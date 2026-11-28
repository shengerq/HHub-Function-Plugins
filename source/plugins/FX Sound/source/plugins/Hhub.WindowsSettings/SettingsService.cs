using System.Text.Json;

namespace Hhub.WindowsSettings;

public interface ISettingsBackend
{
    int[] Read(string id);
    void Write(string id, int[] value);
}

public sealed record SettingBackup(int[] Original, int[] Applied);
public sealed record RecoveryFile(int Version, Dictionary<string, SettingBackup> Entries);

public interface IRecoveryStore
{
    Dictionary<string, SettingBackup> Load();
    void Save(Dictionary<string, SettingBackup> entries);
}

public sealed class FileRecoveryStore(string path) : IRecoveryStore
{
    public Dictionary<string, SettingBackup> Load()
    {
        if (!File.Exists(path)) return [];
        var file = JsonSerializer.Deserialize<RecoveryFile>(File.ReadAllText(path))
            ?? throw new InvalidDataException("恢复记录为空，请保留原文件排查");
        if (file.Version != 1 || file.Entries is null) throw new InvalidDataException("不支持的恢复记录");
        foreach (var (id, entry) in file.Entries)
        {
            if (entry is null) throw new InvalidDataException("恢复记录项目为空");
            SettingsService.Validate(id, entry.Original);
            SettingsService.Validate(id, entry.Applied);
            if (!SettingsService.Target(id, entry.Original).SequenceEqual(entry.Applied))
                throw new InvalidDataException("恢复记录目标无效");
        }
        return file.Entries;
    }

    public void Save(Dictionary<string, SettingBackup> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        // Flush recovery material to disk before allowing the Windows mutation.
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new RecoveryFile(1, entries));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}

public sealed class SettingsService(ISettingsBackend backend, IRecoveryStore store)
{
    private readonly object _gate = new();
    public static readonly string[] Ids = ["mouse", "sticky", "filter"];

    public static void Validate(string id, int[]? value)
    {
        int length = id switch { "mouse" => 3, "sticky" => 1, "filter" => 5, _ => 0 };
        if (length == 0 || value is null || value.Length != length)
            throw new InvalidDataException("无效的设置或恢复记录：" + id);
        if (id == "mouse" && (value![0] < 0 || value[1] < 0 || value[2] is < 0 or > 2))
            throw new InvalidDataException("鼠标参数无效");
    }

    public static int[] Target(string id, int[] original)
    {
        Validate(id, original);
        int[] target = (int[])original.Clone();
        if (id == "mouse") target[2] = 0;
        else target[0] &= ~4; // Disable only the activation shortcut, preserve accessibility features.
        return target;
    }

    public int[] Read(string id)
    {
        lock (_gate) return ReadCore(id);
    }

    private int[] ReadCore(string id)
    {
        int[] value = backend.Read(id);
        Validate(id, value);
        return value;
    }

    // Explicit switch changes persist through the Windows API and preserve all
    // unrelated parameters; legacy optimization backups are not a prerequisite.
    public int[] SetEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            int[] current = ReadCore(id);
            int[] target = (int[])current.Clone();
            if (id == "mouse") target[2] = enabled ? (current[2] == 0 ? 1 : current[2]) : 0;
            else target[0] = enabled ? current[0] | 4 : current[0] & ~4;
            if (current.SequenceEqual(target)) return current;
            backend.Write(id, target);
            int[] actual = ReadCore(id);
            if (!actual.SequenceEqual(target)) throw new InvalidOperationException("Windows 未确认此项更改，请重试。");
            return actual;
        }
    }

    public string Apply(string id)
    {
        lock (_gate) return ApplyCore(id);
    }

    private string ApplyCore(string id)
    {
        var entries = store.Load();
        int[] current = Read(id);
        if (entries.TryGetValue(id, out var existing))
        {
            if (current.SequenceEqual(existing.Applied)) return "已处于目标状态，保留首次备份";
            if (!current.SequenceEqual(existing.Original)) throw new InvalidOperationException("设置已被外部修改，请在 Windows 设置中核对");
        }
        int[] target = Target(id, current);
        if (current.SequenceEqual(target)) return "已处于目标状态，无需修改";
        entries[id] = existing ?? new(current, target);
        store.Save(entries);
        // Recheck after saving: a Windows settings change may race preparation.
        if (!Read(id).SequenceEqual(current)) throw new InvalidOperationException("准备期间设置发生变化，已取消写入");
        backend.Write(id, target);
        if (!Read(id).SequenceEqual(target)) throw new InvalidOperationException("回读未确认，已保留恢复记录，请刷新或恢复此项");
        return "已写入并回读确认";
    }

    public string Restore(string id)
    {
        lock (_gate) return RestoreCore(id);
    }

    private string RestoreCore(string id)
    {
        if (!Ids.Contains(id)) throw new ArgumentException("未知设置");
        var entries = store.Load();
        if (!entries.TryGetValue(id, out var entry)) return "没有此项备份，无需恢复";
        int[] current = Read(id);
        if (!current.SequenceEqual(entry.Original))
        {
            if (!current.SequenceEqual(entry.Applied)) throw new InvalidOperationException("设置已被外部修改，已保留备份并拒绝覆盖");
            backend.Write(id, entry.Original);
            if (!Read(id).SequenceEqual(entry.Original)) throw new InvalidOperationException("恢复回读未确认，已保留备份");
        }
        entries.Remove(id);
        store.Save(entries);
        return "原设置已恢复并回读确认";
    }

    public int BackupCount() { lock (_gate) return store.Load().Count; }

    public SettingView ReadView(string id)
    {
        lock (_gate)
        {
            int[] current;
            try { current = Read(id); }
            catch (Exception ex) { return new(id, null, false, false, ex.Message); }
            try
            {
                var entries = store.Load();
                bool saved = entries.TryGetValue(id, out var entry);
                bool conflict = saved && !current.SequenceEqual(entry!.Original) && !current.SequenceEqual(entry.Applied);
                bool enabled = id == "mouse" ? current[2] != 0 : (current[0] & 4) != 0;
                return new(id, enabled, saved, conflict, null);
            }
            catch (Exception ex) { return new(id, null, false, false, "恢复记录不可用：" + ex.Message); }
        }
    }

    public IReadOnlyList<RestoreOutcome> RestoreAll()
    {
        lock (_gate)
        {
            var outcomes = new List<RestoreOutcome>();
            // Read once before starting; malformed journals never cause a partial guessed restore.
            string[] ids = store.Load().Keys.ToArray();
            foreach (string id in ids)
            {
                try { outcomes.Add(new(id, true, RestoreCore(id))); }
                catch (Exception ex) { outcomes.Add(new(id, false, ex.Message)); }
            }
            return outcomes;
        }
    }
}

public sealed record SettingView(string Id, bool? Enabled, bool HasBackup, bool Conflict, string? Error);
public sealed record RestoreOutcome(string Id, bool Success, string Message);
