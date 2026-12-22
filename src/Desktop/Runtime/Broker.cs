using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using NetworkManager.Core;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal static class Broker
{
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out uint id);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint id);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    static string Name(Guid id) => "NM3_Work_" + id.ToString("N");
    static void Require(bool value) { if (!value) throw new InvalidDataException(); }

    internal static async Task<(Identity Child, int Code)> Send(HostMessage message, CancellationToken stop, Action<Identity>? readyCallback = null)
    {
        bool elevate = message.NeedsAdmin() && !Session.Elevated;
        Require(HostProtocol.Authorize(message, Identity.Current(), Session.Elevated, elevate || Session.Elevated));
        var id = Guid.NewGuid();
        using var server = new NamedPipeServerStream(Name(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = elevate,
            CreateNoWindow = !elevate,
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--local-worker", id.ToString("N"), Environment.ProcessId.ToString() }
        };
        if (elevate) info.Verb = "runas";
        stop.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new IOException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(18));
        var ct = limit.Token;
        var connect = server.WaitForConnectionAsync(ct);
        var exited = child.WaitForExitAsync(ct);
        Require(await Task.WhenAny(connect, exited) == connect);
        await connect;
        Require(GetNamedPipeClientProcessId(server.SafePipeHandle, out var client) && client == child.Id);
        var identity = new Identity(child.Id, child.StartTime.ToUniversalTime().Ticks);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        Require(payload.Length <= 1024 * 1024);
        await server.WriteAsync(BitConverter.GetBytes(payload.Length), ct);
        await server.WriteAsync(payload, ct);
        byte[] ready = new byte[1];
        await server.ReadExactlyAsync(ready, ct);
        Require(ready[0] == 1);
        if (message.Mode is HostMode.Firewall or HostMode.Reconfigure or HostMode.Drill)
            return (identity, 0);
        // After acknowledgement the worker owns its journal, including if the desktop exits.
        readyCallback?.Invoke(identity);
        await child.WaitForExitAsync();
        return (identity, child.ExitCode);
    }

    internal static async Task<int> Receive(Guid id, int pid)
    {
        Require(id != Guid.Empty && pid > 0 && pid != Environment.ProcessId);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        // UAC can give the elevated token a different default owner (Administrators).
        // Compare the pipe owner to the verified server token, not the child's default owner.
        using var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(limit.Token);
        Require(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) && server == pid);
        using var parent = Process.GetProcessById(pid);
        Require(string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && parent.SessionId == Process.GetCurrentProcess().SessionId);
        Require(OpenProcessToken(parent.Handle, 0x0008 | 0x0002, out var handle)); // TOKEN_QUERY | TOKEN_DUPLICATE
        using var access = handle;
        using var user = new WindowsIdentity(handle.DangerousGetHandle());
        using var current = WindowsIdentity.GetCurrent();
        Require(user.User != null && user.User == current.User);
        var pipeOwner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        Require(pipeOwner != null && pipeOwner.Equals(user.Owner));
        bool admin = new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, limit.Token);
        int length = BitConverter.ToInt32(header);
        Require(length is > 0 and <= 1024 * 1024);
        var payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, limit.Token);
        var msg = HostProtocol.Decode(payload);
        var peer = new Identity(pid, parent.StartTime.ToUniversalTime().Ticks);
        Require(HostProtocol.Authorize(msg, peer, admin, Session.Elevated) && !parent.HasExited);
        async Task Ready() => await pipe.WriteAsync(new byte[] { 1 }, limit.Token);
        if (msg.Mode == HostMode.Check) { await Ready(); return 0; }
        async Task<Identity> Launch(HostMode mode, Guid token, CancellationToken ct) =>
            (await Send(new(mode, Identity.Current(), Token: token), ct)).Child;
        async Task<bool> StopParent()
        {
            Require(admin);
            if (parent.HasExited || !peer.Alive()) return true;
            try { parent.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (parent.HasExited || !peer.Alive()) return true;
                throw;
            }
            try { await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { }
            return parent.HasExited || !peer.Alive();
        }
        return await WindowsHost.Run(msg, Ready, Launch, StopParent);
    }
}
