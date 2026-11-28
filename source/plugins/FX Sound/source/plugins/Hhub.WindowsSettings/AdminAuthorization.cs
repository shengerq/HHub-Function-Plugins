using System.ComponentModel;
using System.Security.Principal;

namespace Hhub.WindowsSettings;

internal sealed record AdminAuthorizationState(bool Authorized, bool Requesting, string? Notice, long Revision);
internal interface IGpuAdminSession : IDisposable
{
    bool IsAlive { get; }
    GamingControl Read();
    GamingControl Set(bool enabled);
}

// UAC is launched only in response to the explicit authorize command. No settings
// are written during authorization. The host and ordinary worker stay unelevated.
internal sealed class AdminAuthorization : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Func<CancellationToken, Task<IGpuAdminSession>> _grant;
    private readonly bool _localAdmin;
    private IGpuAdminSession? _session;
    private AdminAuthorizationState _state;
    private bool _disposed;

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    internal AdminAuthorization(Func<CancellationToken, Task<IGpuAdminSession>>? grant = null, bool? localAdmin = null)
    {
        _localAdmin = localAdmin ?? IsAdministrator();
        _grant = grant ?? GpuAdminSession.GrantAsync;
        _state = new(_localAdmin, false, null, 0);
    }
    internal AdminAuthorizationState State
    {
        get
        {
            lock (_gate)
            {
                if (_session is not null && !_session.IsAlive) Disconnect("管理员授权连接已关闭，请重新授权。");
                return _state;
            }
        }
    }
    internal bool HasSession { get { lock (_gate) return _session?.IsAlive == true; } }

    internal void Begin()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_localAdmin || _session?.IsAlive == true || _state.Requesting) return;
            if (_session is not null) { _session.Dispose(); _session = null; }
            _state = new(false, true, null, _state.Revision + 1);
        }
        _ = Task.Run(async () =>
        {
            IGpuAdminSession? acquired = null;
            try
            {
                acquired = await _grant(_cancellation.Token);
                lock (_gate)
                {
                    if (_disposed || _cancellation.IsCancellationRequested) return;
                    if (!acquired.IsAlive) throw new IOException("管理员授权进程未就绪");
                    _session = acquired; acquired = null;
                    _state = new(true, false, null, _state.Revision + 1);
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (!_disposed) _state = new(false, false,
                        ex is Win32Exception { NativeErrorCode: 1223 } ? "已取消管理员授权。" : "管理员授权失败：" + ex.Message, _state.Revision + 1);
                }
            }
            finally { acquired?.Dispose(); }
        });
    }

    internal GamingControl Read() => Call(session => session.Read());
    internal GamingControl Set(bool enabled) => Call(session => session.Set(enabled));
    private GamingControl Call(Func<IGpuAdminSession, GamingControl> action)
    {
        lock (_gate)
        {
            if (_session?.IsAlive != true) throw new InvalidOperationException("请先给予管理员授权。");
            try { return action(_session); }
            catch (Exception ex) when (ex is IOException or TimeoutException or System.Text.Json.JsonException)
            {
                Disconnect("管理员授权连接异常，请重新授权。");
                throw new InvalidOperationException(_state.Notice, ex);
            }
        }
    }
    private void Disconnect(string notice)
    {
        _session?.Dispose(); _session = null;
        _state = new(_localAdmin, false, notice, _state.Revision + 1);
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _cancellation.Cancel();
            _session?.Dispose(); _session = null;
            _state = new(false, false, null, _state.Revision + 1);
        }
    }
}
