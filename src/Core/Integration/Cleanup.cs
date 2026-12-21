using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public sealed record CleanupReport(int Closed, int Failed, bool Available, bool DnsFlushed)
{
    public bool Complete => Failed == 0 && Available && DnsFlushed;
}

// Retry independently of rule publication. Never send DELETE /connections.
public static class Cleanup
{
    public static async Task<CleanupReport> Run(Controller api, Direct[] before, Direct[] after,
        Func<CancellationToken, Task<bool>> flush, CancellationToken stop)
    {
        static string[] Rules(Direct[] entries) => Networks.Temporary(entries)?.Strings("rules") ?? [];
        var delta = Rules(before).ToHashSet();
        delta.SymmetricExceptWith(Rules(after));
        if (delta.Count == 0) return new(0, 0, true, true);
        bool Affected(JsonObject metadata)
        {
            string host = metadata.Str("host").TrimEnd('.').ToLowerInvariant();
            string process = metadata.Str("process");
            if (process == "") process = metadata.Str("processPath");
            process = Path.GetFileName(process);
            IPAddress.TryParse(metadata.Str("destinationIP").Trim(), out var ip);
            return delta.Any(rule =>
            {
                string[] pair = rule.Split(',');
                return pair[0] switch
                {
                    "IP-CIDR" => ip != null && IPNetwork.Parse(pair[1]).Contains(ip),
                    "DOMAIN" => host == pair[1],
                    "DOMAIN-SUFFIX" => host == pair[1] || host.EndsWith("." + pair[1], StringComparison.Ordinal),
                    "PROCESS-NAME" => process.Equals(pair[1], StringComparison.OrdinalIgnoreCase),
                    _ => false
                };
            });
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        int closed = 0, failed = 0;
        bool available = true, dns = false;
        try
        {
            var snapshot = await api.Send(Call.Connections, deadline.Token);
            Check.That(snapshot?["connections"] is JsonArray);
            foreach (var item in snapshot!.Rows("connections").Where(x => Affected(x.Obj("metadata"))))
            {
                deadline.Token.ThrowIfCancellationRequested();
                try { await api.Send(Call.Close, deadline.Token, item.Str("id")); closed++; }
                catch (InvalidDataException) { failed++; }
            }
        }
        catch (Exception) when (!stop.IsCancellationRequested) { available = false; }
        stop.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try { dns = await flush(limit.Token).WaitAsync(limit.Token); }
        catch (Exception) when (!stop.IsCancellationRequested) { dns = false; }
        return new(closed, failed, available, dns);
    }
    internal static async Task<bool> FlushWindows(CancellationToken stop)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"))
        {
            ArgumentList = { "/flushdns" },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        await Worker.Run(info, TimeSpan.FromSeconds(5), stop);
        return true;
    }
}
