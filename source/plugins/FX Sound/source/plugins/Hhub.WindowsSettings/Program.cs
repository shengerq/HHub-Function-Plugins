using System.Text;
using System.Text.Json;
using Hhub.WindowsSettings;

if (args.Length == 2 && args[0] == "--display-guard") return await RefreshRateGuard.RunAsync(args[1]);
if (args.Length == 3 && args[0] == "--gpu-admin" && int.TryParse(args[2], out int parentPid)) return await GpuAdminSession.RunBrokerAsync(args[1], parentPid);
bool integrated = args.Contains("--hhub-stdio");
bool once = args.Contains("--once");
// This worker has no windows; every interactive control belongs to the host UI module.
if (!integrated && !once) return 0;
Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hhub.WindowsSettings");
int dataRootIndex = Array.IndexOf(args, "--data-root");
if (dataRootIndex >= 0)
{
    if (dataRootIndex + 1 >= args.Length) return 2;
    folder = Path.GetFullPath(args[dataRootIndex + 1]);
}
Directory.CreateDirectory(folder);
FileStream lease;
try { lease = new FileStream(Path.Combine(folder, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
catch (IOException) { Console.Error.WriteLine("Windows 设置插件已在运行，请先停止旧实例。"); return 1; }
using var sessionLease = lease;
var service = new SettingsService(new WindowsSettingsBackend(), new FileRecoveryStore(Path.Combine(folder, "recovery.json")));
var cache = new SettingsSnapshotCache(service);
var controller = new SettingsController(service);
using var authorization = new AdminAuthorization();
using var gamingPlatform = new WindowsGamingPlatform { Authorization = authorization };
var gaming = new GamingSettingsService(gamingPlatform);
gaming.Initialize();
foreach (string id in SettingsService.Ids) cache.Refresh(id);
long authorizationRevision = authorization.State.Revision;
DateTimeOffset lastSnapshot = DateTimeOffset.MinValue;
void Snapshot()
{
    lastSnapshot = DateTimeOffset.UtcNow;
    var values = cache.Values();
    values["gaming.controls"] = gaming.Controls;
    var admin = authorization.State;
    values["admin.authorized"] = admin.Authorized;
    values["admin.requesting"] = admin.Requesting;
    values["admin.notice"] = admin.Notice;
    Console.WriteLine(JsonSerializer.Serialize(new { type = "snapshot", capturedAtUtc = DateTimeOffset.UtcNow, values }, json));
}
Snapshot();
if (once) return 0;
using var inputReader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
Task<string?> input = inputReader.ReadLineAsync();
int nextSetting = 0;
Task poll = Task.Delay(TimeSpan.FromSeconds(1));
while (true)
{
    if (await Task.WhenAny(input, poll) != input)
    {
        var admin = authorization.State;
        bool authorizationChanged = admin.Revision != authorizationRevision;
        if (authorizationChanged)
        {
            authorizationRevision = admin.Revision;
            gaming.Refresh("graphics.hags");
        }
        // A lightweight rotating check sees external changes without a full inventory scan.
        string[] ids = SettingsService.Ids.Concat(gaming.Ids).ToArray();
        string next = ids[nextSetting++ % ids.Length];
        long revision = SettingsService.Ids.Contains(next) ? cache.Items[next].Revision : gaming.Controls.First(c => c.Id == next).Revision;
        if (SettingsService.Ids.Contains(next)) cache.Refresh(next); else gaming.Refresh(next);
        // Refresh only the display currently awaiting the user's confirmation.
        var pendingControls = gaming.Controls.Where(c => c.Confirmation is not null).ToArray();
        foreach (var pending in pendingControls.Where(c => c.Id != next)) gaming.Refresh(pending.Id);
        long updated = SettingsService.Ids.Contains(next) ? cache.Items[next].Revision : gaming.Controls.First(c => c.Id == next).Revision;
        if (authorizationChanged || updated != revision || pendingControls.Length > 0 || DateTimeOffset.UtcNow - lastSnapshot >= TimeSpan.FromSeconds(5)) Snapshot();
        poll = Task.Delay(TimeSpan.FromSeconds(1));
        continue;
    }
    string? line = await input;
    if (line is null) break;
    input = inputReader.ReadLineAsync();
    string? requestId = null;
    try
    {
        using var message = JsonDocument.Parse(line);
        var root = message.RootElement;
        string? type = root.GetProperty("type").GetString();
        if (type == "shutdown") break;
        if (type != "command") continue;
        requestId = root.GetProperty("requestId").GetString();
        if (string.IsNullOrEmpty(requestId)) throw new ArgumentException("缺少请求标识");
        string command = root.GetProperty("command").GetString() ?? "";
        if (command == "authorize")
        {
            authorization.Begin();
            authorizationRevision = authorization.State.Revision;
            gaming.Refresh("graphics.hags");
        }
        else if (command == "set")
        {
            var values = root.GetProperty("values");
            string id = values.GetProperty("id").GetString() ?? "";
            bool enabled = values.GetProperty("enabled").GetBoolean();
            cache.Set(id, enabled);
        }
        else if (command == "setGaming")
        {
            var values = root.GetProperty("values");
            gaming.Set(values.GetProperty("id").GetString() ?? "", values.GetProperty("value").GetString() ?? "");
        }
        else if (command == "confirmDisplay")
        {
            var values = root.GetProperty("values");
            gaming.Confirm(values.GetProperty("id").GetString() ?? "", values.GetProperty("keep").GetBoolean());
        }
        else if (command == "refresh")
        {
            if (root.TryGetProperty("values", out var values) && values.TryGetProperty("id", out var id))
            {
                string setting = id.GetString() ?? "";
                if (SettingsService.Ids.Contains(setting)) cache.Refresh(setting); else gaming.Refresh(setting);
            }
            else
            {
                foreach (string setting in SettingsService.Ids) cache.Refresh(setting);
                foreach (string setting in gaming.Ids) gaming.Refresh(setting);
            }
        }
        else if (command == "restoreAll")
        {
            controller.Execute(command);
            foreach (string setting in SettingsService.Ids) cache.Refresh(setting);
        }
        else if (command.Split('.') is [var setting, "disable" or "restore"] && SettingsService.Ids.Contains(setting))
        {
            controller.Execute(command);
            cache.Refresh(setting);
        }
        else throw new ArgumentException("未知命令");
        Snapshot();
        Console.WriteLine(JsonSerializer.Serialize(new { type = "result", requestId, success = true }, json));
    }
    catch (Exception ex)
    {
        Snapshot();
        Console.WriteLine(JsonSerializer.Serialize(new { type = "result", requestId, success = false, error = ex.Message }, json));
    }
}
return 0;
