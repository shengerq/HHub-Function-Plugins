using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hhub.SystemMonitor;

internal sealed class HardwareInventoryCache(string? directory)
{
    internal sealed record Memory(string Fingerprint, string Manufacturer, string Model, double? Clock);
    internal sealed record Graphics(string Fingerprint, string Name, double? MemoryTotal);
    internal sealed record Storage(string Fingerprint, PhysicalDisk[] Disks);
    internal sealed record Inventory(Memory? Memory = null, Graphics? Graphics = null, Storage? Storage = null);

    private readonly string? _path = string.IsNullOrWhiteSpace(directory) ? null : Path.Combine(directory, "hardware-inventory-v1.json");
    private readonly object _gate = new();
    private Inventory? _current;

    internal Inventory Read()
    {
        lock (_gate)
        {
            if (_current is not null) return _current;
            if (_path is not null)
            {
                try
                {
                    using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    if (file.Length <= 32 * 1024)
                        return _current = JsonSerializer.Deserialize<Inventory>(file) ?? new();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            }
            return _current = new();
        }
    }

    internal void Update(Func<Inventory, Inventory> update)
    {
        lock (_gate)
        {
            var previous = Read();
            var next = update(previous);
            if (next == previous) return;
            _current = next;
            if (_path is null) return;
            string temporary = _path + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next));
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? ReadFirmwareFingerprint()
    {
        const uint rawSmbios = 0x52534D42;
        uint size = GetSystemFirmwareTable(rawSmbios, 0, null, 0);
        if (size is < 8 or > 1024 * 1024) return null;
        var data = new byte[size];
        return GetSystemFirmwareTable(rawSmbios, 0, data, size) == size
            ? Convert.ToHexString(SHA256.HashData(data)) : null;
    }

    internal static string? ReadDeviceFingerprint(Guid interfaceClass)
    {
        // Configuration Manager returns only present interfaces with flags set to zero.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint length, ref interfaceClass, null, 0) != 0
                || length is 0 or > 65536) return null;
            var data = new char[length];
            int result = CM_Get_Device_Interface_ListW(ref interfaceClass, null, data, length, 0);
            if (result == 0)
            {
                var devices = new string(data).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                Array.Sort(devices, StringComparer.OrdinalIgnoreCase);
                return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(
                    string.Join('\0', devices).ToUpperInvariant())));
            }
            if (result != 0x1a) return null; // CR_BUFFER_SMALL, the device list changed during enumeration.
        }
        return null;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetSystemFirmwareTable(uint provider, uint table, [Out] byte[]? buffer, uint size);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string? device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? device, [Out] char[] buffer, uint length, uint flags);
}
