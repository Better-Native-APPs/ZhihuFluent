using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.System;
using WinUIEx;
using ZhihuFluent.App.Pages;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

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
    private bool _ready;
    private bool _closed;

    public MainWindow()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _notifications = App.Services.GetRequiredService<WindowsNotificationService>();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        this.CenterOnScreen(1440, 920);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += OnClosed;
        AppRoot.Loaded += OnRootLoaded;
        AppTitleBar.LayoutUpdated += OnTitleBarLayoutUpdated;
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthStateChanged;
        _notifications.Updated += OnNotificationsUpdated;
        ApplyTheme();
        UpdateSearchSuggestions("");
        AccountButtonText.Text = _auth.CurrentUser?.Name ?? "我的账号";
        _ready = true;
        NavView.SelectedItem = NavView.MenuItems[0];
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
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthStateChanged;
        _notifications.Updated -= OnNotificationsUpdated;
        AppWindow.Changed -= OnAppWindowChanged;
        AppTitleBar.LayoutUpdated -= OnTitleBarLayoutUpdated;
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
            WindowNotice.Title = title;
            WindowNotice.Message = message;
            WindowNotice.IsOpen = true;
        });
    }

    private void AccountButton_Click(object sender, RoutedEventArgs args) => OpenProfile();

    private void OnAuthStateChanged(object? sender, ZhihuUser? user) =>
        DispatcherQueue.TryEnqueue(async () => await UpdateAccountAsync(user));

    private async Task UpdateAccountAsync(ZhihuUser? user)
    {
        if (_closed) return;
        _avatarCancellation?.Cancel();
        _avatarCancellation?.Dispose();
        _avatarCancellation = new CancellationTokenSource();
        var token = _avatarCancellation.Token;
        AccountButtonText.Text = user?.Name ?? "我的账号";
        AccountAvatar.DisplayName = user?.Name ?? "知乎用户";
        AccountAvatar.ProfilePicture = null;
        if (user is null) return;
        try
        {
            var avatar = await ZhihuImageLoader.LoadAsync(user.AvatarUrl, 64, token);
            token.ThrowIfCancellationRequested();
            AccountAvatar.ProfilePicture = avatar;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("头像加载失败", ex.Message);
        }
    }

    private void OnNotificationsUpdated(object? sender, EventArgs args)
    {
        UnreadBadge.Value = _notifications.UnreadCount;
        UnreadBadge.Visibility = _notifications.UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ApplyTheme);

    private void ApplyTheme() => AppRoot.RequestedTheme = _settings.Current.ThemeMode switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public void OpenProfile()
    {
        NavView.SelectedItem = null;
        ContentFrame.Navigate(typeof(ProfilePage));
        SetReaderBack(true);
    }

    public void OpenSettings() => NavView.SelectedItem =
        NavView.FooterMenuItems.OfType<NavigationViewItem>().First(item => (string?)item.Tag == "settings");

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_ready || args.SelectedItemContainer?.Tag is not string tag) return;
        SetReaderBack(false);
        if (tag == "settings") ContentFrame.Navigate(typeof(SettingsPage));
        else if (tag == "notifications") ContentFrame.Navigate(typeof(NotificationsPage));
        else ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest(tag));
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

    private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (query.Length == 0) return;
        _recentSearches.RemoveAll(item => string.Equals(item, query, StringComparison.OrdinalIgnoreCase));
        _recentSearches.Insert(0, query);
        if (_recentSearches.Count > 12) _recentSearches.RemoveAt(_recentSearches.Count - 1);
        sender.Text = query;
        UpdateSearchSuggestions(query);
        NavView.SelectedItem = null;
        var request = new FeedNavigationRequest("search", query);
        if (ContentFrame.Content is FeedPage feed) await feed.LoadRequestAsync(request);
        else ContentFrame.Navigate(typeof(FeedPage), request);
        SetReaderBack(false);
    }

    public void OpenTarget(ZhihuContentKind kind, string id) =>
        ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest("hot", TargetKind: kind, TargetId: id));

    public void SetReaderBack(bool active)
    {
        var visibility = active || ContentFrame.Content is ProfilePage or FeedPage { IsSearchMode: true }
            ? Visibility.Visible : Visibility.Collapsed;
        if (TitleBackButton.Visibility == visibility) return;
        TitleBackButton.Visibility = visibility;
        UpdateTitleBarRegions();
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs args) =>
        SetReaderBack(ContentFrame.Content is FeedPage { HasActiveArticle: true });
    private void TitleBackButton_Click(object sender, RoutedEventArgs args) => GoBackToFeed();

    private void GoBackToFeed()
    {
        if (ContentFrame.Content is ProfilePage)
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            return;
        }
        if (ContentFrame.Content is not FeedPage feed) return;
        if (feed.HasActiveArticle) feed.CloseReader();
        else if (feed.IsSearchMode)
        {
            SearchBox.Text = "";
            UpdateSearchSuggestions("");
            NavView.SelectedItem = NavView.MenuItems[0];
        }
    }

    private void AppRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape &&
            (ContentFrame.Content is ProfilePage ||
             ContentFrame.Content is FeedPage feed && (feed.HasActiveArticle || feed.IsSearchMode)))
        {
            GoBackToFeed();
            args.Handled = true;
        }
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnTitleBarLayoutUpdated(object? sender, object args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);

    private void OnTitleBarRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        UpdateTitleBarRegions();

    private void UpdateTitleBarRegions()
    {
        if (AppRoot.XamlRoot is null) return;
        var scale = AppRoot.XamlRoot.RasterizationScale;
        var leftInset = AppWindow.TitleBar.LeftInset / scale;
        var rightInset = AppWindow.TitleBar.RightInset / scale;
        if (TitleBarLeftInset.Width.Value != leftInset) TitleBarLeftInset.Width = new GridLength(leftInset);
        if (TitleBarRightInset.Width.Value != rightInset) TitleBarRightInset.Width = new GridLength(rightInset);
        var regions = new List<RectInt32>();
        foreach (FrameworkElement element in new FrameworkElement[] { TitleBackButton, SearchBox, AccountButton })
        {
            if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            var point = element.TransformToVisual(AppRoot).TransformPoint(new Windows.Foundation.Point());
            regions.Add(new RectInt32((int)(point.X * scale), (int)(point.Y * scale),
                (int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale)));
        }
        var nextRegions = regions.ToArray();
        if (_titleBarRegions.SequenceEqual(nextRegions)) return;
        _titleBarRegions = nextRegions;
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, nextRegions);
    }
}
