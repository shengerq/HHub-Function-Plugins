using System.Text.Json;
using Hhub.Core;
using Hhub.PluginUi;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace Hhub.WindowsSettings.Ui;

public sealed class WindowsSettingsUiModule : IPluginUiModule
{
    public IPluginPageView CreatePage(PluginUiContext context, PluginPage page) => new WindowsSettingsPage(WindowsSettingsWire.Adapt(context));
}

public sealed partial class WindowsSettingsPage : IPluginPageView
{
    private sealed class SettingRow
    {
        public required ToggleSwitch Toggle;
        public required TextBlock Notice;
        public long Revision = -1;
        public bool Available, Updating, Busy;
        public string? Error;
    }

    private readonly PluginUiContext _context;
    private readonly Dictionary<string, SettingRow> _rows = [];
    private readonly List<Action> _detachHandlers = [];
    private bool _disposed;
    public FrameworkElement Root { get; }
    public IReadOnlyList<FrameworkElement> HeaderControls => new FrameworkElement[] { _authorizeButton };

    public WindowsSettingsPage(PluginUiContext context)
    {
        _context = context;
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(_gamingStack);
        AddHeading(stack, "鼠标");
        AddRow(stack, "mouse", "增强指针精确度", "\uE962");
        AddHeading(stack, "键盘");
        AddRow(stack, "sticky", "连按五次 Shift 开启粘滞键", "\uE765");
        AddRow(stack, "filter", "长按右 Shift 八秒开启筛选键", "\uE765");
        InitializeAuthorization();
        Root = new ScrollViewer
        {
            Content = stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled
        };
        Refresh();
    }

    private static void AddHeading(Panel parent, string title) => parent.Children.Add(new TextBlock
    {
        Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, parent.Children.Count == 0 ? 0 : 16, 0, 4)
    });

    private void AddRow(Panel parent, string id, string title, string glyph)
    {
        var grid = new Grid { ColumnSpacing = 12, MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons") });
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        var notice = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _context.Muted, Visibility = Visibility.Collapsed };
        text.Children.Add(notice);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        var toggle = CreateToggle();
        toggle.IsEnabled = false;
        AutomationProperties.SetName(toggle, title);
        if (id is "sticky" or "filter") ToolTipService.SetToolTip(toggle, "打开：允许此触发方式；关闭：禁用此触发方式，不改变辅助功能本身的当前开关。");
        Grid.SetColumn(toggle, 2); grid.Children.Add(toggle);
        var row = new SettingRow { Toggle = toggle, Notice = notice };
        _rows.Add(id, row);
        RoutedEventHandler toggled = async (_, _) =>
        {
            if (_disposed || row.Updating || row.Busy) return;
            bool enabled = toggle.IsOn;
            row.Busy = true;
            row.Error = null;
            toggle.IsEnabled = false;
            try
            {
                await _context.Send("set", new Dictionary<string, JsonElement>
                {
                    ["id"] = JsonSerializer.SerializeToElement(id), ["enabled"] = JsonSerializer.SerializeToElement(enabled)
                });
            }
            catch (Exception ex) { row.Error = ex.Message; }
            finally
            {
                row.Busy = false;
                row.Revision = -1;
                if (!_disposed) UpdateRow(id, row);
            }
        };
        toggle.Toggled += toggled;
        _detachHandlers.Add(() => toggle.Toggled -= toggled);
        parent.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["HhubCardStyle"],
            Padding = new Thickness(16, 8, 16, 8), Child = grid
        });
    }

    private static ToggleSwitch CreateToggle() => new()
    {
        OnContent = null, OffContent = null, MinWidth = 40, Width = 40,
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
    };

    public void Refresh()
    {
        if (_disposed) return;
        foreach (var (id, row) in _rows) UpdateRow(id, row);
        RefreshGaming();
        RefreshAuthorization();
    }

    private void UpdateRow(string id, SettingRow row)
    {
        if (row.Busy || _disposed) return;
        var values = PresentationSnapshot();
        bool live = _context.IsEnabled() && _context.IsFresh();
        long revision = values.TryGetValue(id + ".revision", out var version) && version.TryGetInt64(out var number) ? number : -1;
        bool available = live && values.TryGetValue(id + ".available", out var readable) && readable.ValueKind == JsonValueKind.True;
        if (row.Revision == revision && row.Available == available && row.Error is null) return;
        row.Updating = true;
        try
        {
            if (values.TryGetValue(id + ".enabled", out var state) && state.ValueKind is JsonValueKind.True or JsonValueKind.False)
                row.Toggle.IsOn = state.GetBoolean();
            row.Toggle.IsEnabled = available;
            string? notice = row.Error;
            if (notice is null && values.TryGetValue(id + ".notice", out var problem) && problem.ValueKind == JsonValueKind.String) notice = problem.GetString();
            if (notice is null && !live) notice = _context.IsEnabled() ? "正在读取 Windows 设置…" : "插件已停用。";
            if (notice is null && !available) notice = "当前无法读取此设置。";
            row.Notice.Text = notice ?? "";
            row.Notice.Visibility = string.IsNullOrEmpty(notice) ? Visibility.Collapsed : Visibility.Visible;
            row.Revision = revision;
            row.Available = available;
        }
        finally { row.Updating = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _authorizeButton.Click -= AuthorizeClicked;
        ToolTipService.SetToolTip(_authorizeButton, null);
        foreach (var detach in _detachHandlers) detach();
        _detachHandlers.Clear();
        _rows.Clear();
        _gamingRows.Clear();
        _gamingGroups.Clear();
        _gamingStack.Children.Clear();
        ((ScrollViewer)Root).Content = null;
    }
}
