using System.Text;
using System.Text.Json;
using Hhub.PluginContracts;
using Hhub.PluginSdk;
using Hhub.WindowsSettings;

if (args is ["--display-guard", var pipe]) return await RefreshRateGuard.RunAsync(pipe);
if (args is ["--gpu-admin", var adminPipe, var parent] && int.TryParse(parent, out int pid))
    return await GpuAdminSession.RunBrokerAsync(adminPipe, pid);
if (args is not ["--hhub-plugin-v1"]) return 0;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
string directory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
var definition = PluginApi.Read<PluginDefinition>(File.ReadAllText(Path.Combine(directory, "plugin.json")));
string data = Environment.GetEnvironmentVariable("HHUB_PLUGIN_DATA")
    ?? throw new InvalidOperationException("缺少插件数据目录");
var settings = new SettingsService(new WindowsSettingsBackend(), new FileRecoveryStore(Path.Combine(data, "recovery.json")));
await PluginApplication.RunAsync(definition, new WindowsSettingsWorker(settings), Console.In, Console.Out);
return 0;

internal sealed class WindowsSettingsWorker : IPluginBackend
{
    private static readonly Dictionary<string, string> InputCapabilities = new(StringComparer.Ordinal)
    {
        ["input.mouse-acceleration"] = "mouse",
        ["input.sticky-keys-shortcut"] = "sticky",
        ["input.filter-keys-shortcut"] = "filter"
    };
    private readonly SettingsSnapshotCache _input;
    private readonly AdminAuthorization _authorization = new();
    private readonly IGamingSettingsPlatform _platform;
    private readonly GamingSettingsService _gaming;
    private long _nextRefresh, _authorizationRevision;
    private int _lastIndex, _sequence;
    private string _actionError = "";
    private JsonElement _lastAction = JsonSerializer.SerializeToElement(new { sequence = 0, action = "", id = "", value = "" });

    public WindowsSettingsWorker(SettingsService settings)
    {
        _input = new(settings);
        _platform = new WindowsSettingsPlatform(new WindowsGamingPlatform { Authorization = _authorization });
        _gaming = new(_platform);
    }

    public bool BackgroundActivity => _gaming.Controls.Any(control => control.Confirmation is not null);
    public Task<PluginTarget[]> DiscoverAsync() =>
        Task.FromResult<PluginTarget[]>([new("local.windows", "当前 Windows 用户", "function", "local", true)]);

    public Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        long now = Environment.TickCount64;
        if (_nextRefresh == 0)
        {
            foreach (string id in SettingsService.Ids) _input.Refresh(id);
            _gaming.Initialize();
        }
        else if (now >= _nextRefresh)
        {
            string[] ids = [.. SettingsService.Ids, .. _gaming.Ids];
            string id = ids[_lastIndex];
            _lastIndex = (_lastIndex + 1) % ids.Length;
            if (_input.Items.ContainsKey(id)) _input.Refresh(id);
            else _gaming.Refresh(id);
            foreach (var pending in _gaming.Controls.Where(control => control.Confirmation is not null && control.Id != id))
                _gaming.Refresh(pending.Id);
        }
        if (now >= _nextRefresh) _nextRefresh = now + 900;

        var auth = _authorization.State;
        if (auth.Revision != _authorizationRevision)
        {
            _authorizationRevision = auth.Revision;
            _gaming.Refresh("graphics.hags");
        }

        var inputs = _input.Items.Select(pair => new { id = pair.Key, pair.Value.Enabled, pair.Value.Notice, pair.Value.Revision, pair.Value.ReadAtUtc });
        // The native page consumes optional Windows fields. Encode them in bounded chunks
        // so the host's capability schema stays strict and older readers still see input values.
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            inputs, gaming = _gaming.Controls,
            authorization = new { auth.Authorized, auth.Requesting, auth.Notice }
        }, PluginApi.Json);
        var chunks = snapshot.Chunk(3000).Select(Convert.ToBase64String).ToArray();
        var values = new Dictionary<string, JsonElement>
        {
            ["settings.snapshot"] = JsonSerializer.SerializeToElement(chunks),
            ["settings.action"] = _lastAction,
            ["settings.action-error"] = JsonSerializer.SerializeToElement(_actionError)
        };
        foreach (var (capability, id) in InputCapabilities)
        {
            bool? value = _input.Items[id].Enabled;
            values[capability] = JsonSerializer.SerializeToElement(value is bool enabled ? new[] { enabled } : Array.Empty<bool>());
        }
        return Task.FromResult(values);
    }

    public Task WriteAsync(string targetId, string capabilityId, JsonElement value)
    {
        if (InputCapabilities.TryGetValue(capabilityId, out string? input))
        {
            if (value.GetArrayLength() != 1) throw new InvalidOperationException("开关参数无效");
            _input.Set(input, value[0].GetBoolean());
            return Task.CompletedTask;
        }
        if (capabilityId != "settings.action") throw new InvalidOperationException("未知 Windows 设置操作");
        int sequence = value.GetProperty("sequence").GetInt32();
        if (sequence == _sequence && JsonElement.DeepEquals(value, _lastAction)) return Task.CompletedTask;
        if (sequence <= _sequence || sequence - _sequence != 1) throw new InvalidOperationException("设置操作已过期");

        string action = value.GetProperty("action").GetString()!;
        string id = value.GetProperty("id").GetString()!;
        string argument = value.GetProperty("value").GetString()!;
        _actionError = "";
        try
        {
            switch (action)
            {
                case "set": _input.Set(id, ParseBoolean(argument)); break;
                case "setGaming": _gaming.Set(id, argument); break;
                case "confirmDisplay": _gaming.Confirm(id, ParseBoolean(argument)); break;
                case "authorize" when id.Length == 0 && argument.Length == 0: _authorization.Begin(); break;
                default: throw new InvalidOperationException("未知 Windows 设置操作");
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
            or KeyNotFoundException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            _actionError = error.Message.Length > 1024 ? error.Message[..1024] : error.Message;
        }
        _lastAction = value.Clone();
        _sequence = sequence;
        return Task.CompletedTask;
    }

    private static bool ParseBoolean(string value) => value switch
    {
        "true" => true,
        "false" => false,
        _ => throw new ArgumentException("开关参数无效")
    };

    public ValueTask DisposeAsync()
    {
        try { _platform.Dispose(); }
        finally { _authorization.Dispose(); }
        return ValueTask.CompletedTask;
    }
}
