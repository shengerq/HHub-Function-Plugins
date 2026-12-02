using System.Management;

namespace Hhub.SystemMonitor;

internal sealed record DiskSample(string Name, double Total, double[] Temperature);

internal sealed record PhysicalDisk(uint Number, string Name, ulong Capacity)
{
    private const double GiB = 1073741824;

    internal DiskSample Sample()
    {
        var (temperature, _) = StorageDeviceTemperature.Read($@"\\.\PhysicalDrive{Number}");
        return new(Backend.LimitName(Name), Capacity / GiB, temperature is { } reading ? [reading] : []);
    }

    internal static PhysicalDisk[]? Discover(CancellationToken cancellationToken) =>
        Query(@"root\Microsoft\Windows\Storage", "SELECT Number, Model, FriendlyName, Size FROM MSFT_Disk",
            "Number", "FriendlyName", cancellationToken)
        ?? Query(@"root\CIMV2", "SELECT Index, Model, Size FROM Win32_DiskDrive", "Index", null, cancellationToken);

    private static PhysicalDisk[]? Query(string scope, string query, string numberProperty,
        string? alternateName, CancellationToken cancellationToken)
    {
        try
        {
            using var search = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query),
                new System.Management.EnumerationOptions { Rewindable = false, Timeout = TimeSpan.FromSeconds(2) });
            using var result = search.Get();
            var disks = new List<PhysicalDisk>();
            foreach (ManagementObject item in result)
            {
                using (item)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item[numberProperty] is not uint number || item["Size"] is not ulong capacity || capacity == 0)
                        continue;
                    string? label = (item["Model"] as string)?.Trim();
                    if (string.IsNullOrEmpty(label) && alternateName is not null)
                        label = (item[alternateName] as string)?.Trim();
                    disks.Add(new(number, string.IsNullOrEmpty(label) ? $"Disk {number}" : Backend.LimitName(label), capacity));
                }
            }
            return disks.OrderBy(disk => disk.Number).Take(32).ToArray();
        }
        catch (Exception error) when (error is ManagementException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Physical disk inventory: {error.Message}");
            return null;
        }
    }
}
