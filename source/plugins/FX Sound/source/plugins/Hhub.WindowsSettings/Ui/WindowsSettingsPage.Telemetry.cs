using System.Text.Json;
namespace Hhub.WindowsSettings.Ui;

public sealed partial class WindowsSettingsPage
{
    private IReadOnlyDictionary<string, JsonElement> PresentationSnapshot()
    {
        var snapshot = _context.Snapshot();
        var values = new Dictionary<string, JsonElement>();
        if (snapshot.TryGetValue("settings.input", out var inputs))
            foreach (var input in inputs.EnumerateArray())
            {
                string id = input.GetProperty("id").GetString()!;
                foreach (string key in new[] { "enabled", "notice", "revision", "readAtUtc" }) values[id + "." + key] = input.GetProperty(key);
                values[id + ".available"] = JsonSerializer.SerializeToElement(input.GetProperty("enabled").ValueKind != JsonValueKind.Null);
            }
        if (snapshot.TryGetValue("settings.gaming", out var gaming)) values["gaming.controls"] = gaming;
        if (snapshot.TryGetValue("settings.authorization", out var authorization))
            foreach (string key in new[] { "authorized", "requesting", "notice" }) values["admin." + key] = authorization.GetProperty(key);
        return values;
    }
}
