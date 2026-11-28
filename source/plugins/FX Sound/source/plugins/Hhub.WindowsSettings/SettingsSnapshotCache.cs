namespace Hhub.WindowsSettings;

public sealed record SettingSnapshot(bool? Enabled, string? Notice, DateTimeOffset ReadAtUtc, long Revision);

// Assemble full wire snapshots from the cache without re-reading unrelated settings.
public sealed class SettingsSnapshotCache(SettingsService service)
{
    private readonly Dictionary<string, SettingSnapshot> _items = [];
    public IReadOnlyDictionary<string, SettingSnapshot> Items => _items;

    public void Refresh(string id)
    {
        if (!SettingsService.Ids.Contains(id)) throw new ArgumentException("未知设置");
        try { Store(id, service.Read(id), null); }
        catch (Exception ex) { Store(id, null, ex.Message); }
    }

    public void Set(string id, bool enabled)
    {
        if (!SettingsService.Ids.Contains(id)) throw new ArgumentException("未知设置");
        try { Store(id, service.SetEnabled(id, enabled), null); }
        catch (Exception ex)
        {
            try { Store(id, service.Read(id), ex.Message); }
            catch { Store(id, null, ex.Message); }
            throw;
        }
    }

    private void Store(string id, int[]? value, string? notice)
    {
        bool? enabled = value is null ? null : id == "mouse" ? value[2] != 0 : (value[0] & 4) != 0;
        long revision = _items.TryGetValue(id, out var previous) ? previous.Revision : 0;
        if (previous is null || previous.Enabled != enabled || previous.Notice != notice) revision++;
        _items[id] = new(enabled, notice, DateTimeOffset.UtcNow, revision);
    }

    public Dictionary<string, object?> Values()
    {
        var values = new Dictionary<string, object?>();
        foreach (var (id, state) in _items)
        {
            values[id + ".enabled"] = state.Enabled;
            values[id + ".available"] = state.Enabled is not null;
            values[id + ".notice"] = state.Notice;
            values[id + ".revision"] = state.Revision;
            values[id + ".readAtUtc"] = state.ReadAtUtc;
        }
        return values;
    }
}
