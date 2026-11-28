using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Hhub.WindowsSettings;

internal static class NativeDisplay
{
    [StructLayout(LayoutKind.Sequential)] internal struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] internal struct Rational { public uint Numerator, Denominator; public readonly double Hertz => Denominator == 0 ? 0 : (double)Numerator / Denominator; }
    [StructLayout(LayoutKind.Sequential)] internal struct Source { public Luid Adapter; public uint Id, ModeIndex, Status; }
    [StructLayout(LayoutKind.Sequential)] internal struct Target
    {
        public Luid Adapter; public uint Id, ModeIndex; public int Technology; public uint Rotation, Scaling;
        public Rational Refresh; public uint Scanline; public int Available; public uint Status;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct DisplayPath { public Source Source; public Target Target; public uint Flags; }
    [StructLayout(LayoutKind.Explicit, Size = 64)] internal struct Mode
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid Adapter;
        [FieldOffset(16)] public ulong PixelRate;
        [FieldOffset(24)] public Rational HSync;
        [FieldOffset(32)] public Rational VSync;
        [FieldOffset(40)] public uint ActiveWidth;
        [FieldOffset(44)] public uint ActiveHeight;
        [FieldOffset(48)] public uint TotalWidth;
        [FieldOffset(52)] public uint TotalHeight;
        [FieldOffset(56)] public uint Standard;
        [FieldOffset(60)] public uint Scanline;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Header { public uint Type, Size; public Luid Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct SourceName
    {
        public Header Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct TargetName
    {
        public Header Header; public uint Flags; public int Technology; public ushort Manufacturer, Product; public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct ColorInfo
    {
        public Header Header; public uint Flags, Encoding, BitsPerChannel;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct ColorInfo2
    {
        public Header Header; public uint Flags, Encoding, BitsPerChannel, ActiveMode;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct SetColor { public Header Header; public uint Flags; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort Spec, Driver, Size, Extra; public uint Fields;
        public int X, Y; public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels; public uint BitsPerPixel, Width, Height, Flags, Frequency, IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
    internal sealed record Topology(DisplayPath[] Paths, Mode[] Modes, bool VirtualRefreshAware);

    internal static Header MakeHeader<T>(uint type, Luid adapter, uint id) => new() { Type = type, Size = (uint)Marshal.SizeOf<T>(), Adapter = adapter, Id = id };
    internal static void Check(int result, string message) { if (result != 0) throw new Win32Exception(result, $"{message}（Windows 错误 {result}）"); }
    internal static Topology Query()
    {
        uint flags = 0x52;
        for (int attempt = 0; attempt < 7; attempt++)
        {
            int sizeResult = GetDisplayConfigBufferSizes(flags, out uint paths, out uint modes);
            if (sizeResult == 87 && flags != 2) { flags = flags == 0x52 ? 0x12u : 2u; continue; }
            Check(sizeResult, "无法读取显示拓扑");
            if (paths == 0) return new([], [], flags == 0x52);
            if (paths > 128 || modes > 512) throw new InvalidOperationException("显示拓扑超出受支持范围");
            var pathArray = new DisplayPath[paths]; var modeArray = new Mode[modes];
            int result = QueryDisplayConfig(flags, ref paths, pathArray, ref modes, modeArray, nint.Zero);
            if (result == 87 && flags != 2) { flags = flags == 0x52 ? 0x12u : 2u; continue; }
            if (result == 122) continue;
            Check(result, "无法读取当前显示配置");
            return new(pathArray.Take((int)paths).ToArray(), modeArray.Take((int)modes).ToArray(), flags == 0x52);
        }
        throw new InvalidOperationException("显示器连接正在变化，请重试");
    }
    internal static (string Gdi, string Name, string Identity) Names(DisplayPath path)
    {
        var source = new SourceName { Header = MakeHeader<SourceName>(1, path.Source.Adapter, path.Source.Id), Name = "" };
        Check(GetSourceName(ref source), "无法识别显示源");
        var target = new TargetName { Header = MakeHeader<TargetName>(2, path.Target.Adapter, path.Target.Id), FriendlyName = "", DevicePath = "" };
        Check(GetTargetName(ref target), "无法识别显示器");
        if (string.IsNullOrWhiteSpace(target.DevicePath)) throw new InvalidOperationException("显示器缺少可验证的设备身份");
        return (source.Name, string.IsNullOrWhiteSpace(target.FriendlyName) ? source.Name : target.FriendlyName, target.DevicePath);
    }
    internal static DevMode Current(string gdi)
    {
        var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>(), Device = "", Form = "" };
        if (!EnumDisplaySettingsEx(gdi, -1, ref mode, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取当前显示模式");
        mode.Extra = 0;
        return mode;
    }
    internal static DevMode[] Modes(string gdi)
    {
        var current = Current(gdi); var modes = new List<DevMode>();
        for (int i = 0; i < 2048; i++)
        {
            var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>(), Device = "", Form = "" };
            if (!EnumDisplaySettingsEx(gdi, i, ref mode, 0)) break;
            mode.Extra = 0;
            if (mode.Width == current.Width && mode.Height == current.Height && mode.BitsPerPixel == current.BitsPerPixel && (mode.Flags & 2) == (current.Flags & 2)
                && mode.Orientation == current.Orientation && mode.Frequency > 1) modes.Add(mode);
        }
        return modes.DistinctBy(m => m.Frequency).OrderBy(m => m.Frequency).ToArray();
    }
    internal static void ApplyMode(string gdi, DevMode mode, bool save)
    {
        // Change only frequency. Enumeration modes can contain (0,0) positions;
        // never pass those fields through and move an extended monitor accidentally.
        mode.Fields = 0x00400000; // DM_DISPLAYFREQUENCY
        mode.Extra = 0;
        int test = ChangeDisplaySettingsEx(gdi, ref mode, nint.Zero, 2, nint.Zero);
        if (test != 0) throw new InvalidOperationException($"驱动拒绝此刷新率（{test}）");
        int result = ChangeDisplaySettingsEx(gdi, ref mode, nint.Zero, save ? 1u : 0u, nint.Zero);
        if (result != 0) throw new InvalidOperationException($"刷新率切换失败（{result}）");
    }
    internal static bool SameMode(DevMode left, DevMode right) => left.Width == right.Width && left.Height == right.Height
        && left.X == right.X && left.Y == right.Y && (left.Flags & 2) == (right.Flags & 2)
        && left.Orientation == right.Orientation && left.BitsPerPixel == right.BitsPerPixel && left.Frequency == right.Frequency;

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] pathArray, ref uint modes, [Out] Mode[] modeArray, nint topology);
    [DllImport("user32.dll")] internal static extern int SetDisplayConfig(uint paths, [In] DisplayPath[] pathArray, uint modes, [In] Mode[] modeArray, uint flags);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetSourceName(ref SourceName info);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetTargetName(ref TargetName info);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] internal static extern int GetColorInfo(ref ColorInfo info);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] internal static extern int GetColorInfo2(ref ColorInfo2 info);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigSetDeviceInfo")] internal static extern int SetColorState(ref SetColor info);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumDisplaySettingsEx(string device, int mode, ref DevMode settings, uint flags);
    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DevMode mode, nint window, uint flags, nint parameter);
}
