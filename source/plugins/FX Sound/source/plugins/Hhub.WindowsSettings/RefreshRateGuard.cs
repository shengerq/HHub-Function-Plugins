using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Hhub.WindowsSettings;

// An independent guard restores an unconfirmed temporary mode even if the plugin
// worker exits or its pipe breaks. It shares the host runtime and adds no runtime files.
internal sealed class RefreshRateGuard : IDisposable
{
    internal enum Action { Keep, Restore, NoChange }
    internal sealed record Request(string Gdi, string Identity, NativeDisplay.Luid Adapter, uint TargetId, NativeDisplay.DevMode Original, NativeDisplay.DevMode Target);
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly NamedPipeServerStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly Process _process;
    private bool _finished;
    public DateTimeOffset Deadline { get; } = DateTimeOffset.UtcNow.AddSeconds(15);
    public bool Active => !_finished && !_process.HasExited && DateTimeOffset.UtcNow < Deadline;
    public bool Completed => _process.HasExited;

    public string CollectOutcome()
    {
        if (!Completed) throw new InvalidOperationException("正在还原刷新率");
        string? result = _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
        _finished = true;
        return result ?? "恢复保护进程没有返回可确认结果";
    }

    internal static Action Decide(NativeDisplay.DevMode original, NativeDisplay.DevMode target, NativeDisplay.DevMode current, bool keep)
    {
        if (keep)
        {
            if (!NativeDisplay.SameMode(current, target)) throw new InvalidOperationException("显示模式已变化，未保存过期选择");
            return Action.Keep;
        }
        if (NativeDisplay.SameMode(current, target)) return Action.Restore;
        if (NativeDisplay.SameMode(current, original)) return Action.NoChange;
        throw new InvalidOperationException("刷新率已被外部修改，未覆盖外部选择");
    }

    internal static async Task<bool> WaitForConfirmation(Task<string?> input, TimeSpan timeout)
    {
        try { return await input.WaitAsync(timeout) == "keep"; }
        catch (Exception ex) when (ex is TimeoutException or IOException) { return false; }
    }

    public RefreshRateGuard(Request request)
    {
        string name = "hhub-refresh-" + Guid.NewGuid().ToString("N");
        _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(RefreshRateGuard).Assembly.Location);
        start.ArgumentList.Add("--display-guard"); start.ArgumentList.Add(name);
        _process = Process.Start(start) ?? throw new IOException("无法启动刷新率恢复保护");
        try
        {
            _pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            // AutoFlush touches the pipe immediately. Initialize I/O only after
            // connection, otherwise StreamWriter throws before the guard is ready.
            (_reader, _writer) = PluginPipe.Open(_pipe);
            _writer.WriteLine(JsonSerializer.Serialize(request, Json));
            if (_reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult() != "ready") throw new IOException("刷新率恢复保护未就绪");
        }
        catch { _pipe.Dispose(); _process.Dispose(); throw; }
    }

    public void Finish(bool keep)
    {
        if (_finished) return;
        if (!Active) throw new InvalidOperationException("确认时间已过，刷新率已请求还原");
        _writer.WriteLine(keep ? "keep" : "restore");
        string? result = _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        _finished = true;
        if (result != "ok") throw new InvalidOperationException(result ?? "刷新率保护进程已结束，请重新读取当前状态");
    }
    public void Dispose()
    {
        if (!_finished)
        {
            try { Finish(false); } catch { /* Pipe closure also asks the independent guard to restore. */ }
        }
        _writer.Dispose(); _reader.Dispose(); _pipe.Dispose(); _process.Dispose();
    }

    internal static async Task<int> RunAsync(string name)
    {
        if (!name.StartsWith("hhub-refresh-", StringComparison.Ordinal) || name.Length > 80) return 2;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000);
        var io = PluginPipe.Open(pipe);
        using var reader = io.Reader;
        using var writer = io.Writer;
        var request = JsonSerializer.Deserialize<Request>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!, Json)
            ?? throw new InvalidDataException("刷新率恢复参数缺失");
        if (request.Original.Size != 220 || request.Target.Size != 220 || request.Original.Extra != 0 || request.Target.Extra != 0
            || request.Original.Width == 0 || request.Original.Height == 0 || request.Original.Frequency < 2 || request.Target.Frequency < 2
            || request.Original.Width != request.Target.Width || request.Original.Height != request.Target.Height
            || request.Original.BitsPerPixel != request.Target.BitsPerPixel) throw new InvalidDataException("刷新率恢复参数无效");
        await writer.WriteLineAsync("ready");
        bool keep = await WaitForConfirmation(reader.ReadLineAsync(), TimeSpan.FromSeconds(15));
        string outcome;
        try
        {
            VerifyIdentity(request);
            var current = NativeDisplay.Current(request.Gdi);
            var action = Decide(request.Original, request.Target, current, keep);
            if (action == Action.Keep)
            {
                NativeDisplay.ApplyMode(request.Gdi, request.Target, save: true);
                if (!NativeDisplay.SameMode(NativeDisplay.Current(request.Gdi), request.Target)) throw new InvalidOperationException("刷新率保存后未确认");
            }
            else if (action == Action.Restore)
            {
                NativeDisplay.ApplyMode(request.Gdi, request.Original, save: false);
                if (!NativeDisplay.SameMode(NativeDisplay.Current(request.Gdi), request.Original)) throw new InvalidOperationException("刷新率还原后未确认");
            }
            outcome = "ok";
        }
        catch (Exception ex)
        {
            outcome = ex.Message;
            if (keep)
            {
                try
                {
                    VerifyIdentity(request);
                    if (NativeDisplay.SameMode(NativeDisplay.Current(request.Gdi), request.Target))
                    {
                        NativeDisplay.ApplyMode(request.Gdi, request.Original, save: true);
                        if (!NativeDisplay.SameMode(NativeDisplay.Current(request.Gdi), request.Original)) throw new InvalidOperationException("原始刷新率回读未确认");
                        outcome += "；已还原原始刷新率";
                    }
                }
                catch (Exception restore) { outcome += "；还原未确认：" + restore.Message; }
            }
        }
        try { await writer.WriteLineAsync(outcome); } catch (IOException) { }
        return outcome == "ok" ? 0 : 1;
    }

    private static void VerifyIdentity(Request request)
    {
        var topology = NativeDisplay.Query();
        var matching = topology.Paths.Where(p => p.Target.Available != 0 && p.Target.Id == request.TargetId
            && p.Target.Adapter.Low == request.Adapter.Low && p.Target.Adapter.High == request.Adapter.High).ToArray();
        if (matching.Length != 1) throw new InvalidOperationException("显示器连接已变化，保留外部设置");
        var names = NativeDisplay.Names(matching[0]);
        if (names.Gdi != request.Gdi || !names.Identity.Equals(request.Identity, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("显示器连接已变化，保留外部设置");
        var path = matching[0];
        if (IsCloned(topology, path)) throw new InvalidOperationException("显示复制关系已变化，保留外部设置");
    }

    private static bool IsCloned(NativeDisplay.Topology topology, NativeDisplay.DisplayPath path) => topology.Paths.Count(p =>
        p.Source.Adapter.Low == path.Source.Adapter.Low && p.Source.Adapter.High == path.Source.Adapter.High && p.Source.Id == path.Source.Id) > 1;
}
