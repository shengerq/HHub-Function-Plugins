using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hhub.WindowsSettings;

public sealed partial class WindowsGamingPlatform : IGamingSettingsPlatform
{
    private const string GameBarKey = @"Software\Microsoft\GameBar";
    private static readonly Dictionary<string, (string Title, uint Get, uint Set, int Min, int Max)> InputSettings = new()
    {
        ["input.pointerSpeed"] = ("鼠标指针速度", 0x70, 0x71, 1, 20),
        ["input.repeatDelay"] = ("键盘重复延迟", 0x16, 0x17, 0, 3),
        ["input.repeatSpeed"] = ("键盘重复速度", 0xA, 0xB, 0, 31)
    };
    private readonly Dictionary<string, DisplayIdentity> _displays = [];
    private readonly Dictionary<string, RefreshRateGuard> _guards = [];
    private readonly Dictionary<string, string> _displayNotices = [];

    public IReadOnlyList<GamingControl> Enumerate()
    {
        var result = new List<GamingControl>();
        try
        {
            var topology = NativeDisplay.Query();
            foreach (var path in topology.Paths.Where(p => p.Target.Available != 0 && (p.Flags & 1) != 0))
            {
                var names = NativeDisplay.Names(path);
                string identity = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(names.Identity)))[..20];
                string label = names.Name + " · " + names.Gdi.Replace(@"\\.\DISPLAY", "显示器 ", StringComparison.OrdinalIgnoreCase);
                _displays[identity] = new(identity, label, names.Gdi, names.Identity, path.Target.Adapter, path.Target.Id);
                foreach (string setting in new[] { "refresh", "hdr", "drr" })
                {
                    string id = $"display.{identity}.{setting}";
                    try { result.Add(Read(id)); }
                    catch (Exception ex) { result.Add(new(id, "显示 · " + names.Name, setting switch { "refresh" => "屏幕刷新率", "hdr" => "使用 HDR", _ => "动态刷新率" }, setting == "refresh" ? "choice" : "toggle", null, false, ex.Message)); }
                }
            }
            if (_displays.Count == 0) throw new InvalidOperationException("当前会话没有可读取的活动显示器。");
        }
        catch (Exception ex)
        {
            foreach (var (key, title) in new[] { ("refresh", "屏幕刷新率"), ("hdr", "使用 HDR"), ("drr", "动态刷新率") })
                result.Add(new("display.unavailable." + key, "显示", title, key == "refresh" ? "choice" : "toggle", null, false, ex.Message));
        }
        foreach (string id in new[] { "power.plan", "graphics.hags", "gaming.mode", "gaming.controllerBar" }.Concat(InputSettings.Keys))
        {
            try { result.Add(Read(id)); }
            catch (Exception ex) { result.Add(new(id, id.StartsWith("power") ? "电源" : id.StartsWith("graphics") ? "图形" : id.StartsWith("input") ? "输入" : "游戏", Title(id), id == "power.plan" ? "choice" : InputSettings.ContainsKey(id) ? "slider" : "toggle", null, false, ex.Message, Minimum: InputSettings.TryGetValue(id, out var input) ? input.Min : 0, Maximum: InputSettings.TryGetValue(id, out input) ? input.Max : 100)); }
        }
        return result;
    }

    public GamingControl Read(string id)
    {
        if (id.StartsWith("display.")) return ReadDisplay(id);
        if (id == "power.plan") return ReadPower();
        if (id == "graphics.hags") return ReadHags();
        if (InputSettings.TryGetValue(id, out var input))
        {
            if (!GetInput(input.Get, 0, out uint value, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取输入设置");
            return new(id, "输入", input.Title, "slider", value.ToString(CultureInfo.InvariantCulture), Minimum: input.Min, Maximum: input.Max);
        }
        string valueName = RegistryValueName(id);
        using var key = Registry.CurrentUser.OpenSubKey(GameBarKey);
        if (key?.GetValue(valueName) is not int boolean || boolean is not (0 or 1))
            return new(id, "游戏", Title(id), "toggle", null, false, "Windows 尚未提供可确认的此项状态。");
        return new(id, "游戏", Title(id), "toggle", boolean == 1 ? "true" : "false");
    }

    public GamingControl Write(string id, string value)
    {
        var current = Read(id);
        if (!current.Available) throw new InvalidOperationException(current.Notice ?? "此设置不可用");
        if (id.StartsWith("display.")) return WriteDisplay(id, value);
        if (id == "power.plan")
        {
            if (current.Options?.Any(o => o.Value == value) != true || !Guid.TryParse(value, out var scheme)) throw new ArgumentException("电源计划不存在");
            NativeDisplay.Check((int)PowerSetActiveScheme(nint.Zero, ref scheme), "电源计划切换失败");
        }
        else if (id == "graphics.hags") return WriteHags(value);
        else if (InputSettings.TryGetValue(id, out var input))
        {
            if (!int.TryParse(value, CultureInfo.InvariantCulture, out int number) || number < input.Min || number > input.Max) throw new ArgumentException("输入参数超出有效范围");
            bool success = id == "input.pointerSpeed" ? SetInput(input.Set, 0, (nint)number, 3) : SetInput(input.Set, (uint)number, nint.Zero, 3);
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 未接受输入设置");
        }
        else
        {
            if (value is not ("true" or "false")) throw new ArgumentException("开关参数无效");
            using var key = Registry.CurrentUser.OpenSubKey(GameBarKey, writable: true) ?? throw new InvalidOperationException("Windows 游戏设置不存在");
            key.SetValue(RegistryValueName(id), value == "true" ? 1 : 0, RegistryValueKind.DWord);
            key.Flush();
        }
        var confirmed = Read(id);
        if (!confirmed.Available || confirmed.Value != value) throw new InvalidOperationException("更改后的状态尚未确认");
        return confirmed;
    }

    private static string RegistryValueName(string id) => id switch
    {
        "gaming.mode" => "AutoGameModeEnabled", "gaming.controllerBar" => "UseNexusForGameBarEnabled", _ => throw new ArgumentException("未知设置")
    };
    private static string Title(string id) => id switch
    {
        "power.plan" => "电源计划", "graphics.hags" => "硬件加速 GPU 调度", "gaming.mode" => "游戏模式",
        "gaming.controllerBar" => "允许控制器打开 Game Bar", _ => InputSettings.TryGetValue(id, out var value) ? value.Title : id
    };

    private static GamingControl ReadPower()
    {
        NativeDisplay.Check((int)PowerGetActiveScheme(nint.Zero, out nint pointer), "无法读取当前电源计划");
        Guid active;
        try { active = Marshal.PtrToStructure<Guid>(pointer); }
        finally { LocalFree(pointer); }
        var options = new List<GamingOption>();
        for (uint index = 0; index < 128; index++)
        {
            uint size = 16; byte[] buffer = new byte[16];
            uint code = PowerEnumerate(nint.Zero, nint.Zero, nint.Zero, 16, index, buffer, ref size);
            if (code == 259) break;
            NativeDisplay.Check((int)code, "无法枚举电源计划");
            if (size != 16) throw new InvalidOperationException("电源计划标识格式异常");
            var scheme = new Guid(buffer);
            uint nameSize = 0;
            code = PowerReadFriendlyName(nint.Zero, ref scheme, nint.Zero, nint.Zero, null, ref nameSize);
            if (code is not (0 or 234) || nameSize > 65536) throw new InvalidOperationException("无法读取电源计划名称");
            byte[] name = new byte[nameSize];
            NativeDisplay.Check((int)PowerReadFriendlyName(nint.Zero, ref scheme, nint.Zero, nint.Zero, name, ref nameSize), "无法读取电源计划名称");
            options.Add(new(scheme.ToString(), System.Text.Encoding.Unicode.GetString(name).TrimEnd('\0')));
        }
        bool found = options.Any(o => o.Value == active.ToString());
        return new("power.plan", "电源", "电源计划", "choice", active.ToString(), found, found ? null : "当前电源计划不可枚举，无法安全切换。", options.ToArray());
    }

    public GamingControl Confirm(string id, bool keep)
    {
        if (!_guards.Remove(id, out var guard)) throw new InvalidOperationException("刷新率确认已过期");
        using (guard) guard.Finish(keep);
        return Read(id);
    }
    public void Dispose()
    {
        var failures = new List<string>();
        foreach (var guard in _guards.Values)
        {
            try
            {
                if (guard.Completed)
                {
                    string outcome = guard.CollectOutcome();
                    if (outcome != "ok") failures.Add(outcome);
                }
                else guard.Finish(false);
            }
            catch (Exception ex) { failures.Add(ex.Message); }
            finally { guard.Dispose(); }
        }
        _guards.Clear();
        if (failures.Count > 0) throw new InvalidOperationException("退出时刷新率恢复未确认：" + string.Join("；", failures));
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetInput(uint action, uint param, out uint value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInput(uint action, uint param, nint value, uint flags);
    [DllImport("powrprof.dll")] private static extern uint PowerEnumerate(nint root, nint scheme, nint subgroup, uint accessor, uint index, [Out] byte[] buffer, ref uint size);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(nint root, out nint scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(nint root, ref Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerReadFriendlyName(nint root, ref Guid scheme, nint subgroup, nint setting, [Out] byte[]? buffer, ref uint size);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
