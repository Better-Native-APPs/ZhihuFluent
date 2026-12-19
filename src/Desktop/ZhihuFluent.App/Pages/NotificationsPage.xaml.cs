using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Pages;

public sealed partial class NotificationsPage : Page
{
    private readonly IZhihuAuthService _auth;
    private readonly IZhihuNotificationService _notifications;
    private CancellationTokenSource? _lifetime;
    private bool _busy;
    private int _offset;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    public NotificationsPage()
    {
        InitializeComponent();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _notifications = App.Services.GetRequiredService<IZhihuNotificationService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _lifetime = new CancellationTokenSource();
        _auth.AuthStateChanged += OnAuthChanged;
        await LoadAsync(reset: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _auth.AuthStateChanged -= OnAuthChanged;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
    }

    private void OnAuthChanged(object? sender, ZhihuUser? user) =>
        DispatcherQueue.TryEnqueue(async () => await LoadAsync(reset: true));

    private async Task LoadAsync(bool reset)
    {
        if (_busy || _lifetime is null || _lifetime.IsCancellationRequested) return;
        LoginPrompt.IsOpen = !_auth.IsAuthenticated;
        if (!_auth.IsAuthenticated)
        {
            NotificationItems.Children.Clear();
            MoreButton.Visibility = Visibility.Collapsed;
            return;
        }
        _busy = true;
        Busy.IsActive = true;
        MoreButton.IsEnabled = false;
        var token = _lifetime.Token;
        try
        {
            if (reset)
            {
                _offset = 0;
                _ids.Clear();
                NotificationItems.Children.Clear();
                Notice.IsOpen = false;
            }
            var page = await _notifications.GetRecentNotificationsAsync(_offset, 20, token);
            token.ThrowIfCancellationRequested();
            foreach (var notification in page.Items)
            {
                if (!_ids.Add(notification.Id)) continue;
                var body = new StackPanel { Spacing = 8 };
                body.Children.Add(new TextBlock
                {
                    Text = notification.Title,
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                    TextWrapping = TextWrapping.Wrap
                });
                body.Children.Add(new TextBlock { Text = notification.Summary, TextWrapping = TextWrapping.Wrap });
                body.Children.Add(new TextBlock
                {
                    Text = $"{notification.CreatedTime.ToLocalTime():MM-dd HH:mm} · {(notification.IsRead ? "已读" : "未读")}",
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"], FontSize = 12
                });
                var button = new Button
                {
                    Content = body, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(20)
                };
                button.Click += async (_, _) =>
                {
                    try
                    {
                        if (notification.TargetId is { Length: > 0 } id)
                            App.Current.MainWindow?.OpenTarget(notification.TargetKind, id);
                        else if (Uri.TryCreate(notification.TargetUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                            await Windows.System.Launcher.LaunchUriAsync(uri);
                    }
                    catch (Exception ex) { ShowError(ex.Message); }
                };
                NotificationItems.Children.Add(button);
            }
            _offset += page.Items.Count;
            MoreButton.Visibility = page.IsEnd ? Visibility.Collapsed : Visibility.Visible;
            EmptyText.Visibility = _ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _busy = false; Busy.IsActive = false; MoreButton.IsEnabled = true; }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs args) => await LoadAsync(reset: true);
    private async void More_Click(object sender, RoutedEventArgs args) => await LoadAsync(reset: false);
    private async void Login_Click(object sender, RoutedEventArgs args)
    {
        try { if (App.Current.MainWindow is { } window) await window.ShowLoginAsync(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }
    private void TestNotification_Click(object sender, RoutedEventArgs args) =>
        App.Services.GetRequiredService<WindowsNotificationService>().SendTestNotification();
    private void ShowError(string message)
    {
        Notice.Title = "消息加载失败";
        Notice.Message = message;
        Notice.IsOpen = true;
    }
}
