using DevWinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinUIEx;
using ZhihuFluent.App.Pages;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentIconVariant = FluentIcons.Common.IconVariant;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;

namespace ZhihuFluent.App;

public sealed partial class MainWindow : Window
{
    private readonly AppSettingsService _settings;
    private readonly IZhihuAuthService _auth;
    private readonly WindowsNotificationService _notifications;
    private readonly TrayService _tray = new();
    private readonly List<string> _recentSearches = [];
    private static readonly string[] SearchSuggestions = ["Windows 11", "人工智能", "阅读", "科技", "生活方式"];
    private XamlRoot? _titleBarRoot;
    private RectInt32[] _titleBarRegions = [];
    private CancellationTokenSource? _avatarCancellation;
    private CancellationTokenSource? _menuRefreshCancellation;
    private ImageSource? _avatarSource;
    private PersonPicture? _flyoutAvatar;
    private TextBlock? _flyoutUserName;
    private TextBlock? _flyoutUserHeadline;
    private TextBlock? _flyoutAnswerCount;
    private TextBlock? _flyoutFollowingCount;
    private TextBlock? _flyoutFollowerCount;
    private Button? _activePageRefreshButton;
    private bool _ready;
    private bool _closed;
    private bool _suppressNavSelection;
    private bool _refreshing;
    private bool _signingOut;

    public MainWindow()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _notifications = App.Services.GetRequiredService<WindowsNotificationService>();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        this.CenterOnScreen(1440, 920);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += OnClosed;
        AppRoot.Loaded += OnRootLoaded;
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthStateChanged;
        _notifications.Updated += OnNotificationsUpdated;
        ApplyTheme();
        UpdateSearchSuggestions("");
        ApplyAccountDisplay(_auth.CurrentUser);
        UpdateUnreadDot();
        _ready = true;
        NavView.SelectedItem = NavView.MenuItems[0];
        UpdateNavIconVariants();
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs args)
    {
        _titleBarRoot = AppRoot.XamlRoot;
        if (_titleBarRoot is not null) _titleBarRoot.Changed += OnTitleBarRootChanged;
        UpdateTitleBarRegions();
        try { if (!_tray.IsAvailable) _tray.Initialize(this, _notifications); }
        catch (Exception ex) { ShowNotice("托盘初始化失败", ex.Message); }
        if (_settings.LoadError is { } error) ShowNotice("设置", error);
        await UpdateAccountAsync(_auth.CurrentUser);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!App.Current.IsExiting && _settings.Current.MinimizeToTrayOnClose && _tray.IsAvailable)
        {
            args.Cancel = true;
            this.Hide();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _avatarCancellation?.Cancel();
        _avatarCancellation?.Dispose();
        _avatarCancellation = null;
        _menuRefreshCancellation?.Cancel();
        _menuRefreshCancellation?.Dispose();
        _menuRefreshCancellation = null;
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthStateChanged;
        _notifications.Updated -= OnNotificationsUpdated;
        if (_activePageRefreshButton is not null)
        {
            _activePageRefreshButton.Click -= PageRefreshButton_Click;
            _activePageRefreshButton = null;
        }
        AppWindow.Changed -= OnAppWindowChanged;
        if (_titleBarRoot is not null) _titleBarRoot.Changed -= OnTitleBarRootChanged;
        DisposeTray();
    }

    public void DisposeTray() => _tray.Dispose();

    public void RestoreWindow()
    {
        this.Show();
        this.Restore();
        Activate();
    }

    public void ShowNotice(string title, string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            WindowNotice.Title = title;
            WindowNotice.Message = message;
            WindowNotice.Visibility = Visibility.Visible;
            WindowNotice.IsOpen = true;
            var announcement = string.IsNullOrWhiteSpace(title) ? message : $"{title}：{message}";
            AccessibilityAnnouncer.Announce(WindowNotice, announcement, "ZhihuFluent.Notice");
        });
    }

    private void WindowNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        WindowNotice.Visibility = Visibility.Collapsed;
    }

    private void OnAuthStateChanged(object? sender, ZhihuUser? user) =>
        DispatcherQueue.TryEnqueue(async () => await UpdateAccountAsync(user));

    private void ApplyAccountDisplay(ZhihuUser? user)
    {
        var name = user?.Name ?? "知乎用户";
        var headline = string.IsNullOrWhiteSpace(user?.Headline) ? "尚未填写个人简介" : user.Headline;
        AccountAvatar.DisplayName = name;
        AccountAvatar.ProfilePicture = _avatarSource;
        ToolTipService.SetToolTip(AccountButton, user is null ? "我的账号" : name);
        AutomationProperties.SetName(AccountButton, user is null ? "我的账号" : $"我的账号：{name}");

        if (_flyoutAvatar is not null)
        {
            _flyoutAvatar.DisplayName = name;
            _flyoutAvatar.ProfilePicture = _avatarSource;
        }
        if (_flyoutUserName is not null) _flyoutUserName.Text = name;
        if (_flyoutUserHeadline is not null) _flyoutUserHeadline.Text = headline;
        if (_flyoutAnswerCount is not null) _flyoutAnswerCount.Text = user is null ? "—" : FormatCompactCount(user.AnswerCount);
        if (_flyoutFollowingCount is not null) _flyoutFollowingCount.Text = user is null ? "—" : FormatCompactCount(user.FollowingCount);
        if (_flyoutFollowerCount is not null) _flyoutFollowerCount.Text = user is null ? "—" : FormatCompactCount(user.FollowerCount);

        MenuAnswersItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.AnswerCount);
        MenuArticlesItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.ArticlesCount);
        MenuFollowingItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.FollowingCount);
    }

    private async Task UpdateAccountAsync(ZhihuUser? user)
    {
        if (_closed) return;
        _avatarCancellation?.Cancel();
        _avatarCancellation?.Dispose();
        _avatarCancellation = new CancellationTokenSource();
        var token = _avatarCancellation.Token;
        if (user is null)
        {
            _avatarSource = null;
            ApplyAccountDisplay(null);
            return;
        }
        ApplyAccountDisplay(user);
        try
        {
            var avatar = await ZhihuImageLoader.LoadAsync(user.AvatarUrl, 96, token);
            token.ThrowIfCancellationRequested();
            _avatarSource = avatar;
            ApplyAccountDisplay(user);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("头像加载失败", ex.Message);
        }
    }

    private void AccountCard_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement root) return;
        _flyoutAvatar = root.FindName("FlyoutAvatar") as PersonPicture;
        _flyoutUserName = root.FindName("FlyoutUserName") as TextBlock;
        _flyoutUserHeadline = root.FindName("FlyoutUserHeadline") as TextBlock;
        _flyoutAnswerCount = root.FindName("FlyoutAnswerCount") as TextBlock;
        _flyoutFollowingCount = root.FindName("FlyoutFollowingCount") as TextBlock;
        _flyoutFollowerCount = root.FindName("FlyoutFollowerCount") as TextBlock;
        ApplyAccountDisplay(_auth.CurrentUser);
    }

    private void AccountMenuFlyout_Opening(object? sender, object args)
    {
        ApplyAccountDisplay(_auth.CurrentUser);
        _ = RefreshAccountForMenuAsync();
    }

    private async Task RefreshAccountForMenuAsync()
    {
        if (_closed || !_auth.IsAuthenticated) return;
        _menuRefreshCancellation?.Cancel();
        _menuRefreshCancellation?.Dispose();
        _menuRefreshCancellation = new CancellationTokenSource();
        var token = _menuRefreshCancellation.Token;
        try
        {
            var user = await _auth.GetCurrentUserAsync(token);
            token.ThrowIfCancellationRequested();
            if (!_closed) await UpdateAccountAsync(user);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            // Best-effort refresh when opening the account flyout.
        }
    }

    private async void AccountCardSignOut_Click(object sender, RoutedEventArgs args)
    {
        if (_signingOut || _closed) return;
        _signingOut = true;
        AccountMenuFlyout.Hide();
        try
        {
            await _auth.SignOutAsync();
            App.Current.SwitchToStartup(clearWebCookies: true);
        }
        catch (Exception ex)
        {
            ShowNotice("退出登录失败", ex.Message);
        }
        finally
        {
            _signingOut = false;
        }
    }

    private void MenuProfile_Click(object sender, RoutedEventArgs args) => OpenProfile("answers");
    private void MenuAnswers_Click(object sender, RoutedEventArgs args) => OpenProfile("answers");
    private void MenuArticles_Click(object sender, RoutedEventArgs args) => OpenProfile("articles");
    private void MenuFollowing_Click(object sender, RoutedEventArgs args) => SelectNavTag("following");
    private void MenuCollections_Click(object sender, RoutedEventArgs args) => SelectNavTag("collections");
    private void MenuHistory_Click(object sender, RoutedEventArgs args) => SelectNavTag("history");
    private void MenuSettings_Click(object sender, RoutedEventArgs args) => OpenSettings();

    private void OnNotificationsUpdated(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(UpdateUnreadDot);

    private void UpdateUnreadDot()
    {
        if (_closed) return;
        StoreNavigationViewItemAttach.SetShowNotificationDot(NavNotifications, _notifications.UnreadCount > 0);
        AutomationProperties.SetName(
            NavNotifications,
            _notifications.UnreadCount > 0 ? $"消息，{_notifications.UnreadCount} 条未读" : "消息");
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ApplyTheme);

    private void ApplyTheme() => AppRoot.RequestedTheme = _settings.Current.ThemeMode switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public void NavigateToReader(ReaderNavigationRequest request)
    {
        ContentFrame.Navigate(typeof(ReaderPage), request);
        UpdateBackButton();
    }

    public void NavigateToQuestion(QuestionNavigationRequest request)
    {
        ContentFrame.Navigate(typeof(QuestionPage), request);
        UpdateBackButton();
    }

    public void OpenTarget(ZhihuContentKind kind, string id)
    {
        if (kind == ZhihuContentKind.Question)
            NavigateToQuestion(new QuestionNavigationRequest(id));
        else
            NavigateToReader(new ReaderNavigationRequest(kind, id));
    }

    public void OpenProfile(string initialTab = "answers")
    {
        SetSelectedNavItemSilently(null);
        ContentFrame.Navigate(typeof(ProfilePage), new ProfileNavigationRequest(initialTab));
        UpdateBackButton();
    }

    public void OpenSettings() => SelectNavTag("settings");

    public void SelectNavTag(string tag)
    {
        var item = FindNavItem(tag);
        if (item is null) return;
        if (ReferenceEquals(NavView.SelectedItem, item))
        {
            NavigateToRootTag(tag);
            return;
        }
        NavView.SelectedItem = item;
    }

    private NavigationViewItem? FindNavItem(string tag) =>
        NavView.MenuItems.OfType<NavigationViewItem>()
            .Concat(NavView.FooterMenuItems.OfType<NavigationViewItem>())
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));

    private void SetSelectedNavItemSilently(NavigationViewItem? item)
    {
        if (ReferenceEquals(NavView.SelectedItem, item))
        {
            UpdateNavIconVariants();
            return;
        }
        _suppressNavSelection = true;
        try { NavView.SelectedItem = item; }
        finally { _suppressNavSelection = false; }
        UpdateNavIconVariants();
    }

    private void UpdateNavIconVariants()
    {
        foreach (var navItem in NavView.MenuItems.OfType<NavigationViewItem>()
            .Concat(NavView.FooterMenuItems.OfType<NavigationViewItem>()))
        {
            if (navItem.Icon is FluentSymbolIcon icon)
                icon.IconVariant = ReferenceEquals(navItem, NavView.SelectedItem)
                    ? FluentIconVariant.Filled
                    : FluentIconVariant.Regular;
        }
    }

    private void NavigateToRootTag(string tag)
    {
        if (tag == "settings") ContentFrame.Navigate(typeof(SettingsPage));
        else if (tag == "notifications") ContentFrame.Navigate(typeof(NotificationsPage));
        else ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest(tag));
        ContentFrame.BackStack.Clear();
        UpdateBackButton();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        UpdateNavIconVariants();
        if (!_ready || _suppressNavSelection || args.SelectedItemContainer?.Tag is not string tag) return;
        NavigateToRootTag(tag);
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!_ready || args.InvokedItemContainer?.Tag is not string tag) return;
        if (ReferenceEquals(args.InvokedItemContainer, NavView.SelectedItem))
        {
            if (ContentFrame.CanGoBack) NavigateToRootTag(tag);
            else _ = RefreshCurrentPageAsync();
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            UpdateSearchSuggestions(sender.Text);
    }

    private void UpdateSearchSuggestions(string text)
    {
        var query = text.Trim();
        SearchBox.ItemsSource = _recentSearches.Concat(SearchSuggestions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(item => query.Length == 0 || item.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(8).ToArray();
    }

    public void OpenSearch(string query)
    {
        var trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return;
        _recentSearches.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
        _recentSearches.Insert(0, trimmed);
        if (_recentSearches.Count > 12) _recentSearches.RemoveAt(_recentSearches.Count - 1);
        SearchBox.Text = trimmed;
        UpdateSearchSuggestions(trimmed);
        SetSelectedNavItemSilently(null);
        ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest("search", trimmed));
        UpdateBackButton();
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (query.Length == 0) return;
        OpenSearch(query);
    }

    public void SetReaderBack(bool active) => UpdateBackButton();

    private void UpdateBackButton()
    {
        var visibility = ContentFrame.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        if (TitleBackButton.Visibility == visibility) return;
        TitleBackButton.Visibility = visibility;
        UpdateTitleBarRegions();
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs args)
    {
        UpdateBackButton();
        AttachPageRefreshButton(args.Content);
        switch (args.Content)
        {
            case SettingsPage:
                SetSelectedNavItemSilently(FindNavItem("settings"));
                break;
            case NotificationsPage:
                SetSelectedNavItemSilently(FindNavItem("notifications"));
                break;
            case ProfilePage:
                SetSelectedNavItemSilently(null);
                break;
            case FeedPage when args.Parameter is FeedNavigationRequest request:
                SetSelectedNavItemSilently(string.Equals(request.Kind, "search", StringComparison.Ordinal)
                    ? null
                    : FindNavItem(request.Kind));
                break;
        }
    }

    private void TitleBackButton_Click(object sender, RoutedEventArgs args) => GoBack();

    private void GoBack() => TryGoBack();

    private bool TryGoBack()
    {
        if (ContentFrame.Content is FeedPage feed && feed.TryHandleBack()) return true;
        if (ContentFrame.Content is ReaderPage reader && reader.TryHandleBack()) return true;
        if (ContentFrame.Content is QuestionPage question && question.TryHandleBack()) return true;
        if (!ContentFrame.CanGoBack) return false;
        ContentFrame.GoBack();
        return true;
    }

    private void AttachPageRefreshButton(object? content)
    {
        if (_activePageRefreshButton is not null)
        {
            _activePageRefreshButton.Click -= PageRefreshButton_Click;
            _activePageRefreshButton = null;
        }
        if (content is FrameworkElement page && page.FindName("PageRefreshButton") is Button button)
        {
            _activePageRefreshButton = button;
            button.Click += PageRefreshButton_Click;
            button.IsEnabled = !_refreshing;
        }
    }

    private async void PageRefreshButton_Click(object sender, RoutedEventArgs args) => await RefreshCurrentPageAsync();

    private async Task RefreshCurrentPageAsync()
    {
        if (_closed || _refreshing) return;
        Task? refreshTask = ContentFrame.Content switch
        {
            FeedPage feed => feed.RefreshAsync(),
            QuestionPage question => question.RefreshAsync(),
            ReaderPage reader => reader.RefreshAsync(),
            ProfilePage profile => profile.RefreshAsync(),
            NotificationsPage notifications => notifications.RefreshAsync(),
            _ => null
        };
        if (refreshTask is null) return;
        var refreshButton = _activePageRefreshButton;
        _refreshing = true;
        if (refreshButton is not null) refreshButton.IsEnabled = false;
        try
        {
            await refreshTask;
        }
        catch (Exception ex)
        {
            if (!_closed) ShowNotice("刷新失败", ex.Message);
        }
        finally
        {
            _refreshing = false;
            if (!_closed)
            {
                if (refreshButton is not null) refreshButton.IsEnabled = true;
                if (_activePageRefreshButton is not null) _activePageRefreshButton.IsEnabled = true;
            }
        }
    }

    private void AppRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            if (TryGoBack()) args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.F5)
        {
            _ = RefreshCurrentPageAsync();
            args.Handled = true;
            return;
        }
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        if (args.Key == VirtualKey.R && ctrlDown)
        {
            _ = RefreshCurrentPageAsync();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.L && ctrlDown)
        {
            SearchBox.Focus(FocusState.Programmatic);
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Left && altDown)
        {
            if (TryGoBack()) args.Handled = true;
        }
    }

    private void AppRoot_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (args.GetCurrentPoint(AppRoot).Properties.IsXButton1Pressed && TryGoBack())
            args.Handled = true;
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnTitleBarLayoutUpdated(object? sender, object args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closed) return;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_closed) UpdateTitleBarRegions();
        });
    }

    private void OnTitleBarRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        UpdateTitleBarRegions();

    private void UpdateTitleBarRegions()
    {
        if (_closed || AppRoot.XamlRoot is null || !AppRoot.IsLoaded) return;
        try
        {
            var scale = AppRoot.XamlRoot.RasterizationScale;
            if (!double.IsFinite(scale) || scale <= 0) return;
            var leftInset = Math.Max(0, AppWindow.TitleBar.LeftInset / scale);
            var rightInset = Math.Max(0, AppWindow.TitleBar.RightInset / scale);
            if (double.IsFinite(leftInset) && Math.Abs(TitleBarLeftInset.Width.Value - leftInset) > 0.5)
                TitleBarLeftInset.Width = new GridLength(leftInset);
            if (double.IsFinite(rightInset) && Math.Abs(TitleBarRightInset.Width.Value - rightInset) > 0.5)
                TitleBarRightInset.Width = new GridLength(rightInset);
            var regions = new List<RectInt32>();
            foreach (FrameworkElement element in new FrameworkElement[] { TitleBackButton, SearchBox, AccountButton })
            {
                if (!element.IsLoaded || element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
                var point = element.TransformToVisual(AppRoot).TransformPoint(new Windows.Foundation.Point());
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                var rx = Math.Max(0, (int)Math.Floor(point.X * scale));
                var ry = Math.Max(0, (int)Math.Floor(point.Y * scale));
                var rw = (int)Math.Ceiling(element.ActualWidth * scale);
                var rh = (int)Math.Ceiling(element.ActualHeight * scale);
                if (rw > 0 && rh > 0)
                    regions.Add(new RectInt32(rx, ry, rw, rh));
            }
            var nextRegions = regions.ToArray();
            if (_titleBarRegions.SequenceEqual(nextRegions)) return;
            _titleBarRegions = nextRegions;
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(NonClientRegionKind.Passthrough, nextRegions);
        }
        catch
        {
            // Ignore transient window-resize/DPI races.
        }
    }

    private static string FormatCompactCount(int value) => value switch
    {
        >= 100_000 => $"{value / 10_000.0:0.#}万",
        >= 10_000 => $"{value / 10_000.0:0.##}万",
        _ => value.ToString("N0")
    };
}
