using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;

namespace ZhihuFluent.App.Pages;

public sealed partial class NotificationsPage : Page
{
    private readonly IZhihuClient _client;
    private readonly IZhihuNotificationService _notifications;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private CancellationTokenSource? _lifetime;
    private bool _busy;
    private bool _isEnd;
    private int _offset;
    private int _unreadCount;

    public NotificationsPage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _notifications = _client.Notifications;
        _renderer = App.Services.GetRequiredService<NativeZhihuDocumentRenderer>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public Task RefreshAsync() => LoadAsync(reset: true);

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _lifetime = new CancellationTokenSource();
        await LoadAsync(reset: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
    }

    private async Task LoadAsync(bool reset)
    {
        if (_busy || _lifetime is null || _lifetime.IsCancellationRequested || (!reset && _isEnd)) return;
        _busy = true;
        Busy.IsActive = true;
        Busy.Visibility = Visibility.Visible;
        MoreButton.IsEnabled = false;
        MoreButton.Content = "加载更多";
        var token = _lifetime.Token;
        try
        {
            if (reset)
            {
                _offset = 0;
                _isEnd = false;
                _unreadCount = 0;
                _ids.Clear();
                NotificationItems.Children.Clear();
                CloseNotice();
                SignInButton.Visibility = Visibility.Collapsed;
                EmptyState.Visibility = Visibility.Collapsed;
            }
            var page = await _notifications.GetRecentNotificationsAsync(_offset, 20, token);
            token.ThrowIfCancellationRequested();
            foreach (var notification in page.Items)
            {
                if (!_ids.Add(notification.Id)) continue;
                if (!notification.IsRead) _unreadCount++;
                NotificationItems.Children.Add(BuildCard(notification));
            }
            _offset += page.Items.Count;
            _isEnd = page.IsEnd || page.Items.Count == 0;
            MoreButton.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = _ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SummarySubtitle.Text = _ids.Count == 0
                ? "来自知乎的互动、赞同与系统通知"
                : _unreadCount > 0 ? $"当前已加载 {_ids.Count} 条消息，{_unreadCount} 条未读" : $"当前已加载 {_ids.Count} 条消息，全部已读";
            if (reset)
            {
                AccessibilityAnnouncer.Announce(
                    SummarySubtitle,
                    _ids.Count == 0 ? "暂时没有新消息" : SummarySubtitle.Text,
                    "ZhihuFluent.NotificationsLoaded");
            }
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
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError(ex.Message);
                MoreButton.Content = "重试";
                MoreButton.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _busy = false;
                Busy.IsActive = false;
                Busy.Visibility = Visibility.Collapsed;
                MoreButton.IsEnabled = true;
            }
        }
    }

    private UIElement BuildCard(ZhihuNotificationItem notification)
    {
        var webUrl = ResolveWebUrl(notification);
        var body = new StackPanel { Spacing = 8 };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftMeta = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!notification.IsRead)
        {
            var unreadDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(unreadDot, AccessibilityView.Raw);
            leftMeta.Children.Add(unreadDot);
        }
        var categoryText = FormatCategory(notification.Type, notification.TargetKind);
        leftMeta.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["FeedTagStyle"],
            Child = new TextBlock
            {
                Text = categoryText,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }
        });
        header.Children.Add(leftMeta);

        var localTime = notification.CreatedTime.ToLocalTime();
        var timeFormat = localTime.Year == DateTimeOffset.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm";
        var timeText = localTime > DateTimeOffset.UnixEpoch ? localTime.ToString(timeFormat) : "";
        var timestamp = new TextBlock
        {
            Text = timeText,
            Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(timestamp, 1);
        header.Children.Add(timestamp);
        body.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(notification.Title))
        {
            var titleBlock = new TextBlock
            {
                Text = notification.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                FontSize = 15,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetHeadingLevel(titleBlock, AutomationHeadingLevel.Level3);
            body.Children.Add(titleBlock);
        }

        var richSource = !string.IsNullOrWhiteSpace(notification.RawHtml)
            ? notification.RawHtml
            : notification.Summary;
        if (!string.IsNullOrWhiteSpace(richSource))
        {
            var document = _client.DocumentParser.Parse(richSource);
            if (document.Blocks.Count > 0)
                body.Children.Add(_renderer.RenderCompact(document, fontSize: 14));
        }

        MenuFlyout? flyout = null;
        if (!string.IsNullOrWhiteSpace(webUrl))
        {
            flyout = new MenuFlyout();
            var openInBrowser = new MenuFlyoutItem
            {
                Text = "在浏览器中打开",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
            };
            openInBrowser.Click += async (_, _) => await NativeZhihuDocumentRenderer.OpenExternalAsync(webUrl);
            var copyLink = new MenuFlyoutItem
            {
                Text = "复制链接",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
            };
            copyLink.Click += (_, _) => NativeZhihuDocumentRenderer.CopyToClipboard(webUrl);
            flyout.Items.Add(openInBrowser);
            flyout.Items.Add(copyLink);
        }

        var openButton = new Button
        {
            Content = body,
            Style = (Style)Application.Current.Resources["FluentSubtleButtonStyle"],
            IsTabStop = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(20, 16, 20, 16),
            CornerRadius = new CornerRadius(10),
            ContextFlyout = flyout
        };
        var readLabel = notification.IsRead ? "已读" : "未读";
        var primaryLabel = string.IsNullOrWhiteSpace(notification.Title) ? notification.Summary : notification.Title;
        var accessibleName = string.IsNullOrWhiteSpace(timeText)
            ? $"{readLabel}，{categoryText}：{primaryLabel}"
            : $"{readLabel}，{categoryText}：{primaryLabel}，{timeText}";
        AutomationProperties.SetName(openButton, accessibleName);
        openButton.Click += async (_, _) => await OpenNotificationAsync(notification, webUrl);

        var card = new Border
        {
            Style = (Style)Application.Current.Resources["FluentCardStyle"],
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            Child = openButton
        };

        card.PointerEntered += (_, _) =>
            card.Background = (Brush)Application.Current.Resources["ZhihuCardHoverBrush"];
        card.PointerExited += (_, _) =>
            card.Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];

        return card;
    }

    private async Task OpenNotificationAsync(ZhihuNotificationItem notification, string? webUrl)
    {
        try
        {
            if (notification.TargetId is { Length: > 0 } id)
                App.Current.MainWindow?.OpenTarget(notification.TargetKind, id);
            else if (!string.IsNullOrWhiteSpace(webUrl))
                await ZhihuLinkRouter.OpenUrlAsync(webUrl);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private static string FormatCategory(string? type, ZhihuContentKind targetKind)
    {
        var normalized = (type ?? "").ToLowerInvariant();
        if (normalized.Contains("vote") || normalized.Contains("like") || normalized.Contains("thank")) return "赞同与喜欢";
        if (normalized.Contains("comment") || normalized.Contains("reply")) return "评论与回复";
        if (normalized.Contains("follow")) return "关注";
        if (normalized.Contains("invite")) return "邀请回答";
        if (normalized.Contains("mention") || normalized.Contains("at")) return "提到你";
        if (normalized.Contains("system") || normalized.Contains("official") || normalized.Contains("announce")) return "系统通知";
        return targetKind switch
        {
            ZhihuContentKind.Answer => "回答动态",
            ZhihuContentKind.Article => "专栏文章",
            ZhihuContentKind.Question => "问题动态",
            ZhihuContentKind.Pin => "想法动态",
            _ => "消息"
        };
    }

    private static string? ResolveWebUrl(ZhihuNotificationItem notification)
    {
        if (!string.IsNullOrWhiteSpace(notification.TargetUrl))
        {
            var unwrapped = NativeZhihuDocumentRenderer.UnwrapZhihuLink(notification.TargetUrl);
            if (Uri.TryCreate(unwrapped, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" &&
                !uri.Host.StartsWith("api.", StringComparison.OrdinalIgnoreCase))
                return uri.AbsoluteUri;
        }
        if (!string.IsNullOrWhiteSpace(notification.TargetId))
        {
            return notification.TargetKind switch
            {
                ZhihuContentKind.Article => $"https://zhuanlan.zhihu.com/p/{notification.TargetId}",
                ZhihuContentKind.Question => $"https://www.zhihu.com/question/{notification.TargetId}",
                ZhihuContentKind.Pin => $"https://www.zhihu.com/pin/{notification.TargetId}",
                _ => $"https://www.zhihu.com/answer/{notification.TargetId}"
            };
        }
        return !string.IsNullOrWhiteSpace(notification.TargetUrl)
            ? NativeZhihuDocumentRenderer.UnwrapZhihuLink(notification.TargetUrl)
            : null;
    }

    private async void NotificationsScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_busy || _isEnd) return;
        if (NotificationsScroll.ScrollableHeight > 0 &&
            NotificationsScroll.VerticalOffset >= NotificationsScroll.ScrollableHeight - 240)
            await LoadAsync(reset: false);
    }

    private async void More_Click(object sender, RoutedEventArgs args) => await LoadAsync(reset: false);

    private void SignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");

    private void Notice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        Notice.Visibility = Visibility.Collapsed;
    }

    private void CloseNotice()
    {
        Notice.IsOpen = false;
        Notice.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        Notice.Title = "消息加载失败";
        Notice.Message = message;
        Notice.Visibility = Visibility.Visible;
        Notice.IsOpen = true;
        AccessibilityAnnouncer.Announce(Notice, $"消息加载失败：{message}", "ZhihuFluent.NotificationsError");
    }
}
