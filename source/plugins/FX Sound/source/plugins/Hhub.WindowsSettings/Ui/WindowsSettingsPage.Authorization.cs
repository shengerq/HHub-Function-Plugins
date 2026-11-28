using System.Text.Json;
using Microsoft.UI.Xaml.Controls;

namespace Hhub.WindowsSettings.Ui;

public sealed partial class WindowsSettingsPage
{
    private readonly Button _authorizeButton = new()
    {
        Content = "给予管理员授权", FontSize = 12, Height = 28, MinHeight = 28,
        Padding = new Microsoft.UI.Xaml.Thickness(10, 0, 10, 0), CornerRadius = new Microsoft.UI.Xaml.CornerRadius(4), IsEnabled = false
    };
    private bool _authorizationClick;
    private string? _authorizationError;

    private void InitializeAuthorization() => _authorizeButton.Click += AuthorizeClicked;

    private async void AuthorizeClicked(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        if (_disposed || _authorizationClick) return;
        _authorizationClick = true; _authorizationError = null; _authorizeButton.IsEnabled = false;
        try { await _context.Send("authorize", new Dictionary<string, JsonElement>()); }
        catch (Exception ex) { _authorizationError = ex.Message; }
        finally { _authorizationClick = false; if (!_disposed) RefreshAuthorization(); }
    }

    private void RefreshAuthorization()
    {
        if (_disposed) return;
        var values = PresentationSnapshot();
        bool fresh = _context.IsFresh() && _context.IsEnabled();
        bool authorized = fresh && values.TryGetValue("admin.authorized", out var granted) && granted.ValueKind == JsonValueKind.True;
        bool pending = values.TryGetValue("admin.requesting", out var waiting) && waiting.ValueKind == JsonValueKind.True;
        _authorizeButton.Content = authorized ? "已授权" : pending || _authorizationClick ? "等待授权…" : "给予管理员授权";
        _authorizeButton.IsEnabled = fresh && !authorized && !pending && !_authorizationClick;
        string? notice = _authorizationError;
        if (notice is null && values.TryGetValue("admin.notice", out var message) && message.ValueKind == JsonValueKind.String) notice = message.GetString();
        string tooltip = notice ?? "仅为本插件的受限系统操作申请管理员授权，关闭插件后释放。";
        if (!Equals(ToolTipService.GetToolTip(_authorizeButton), tooltip)) ToolTipService.SetToolTip(_authorizeButton, tooltip);
    }
}
