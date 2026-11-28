using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Hhub.WindowsSettings;

public sealed class WindowsSettingsBackend : ISettingsBackend
{
    public int[] Read(string id)
    {
        switch (id)
        {
            case "mouse":
                int[] mouse = new int[3];
                Check(MouseInfo(0x0003, 0, mouse, 0));
                return mouse;
            case "sticky":
                var sticky = new StickyKeys { Size = 8 };
                Check(StickyInfo(0x003A, sticky.Size, ref sticky, 0));
                // High bits reflect currently latched/locked keys, not saved configuration.
                return [sticky.Flags & 0x1ff];
            case "filter":
                var filter = new FilterKeys { Size = 24 };
                Check(FilterInfo(0x0032, filter.Size, ref filter, 0));
                return [filter.Flags, filter.Wait, filter.Delay, filter.Repeat, filter.Bounce];
            default: throw new ArgumentException("未知设置");
        }
    }

    public void Write(string id, int[] value)
    {
        SettingsService.Validate(id, value);
        switch (id)
        {
            case "mouse": Check(MouseInfo(0x0004, 0, value, 3)); break;
            case "sticky":
                var sticky = new StickyKeys { Size = 8, Flags = value[0] };
                Check(StickyInfo(0x003B, sticky.Size, ref sticky, 3));
                break;
            case "filter":
                var filter = new FilterKeys { Size = 24, Flags = value[0], Wait = value[1], Delay = value[2], Repeat = value[3], Bounce = value[4] };
                Check(FilterInfo(0x0033, filter.Size, ref filter, 3));
                break;
        }
    }

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 未接受设置请求");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StickyKeys { public uint Size; public int Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FilterKeys { public uint Size; public int Flags, Wait, Delay, Repeat, Bounce; }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MouseInfo(uint action, uint parameter, [In, Out] int[] value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StickyInfo(uint action, uint parameter, ref StickyKeys value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FilterInfo(uint action, uint parameter, ref FilterKeys value, uint flags);
}
