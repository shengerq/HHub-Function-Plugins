using System.Text.Json;
using Hhub.PluginUi;

namespace Hhub.WindowsSettings.Ui;

internal static class WindowsSettingsWire
{
    public static PluginUiContext Adapt(PluginUiContext context)
    {
        IReadOnlyDictionary<string, JsonElement>? previous = null;
        IReadOnlyDictionary<string, JsonElement> presentation = new Dictionary<string, JsonElement>();
        return context with { Snapshot = Snapshot, Send = SendAsync };

        IReadOnlyDictionary<string, JsonElement> Snapshot()
        {
            var current = context.Snapshot();
            if (ReferenceEquals(current, previous)) return presentation;

            var translated = new Dictionary<string, JsonElement>();
            if (current.TryGetValue("settings.snapshot", out var chunks))
            {
                using var bytes = new MemoryStream();
                foreach (var chunk in chunks.EnumerateArray()) bytes.Write(Convert.FromBase64String(chunk.GetString()!));
                bytes.Position = 0;
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                translated["settings.input"] = root.GetProperty("inputs").Clone();
                translated["settings.gaming"] = root.GetProperty("gaming").Clone();
                translated["settings.authorization"] = root.GetProperty("authorization").Clone();
            }
            previous = current;
            return presentation = translated;
        }

        async Task SendAsync(string action, IReadOnlyDictionary<string, JsonElement> arguments)
        {
            var write = context.WriteCapability ?? throw new InvalidOperationException("主体未提供设置写入接口");
            var report = context.Snapshot();
            if (!context.IsFresh() || !report.TryGetValue("settings.action", out var previousAction))
                throw new InvalidOperationException("正在读取 Windows 设置，请稍候");
            int sequence = checked(previousAction.GetProperty("sequence").GetInt32() + 1);
            string id = arguments.TryGetValue("id", out var key) ? key.GetString()! : "";
            string field = action switch { "set" => "enabled", "confirmDisplay" => "keep", _ => "value" };
            string value = arguments.TryGetValue(field, out var argument)
                ? argument.ValueKind == JsonValueKind.String ? argument.GetString()! : argument.GetRawText()
                : "";
            await write("settings.action", JsonSerializer.SerializeToElement(new { sequence, action, id, value }));
            if (context.Snapshot().TryGetValue("settings.action-error", out var error) && error.GetString() is { Length: > 0 } message)
                throw new InvalidOperationException(message);
        }
    }
}
