using System.Management;

namespace Hhub.SystemMonitor;

internal static class MemoryModules
{
    internal readonly record struct Identity(string Manufacturer, string Model);

    internal static Identity Read()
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
            string manufacturers = string.Join(" / ", modules.Select(module => module.Manufacturer)
                .Where(text => text.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase));
            string models = string.Join(" / ", modules.Where(module => module.Model.Length != 0)
                .GroupBy(module => module.Model, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Count() == 1 ? group.Key : $"{group.Key} ×{group.Count()}"));
            return new(Limit(manufacturers, 256), Limit(models, 1024));
        }
        catch (Exception error) when (error is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Console.Error.WriteLine($"Memory inventory: {error.GetType().Name}");
            return new("", "");
        }
    }

    private static string Clean(object? value)
    {
        string text = new string((value as string ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        return text.ToUpperInvariant() is "UNKNOWN" or "NOT SPECIFIED" or "NONE" or "N/A" or "TO BE FILLED BY O.E.M."
            or "DEFAULT STRING" or "NOT AVAILABLE" or "NO DIMM" ? "" : text;
    }

    private static string Limit(string value, int length) => value.Length > length ? value[..(length - 1)] + "…" : value;
}
