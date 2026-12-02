using System.Management;
using LibreHardwareMonitor.Hardware;

namespace Hhub.SystemMonitor;

internal static class MemoryModules
{
    internal readonly record struct Identity(string Manufacturer, string Model);

    internal static (Identity? Identity, double? Clock) ReadFirmware()
    {
        try
        {
            var devices = new SMBios().MemoryDevices.Where(device => device.Size > 0).ToArray();
            return (ReadIdentity(devices.Select(device => (Clean(device.ManufacturerName), Clean(device.PartNumber)))),
                devices.Where(device => device.ConfiguredSpeed is > 0 and < ushort.MaxValue)
                    .Select(device => (double?)device.ConfiguredSpeed).Min());
        }
        catch (Exception error) when (Backend.SensorUnavailable(error))
        {
            Console.Error.WriteLine($"Memory firmware: {error.GetType().Name}");
            return default;
        }
    }

    internal static Identity? Read()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\cimv2"),
                new ObjectQuery("SELECT Manufacturer, PartNumber, Capacity FROM Win32_PhysicalMemory"),
                new System.Management.EnumerationOptions { ReturnImmediately = true, Timeout = TimeSpan.FromSeconds(3) });
            using var devices = searcher.Get();
            var modules = new List<(string Manufacturer, string Model)>();
            foreach (ManagementObject device in devices)
            {
                using (device)
                {
                    if (device["Capacity"] is ulong capacity && capacity > 0)
                        modules.Add((Clean(device["Manufacturer"]), Clean(device["PartNumber"])));
                }
            }
            return ReadIdentity(modules);
        }
        catch (Exception error) when (error is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Console.Error.WriteLine($"Memory inventory: {error.GetType().Name}");
            return null;
        }
    }

    private static Identity? ReadIdentity(IEnumerable<(string Manufacturer, string Model)> modules)
    {
        var available = modules.ToArray();
        string manufacturers = string.Join(" / ", available.Select(module => module.Manufacturer)
            .Where(text => text.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase));
        string models = string.Join(" / ", available.Where(module => module.Model.Length != 0)
            .GroupBy(module => module.Model, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ×{group.Count()}"));
        return manufacturers.Length == 0 && models.Length == 0 ? null : new(Limit(manufacturers, 256), Limit(models, 1024));
    }

    private static string Clean(object? value)
    {
        string text = new string((value as string ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        return text.ToUpperInvariant() is "UNKNOWN" or "NOT SPECIFIED" or "NONE" or "N/A" or "TO BE FILLED BY O.E.M."
            or "DEFAULT STRING" or "NOT AVAILABLE" or "NO DIMM" ? "" : text;
    }

    private static string Limit(string value, int length) => value.Length > length ? value[..(length - 1)] + "…" : value;
}
