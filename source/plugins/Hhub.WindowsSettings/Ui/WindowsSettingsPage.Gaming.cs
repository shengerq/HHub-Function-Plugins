using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace Hhub.WindowsSettings.Ui;

public sealed partial class WindowsSettingsPage
{
    private sealed class GamingRow
    {
        public required GamingControl Model;
        public required TextBlock Notice;
        public required Control Editor;
        public required StackPanel Confirmation;
        public DispatcherTimer? Debounce;
        public bool Busy, Updating;
        public long Revision = -1;
        public string? Error, OptionsSignature;
    }
    private readonly StackPanel _gamingStack = new() { Spacing = 8 };
    private readonly Dictionary<string, StackPanel> _gamingGroups = [];
    private readonly Dictionary<string, GamingRow> _gamingRows = [];
    private bool _displayHeading;
    private static readonly JsonSerializerOptions GamingJson = new(JsonSerializerDefaults.Web);

    private void RefreshGaming()
    {
        if (!PresentationSnapshot().TryGetValue("gaming.controls", out var data) || data.ValueKind != JsonValueKind.Array) return;
        GamingControl[] controls;
        try { controls = data.Deserialize<GamingControl[]>(GamingJson) ?? []; }
        catch (JsonException) { return; }
        foreach (var model in controls)
        {
            if (!_gamingRows.TryGetValue(model.Id, out var row)) row = CreateGamingRow(model);
            row.Model = model;
            UpdateGamingRow(row);
        }
    }

    private GamingRow CreateGamingRow(GamingControl model)
    {
        string groupName = model.Group;
        const string displayPrefix = "显示 · ";
        if (!_gamingGroups.TryGetValue(groupName, out var group))
        {
            if (groupName.StartsWith(displayPrefix, StringComparison.Ordinal))
            {
                if (!_displayHeading)
                {
                    AddHeading(_gamingStack, "显示");
                    _displayHeading = true;
                }
                AddHeading(_gamingStack, groupName[displayPrefix.Length..]);
            }
            else
            {
                AddHeading(_gamingStack, groupName);
                if (groupName == "显示") _displayHeading = true;
            }
            group = new StackPanel { Spacing = 8 };
            _gamingGroups.Add(groupName, group);
            _gamingStack.Children.Add(group);
        }
        var grid = new Grid { ColumnSpacing = 12, MinHeight = 48 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = model.Id.StartsWith("display") || model.Id.StartsWith("monitor.") ? "\uE7F4" : model.Id.StartsWith("power") ? "\uE7E8" : "\uE713", FontSize = 20, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons") });
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        string title = model.Title;
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        var notice = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = _context.Muted, Visibility = Visibility.Collapsed };
        text.Children.Add(notice); Grid.SetColumn(text, 1); grid.Children.Add(text);
        var right = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Control editor = model.Kind switch
        {
            "choice" => new ComboBox { Width = 200, DisplayMemberPath = "Label", SelectedValuePath = "Value", FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right },
            "slider" => new Slider { Width = 200, Minimum = model.Minimum, Maximum = model.Maximum, StepFrequency = model.Step, TickPlacement = Microsoft.UI.Xaml.Controls.Primitives.TickPlacement.None, IsThumbToolTipEnabled = false, IsDirectionReversed = model.Id == "input.repeatDelay", HorizontalAlignment = HorizontalAlignment.Right },
            _ => CreateToggle()
        };
        AutomationProperties.SetName(editor, model.Group + " · " + model.Title);
        right.Children.Add(editor);
        if (editor is Slider && !model.Id.StartsWith("monitor.", StringComparison.Ordinal))
        {
            var endpoints = new Grid();
            endpoints.Children.Add(new TextBlock { Text = model.Id == "input.repeatDelay" ? "长" : "慢", FontSize = 12, Foreground = _context.Muted, HorizontalAlignment = HorizontalAlignment.Left });
            endpoints.Children.Add(new TextBlock { Text = model.Id == "input.repeatDelay" ? "短" : "快", FontSize = 12, Foreground = _context.Muted, HorizontalAlignment = HorizontalAlignment.Right });
            right.Children.Add(endpoints);
        }
        var confirmation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        var keep = new Button { Content = "保留更改", FontSize = 14 };
        var revert = new Button { Content = "还原", FontSize = 14 };
        confirmation.Children.Add(keep); confirmation.Children.Add(revert); right.Children.Add(confirmation);
        Grid.SetColumn(right, 2); grid.Children.Add(right);
        var row = new GamingRow { Model = model, Notice = notice, Editor = editor, Confirmation = confirmation };
        _gamingRows.Add(model.Id, row);
        RoutedEventHandler keepClicked = async (_, _) => await SendGamingAsync(row, true);
        RoutedEventHandler revertClicked = async (_, _) => await SendGamingAsync(row, false);
        keep.Click += keepClicked;
        revert.Click += revertClicked;
        _detachHandlers.Add(() => { keep.Click -= keepClicked; revert.Click -= revertClicked; });
        if (editor is ToggleSwitch toggle)
        {
            RoutedEventHandler toggled = async (_, _) =>
            {
                if (!row.Updating && !row.Busy) await SendGamingAsync(row);
            };
            toggle.Toggled += toggled;
            _detachHandlers.Add(() => toggle.Toggled -= toggled);
        }
        if (editor is ComboBox choice)
        {
            SelectionChangedEventHandler changed = async (_, _) =>
            {
                if (!row.Updating && !row.Busy && choice.SelectedValue is string selected && selected != row.Model.Value)
                    await SendGamingAsync(row);
            };
            choice.SelectionChanged += changed;
            _detachHandlers.Add(() => { choice.SelectionChanged -= changed; choice.ItemsSource = null; });
        }
        if (editor is Slider slider)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            row.Debounce = timer;
            EventHandler<object> tick = async (_, _) => { timer.Stop(); await SendGamingAsync(row); };
            Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventHandler changed = (_, _) =>
            {
                if (_disposed || row.Updating || row.Busy) return;
                timer.Stop();
                timer.Start();
            };
            timer.Tick += tick;
            slider.ValueChanged += changed;
            _detachHandlers.Add(() =>
            {
                timer.Stop();
                timer.Tick -= tick;
                slider.ValueChanged -= changed;
            });
        }
        group.Children.Add(new Border { Style = (Style)Application.Current.Resources["HhubCardStyle"], Padding = new Thickness(16, 8, 16, 8), Child = grid });
        return row;
    }

    private async Task SendGamingAsync(GamingRow row, bool? keep = null)
    {
        if (_disposed || row.Busy || row.Updating) return;
        row.Busy = true; row.Error = null; row.Editor.IsEnabled = false; row.Confirmation.IsHitTestVisible = false;
        try
        {
            if (!_context.IsFresh() || !_context.IsEnabled()) throw new InvalidOperationException("设置状态已过期，请等待重新读取。");
            var values = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(row.Model.Id) };
            if (keep is { } confirmed) values["keep"] = JsonSerializer.SerializeToElement(confirmed);
            else
            {
                string value = row.Editor switch
                {
                    ToggleSwitch toggle => toggle.IsOn ? "true" : "false",
                    ComboBox choice => choice.SelectedValue as string ?? "",
                    Slider slider => slider.Value.ToString("0", CultureInfo.InvariantCulture),
                    _ => throw new InvalidOperationException("不支持此控件")
                };
                values["value"] = JsonSerializer.SerializeToElement(value);
            }
            await _context.Send(keep is null ? "setGaming" : "confirmDisplay", values);
        }
        catch (Exception ex) { row.Error = ex.Message; }
        finally
        {
            row.Busy = false; row.Revision = -1; row.Confirmation.IsHitTestVisible = true;
            if (!_disposed) { RefreshGaming(); UpdateGamingRow(row); }
        }
    }

    private void UpdateGamingRow(GamingRow row)
    {
        if (_disposed || row.Busy || row.Debounce?.IsEnabled == true) return;
        bool live = _context.IsFresh() && _context.IsEnabled();
        bool enabled = live && row.Model.Available;
        if (row.Revision == row.Model.Revision && row.Editor.IsEnabled == enabled && row.Error is null) return;
        row.Updating = true;
        try
        {
            var model = row.Model;
            if (row.Editor is ToggleSwitch toggle)
            {
                toggle.IsOn = model.Value == "true";
            }
            if (row.Editor is ComboBox choice)
            {
                string signature = JsonSerializer.Serialize(model.Options);
                if (row.OptionsSignature != signature) { choice.ItemsSource = model.Options ?? []; row.OptionsSignature = signature; }
                choice.SelectedValue = model.Value;
            }
            if (row.Editor is Slider slider && double.TryParse(model.Value, CultureInfo.InvariantCulture, out double value))
            {
                slider.Minimum = model.Minimum; slider.Maximum = model.Maximum; slider.StepFrequency = model.Step;
                slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
            }
            row.Editor.IsEnabled = enabled;
            string? notice = row.Error ?? model.Notice;
            if (!live && notice is null) notice = _context.IsEnabled() ? "正在读取 Windows 设置…" : "插件已停用。";
            if (!enabled && notice is null) notice = "当前设备或驱动不支持此项。";
            row.Notice.Text = notice ?? ""; row.Notice.Visibility = string.IsNullOrEmpty(notice) ? Visibility.Collapsed : Visibility.Visible;
            row.Confirmation.Visibility = model.Confirmation == model.Id && live ? Visibility.Visible : Visibility.Collapsed;
            row.Revision = model.Revision;
        }
        finally { row.Updating = false; }
    }
}
