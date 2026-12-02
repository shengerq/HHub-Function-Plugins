using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Hhub.PluginContracts;
using Hhub.PluginSdk;

namespace Hhub.PhoneRemote;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task Main(string[] args)
    {
        if (args is not ["--hhub-plugin-v1"]) return;
        using var reflection = AssemblyLoadContext.GetLoadContext(typeof(Program).Assembly)!.EnterContextualReflection();
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        string directory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
        string data = Environment.GetEnvironmentVariable("HHUB_PLUGIN_DATA")
            ?? throw new InvalidOperationException("缺少插件数据目录");
        var definition = PluginApi.Read<PluginDefinition>(File.ReadAllText(Path.Combine(directory, "plugin.json")));
        using var lease = new FileStream(Path.Combine(data, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await PluginApplication.RunAsync(definition, new RemoteBackend(data, Path.Combine(directory, "web")), Console.In, Console.Out);
    }
}

internal sealed class RemoteBackend(string directory, string web) : IPluginBackend
{
    private readonly string _settingsFile = Path.Combine(directory, "settings.json");
    private readonly Dictionary<string, int> _commands = new(StringComparer.Ordinal)
    {
        ["remote.approve"] = 0, ["remote.renew"] = 0, ["remote.revoke"] = 0
    };
    private RemoteSettings? _configured;
    private RemoteServer? _server;
    private string? _trustFile;
    private string _error = "";

    public bool BackgroundActivity => _server is not null;

    public Task<PluginTarget[]> DiscoverAsync() =>
        Task.FromResult<PluginTarget[]>([new("local.remote", "此电脑的手机远控", "function", "local", true)]);

    public Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        var configured = LoadSettings();
        var status = _server?.Status();
        return Task.FromResult(new Dictionary<string, JsonElement>
        {
            ["remote.running"] = Element(BackgroundActivity),
            ["remote.address"] = Element(status?.Address ?? PreviewAddress(configured)),
            ["remote.trust-file"] = Element(_trustFile ?? ""),
            ["remote.qr"] = Element(status?.Qr ?? ""),
            ["remote.pending"] = Element(status?.Pending ?? false),
            ["remote.approved"] = Element(status?.Approved ?? false),
            ["remote.connected"] = Element(status?.Connected ?? false),
            ["remote.settings"] = Element(configured),
            ["remote.error"] = Element(_error),
            ["remote.approve"] = Element(_commands["remote.approve"]),
            ["remote.renew"] = Element(_commands["remote.renew"]),
            ["remote.revoke"] = Element(_commands["remote.revoke"])
        });
    }

    public async Task WriteAsync(string targetId, string capabilityId, JsonElement value)
    {
        try
        {
            switch (capabilityId)
            {
                case "remote.running":
                    await SetRunningAsync(value.GetBoolean());
                    break;
                case "remote.settings":
                    if (_server is not null) throw new InvalidOperationException("请先关闭手机远控");
                    var configured = value.Deserialize<RemoteSettings>(Program.Json)!;
                    if (configured != LoadSettings())
                    {
                        ValidateConfiguration(configured);
                        File.WriteAllText(_settingsFile + ".tmp", JsonSerializer.Serialize(configured, Program.Json));
                        File.Move(_settingsFile + ".tmp", _settingsFile, true);
                        _configured = configured;
                        _trustFile = null;
                    }
                    break;
                default:
                    int previous = _commands[capabilityId];
                    int next = value.GetInt32();
                    if (next == previous) return;
                    if (next != previous + 1 || _server is null) throw new InvalidOperationException("此配对操作已失效");
                    switch (capabilityId)
                    {
                        case "remote.approve": _server.Approve(); break;
                        case "remote.renew": _server.Renew(); break;
                        case "remote.revoke": _server.Revoke(); break;
                    }
                    _commands[capabilityId] = next;
                    break;
            }
            _error = "";
        }
        catch (Exception error)
        {
            _error = error.Message;
            throw;
        }
    }

    private RemoteSettings LoadSettings()
    {
        if (_configured is not null) return _configured;
        if (!File.Exists(_settingsFile)) return _configured = new();
        return _configured = JsonSerializer.Deserialize<RemoteSettings>(File.ReadAllText(_settingsFile), Program.Json) ?? new();
    }

    private static string PreviewAddress(RemoteSettings configured)
    {
        var resolved = configured.ResolveDefaults();
        return Uri.CheckHostName(resolved.Host) is UriHostNameType.Dns or UriHostNameType.IPv4
            && resolved.Port is >= 1 and <= 65535
            ? resolved.Address.GetLeftPart(UriPartial.Authority) : "";
    }

    private static void ValidateConfiguration(RemoteSettings configured)
    {
        // Validate explicit settings without requiring the network to be available.
        string bind = string.IsNullOrWhiteSpace(configured.Bind) ? "127.0.0.1" : configured.Bind.Trim();
        string host = string.IsNullOrWhiteSpace(configured.Host) ? bind : configured.Host.Trim();
        (configured with { Bind = bind, Host = host }).Validate();
    }

    private async Task SetRunningAsync(bool enabled)
    {
        if (enabled && _server is null)
        {
            var settings = LoadSettings().ResolveDefaults();
            settings.Validate();
            bool automatic = settings.Certificate.Length == 0;
            using var certificate = automatic ? LocalCertificate.Open(directory, settings.Address.IdnHost) : settings.OpenCertificate();
            _server = await RemoteServer.StartAsync(settings, certificate, web, PlatformAccess.CallAsync, deviceSettings: true);
            _trustFile = automatic ? Path.Combine(directory, LocalCertificate.TrustFileName) : null;
        }
        else if (!enabled && _server is { } server)
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Program.Json);

    public async ValueTask DisposeAsync()
    {
        if (_server is { } server) await server.DisposeAsync();
    }
}
