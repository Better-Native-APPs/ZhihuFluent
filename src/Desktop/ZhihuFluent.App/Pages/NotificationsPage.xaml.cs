using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Pages;

public sealed partial class NotificationsPage : Page
{
    private readonly IZhihuNotificationService _notifications;
    private CancellationTokenSource? _lifetime;
    private bool _busy;
    private int _offset;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    public NotificationsPage()
    {
        InitializeComponent();
        _notifications = App.Services.GetRequiredService<IZhihuNotificationService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _lifetime = new CancellationTokenSource();
        await LoadAsync(reset: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
    }

    private async Task LoadAsync(bool reset)
    {
        if (_busy || _lifetime is null || _lifetime.IsCancellationRequested) return;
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
                SignInButton.Visibility = Visibility.Collapsed;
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
        catch (ZhihuApiException ex) when (ex.Kind is ZhihuErrorKind.Unauthorized or ZhihuErrorKind.RiskControlChallenge)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError(ex.Message);
                SignInButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { _busy = false; Busy.IsActive = false; MoreButton.IsEnabled = true; }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs args) => await LoadAsync(reset: true);
    private async void More_Click(object sender, RoutedEventArgs args) => await LoadAsync(reset: false);
    private void SignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");
    private void TestNotification_Click(object sender, RoutedEventArgs args) =>
        App.Services.GetRequiredService<WindowsNotificationService>().SendTestNotification();
    private void ShowError(string message)
    {
        Notice.Title = "消息加载失败";
        Notice.Message = message;
        Notice.IsOpen = true;
    }
}
