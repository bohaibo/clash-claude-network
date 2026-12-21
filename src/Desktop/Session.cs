using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NetworkManager;

internal static class Session
{
    public static bool Elevated => new WindowsPrincipal(WindowsIdentity.GetCurrent())
        .IsInRole(WindowsBuiltInRole.Administrator);

    public static readonly string Id = "NM3_" + Convert.ToHexString(SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{WindowsIdentity.GetCurrent().User}:{Process.GetCurrentProcess().SessionId}")))[..24];

    public static async Task Activate()
    {
        using var pipe = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(deadline.Token);
        await pipe.WriteAsync(new byte[] { 1 }, deadline.Token);
    }

    public static async Task Listen(Action activate, CancellationToken stop)
    {
        using var pipe = new NamedPipeServerStream(Id, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        var request = new byte[1];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(stop);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(1000);
                if (await pipe.ReadAsync(request, timeout.Token) == 1 && request[0] == 1)
                    activate();
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) { if (!pipe.IsConnected) await Task.Delay(100, stop); }
            finally { if (pipe.IsConnected) pipe.Disconnect(); }
        }
    }
}

// This broker only performs a fixed, one-shot identity/roundtrip test.
// No runas, UAC, shell, arbitrary arguments or configuration protocol in phase 1.
internal static class Worker
{
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    static string Name(Guid id) => "NM3_Check_" + id.ToString("N");

    public static async Task<int> Answer(Guid id, int parent)
    {
        using var deadline = new CancellationTokenSource(4000);
        using var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != parent)
            return 4;
        var challenge = new byte[32];
        await pipe.ReadExactlyAsync(challenge, deadline.Token);
        await pipe.WriteAsync(SHA256.HashData(challenge), deadline.Token);
        return 0;
    }

    public static async Task<bool> Probe()
    {
        var id = Guid.NewGuid();
        using var server = new NamedPipeServerStream(Name(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        using var deadline = new CancellationTokenSource(8000);
        var token = deadline.Token;
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "--probe-worker", id.ToString("N"), Environment.ProcessId.ToString() }
        };
        using var child = Process.Start(info) ?? throw new IOException();
        try
        {
            await server.WaitForConnectionAsync(token);
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out uint peer) || peer != child.Id)
                return false;
            var nonce = RandomNumberGenerator.GetBytes(32);
            await server.WriteAsync(nonce, token);
            var reply = new byte[32];
            await server.ReadExactlyAsync(reply, token);
            await child.WaitForExitAsync(token);
            return child.ExitCode == 0 && CryptographicOperations.FixedTimeEquals(reply, SHA256.HashData(nonce));
        }
        finally { if (!child.HasExited) child.Kill(); }
    }
}
