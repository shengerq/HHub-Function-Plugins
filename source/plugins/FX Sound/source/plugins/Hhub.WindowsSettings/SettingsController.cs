namespace Hhub.WindowsSettings;

public sealed record SettingDefinition(string Id, string Title, string Description);

public sealed class SettingsController(SettingsService service)
{
    public SettingsService Service { get; } = service;
    private string _status = "就绪";
    private bool _lastFailed;
    public string Status => Volatile.Read(ref _status);
    public bool LastFailed => Volatile.Read(ref _lastFailed);

    public static readonly SettingDefinition[] Settings =
    [
        new("mouse", "鼠标加速度", "关闭后 Windows 指针移动更一致，会改变指针手感。使用原始输入的游戏可能不受此项影响。"),
        new("sticky", "连按 Shift 快捷键", "关闭连按五次 Shift 的激活快捷键。保留粘滞键功能的当前开关与其他配置。"),
        new("filter", "长按右 Shift 快捷键", "关闭长按右 Shift 的激活快捷键。保留筛选键功能的当前开关与按键时间参数。")
    ];

    public string Execute(string command)
    {
        try
        {
            string result;
            if (command == "refresh") result = "已刷新";
            else if (command == "restoreAll")
            {
                var outcomes = Service.RestoreAll();
                result = outcomes.Count == 0 ? "没有需要恢复的设置" : string.Join("；", outcomes.Select(o => $"{Settings.First(s => s.Id == o.Id).Title}：{o.Message}"));
                if (outcomes.Any(o => !o.Success)) throw new InvalidOperationException(result);
            }
            else
            {
                string[] parts = command.Split('.');
                if (parts.Length != 2 || !SettingsService.Ids.Contains(parts[0])) throw new ArgumentException("未知命令");
                result = parts[1] switch
                {
                    "disable" => Service.Apply(parts[0]),
                    "restore" => Service.Restore(parts[0]),
                    _ => throw new ArgumentException("未知命令")
                };
            }
            Volatile.Write(ref _status, result);
            Volatile.Write(ref _lastFailed, false);
            return result;
        }
        catch (Exception ex) { Volatile.Write(ref _status, ex.Message); Volatile.Write(ref _lastFailed, true); throw; }
    }
}
