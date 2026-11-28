using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hhub.WindowsSettings;

public sealed partial class WindowsGamingPlatform
{
    internal AdminAuthorization? Authorization { get; init; }
    private const string GraphicsKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct OpenAdapter
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public uint Handle; public NativeDisplay.Luid Luid; public uint Source;
    }
    [StructLayout(LayoutKind.Sequential)] private struct QueryAdapter { public uint Handle, Type; public nint Data; public uint Size; }

    private static (bool Supported, bool Enabled) ReadSchedulingCapabilities(IEnumerable<string> displayNames)
    {
        var states = new List<bool>();
        foreach (string name in displayNames.Distinct())
        {
            var adapter = new OpenAdapter { Device = name };
            if (OpenAdapterFromName(ref adapter) < 0) continue;
            nint data = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(data, 0);
                var query = new QueryAdapter { Handle = adapter.Handle, Type = 70, Data = data, Size = 4 };
                // WDDM 2.7 capability flags are read from the running driver; no model-name guessing.
                if (QueryAdapterInfo(ref query) >= 0)
                {
                    int flags = Marshal.ReadInt32(data);
                    if ((flags & 1) != 0) states.Add((flags & 2) != 0);
                }
            }
            finally { Marshal.FreeHGlobal(data); uint handle = adapter.Handle; CloseAdapter(ref handle); }
        }
        if (states.Count == 0) return (false, false);
        if (states.Distinct().Count() != 1) throw new InvalidOperationException("多显卡的当前硬件调度状态不一致，暂不提供全局更改。");
        return (true, states[0]);
    }

    private GamingControl ReadHags()
    {
        if (Authorization?.HasSession == true) return Authorization.Read();
        var control = ReadHagsLocal(_displays.Values.Select(d => d.Gdi));
        if (!control.Available && control.Value is not null && Authorization is not null)
        {
            var status = Authorization.State;
            if (status.Requesting) control = control with { Notice = "等待管理员授权…" };
            else if (status.Notice is not null) control = control with { Notice = status.Notice + " 更改此项需要管理员权限。" };
        }
        return control;
    }

    private static GamingControl ReadHagsLocal(IEnumerable<string> displayNames)
    {
        var caps = ReadSchedulingCapabilities(displayNames);
        if (!caps.Supported) return new("graphics.hags", "图形", Title("graphics.hags"), "toggle", null, false, "当前活动显卡或驱动未报告支持硬件加速 GPU 调度。");
        using var key = Registry.LocalMachine.OpenSubKey(GraphicsKey);
        int configured = key?.GetValue("HwSchMode") is int mode ? mode : 0;
        bool desired = configured switch { 1 => false, 2 => true, _ => caps.Enabled };
        bool writable;
        try { using var writeProbe = Registry.LocalMachine.OpenSubKey(GraphicsKey, writable: true); writable = writeProbe is not null; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { writable = false; }
        string? notice = desired != caps.Enabled ? "已保存配置，需要重启 Windows 后生效。" : null;
        if (!writable) notice = (notice is null ? "" : notice + " ") + "更改此项需要管理员权限。";
        return new("graphics.hags", "图形", Title("graphics.hags"), "toggle", desired ? "true" : "false", writable, notice);
    }

    private GamingControl WriteHags(string value)
    {
        if (value is not ("true" or "false")) throw new ArgumentException("开关参数无效");
        if (Authorization?.HasSession == true) return Authorization.Set(value == "true");
        return WriteHagsLocal(_displays.Values.Select(d => d.Gdi), value == "true");
    }

    private static GamingControl WriteHagsLocal(IEnumerable<string> displayNames, bool enabled)
    {
        string[] names = displayNames.ToArray();
        var before = ReadHagsLocal(names);
        if (!before.Available) throw new InvalidOperationException(before.Notice);
        using var key = Registry.LocalMachine.OpenSubKey(GraphicsKey, writable: true) ?? throw new UnauthorizedAccessException("需要管理员权限");
        int target = enabled ? 2 : 1;
        key.SetValue("HwSchMode", target, RegistryValueKind.DWord); key.Flush();
        if (key.GetValue("HwSchMode") is not int confirmed || confirmed != target) throw new InvalidOperationException("GPU 调度配置未保存");
        return ReadHagsLocal(names);
    }

    internal static GamingControl ExecutePrivilegedHags(bool? enabled)
    {
        if (!AdminAuthorization.IsAdministrator()) throw new UnauthorizedAccessException("未取得管理员权限");
        var topology = NativeDisplay.Query();
        string[] names = topology.Paths.Where(p => p.Target.Available != 0).Select(p => NativeDisplay.Names(p).Gdi).Distinct().ToArray();
        return enabled is { } value ? WriteHagsLocal(names, value) : ReadHagsLocal(names);
    }

    [DllImport("gdi32.dll", EntryPoint = "D3DKMTOpenAdapterFromGdiDisplayName")] private static extern int OpenAdapterFromName(ref OpenAdapter adapter);
    [DllImport("gdi32.dll", EntryPoint = "D3DKMTQueryAdapterInfo")] private static extern int QueryAdapterInfo(ref QueryAdapter info);
    [DllImport("gdi32.dll", EntryPoint = "D3DKMTCloseAdapter")] private static extern int CloseAdapter(ref uint handle);
}
