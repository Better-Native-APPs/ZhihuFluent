using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinUIEx;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Forms;

public sealed partial class StartupWindow : Window
{
    private readonly IZhihuAuthService _auth;
    private readonly AppSettingsService _settings;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _autoRestore;
    private readonly bool _clearWebCookies;
    private CancellationTokenSource? _pollCancellation;
    private WebView2? _webView;
    private string? _failedCookieState;
    private bool _started;
    private bool _restoring;
    private bool _initializing;
    private bool _checking;
    private bool _completing;
    private bool _closed;

    public event EventHandler<ZhihuUser>? Authenticated;

    public StartupWindow(bool autoRestore = true, bool clearWebCookies = false, string? notice = null)
    {
        InitializeComponent();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _autoRestore = autoRestore;
        _clearWebCookies = clearWebCookies;
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(StartupTitleBar);
        AppWindow.Resize(new SizeInt32(520, 700));
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsMaximizable = false;
        this.CenterOnScreen();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        _settings.Changed += OnSettingsChanged;
        Closed += OnClosed;
        ApplyTheme();
        if (!string.IsNullOrWhiteSpace(notice)) ShowSignInNotice(notice, InfoBarSeverity.Informational);
        if (!autoRestore)
        {
            RestorePanel.Visibility = Visibility.Collapsed;
            RestoreProgress.IsActive = false;
            SignInPanel.Visibility = Visibility.Visible;
        }
    }

    private async void StartupRoot_Loaded(object sender, RoutedEventArgs args)
    {
        if (_started || _closed) return;
        _started = true;
        if (_autoRestore) await RestoreSessionAsync();
        else await EnterSignInAsync();
    }

    private async Task RestoreSessionAsync()
    {
        if (_restoring || _closed) return;
        _restoring = true;
        var token = _lifetime.Token;
        RestoreNotice.IsOpen = false;
        RestoreProgress.IsActive = true;
        RestoreStatus.Text = "正在验证登录状态…";
        RetryRestoreButton.IsEnabled = false;
        UseSignInButton.IsEnabled = false;
        try
        {
            var user = await _auth.TryRestoreSessionAsync(token);
            token.ThrowIfCancellationRequested();
            if (user is not null)
            {
                Authenticated?.Invoke(this, user);
                return;
            }
            await EnterSignInAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            RestoreStatus.Text = "暂时无法验证登录状态";
            RestoreNotice.Title = "登录状态恢复失败";
            RestoreNotice.Message = $"已保留保存的会话，请检查网络后重试。{ex.Message}";
            RestoreNotice.IsOpen = true;
        }
        finally
        {
            _restoring = false;
            if (!_closed)
            {
                RestoreProgress.IsActive = false;
                RetryRestoreButton.IsEnabled = true;
                UseSignInButton.IsEnabled = true;
            }
        }
    }

    private async Task EnterSignInAsync()
    {
        if (_closed || _initializing) return;
        RestorePanel.Visibility = Visibility.Collapsed;
        RestoreProgress.IsActive = false;
        SignInPanel.Visibility = Visibility.Visible;
        if (_webView?.CoreWebView2 is not null) return;
        _initializing = true;
        RefreshSignInButton.IsEnabled = false;
        SignInStatus.Text = "正在加载知乎登录页…";
        SignInOverlay.Visibility = Visibility.Visible;
        var token = _lifetime.Token;
        var webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _webView = webView;
        WebHost.Children.Add(webView);
        webView.NavigationCompleted += OnNavigationCompleted;
        try
        {
            await webView.EnsureCoreWebView2Async();
            token.ThrowIfCancellationRequested();
            var core = webView.CoreWebView2;
            core.Settings.UserAgent = ZhihuClientConstants.DefaultUserAgent;
            core.Settings.IsStatusBarEnabled = false;
            if (_clearWebCookies) core.CookieManager.DeleteAllCookies();
            core.Navigate("https://www.zhihu.com/signin");
            StartPolling();
        }
        catch (Exception) when (_closed || token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StopPolling();
            DestroyWebView();
            SignInOverlay.Visibility = Visibility.Collapsed;
            ShowSignInNotice($"无法加载知乎登录页，请点击刷新重试。{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _initializing = false;
            if (!_closed) RefreshSignInButton.IsEnabled = true;
        }
    }

    private async void OnNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_closed || _completing) return;
        SignInOverlay.Visibility = Visibility.Collapsed;
        if (!args.IsSuccess)
            ShowSignInNotice("登录页加载失败，请检查网络后点击刷新。", InfoBarSeverity.Warning);
        await CheckForSignInAsync();
    }

    private void StartPolling()
    {
        StopPolling();
        if (_closed || _completing || SignInPanel.Visibility != Visibility.Visible) return;
        _pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = PollForSignInAsync(_pollCancellation.Token);
    }

    private void StopPolling()
    {
        _pollCancellation?.Cancel();
        _pollCancellation?.Dispose();
        _pollCancellation = null;
    }

    private async Task PollForSignInAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (_closed || _completing || SignInPanel.Visibility != Visibility.Visible) return;
                await CheckForSignInAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task CheckForSignInAsync(bool retry = false)
    {
        if (_closed || _checking || _completing || _webView?.CoreWebView2 is null) return;
        _checking = true;
        var token = _lifetime.Token;
        var webView = _webView;
        try
        {
            var manager = webView.CoreWebView2.CookieManager;
            var wwwCookies = await manager.GetCookiesAsync("https://www.zhihu.com/");
            token.ThrowIfCancellationRequested();
            var rootCookies = await manager.GetCookiesAsync("https://zhihu.com/");
            token.ThrowIfCancellationRequested();
            var cookies = wwwCookies.Concat(rootCookies)
                .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name) && IsZhihuDomain(cookie.Domain))
                .GroupBy(cookie => (cookie.Name, cookie.Domain, cookie.Path))
                .Select(group => group.First()).ToArray();
            if (!cookies.Any(cookie => cookie.Name == "z_c0" && !string.IsNullOrWhiteSpace(cookie.Value))) return;
            var cookieState = string.Join("; ", cookies.OrderBy(cookie => cookie.Name, StringComparer.Ordinal)
                .ThenBy(cookie => cookie.Domain, StringComparer.Ordinal)
                .ThenBy(cookie => cookie.Path, StringComparer.Ordinal)
                .Select(cookie => $"{cookie.Name}={cookie.Value}"));
            if (!retry && cookieState == _failedCookieState) return;

            _completing = true;
            StopPolling();
            SignInNotice.IsOpen = false;
            RefreshSignInButton.IsEnabled = false;
            SignInStatus.Text = "登录成功，正在同步账号信息…";
            SignInOverlay.Visibility = Visibility.Visible;
            try
            {
                // An empty URI includes every cookie path; keep only the official site's cookies.
                var allCookies = await manager.GetCookiesAsync("");
                token.ThrowIfCancellationRequested();
                var cookieHeader = string.Join("; ", cookies.Concat(allCookies)
                    .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name) && IsZhihuDomain(cookie.Domain))
                    .GroupBy(cookie => cookie.Name, StringComparer.Ordinal)
                    .Select(group => group.OrderByDescending(cookie => !string.IsNullOrWhiteSpace(cookie.Value)).First())
                    .OrderBy(cookie => cookie.Name, StringComparer.Ordinal)
                    .Select(cookie => $"{cookie.Name}={cookie.Value}"));
                var user = await _auth.CompleteWebSignInAsync(cookieHeader, token);
                token.ThrowIfCancellationRequested();
                DestroyWebView();
                Authenticated?.Invoke(this, user);
            }
            catch (Exception) when (_closed || token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _failedCookieState = cookieState;
                _completing = false;
                SignInOverlay.Visibility = Visibility.Collapsed;
                RefreshSignInButton.IsEnabled = true;
                ShowSignInNotice($"账号同步失败，请完成登录后重试。{ex.Message}", InfoBarSeverity.Error, canRetry: true);
                StartPolling();
            }
        }
        catch (Exception) when (_closed || token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowSignInNotice($"暂时无法读取登录状态，请点击刷新重试。{ex.Message}", InfoBarSeverity.Warning);
        }
        finally { _checking = false; }
    }

    private static bool IsZhihuDomain(string domain)
    {
        var host = domain.TrimStart('.');
        return host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".zhihu.com", StringComparison.OrdinalIgnoreCase);
    }

    private void DestroyWebView()
    {
        var webView = _webView;
        _webView = null;
        if (webView is not null)
        {
            webView.NavigationCompleted -= OnNavigationCompleted;
            webView.Close();
        }
        WebHost.Children.Clear();
    }

    private async void RetryRestore_Click(object sender, RoutedEventArgs args) => await RestoreSessionAsync();
    private async void UseSignIn_Click(object sender, RoutedEventArgs args) => await EnterSignInAsync();
    private async void RetryCompletion_Click(object sender, RoutedEventArgs args) => await CheckForSignInAsync(retry: true);

    private async void RefreshSignIn_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _completing || _initializing) return;
        _failedCookieState = null;
        SignInNotice.IsOpen = false;
        if (_webView?.CoreWebView2 is null) await EnterSignInAsync();
        else
        {
            try { _webView.CoreWebView2.Navigate("https://www.zhihu.com/signin"); }
            catch (Exception ex) { ShowSignInNotice($"刷新失败：{ex.Message}", InfoBarSeverity.Error); }
        }
    }

    private void ShowSignInNotice(string message, InfoBarSeverity severity, bool canRetry = false)
    {
        SignInNotice.Message = message;
        SignInNotice.Severity = severity;
        RetryCompletionButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        SignInNotice.IsOpen = true;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_closed) ApplyTheme();
    });

    private void ApplyTheme() => StartupRoot.RequestedTheme = _settings.Current.ThemeMode switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _settings.Changed -= OnSettingsChanged;
        _lifetime.Cancel();
        StopPolling();
        DestroyWebView();
        _lifetime.Dispose();
    }
}
