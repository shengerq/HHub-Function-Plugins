using System.Text.Json;

namespace Hhub.WindowsSettings;

public sealed class GamingSettingsService(IGamingSettingsPlatform platform)
{
    private readonly Dictionary<string, GamingControl> _controls = [];
    public IReadOnlyList<GamingControl> Controls => _controls.Values.ToArray();
    public string[] Ids => _controls.Keys.ToArray();

    public void Initialize()
    {
        foreach (var item in platform.Enumerate()) Store(item);
    }

    public void Refresh(string id)
    {
        if (!_controls.TryGetValue(id, out var previous)) throw new ArgumentException("未知设置");
        try { Store(platform.Read(id)); }
        catch (Exception ex) { Store(previous with { Available = false, Notice = ex.Message, Confirmation = null }); }
    }

    public void Set(string id, string value)
    {
        if (!_controls.TryGetValue(id, out var state)) throw new ArgumentException("未知设置");
        if (!state.Available) throw new InvalidOperationException(state.Notice ?? "当前选项不可用");
        if (state.Kind == "toggle" && value is not ("true" or "false")) throw new ArgumentException("开关参数无效");
        if (state.Kind == "choice" && state.Options?.Any(o => o.Value == value) != true) throw new ArgumentException("请选择 Windows 提供的选项");
        if (state.Kind == "slider" && (!double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number) || number < state.Minimum || number > state.Maximum || number != Math.Truncate(number)))
            throw new ArgumentException("参数超出有效范围");
        try { Store(platform.Write(id, value)); }
        catch (Exception ex) { Refresh(id); Store(_controls[id] with { Notice = ex.Message }); throw; }
    }

    public void Confirm(string id, bool keep)
    {
        if (!_controls.ContainsKey(id)) throw new ArgumentException("未知设置");
        try { Store(platform.Confirm(id, keep)); }
        catch (Exception ex) { Refresh(id); Store(_controls[id] with { Notice = ex.Message }); throw; }
    }

    private void Store(GamingControl control)
    {
        _controls.TryGetValue(control.Id, out var old);
        static string Signature(GamingControl item) => JsonSerializer.Serialize(item with { Revision = 0, ReadAtUtc = null });
        long revision = old?.Revision ?? 0;
        if (old is null || Signature(old) != Signature(control)) revision++;
        _controls[control.Id] = control with { Revision = revision, ReadAtUtc = DateTimeOffset.UtcNow };
    }
}
