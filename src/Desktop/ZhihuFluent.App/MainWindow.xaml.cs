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
using ZhihuFluent.App.Dialogs;
using ZhihuFluent.App.Pages;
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
    private bool _ready;
    private bool _loginOpen;

    public MainWindow()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _notifications = App.Services.GetRequiredService<WindowsNotificationService>();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new SizeInt32(1380, 900));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        AppRoot.Loaded += OnRootLoaded;
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthStateChanged;
        _notifications.Updated += OnNotificationsUpdated;
        ApplyTheme();
        _ready = true;
        NavView.SelectedItem = NavView.MenuItems[0];
    }

    private void OnRootLoaded(object sender, RoutedEventArgs args)
    {
        UpdateTitleBarRegions();
        try { if (!_tray.IsAvailable) _tray.Initialize(this, _notifications); }
        catch (Exception ex) { ShowNotice("托盘初始化失败", ex.Message); }
        if (_settings.LoadError is { } error) ShowNotice("设置", error);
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
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthStateChanged;
        _notifications.Updated -= OnNotificationsUpdated;
        _notifications.Dispose();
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

    public async Task<bool> ShowLoginAsync()
    {
        if (_loginOpen || AppRoot.XamlRoot is null) return false;
        _loginOpen = true;
        try
        {
            var dialog = new LoginDialog { XamlRoot = AppRoot.XamlRoot, RequestedTheme = AppRoot.RequestedTheme };
            await dialog.ShowAsync();
            return _auth.IsAuthenticated;
        }
        finally { _loginOpen = false; }
    }

    private async void AccountButton_Click(object sender, RoutedEventArgs args)
    {
        if (_auth.IsAuthenticated) ContentFrame.Navigate(typeof(SettingsPage));
        else
        {
            try { await ShowLoginAsync(); }
            catch (Exception ex) { ShowNotice("登录", ex.Message); }
        }
    }

    private void OnAuthStateChanged(object? sender, ZhihuUser? user) => DispatcherQueue.TryEnqueue(() =>
    {
        AccountButton.Content = user?.Name ?? "登录";
        AccountNavItem.Content = user is null ? "登录 / 账号" : $"账号 · {user.Name}";
        if (ContentFrame.Content is FeedPage feed) feed.OnAuthChanged();
    });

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

    private void ThemeButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            _settings.Update(_settings.Current with
            {
                ThemeMode = AppRoot.ActualTheme == ElementTheme.Dark ? ThemeMode.Light : ThemeMode.Dark
            });
        }
        catch (Exception ex) { ShowNotice("主题设置未保存", ex.Message); }
    }

    private async void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_ready || args.SelectedItemContainer?.Tag is not string tag) return;
        SetReaderBack(false);
        if (tag == "account")
        {
            if (_auth.IsAuthenticated) ContentFrame.Navigate(typeof(SettingsPage));
            else
            {
                try { await ShowLoginAsync(); }
                catch (Exception ex) { ShowNotice("登录", ex.Message); }
            }
        }
        else if (tag == "settings") ContentFrame.Navigate(typeof(SettingsPage));
        else if (tag == "notifications") ContentFrame.Navigate(typeof(NotificationsPage));
        else ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest(tag));
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.QueryText))
            ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest("search", args.QueryText.Trim()));
    }

    public void OpenTarget(ZhihuContentKind kind, string id) =>
        ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest("hot", TargetKind: kind, TargetId: id));

    public void SetReaderBack(bool active) => TitleBackButton.IsEnabled = active;
    private void ContentFrame_Navigated(object sender, NavigationEventArgs args) =>
        SetReaderBack(ContentFrame.Content is FeedPage { HasActiveArticle: true });
    private void TitleBackButton_Click(object sender, RoutedEventArgs args) =>
        (ContentFrame.Content as FeedPage)?.CloseReader();

    private void AppRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && ContentFrame.Content is FeedPage { HasActiveArticle: true } feed)
        {
            feed.CloseReader();
            args.Handled = true;
        }
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void UpdateTitleBarRegions()
    {
        if (AppRoot.XamlRoot is null) return;
        var scale = AppRoot.XamlRoot.RasterizationScale;
        var regions = new List<RectInt32>();
        foreach (FrameworkElement element in new FrameworkElement[] { TitleBackButton, SearchBox, ThemeButton, AccountButton })
        {
            var point = element.TransformToVisual(AppRoot).TransformPoint(new Windows.Foundation.Point());
            regions.Add(new RectInt32((int)(point.X * scale), (int)(point.Y * scale),
                (int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale)));
        }
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(NonClientRegionKind.Passthrough, regions.ToArray());
    }
}
