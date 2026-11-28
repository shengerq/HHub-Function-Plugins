using System.Globalization;

namespace Hhub.WindowsSettings;

public sealed partial class WindowsGamingPlatform
{
    private sealed record DisplayIdentity(string Id, string Name, string Gdi, string DevicePath, NativeDisplay.Luid Adapter, uint TargetId);
    private (DisplayIdentity Display, NativeDisplay.Topology Topology, int Index) Resolve(string id)
    {
        string[] parts = id.Split('.');
        if (parts.Length != 3 || !_displays.TryGetValue(parts[1], out var display)) throw new InvalidOperationException("显示器当前不可用");
        var topology = NativeDisplay.Query();
        int index = Array.FindIndex(topology.Paths, p => p.Target.Available != 0 && p.Target.Id == display.TargetId
            && p.Target.Adapter.Low == display.Adapter.Low && p.Target.Adapter.High == display.Adapter.High);
        if (index < 0) throw new InvalidOperationException("显示器已断开");
        var names = NativeDisplay.Names(topology.Paths[index]);
        if (names.Gdi != display.Gdi || !names.Identity.Equals(display.DevicePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("显示器连接已变化，请重新进入此页面");
        return (display, topology, index);
    }
    private static bool IsCloned(NativeDisplay.Topology topology, NativeDisplay.DisplayPath path) => topology.Paths.Count(p =>
        p.Source.Id == path.Source.Id && p.Source.Adapter.Low == path.Source.Adapter.Low && p.Source.Adapter.High == path.Source.Adapter.High) > 1;

    private GamingControl ReadDisplay(string id)
    {
        var (display, topology, index) = Resolve(id);
        var path = topology.Paths[index];
        string group = "显示 · " + display.Name;
        string setting = id.Split('.')[2];
        if (setting == "refresh")
        {
            if (_guards.TryGetValue(id, out var completed) && completed.Completed)
            {
                try
                {
                    string outcome = completed.CollectOutcome();
                    if (outcome != "ok") _displayNotices[id] = "自动还原未确认：" + outcome;
                }
                catch (Exception ex) { _displayNotices[id] = "自动还原未确认：" + ex.Message; }
                _guards.Remove(id); completed.Dispose();
            }
            var current = NativeDisplay.Current(display.Gdi);
            var modes = NativeDisplay.Modes(display.Gdi);
            var options = modes.Select(m => new GamingOption(m.Frequency.ToString(CultureInfo.InvariantCulture),
                m.Frequency == current.Frequency && path.Target.Refresh.Hertz > 1 && Math.Abs(path.Target.Refresh.Hertz - m.Frequency) < 1
                    ? path.Target.Refresh.Hertz.ToString("0.##", CultureInfo.InvariantCulture) + " Hz" : m.Frequency + " Hz")).ToArray();
            bool cloned = IsCloned(topology, path);
            bool pending = _guards.ContainsKey(id);
            bool accepting = pending && _guards[id].Active;
            string? pendingMessage = pending ? accepting ? $"请在 {Math.Max(1, (int)Math.Ceiling((_guards[id].Deadline - DateTimeOffset.UtcNow).TotalSeconds))} 秒内保留更改，否则自动还原。" : "正在还原刷新率…" : null;
            return new(id, group, "屏幕刷新率", "choice", current.Frequency.ToString(CultureInfo.InvariantCulture), !cloned && options.Length > 0 && current.Frequency > 1 && !pending,
                cloned ? "复制显示模式共享同一显示源，请先切换为扩展模式。" : pending ? pendingMessage : options.Length == 0 ? "驱动没有提供当前分辨率的可选刷新率。" : current.Frequency < 2 ? "无法确认当前刷新率，暂不允许更改。" : _displayNotices.GetValueOrDefault(id),
                options, Confirmation: pending ? accepting ? id : "restoring" : null);
        }
        if (setting == "hdr")
        {
            var modern = new NativeDisplay.ColorInfo2 { Header = NativeDisplay.MakeHeader<NativeDisplay.ColorInfo2>(15, path.Target.Adapter, path.Target.Id) };
            int result = NativeDisplay.GetColorInfo2(ref modern);
            bool supported, enabled, limited;
            string? uncertain = null;
            if (result == 0)
            {
                supported = (modern.Flags & 16) != 0; enabled = (modern.Flags & 32) != 0; limited = (modern.Flags & 8) != 0;
            }
            else
            {
                var old = new NativeDisplay.ColorInfo { Header = NativeDisplay.MakeHeader<NativeDisplay.ColorInfo>(9, path.Target.Adapter, path.Target.Id) };
                NativeDisplay.Check(NativeDisplay.GetColorInfo(ref old), "无法读取 HDR 状态");
                // On older Windows, forced wide color is not evidence of HDR.
                supported = (old.Flags & 1) != 0 && (old.Flags & 4) == 0 && HdrEdid.SupportsHdr(display.DevicePath);
                if (!supported && (old.Flags & 1) != 0 && (old.Flags & 4) == 0) uncertain = "旧版 Windows 接口无法确认此显示链路的 HDR 能力。";
                enabled = supported && (old.Flags & 2) != 0; limited = (old.Flags & 8) != 0;
            }
            return new(id, group, "使用 HDR", "toggle", uncertain is not null ? null : enabled ? "true" : "false", supported && !limited,
                !supported ? uncertain ?? "此显示器或当前连接不支持 HDR。" : limited ? "HDR 受到系统策略或当前显示状态限制。" : null);
        }
        if (setting == "drr")
        {
            bool enabled = (path.Flags & 16) != 0;
            var prepared = PrepareDynamic(topology, index, !enabled);
            return new(id, group, "动态刷新率", "toggle", enabled ? "true" : "false", prepared.Supported,
                prepared.Supported ? null : prepared.Reason);
        }
        throw new ArgumentException("未知显示设置");
    }

    private GamingControl WriteDisplay(string id, string value)
    {
        var (display, topology, index) = Resolve(id);
        var path = topology.Paths[index];
        string setting = id.Split('.')[2];
        if (setting == "refresh")
        {
            if (IsCloned(topology, path)) throw new InvalidOperationException("复制显示模式不能单独修改一块屏幕");
            if (_guards.ContainsKey(id)) throw new InvalidOperationException("请先确认或还原上次刷新率更改");
            var mode = NativeDisplay.Modes(display.Gdi).Where(m => m.Frequency.ToString(CultureInfo.InvariantCulture) == value).ToArray();
            if (mode.Length != 1) throw new ArgumentException("刷新率已失效，请重新选择");
            var original = NativeDisplay.Current(display.Gdi);
            var target = original; target.Frequency = mode[0].Frequency;
            if (NativeDisplay.SameMode(original, target)) return ReadDisplay(id);
            var guard = new RefreshRateGuard(new(display.Gdi, display.DevicePath, path.Target.Adapter, path.Target.Id, original, target));
            try
            {
                NativeDisplay.ApplyMode(display.Gdi, target, save: false);
                if (!NativeDisplay.SameMode(NativeDisplay.Current(display.Gdi), target)) throw new InvalidOperationException("新刷新率未确认，已请求还原");
                _guards[id] = guard;
                _displayNotices.Remove(id);
            }
            catch { guard.Dispose(); throw; }
            return ReadDisplay(id);
        }
        if (value is not ("true" or "false")) throw new ArgumentException("开关参数无效");
        bool enabled = value == "true";
        if (setting == "hdr")
        {
            var modern = new NativeDisplay.ColorInfo2 { Header = NativeDisplay.MakeHeader<NativeDisplay.ColorInfo2>(15, path.Target.Adapter, path.Target.Id) };
            bool newApi = NativeDisplay.GetColorInfo2(ref modern) == 0;
            var change = new NativeDisplay.SetColor { Header = NativeDisplay.MakeHeader<NativeDisplay.SetColor>(newApi ? 16u : 10u, path.Target.Adapter, path.Target.Id), Flags = enabled ? 1u : 0u };
            NativeDisplay.Check(NativeDisplay.SetColorState(ref change), "Windows 拒绝更改 HDR");
        }
        else if (setting == "drr")
        {
            var prepared = PrepareDynamic(topology, index, enabled);
            if (!prepared.Supported) throw new InvalidOperationException(prepared.Reason);
            NativeDisplay.Check(NativeDisplay.SetDisplayConfig((uint)prepared.Paths.Length, prepared.Paths, (uint)topology.Modes.Length, topology.Modes, 0x280A0 | 0x200), "动态刷新率更改失败");
        }
        else throw new ArgumentException("未知显示设置");
        var actual = ReadDisplay(id);
        if (actual.Value != value) throw new InvalidOperationException("更改后的显示状态未确认");
        return actual;
    }

    private static (bool Supported, string? Reason, NativeDisplay.DisplayPath[] Paths) PrepareDynamic(NativeDisplay.Topology topology, int index, bool enable)
    {
        var paths = (NativeDisplay.DisplayPath[])topology.Paths.Clone();
        var path = paths[index];
        if (!topology.VirtualRefreshAware || (path.Flags & 8) == 0) return (false, "当前 Windows 或驱动未提供动态刷新率配置。", paths);
        if (IsCloned(topology, path)) return (false, "复制显示模式不支持单屏动态刷新率调整。", paths);
        uint modeIndex = path.Target.ModeIndex >> 16;
        if (modeIndex >= topology.Modes.Length || topology.Modes[modeIndex].Type != 2) return (false, "无法确认此屏幕的物理刷新率。", paths);
        var physical = topology.Modes[modeIndex].VSync;
        if (physical.Numerator == 0 || physical.Denominator == 0) return (false, "无法确认此屏幕的物理刷新率。", paths);
        if (enable && physical.Hertz < 119) return (false, "当前物理刷新率低于 120 Hz，不能启用动态刷新率。", paths);
        path.Flags = enable ? path.Flags | 16 : path.Flags & ~16u;
        path.Target.Refresh = enable ? new() { Numerator = physical.Numerator, Denominator = checked(physical.Denominator * 2) } : physical;
        paths[index] = path;
        // VALIDATE performs no display change. Never infer support from refresh rate alone.
        int result = NativeDisplay.SetDisplayConfig((uint)paths.Length, paths, (uint)topology.Modes.Length, topology.Modes, 0x28060);
        return result == 0 ? (true, null, paths) : (false, "此显示器或驱动未通过动态刷新率配置校验。", paths);
    }
}
