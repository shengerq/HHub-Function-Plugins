using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hhub.PluginContracts;
using Hhub.PluginSdk;

internal sealed class Backend : IPluginBackend
{
    private const uint Present = 0x100, BufferSmall = 0x1A, Removable = 4;
    private static readonly Guid DeviceProperties = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private static readonly PropertyKey Product = new(new("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), 4);
    private long _captured;
    private long _checked;
    private string[] _present = [];
    private JsonElement _inventory;

    public bool BackgroundActivity => false;

    public Task<PluginTarget[]> DiscoverAsync() =>
        Task.FromResult<PluginTarget[]>([new("local.peripherals", "外设清单", "function", "local", true)]);

    public Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        if (_inventory.ValueKind == JsonValueKind.Undefined || Stopwatch.GetElapsedTime(_checked) >= TimeSpan.FromSeconds(1))
        {
            var present = PresentIds();
            Array.Sort(present, StringComparer.OrdinalIgnoreCase);
            if (_inventory.ValueKind == JsonValueKind.Undefined ||
                !_present.SequenceEqual(present, StringComparer.OrdinalIgnoreCase) ||
                Stopwatch.GetElapsedTime(_captured) >= TimeSpan.FromSeconds(10))
            {
                _inventory = JsonSerializer.SerializeToElement(Group(Capture(present)), PluginApi.Json);
                _present = present;
                _captured = Stopwatch.GetTimestamp();
            }
            _checked = Stopwatch.GetTimestamp();
        }
        return Task.FromResult(new Dictionary<string, JsonElement> { ["devices.connected"] = _inventory });
    }

    private static List<Node> Capture(string[] present)
    {
        var instances = new Dictionary<uint, string>();
        foreach (string id in present)
            if (Locate(out uint device, id, 0) == 0) instances.TryAdd(device, id);
        var nodes = new List<Node>(instances.Count);
        byte[] buffer = new byte[8192];
        foreach (var (device, id) in instances)
        {
            string? parent = GetParent(out uint parentDevice, device, 0) == 0 ? instances.GetValueOrDefault(parentDevice) : null;
            var classId = Property(device, new(DeviceProperties, 10), buffer, 0xD);
            string category = classId.Length == 16 ? Category(new Guid(classId).ToString()) : "";
            if (IsRenderEndpoint(id)) category = "扬声器";
            if (category is ("HID" or "") && id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase))
            {
                string compatible = Text(Property(device, new(DeviceProperties, 4), buffer, 0x2012));
                if (compatible.Contains("UP:0001_U:0005", StringComparison.OrdinalIgnoreCase)
                    || compatible.Contains("UP:0001_U:0004", StringComparison.OrdinalIgnoreCase)
                    || compatible.Contains("MS_COMP_XUSB", StringComparison.OrdinalIgnoreCase)) category = "手柄";
            }
            string name = "", product = "";
            bool removable = false;
            if (IsUsbDevice(id) || IsBluetoothDevice(id))
            {
                product = Text(Property(device, Product, buffer, 0x12));
                name = Text(Property(device, new(DeviceProperties, 14), buffer, 0x12));
                if (name.Length == 0) name = Text(Property(device, new(DeviceProperties, 2), buffer, 0x12));
                var flags = Property(device, new(DeviceProperties, 17), buffer, 7);
                removable = flags.Length == 4 && (BitConverter.ToUInt32(flags) & Removable) != 0;
            }
            else if (category is "扬声器" or "音频")
            {
                name = Text(Property(device, new(DeviceProperties, 14), buffer, 0x12));
                if (name.Length == 0) name = Text(Property(device, new(DeviceProperties, 2), buffer, 0x12));
            }
            nodes.Add(new(id, parent, name, product, category, removable));
        }
        return nodes;
    }

    private static string[] PresentIds()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint status = DeviceListSize(out uint length, null, Present);
            if (status != 0 || length > 1024 * 1024)
                throw new IOException($"device.list-size: {status}");
            char[] ids = new char[length];
            status = DeviceList(null, ids, length, Present);
            if (status == 0) return new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (status != BufferSmall) throw new IOException($"device.list: {status}");
        }
        throw new IOException("device.list-changing");
    }

    private static ReadOnlySpan<byte> Property(uint device, PropertyKey key, byte[] buffer, uint expectedType)
    {
        uint size = (uint)buffer.Length;
        return GetProperty(device, in key, out uint type, buffer, ref size, 0) == 0 && type == expectedType && size <= buffer.Length
            ? buffer.AsSpan(0, (int)size) : [];
    }

    private static string Text(ReadOnlySpan<byte> bytes) => Encoding.Unicode.GetString(bytes).TrimEnd('\0');

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DeviceListSize(out uint length, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DeviceList(string? filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint Locate(out uint device, string id, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Parent", ExactSpelling = true)]
    private static extern uint GetParent(out uint parent, uint device, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW", ExactSpelling = true)]
    private static extern uint GetProperty(uint device, in PropertyKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

    internal static Peripheral[] Group(IEnumerable<Node> source)
    {
        var nodes = source.DistinctBy(node => node.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, (Node Anchor, string Connection, List<Node> Members)>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes.Values)
        {
            if (node.Category.Length == 0) continue;
            bool playback = IsRenderEndpoint(node.Id);
            Node? anchor = null;
            string connection = "";
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (Node? current = node; current is not null && visited.Add(current.Id);
                current = current.Parent is { } parent ? nodes.GetValueOrDefault(parent) : null)
            {
                if (playback && IsFxSound(current)) break;
                if (IsBluetoothDevice(current.Id))
                {
                    anchor = current;
                    connection = "蓝牙";
                    break;
                }
                if (IsUsbDevice(current.Id))
                {
                    // USB audio interfaces can report fixed hardware even when their output is usable.
                    anchor = (current.IsRemovable || playback) ? current : null;
                    connection = "USB";
                    break;
                }
                if (playback && IsHardwareAudioCodec(current.Id))
                {
                    // One codec can expose multiple physical render endpoints, including displays.
                    anchor = node;
                    connection = "音频";
                    break;
                }
            }
            if (anchor is null) continue;
            if (!groups.TryGetValue(anchor.Id, out var group)) group = (anchor, connection, []);
            group.Members.Add(node);
            groups[anchor.Id] = group;
        }
        return groups.Values.Select(group =>
        {
            var categories = group.Members.Select(node => node.Category).Distinct().ToArray();
            string category = new[] { "摄像头", "扬声器", "音频", "打印机", "磁盘" }.FirstOrDefault(categories.Contains)
                ?? (categories.Contains("手柄") ? "手柄" : categories.Contains("鼠标") && categories.Contains("键盘") ? "HID"
                    : categories.FirstOrDefault(item => item != "HID") ?? "HID");
            string name = !string.IsNullOrWhiteSpace(group.Anchor.Product) ? group.Anchor.Product : group.Anchor.Name;
            if (category == "扬声器" && group.Members.FirstOrDefault(node => node.Category == category && node.Name.Length > 0) is { } output)
                name = output.Name;
            if (string.IsNullOrWhiteSpace(name)) name = category;
            return new Peripheral(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(group.Anchor.Id.ToUpperInvariant()))),
                name[..Math.Min(name.Length, 120)], category, group.Connection);
        }).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id, StringComparer.Ordinal)
            .Take(128).ToArray();
    }

    private static bool IsRenderEndpoint(string id) =>
        id.StartsWith(@"SWD\MMDEVAPI\{0.0.0.", StringComparison.OrdinalIgnoreCase);

    private static bool IsHardwareAudioCodec(string id) =>
        id.StartsWith(@"HDAUDIO\FUNC_01&VEN_", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(@"INTELAUDIO\FUNC_01&VEN_", StringComparison.OrdinalIgnoreCase);

    private static bool IsFxSound(Node node) =>
        node.Id.StartsWith(@"ROOT\FXVAD\", StringComparison.OrdinalIgnoreCase)
        || node.Name.Contains("FxSound Audio Enhancer", StringComparison.OrdinalIgnoreCase);

    private static bool IsUsbDevice(string id) => id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)
        && !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);

    private static bool IsBluetoothDevice(string id) => id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase);

    private static string Category(string? id) => id?.Trim('{', '}').ToLowerInvariant() switch
    {
        "4d36e96f-e325-11ce-bfc1-08002be10318" => "鼠标",
        "4d36e96b-e325-11ce-bfc1-08002be10318" => "键盘",
        "745a17a0-74d3-11d0-b6fe-00a0c90f57da" => "HID",
        "4d36e96c-e325-11ce-bfc1-08002be10318" or "c166523c-fe0c-4a94-a586-f1a80cfbbf3e" => "音频",
        "ca3e7ab9-b4c3-4ae6-8251-579ef933890f" or "6bdd1fc6-810f-11d0-bec7-08002be2092f" => "摄像头",
        "4d36e967-e325-11ce-bfc1-08002be10318" => "磁盘",
        "4d36e979-e325-11ce-bfc1-08002be10318" or "4658ee7e-f050-11d1-b6bd-00c04fa372a7" => "打印机",
        _ => ""
    };

    public Task WriteAsync(string targetId, string capabilityId, JsonElement value) =>
        throw new InvalidOperationException("discovery.read-only");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal sealed record Node(string Id, string? Parent, string Name, string? Product, string Category, bool IsRemovable);
    internal sealed record Peripheral(string Id, string Name, string Category, string Connection);
}
