using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hhub.SystemMonitor;

internal static unsafe class GraphicsInventory
{
    private const double GiB = 1073741824;
    private const uint SoftwareAdapter = 2;
    private static readonly Guid FactoryInterface = new("770aae78-f26f-4dba-a829-253c83d1b387");

    internal static (string Name, double MemoryTotal)? Read()
    {
        if (CreateDXGIFactory1(in FactoryInterface, out nint factory) < 0) return null;
        try
        {
            // IDXGIFactory1::EnumAdapters1 and IDXGIAdapter1::GetDesc1 follow their base interfaces.
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)factory)[12];
            (string Name, double MemoryTotal)? primary = null;
            AdapterDescription primaryDescription = default;
            for (uint index = 0; index < 64; index++)
            {
                nint adapter;
                if (enumerate(factory, index, &adapter) < 0) break;
                try
                {
                    var describe = (delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)(*(nint**)adapter)[10];
                    AdapterDescription description = default;
                    if (describe(adapter, &description) < 0 || (description.Flags & SoftwareAdapter) != 0) continue;
                    double capacity = description.DedicatedVideoMemory / GiB;
                    if (primary is { } current && current.MemoryTotal >= capacity) continue;
                    string name = Backend.LimitName(new string(new ReadOnlySpan<char>(description.Description, 128)).TrimEnd('\0'));
                    if (name.Length != 0)
                    {
                        primary = (name, capacity);
                        primaryDescription = description;
                    }
                }
                finally { Marshal.Release(adapter); }
            }
            return primary is { } selected
                ? (selected.Name, ReadDriverCapacity(primaryDescription) ?? selected.MemoryTotal) : null;
        }
        finally { Marshal.Release(factory); }
    }

    private static double? ReadDriverCapacity(AdapterDescription adapter)
    {
        if (adapter.DedicatedVideoMemory == 0) return null;
        string device = $"pci\\ven_{adapter.VendorId:x4}&dev_{adapter.DeviceId:x4}&subsys_{adapter.SubsystemId:x8}";
        try
        {
            using var registry = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (registry is null) return null;
            long? capacity = null;
            foreach (string entry in registry.GetSubKeyNames().Where(name => name.Length == 4 && name.All(char.IsAsciiDigit)))
            {
                using var driver = registry.OpenSubKey(entry);
                if (driver?.GetValue("MatchingDeviceId") is not string hardwareId
                    || !hardwareId.Equals(device, StringComparison.OrdinalIgnoreCase) && !hardwareId.StartsWith(device + "&", StringComparison.OrdinalIgnoreCase)
                    || driver.GetValue("HardwareInformation.qwMemorySize") is not long bytes || bytes <= 0)
                    continue;
                if (capacity is { } known && known != bytes) return null;
                capacity = bytes;
            }
            return capacity is { } total && total >= (double)adapter.DedicatedVideoMemory
                && total <= (double)adapter.DedicatedVideoMemory * 1.25 ? total / GiB : null;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubsystemId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow, LuidHigh, Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid interfaceId, out nint factory);
}
