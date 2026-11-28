using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Hhub.WindowsSettings;

internal sealed class WindowsSettingsPlatform(WindowsGamingPlatform settings) : IGamingSettingsPlatform
{
    private readonly PowerDisplay _monitors = new();

    private readonly Dictionary<string, string> _displayGroups = new(StringComparer.Ordinal);

    public IReadOnlyList<GamingControl> Enumerate()
    {
        var monitorControls = _monitors.Enumerate();
        foreach (var control in monitorControls)
            _displayGroups[control.Id.Split('.')[1]] = control.Group;
        return [.. monitorControls, .. settings.Enumerate().Select(MatchDisplayGroup)];
    }

    public GamingControl Read(string id) => IsMonitorControl(id) ? _monitors.Read(id) : MatchDisplayGroup(settings.Read(id));
    public GamingControl Write(string id, string value) => IsMonitorControl(id) ? _monitors.Write(id, value) : MatchDisplayGroup(settings.Write(id, value));
    public GamingControl Confirm(string id, bool keep) => MatchDisplayGroup(settings.Confirm(id, keep));

    private static bool IsMonitorControl(string id) => id.StartsWith("monitor.", StringComparison.Ordinal);

    private GamingControl MatchDisplayGroup(GamingControl control) =>
        control.Id.Split('.') is ["display", var monitor, _] && _displayGroups.TryGetValue(monitor, out string? group)
            ? control with { Group = group } : control;

    public void Dispose() => settings.Dispose();
}

internal sealed class PowerDisplay
{
    private sealed record Monitor(string Gdi, string Name, string Path, bool BuiltIn);
    private readonly Dictionary<string, Monitor> _monitors = new(StringComparer.Ordinal);
    private static readonly string[] ExternalControls = ["brightness", "contrast", "volume"];

    public List<GamingControl> Enumerate()
    {
        var rows = new List<GamingControl>();
        Monitor[] active;
        try { active = GetMonitors(); }
        catch (Exception error) when (CanReport(error)) { return rows; }
        foreach (var display in active)
        {
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(display.Path)))[..20];
            _monitors[hash] = display;
            foreach (string feature in display.BuiltIn ? new[] { "brightness" } : ExternalControls)
                rows.Add(Read($"monitor.{hash}.{feature}"));
        }
        return rows;
    }

    public GamingControl Read(string id) => ReadOrWrite(id, null);

    public GamingControl Write(string id, string value)
    {
        if (!int.TryParse(value, CultureInfo.InvariantCulture, out int percent) || percent is < 0 or > 100)
            throw new ArgumentException("请输入 0 到 100 的调节值");
        return ReadOrWrite(id, percent);
    }

    private GamingControl ReadOrWrite(string id, int? requested)
    {
        string[] parts = id.Split('.');
        if (parts is not ["monitor", var hash, var feature] || !_monitors.TryGetValue(hash, out var monitor))
            throw new ArgumentException("未知的显示器");
        string title = feature switch
        {
            "brightness" => "亮度",
            "contrast" when !monitor.BuiltIn => "对比度",
            "volume" when !monitor.BuiltIn => "显示器音量",
            _ => throw new ArgumentException("未知的显示器调节项")
        };
        string group = "显示 · " + monitor.Name;
        try
        {
            var matches = GetMonitors().Where(item => item.Gdi.Equals(monitor.Gdi, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || !matches[0].Path.Equals(monitor.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("显示器已断开、换接或共享显示源，请重新打开此页面。");
            int percent = monitor.BuiltIn ? ReadInternal(monitor, requested) : ReadExternal(monitor, feature, requested);
            return new(id, group, title, "slider", percent.ToString(CultureInfo.InvariantCulture), Maximum: 100);
        }
        catch (Exception error) when (requested is null && CanReport(error))
        {
            return new(id, group, title, "slider", null, false, error.Message, Maximum: 100);
        }
    }

    private static bool CanReport(Exception error) =>
        error is InvalidOperationException or ManagementException or COMException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private static Monitor[] GetMonitors()
    {
        var monitors = new List<Monitor>();
        foreach (var path in NativeDisplay.Query().Paths)
        {
            if (path.Target.Available == 0 || (path.Flags & 1) == 0) continue;
            try
            {
                var names = NativeDisplay.Names(path);
                bool builtIn = path.Target.Technology is int.MinValue or 6 or 11 or 13;
                string suffix = names.Gdi.Replace(@"\\.\DISPLAY", "", StringComparison.OrdinalIgnoreCase);
                string name = (builtIn ? "内置显示" : names.Name) + " " + suffix;
                monitors.Add(new(names.Gdi, name.TrimEnd(), names.Identity, builtIn));
            }
            catch (Exception error) when (CanReport(error)) { }
        }
        return monitors.ToArray();
    }

    private static bool SameInstance(string devicePath, string instance)
    {
        string[] parts = devicePath.Split('#');
        if (parts.Length < 3 || !parts[0].EndsWith("DISPLAY", StringComparison.OrdinalIgnoreCase)) return false;
        string prefix = "DISPLAY\\" + parts[1] + "\\" + parts[2] + "_";
        return instance.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            instance.Length > prefix.Length && instance[prefix.Length..].All(char.IsAsciiDigit);
    }

    private static ManagementObject FindWmiMonitor(Monitor monitor, string wmiClass)
    {
        using var query = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"), new ObjectQuery($"SELECT * FROM {wmiClass}"),
            new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(2), ReturnImmediately = true });
        using var records = query.Get();
        ManagementPath? match = null;
        foreach (ManagementObject record in records)
        {
            using (record)
            {
                if (record["Active"] is not true || record["InstanceName"] is not string instance || !SameInstance(monitor.Path, instance))
                    continue;
                if (match is not null) throw new InvalidOperationException("无法唯一确认内置显示器。");
                match = new ManagementPath(record.Path.RelativePath);
            }
        }
        return new ManagementObject(query.Scope, match ?? throw new InvalidOperationException("Windows 未提供该内置显示器的亮度接口。"), null);
    }

    private static int ReadInternal(Monitor monitor, int? requested)
    {
        using var status = FindWmiMonitor(monitor, "WmiMonitorBrightness");
        int current = Convert.ToInt32(status["CurrentBrightness"], CultureInfo.InvariantCulture);
        if (requested is null || requested == current) return current;
        if (status["Level"] is not byte[] { Length: > 0 } levels)
            throw new InvalidOperationException("Windows 未提供可用的亮度等级。");
        byte target = levels.MinBy(value => Math.Abs(value - requested.Value));
        if (target == current) return current;
        using var methods = FindWmiMonitor(monitor, "WmiMonitorBrightnessMethods");
        using var parameters = methods.GetMethodParameters("WmiSetBrightness");
        parameters["Timeout"] = 0U;
        parameters["Brightness"] = target;
        using var response = methods.InvokeMethod("WmiSetBrightness", parameters, null);
        if (response is null || Convert.ToUInt32(response["ReturnValue"], CultureInfo.InvariantCulture) != 0)
            throw new InvalidOperationException("Windows 未接受亮度调整。");
        status.Get();
        int actual = Convert.ToInt32(status["CurrentBrightness"], CultureInfo.InvariantCulture);
        if (actual != target) throw new InvalidOperationException("内置显示器尚未确认新的亮度。");
        return actual;
    }

    private static int ReadExternal(Monitor display, string feature, int? requested)
    {
        nint monitor = FindGdiMonitor(display.Gdi);
        if (monitor == 0 || !GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out uint count) || count != 1)
            throw new InvalidOperationException("Windows 无法唯一确认外接显示器的 DDC/CI 通道。");
        var handles = new PhysicalMonitor[1];
        if (!GetPhysicalMonitorsFromHMONITOR(monitor, 1, handles))
            throw new InvalidOperationException("无法建立 DDC/CI 通道，请检查显示器菜单中的 DDC/CI 开关。");
        try
        {
            nint handle = handles[0].Handle;
            var (minimum, current, maximum) = ReadRange(handle, feature);
            if (requested is null) return Percentage(minimum, current, maximum);
            uint target = minimum + (uint)Math.Round((maximum - minimum) * (requested.Value / 100.0));
            if (target == current) return Percentage(minimum, current, maximum);
            bool accepted = feature switch
            {
                "brightness" => SetMonitorBrightness(handle, target),
                "contrast" => SetMonitorContrast(handle, target),
                _ => SetVCPFeature(handle, 0x62, target)
            };
            if (!accepted) throw new InvalidOperationException("显示器拒绝了这项 DDC/CI 更改。");
            var confirmed = ReadRange(handle, feature);
            if (confirmed.Current != target) throw new InvalidOperationException("显示器未确认请求的数值。");
            return Percentage(confirmed.Minimum, confirmed.Current, confirmed.Maximum);
        }
        finally { DestroyPhysicalMonitors(1, handles); }
    }

    private static (uint Minimum, uint Current, uint Maximum) ReadRange(nint handle, string feature)
    {
        uint min = 0, value, max;
        bool readable = feature switch
        {
            "brightness" => GetMonitorBrightness(handle, out min, out value, out max),
            "contrast" => GetMonitorContrast(handle, out min, out value, out max),
            _ => GetVCPFeatureAndVCPFeatureReply(handle, 0x62, out uint type, out value, out max) && type == 1
        };
        if (!readable || max <= min || value < min || value > max || max > ushort.MaxValue)
            throw new InvalidOperationException("此显示器或连接未提供可确认的 DDC/CI 控制。");
        return (min, value, max);
    }

    internal static int Percentage(uint minimum, uint value, uint maximum) =>
        (int)Math.Round((value - minimum) * 100.0 / (maximum - minimum));

    private static nint FindGdiMonitor(string gdi)
    {
        nint found = 0;
        EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>(), Device = "" };
            if (!GetMonitorInfo(handle, ref info) || !info.Device.Equals(gdi, StringComparison.OrdinalIgnoreCase)) return true;
            found = handle;
            return false;
        }, 0);
        return found;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Bounds, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public nint Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }
    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint monitor, out uint count);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(nint monitor, uint count, [Out] PhysicalMonitor[] handles);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, [In] PhysicalMonitor[] handles);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(nint monitor, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorContrast(nint monitor, out uint minimum, out uint current, out uint maximum);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(nint monitor, uint value);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorContrast(nint monitor, uint value);
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(nint monitor, byte code, out uint type, out uint value, out uint maximum);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(nint monitor, byte code, uint value);
}
