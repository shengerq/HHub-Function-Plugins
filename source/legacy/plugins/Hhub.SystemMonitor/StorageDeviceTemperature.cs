using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hhub.SystemMonitor;

internal static class StorageDeviceTemperature
{
    // IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceTemperatureProperty. Read-only query.
    internal static (double? Temperature, int Error) Read(string physicalPath)
    {
        using var handle = CreateFile(physicalPath, 0, 3, 0, 3, 0, 0);
        if (handle.IsInvalid) return (null, Marshal.GetLastWin32Error());
        byte[] query = new byte[12], output = new byte[4096];
        BinaryPrimitives.WriteUInt32LittleEndian(query, 52);
        int error = 0;
        if (DeviceIoControl(handle, 0x2D1400, query, query.Length, output, output.Length, out int returned, 0))
        {
            if (Parse(output.AsSpan(0, returned)) is { } temperature) return (temperature, 0);
        }
        else error = Marshal.GetLastWin32Error();

        // NVMe controllers need not implement the generic temperature property.
        // Query the standardized SMART/health log independently, with no vendor command.
        byte[] health = NvmeHealthQuery();
        if (DeviceIoControl(handle, 0x2D1400, health, health.Length, output, output.Length, out returned, 0))
        {
            if (ParseNvmeHealth(output.AsSpan(0, returned)) is { } temperature) return (temperature, 0);
        }
        else error = Marshal.GetLastWin32Error();
        return (null, error);
    }

    internal static byte[] NvmeHealthQuery()
    {
        byte[] query = new byte[48 + 512];
        void Set(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(query.AsSpan(offset), value);
        Set(0, 50); // StorageDeviceProtocolSpecificProperty
        Set(8, 3); // ProtocolTypeNvme
        Set(12, 2); // NVMeDataTypeLogPage
        Set(16, 2); // NVME_LOG_PAGE_HEALTH_INFO
        Set(24, 40); // Payload offset relative to STORAGE_PROTOCOL_SPECIFIC_DATA
        Set(28, 512);
        return query;
    }

    internal static double? ParseNvmeHealth(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < 48 || BinaryPrimitives.ReadUInt32LittleEndian(descriptor[0..]) != 48
            || BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]) < 48
            || BinaryPrimitives.ReadUInt32LittleEndian(descriptor[8..]) != 3
            || BinaryPrimitives.ReadUInt32LittleEndian(descriptor[12..]) != 2) return null;
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[24..]);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[28..]);
        if (offset < 40 || length < 512 || offset > descriptor.Length - 8 || length > descriptor.Length - 8 - offset) return null;
        // Byte zero is critical-warning flags; bytes 1..2 are composite temperature in kelvin.
        int kelvin = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.Slice(checked(8 + (int)offset + 1), 2));
        return kelvin is > 273 and < 528 ? kelvin - 273.15 : null;
    }

    internal static double? Parse(ReadOnlySpan<byte> descriptor)
    {
        // Header is 24 bytes. Do not confuse warning/critical thresholds with readings.
        if (descriptor.Length < 24) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[12..]);
        if (size < 24 || size > descriptor.Length || count > (size - 24) / 16) return null;
        double? first = null;
        for (int i = 0; i < count; i++)
        {
            var sensor = descriptor.Slice(24 + i * 16, 16);
            int index = BinaryPrimitives.ReadUInt16LittleEndian(sensor);
            int reading = BinaryPrimitives.ReadInt16LittleEndian(sensor[2..]);
            if (reading is <= 0 or >= 255) continue;
            if (index == 0) return reading;
            first ??= reading;
        }
        return first;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}
