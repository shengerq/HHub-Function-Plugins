using Microsoft.Win32;

namespace Hhub.WindowsSettings;

internal static class HdrEdid
{
    internal static bool SupportsHdr(string monitorPath)
    {
        string[] parts = monitorPath.Split('#');
        if (parts.Length < 3 || !parts[0].EndsWith("DISPLAY", StringComparison.OrdinalIgnoreCase)
            || parts[1].IndexOfAny(['\\', '/', '\0']) >= 0 || parts[2].IndexOfAny(['\\', '/', '\0']) >= 0) return false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + parts[1] + "\\" + parts[2] + @"\Device Parameters");
            return key?.GetValue("EDID") is byte[] bytes && Parse(bytes);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    // CTA-861 HDR static metadata provides independent evidence on pre-24H2
    // systems where "advanced color supported" can also mean SDR wide color.
    internal static bool Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 128 || !bytes[..8].SequenceEqual(new byte[] { 0, 255, 255, 255, 255, 255, 255, 0 })) return false;
        int extensionCount = Math.Min(bytes[126], bytes.Length / 128 - 1);
        for (int extension = 1; extension <= extensionCount; extension++)
        {
            var block = bytes.Slice(extension * 128, 128);
            if (block[0] != 2 || block[1] < 3) continue;
            int sum = 0; foreach (byte b in block) sum += b;
            if ((sum & 255) != 0) continue;
            int end = block[2] == 0 ? 127 : block[2];
            if (end < 4 || end > 127) continue;
            for (int index = 4; index < end;)
            {
                int length = block[index] & 31; int tag = block[index] >> 5;
                if (index + 1 + length > end) break;
                if (tag == 7 && length >= 3 && block[index + 1] == 6 && (block[index + 2] & 12) != 0) return true;
                index += length + 1;
            }
        }
        return false;
    }
}
