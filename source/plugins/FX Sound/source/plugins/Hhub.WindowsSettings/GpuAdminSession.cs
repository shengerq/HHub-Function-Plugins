using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Hhub.WindowsSettings;

internal sealed record GpuAdminRequest(string Command, bool? Enabled = null);
internal sealed record GpuAdminReply(bool Success, GamingControl? Control = null, string? Error = null, bool Administrator = false);

// No arbitrary registry paths, files or command lines are accepted by the broker.
internal static class GpuAdminProtocol
{
    internal static GpuAdminReply Handle(GpuAdminRequest request, Func<bool?, GamingControl> execute)
    {
        try
        {
            return request.Command switch
            {
                "readHags" when request.Enabled is null => new(true, execute(null)),
                "setHags" when request.Enabled is { } enabled => new(true, execute(enabled)),
                "shutdown" when request.Enabled is null => new(true),
                _ => new(false, Error: "授权进程不支持此操作")
            };
        }
        catch (Exception ex) { return new(false, Error: ex.Message); }
    }
}

internal sealed class GpuAdminSession : IGpuAdminSession
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly NamedPipeServerStream _pipe;
    private readonly Process _process;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private bool _disposed;
    public bool IsAlive => !_disposed && _pipe.IsConnected && !_process.HasExited;

    private GpuAdminSession(NamedPipeServerStream pipe, Process process)
    {
        _pipe = pipe; _process = process;
        (_reader, _writer) = PluginPipe.Open(pipe);
    }

    internal static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        using (var identity = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    internal static void VerifyClientProcess(NamedPipeServerStream pipe, int expectedPid)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != expectedPid)
            throw new UnauthorizedAccessException("管理员授权通道身份校验失败");
    }

    internal static async Task<IGpuAdminSession> GrantAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string name = "hhub-gpu-admin-" + Guid.NewGuid().ToString("N");
        var security = CreatePipeSecurity();
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            4096, 4096, security, HandleInheritability.None);
        Process? process = null;
        GpuAdminSession? session = null;
        try
        {
            // This is the only elevation point; the user explicitly clicks the button first.
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(typeof(GpuAdminSession).Assembly.Location)!
            };
            start.ArgumentList.Add(typeof(GpuAdminSession).Assembly.Location);
            start.ArgumentList.Add("--gpu-admin"); start.ArgumentList.Add(name);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            cancellation.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new IOException("无法启动管理员授权进程");
            await pipe.WaitForConnectionAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(60), cancellation);
            using var current = Process.GetCurrentProcess();
            VerifyClientProcess(pipe, process.Id);
            if (process.SessionId != current.SessionId) throw new UnauthorizedAccessException("管理员授权通道会话不匹配");
            session = new(pipe, process);
            string? line = await session._reader.ReadLineAsync(cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
            var reply = JsonSerializer.Deserialize<GpuAdminReply>(line ?? "", Json);
            if (reply is not { Success: true, Administrator: true }) throw new UnauthorizedAccessException(reply?.Error ?? "未取得管理员权限");
            return session;
        }
        catch
        {
            if (session is not null) session.Dispose();
            else { pipe.Dispose(); process?.Dispose(); }
            throw;
        }
    }

    public GamingControl Read() => Call(new("readHags"));
    public GamingControl Set(bool enabled) => Call(new("setHags", enabled));
    private GamingControl Call(GpuAdminRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _writer.WriteLine(JsonSerializer.Serialize(request, Json));
        string? line = _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        if (line is null) throw new IOException("管理员授权通道已关闭");
        var result = JsonSerializer.Deserialize<GpuAdminReply>(line, Json) ?? throw new IOException("管理员授权返回了空结果");
        if (!result.Success) throw new InvalidOperationException(result.Error ?? "管理员操作失败");
        var control = result.Control ?? throw new IOException("管理员操作没有返回可确认状态");
        if (control.Id != "graphics.hags" || control.Kind != "toggle") throw new IOException("管理员操作返回了错误的目标");
        if (request.Command == "setHags" && control.Value != (request.Enabled == true ? "true" : "false"))
            throw new InvalidOperationException("GPU 调度配置的回读尚未确认");
        return control;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_pipe.IsConnected && !_process.HasExited) _writer.WriteLine(JsonSerializer.Serialize(new GpuAdminRequest("shutdown"), Json)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        // Closing the pipe also ends the elevated worker if the ordinary worker exits.
        try { _writer.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally { _reader.Dispose(); _pipe.Dispose(); _process.Dispose(); }
    }

    internal static async Task<int> RunBrokerAsync(string name, int parentPid)
    {
        if (!name.StartsWith("hhub-gpu-admin-", StringComparison.Ordinal) || name.Length != 47 || parentPid <= 0 || !AdminAuthorization.IsAdministrator()) return 2;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != parentPid) return 3;
        using var parent = Process.GetProcessById(parentPid);
        using var current = Process.GetCurrentProcess();
        if (parent.SessionId != current.SessionId) return 3;
        var io = PluginPipe.Open(pipe);
        using var reader = io.Reader; using var writer = io.Writer;
        await writer.WriteLineAsync(JsonSerializer.Serialize(new GpuAdminReply(true, Administrator: true), Json));
        while (true)
        {
            string? line;
            try { line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (Exception ex) when (ex is IOException or TimeoutException) { break; }
            if (line is null) break;
            GpuAdminRequest? request;
            try { request = line.Length <= 1024 ? JsonSerializer.Deserialize<GpuAdminRequest>(line, Json) : null; }
            catch (JsonException) { request = null; }
            var reply = request is null ? new GpuAdminReply(false, Error: "授权请求格式无效")
                : GpuAdminProtocol.Handle(request, WindowsGamingPlatform.ExecutePrivilegedHags);
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Json)); }
            catch (IOException) { break; }
            if (request?.Command == "shutdown") break;
        }
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
