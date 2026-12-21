using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using NetworkManager.Core.Recovery;

namespace NetworkManager.Core.Integration;

internal static class Check
{
    public static void That([DoesNotReturnIf(false)] bool condition, string reason = "集成验证失败")
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}

public enum Call { Config, Proxies, Rules, Connections, Reload, Close, DisableTun }
public interface IChannel
{
    Task<Stream> Connect(CancellationToken stop);
}

// No TCP fallback. Verify the peer before writing even the first authorization byte.
internal sealed class WindowsChannel(string pipe, Identity expected) : IChannel
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);

    public async Task<Stream> Connect(CancellationToken stop)
    {
        Check.That(expected.Alive() && Controller.UniquePipe([pipe]) == pipe);
        var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await stream.ConnectAsync(3000, stop);
            Check.That(GetNamedPipeServerProcessId(stream.SafePipeHandle, out uint pid) &&
                pid == expected.Pid && expected.Alive(), "管道归属已变化");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}

public sealed class Controller(IChannel channel, string secret)
{
    const int Limit = 32 * 1024 * 1024;
    public static string UniquePipe(IEnumerable<string> names)
    {
        var hits = names.Where(n => n.StartsWith("verge-mihomo-", StringComparison.OrdinalIgnoreCase)).ToArray();
        Check.That(hits.Length == 1 && Regex.IsMatch(hits[0], @"\Averge-mihomo-[a-zA-Z0-9_-]{1,128}\z"), "控制管道缺失或不唯一");
        return hits[0];
    }
    public static async Task<byte[]> Read(Stream input, CancellationToken stop)
    {
        using var reader = new BufferedStream(input, 16384);
        var octet = new byte[1];
        int overhead = 0;
        async Task<string> Line()
        {
            var line = new StringBuilder();
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                Check.That(++overhead <= 1024 * 1024 && line.Length <= 8192);
                await reader.ReadExactlyAsync(octet, stop);
                if (octet[0] == 13)
                {
                    await reader.ReadExactlyAsync(octet, stop);
                    Check.That(octet[0] == 10);
                    return line.ToString();
                }
                Check.That(octet[0] is >= 32 and < 127 or 9);
                line.Append((char)octet[0]);
            }
        }
        for (int interim = 0; interim < 5; interim++)
        {
            string status = await Line();
            Check.That(Regex.IsMatch(status, @"\AHTTP/1\.[01] [12][0-9]{2}( |$)"), "控制器响应无效");
            int code = int.Parse(status.AsSpan(9, 3), CultureInfo.InvariantCulture);
            int? length = null;
            bool chunks = false;
            for (int count = 0; ; count++)
            {
                var line = await Line();
                if (line == "") break;
                int sep = line.IndexOf(':');
                Check.That(count < 128 && sep > 0 && Regex.IsMatch(line[..sep], @"\A[A-Za-z0-9_-]+\z"));
                var value = line[(sep + 1)..].Trim();
                switch (line[..sep].ToLowerInvariant())
                {
                    case "transfer-encoding":
                        Check.That(!chunks && length == null && value.Equals("chunked", StringComparison.OrdinalIgnoreCase));
                        chunks = true;
                        break;
                    case "content-length":
                        Check.That(!chunks && length == null);
                        Check.That(int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= Limit);
                        length = n;
                        break;
                }
            }
            if (code < 200 || code == 204)
            {
                Check.That(code != 101 && !chunks && length.GetValueOrDefault() == 0);
                if (code == 204) return [];
                continue;
            }
            if (length is int size)
            {
                var bytes = new byte[size];
                await reader.ReadExactlyAsync(bytes, stop);
                return bytes;
            }
            Check.That(chunks);
            using var body = new MemoryStream();
            while (true)
            {
                string text = (await Line()).Split(';', 2)[0];
                Check.That(text.Length <= 8 && int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _));
                int n = int.Parse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                Check.That(n >= 0 && n <= Limit - body.Length);
                if (n == 0)
                {
                    while (true)
                    {
                        string trailer = await Line();
                        if (trailer == "") return body.ToArray();
                        Check.That(trailer.IndexOf(':') > 0 && !Regex.IsMatch(trailer, "^(Content-Length|Transfer-Encoding):", RegexOptions.IgnoreCase));
                    }
                }
                byte[] part = new byte[n];
                await reader.ReadExactlyAsync(part, stop);
                Check.That(await Line() == "");
                body.Write(part);
            }
        }
        throw new InvalidDataException();
    }

    public async Task<JsonObject?> Send(Call operation, CancellationToken stop, string? value = null)
    {
        Check.That(secret.Length <= 4096 && secret.All(c => c is >= '!' and <= '~'));
        var target = operation switch
        {
            Call.DisableTun when value == null => "PATCH /configs",
            Call.Config => "GET /configs",
            Call.Rules => "GET /rules",
            Call.Proxies => "GET /proxies",
            Call.Connections => "GET /connections",
            Call.Reload when !string.IsNullOrEmpty(value) => "PUT /configs?force=true",
            Call.Close when Guid.TryParseExact(value, "D", out _) => "DELETE /connections/" + value,
            _ => throw new InvalidDataException()
        };
        byte[] body = operation == Call.Reload ? JsonSerializer.SerializeToUtf8Bytes(new { payload = value }) : operation == Call.DisableTun ? JsonSerializer.SerializeToUtf8Bytes(new { tun = new { enable = false } }) : [];
        var header = Encoding.ASCII.GetBytes($"{target} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nAuthorization: Bearer {secret}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        bool query = operation is not (Call.Reload or Call.Close or Call.DisableTun);
        for (int i = 0; ; i++)
        {
            try
            {
                using var pipe = await channel.Connect(token).WaitAsync(token);
                using var registration = token.Register(pipe.Dispose);
                await pipe.WriteAsync(header, token);
                await pipe.WriteAsync(body, token);
                await pipe.FlushAsync(token);
                var data = await Read(pipe, token);
                token.ThrowIfCancellationRequested();
                if (data.Length == 0 && !query) return null;
                Check.That(data.Length != 0);
                return Files.Json(data);
            }
            catch (IOException) when (query && i < 2 && !token.IsCancellationRequested)
            { await Task.Delay(100, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { throw new InvalidDataException("控制器应答不完整或请求失败"); }
        }
    }
}
