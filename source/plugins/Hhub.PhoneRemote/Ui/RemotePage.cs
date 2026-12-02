using System.Text.Json;
using Hhub.Core;
using Hhub.PluginUi;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace Hhub.PhoneRemote.Ui;

public sealed class RemoteUiModule : IPluginUiModule
{
    public IPluginPageView CreatePage(PluginUiContext context, PluginPage page) => new RemotePage(context);
}

internal sealed class RemotePage : IPluginPageView
{
    private readonly PluginUiContext _context;
    private readonly ToggleSwitch _toggle = new() { OnContent = "", OffContent = "", MinWidth = 0 };
    private readonly TextBlock _state = new() { Text = "正在读取状态", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _address = new() { Text = "—", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _trustPath = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly FrameworkElement _trustRow;
    private readonly TextBlock _pairState = new() { Text = "远控已关闭", HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Image _qrImage = new() { Width = 168, Height = 168, Visibility = Visibility.Collapsed };
    private readonly TextBox _host = new() { PlaceholderText = "留空使用局域网 IP", MaxLength = 253 };
    private readonly TextBox _bind = new() { PlaceholderText = "留空自动检测", MaxLength = 15 };
    private readonly TextBox _port = new() { Text = "8443", MaxLength = 5 };
    private readonly TextBox _certificate = new() { PlaceholderText = "留空自动生成，可填个人证书指纹", MaxLength = 80 };
    private readonly Button _approve, _renew, _revoke, _save;
    private bool _updating, _pending, _disposed;
    private string? _lastQr, _lastSettings;
    private CancellationTokenSource? _qrLoad;
    public FrameworkElement Root { get; }
    public IReadOnlyList<FrameworkElement> HeaderControls => (FrameworkElement[])[_toggle];

    public RemotePage(PluginUiContext context)
    {
        _context = context;
        AutomationProperties.SetName(_toggle, "手机远控开关");
        _toggle.Toggled += ToggleRemote;
        _approve = Action("允许配对", "approve"); _renew = Action("生成二维码", "renew"); _revoke = Action("断开手机", "revoke");
        _save = new Button { Content = "保存连接参数", HorizontalAlignment = HorizontalAlignment.Right };
        _save.Click += SaveConnection;

        var pairing = new StackPanel { Spacing = 12 };
        pairing.Children.Add(Heading("扫码配对")); pairing.Children.Add(_qrImage); pairing.Children.Add(_pairState);
        _approve.HorizontalAlignment = _renew.HorizontalAlignment = _revoke.HorizontalAlignment = HorizontalAlignment.Center;
        pairing.Children.Add(_approve); pairing.Children.Add(_renew); pairing.Children.Add(_revoke);
        var parameters = new StackPanel { Spacing = 8 };
        parameters.Children.Add(Heading("连接参数"));
        parameters.Children.Add(Row("连接状态", _state)); parameters.Children.Add(Row("访问地址", _address));
        parameters.Children.Add(Row("域名或 IP", _host)); parameters.Children.Add(Row("局域网 IPv4", _bind));
        parameters.Children.Add(Row("端口", _port)); parameters.Children.Add(Row("HTTPS 证书", _certificate));
        _trustRow = Row("手机信任证书", _trustPath);
        parameters.Children.Add(_trustRow);
        parameters.Children.Add(_save); parameters.Children.Add(_message);
        var layout = new Grid { ColumnSpacing = 12, RowSpacing = 12, VerticalAlignment = VerticalAlignment.Top };
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star) });
        layout.RowDefinitions.Add(new()); layout.RowDefinitions.Add(new());
        var left = Card(pairing); var right = Card(parameters);
        layout.Children.Add(left); Grid.SetColumn(right, 1); layout.Children.Add(right);
        layout.SizeChanged += LayoutChanged;
        Root = new ScrollViewer { Content = layout, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, AllowDrop = true };
        Refresh();
    }

    private Button Action(string label, string command)
    {
        var button = new Button { Content = label, Tag = command };
        button.Click += RunCommand;
        return button;
    }
    private static void LayoutChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid layout || layout.Children[1] is not FrameworkElement right || (args.PreviousSize.Width < 530) == (args.NewSize.Width < 530)
            && args.PreviousSize.Width != 0) return;
        bool narrow = args.NewSize.Width < 530;
        layout.ColumnDefinitions[1].Width = narrow ? new(0) : new(2, GridUnitType.Star);
        Grid.SetColumn(right, narrow ? 0 : 1);
        Grid.SetRow(right, narrow ? 1 : 0);
    }

    private async void ToggleRemote(object sender, RoutedEventArgs args)
    {
        if (!_updating && !_pending && !_disposed) await ExecuteAsync(_toggle.IsOn ? "start" : "stop");
    }

    private async void RunCommand(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string command }) await ExecuteAsync(command);
    }

    private async void SaveConnection(object sender, RoutedEventArgs args)
    {
        if (_disposed) return;
        if (!int.TryParse(_port.Text, out int port)) { _message.Text = "端口须为 1–65535"; _message.Visibility = Visibility.Visible; return; }
        await ExecuteAsync("save", new Dictionary<string, JsonElement>
        {
            ["host"] = JsonSerializer.SerializeToElement(_host.Text.Trim()), ["bind"] = JsonSerializer.SerializeToElement(_bind.Text.Trim()),
            ["port"] = JsonSerializer.SerializeToElement(port), ["certificate"] = JsonSerializer.SerializeToElement(_certificate.Text.Trim())
        });
    }

    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private static Border Card(UIElement child) => new() { Style = (Style)Application.Current.Resources["HhubCardStyle"], Padding = new(16), Child = child };
    private static Grid Row(string label, FrameworkElement value)
    {
        var row = new Grid { ColumnSpacing = 10, MinHeight = 34 };
        row.ColumnDefinitions.Add(new() { Width = new(92) }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        AutomationProperties.SetName(value, label); value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, 1); row.Children.Add(value); return row;
    }

    private async Task ExecuteAsync(string command, IReadOnlyDictionary<string, JsonElement>? values = null)
    {
        if (_pending || _disposed) return;
        _pending = true; Refresh();
        try
        {
            var write = _context.WriteCapability ?? throw new InvalidOperationException("插件写入接口不可用");
            await _context.RunAction(async () =>
            {
                if (command is "start" or "stop")
                    await write("remote.running", JsonSerializer.SerializeToElement(command == "start"));
                else if (command == "save")
                    await write("remote.settings", JsonSerializer.SerializeToElement(values));
                else
                {
                    string id = "remote." + command;
                    int token = _context.Snapshot()[id].GetInt32();
                    await write(id, JsonSerializer.SerializeToElement(checked(token + 1)));
                }
            });
        }
        finally { _pending = false; Refresh(); }
    }

    public void Refresh()
    {
        if (_disposed) return;
        var snapshot = _context.Snapshot(); bool fresh = _context.IsFresh();
        bool ReadFlag(string key) => fresh && PluginPageData.Boolean(snapshot, key);
        string? ReadText(string key) => fresh && snapshot.TryGetValue(key, out var item) && item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text ? text : null;
        bool running = ReadFlag("remote.running"), pending = ReadFlag("remote.pending"), connected = ReadFlag("remote.connected");
        bool approved = ReadFlag("remote.approved");
        string? qr = ReadText("remote.qr");
        if (fresh && snapshot.TryGetValue("remote.settings", out var settings) && settings.GetRawText() != _lastSettings)
        {
            _lastSettings = settings.GetRawText(); _host.Text = settings.GetProperty("host").GetString() ?? "";
            _bind.Text = settings.GetProperty("bind").GetString() ?? ""; _port.Text = settings.GetProperty("port").ToString();
            _certificate.Text = settings.GetProperty("certificate").GetString() ?? "";
        }
        _updating = true;
        _toggle.IsEnabled = !_pending && _context.IsEnabled() && fresh; _toggle.IsOn = running;
        _updating = false;
        _state.Text = _pending ? "处理中" : running ? (connected ? "手机已连接" : "等待配对") : "已关闭";
        _address.Text = ReadText("remote.address") ?? "—";
        string? trustFile = ReadText("remote.trust-file");
        _trustPath.Text = trustFile is null ? "" : "首次扫码前，将此证书导入手机并信任。\n" + trustFile;
        _trustRow.Visibility = trustFile is null ? Visibility.Collapsed : Visibility.Visible;
        _pairState.Text = pending ? (approved ? "等待手机确认" : "允许这台手机连接？") : connected ? "1 台手机已连接" : running ? (qr is null ? "二维码已失效" : "") : "远控已关闭";
        _pairState.Visibility = _pairState.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _approve.Visibility = pending && !approved ? Visibility.Visible : Visibility.Collapsed;
        _revoke.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        _renew.Visibility = running && !pending && !connected && qr is null ? Visibility.Visible : Visibility.Collapsed;
        _approve.IsEnabled = _revoke.IsEnabled = _renew.IsEnabled = !_pending;
        _save.IsEnabled = _host.IsEnabled = _bind.IsEnabled = _port.IsEnabled = _certificate.IsEnabled = !running && !_pending && _context.IsEnabled() && fresh;
        _message.Text = ReadText("remote.error") ?? ""; _message.Visibility = _message.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _qrImage.Visibility = qr is not null && !connected ? Visibility.Visible : Visibility.Collapsed;
        if (_lastQr == qr) return;
        _qrLoad?.Cancel();
        _lastQr = qr;
        _qrImage.Source = null;
        if (qr is not null) _ = LoadQrAsync(qr);
    }

    private async Task LoadQrAsync(string qr)
    {
        using var load = new CancellationTokenSource();
        _qrLoad = load;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using var writer = new DataWriter(stream);
            writer.WriteBytes(Convert.FromBase64String(qr));
            await writer.StoreAsync().AsTask(load.Token);
            writer.DetachStream();
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream).AsTask(load.Token);
            if (!_disposed && !load.IsCancellationRequested) _qrImage.Source = bitmap;
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error) when (error is FormatException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
        finally { if (ReferenceEquals(_qrLoad, load)) _qrLoad = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _qrLoad?.Cancel();
        _lastQr = _lastSettings = null;
        _qrImage.Source = null;
        _toggle.Toggled -= ToggleRemote;
        _save.Click -= SaveConnection;
        _approve.Click -= RunCommand;
        _renew.Click -= RunCommand;
        _revoke.Click -= RunCommand;
        var scroll = (ScrollViewer)Root;
        if (scroll.Content is Grid layout) layout.SizeChanged -= LayoutChanged;
        scroll.Content = null;
    }
}
