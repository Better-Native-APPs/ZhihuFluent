using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinRT.Interop;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Forms;

public sealed partial class WebSignInWindow : Window
{
    private const string DefaultSignInUrl = "https://www.zhihu.com/signin";
    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly string _initialUrl;
    private readonly bool _clearWebCookies;
    private readonly bool _challengeOnly;
    private readonly CancellationTokenSource _lifetime = new();
    private WebView2? _webView;
    private DispatcherTimer? _pollTimer;
    private string? _failedCookieState;
    private string? _lastClearanceCookieHeader;
    private bool _sawChallengePage;
    private bool _clearanceDelivered;
    private bool _started;
    private bool _initializing;
    private bool _checking;
    private bool _completing;
    private bool _closed;

    public event EventHandler<ZhihuUser>? Authenticated;
    public event EventHandler<string>? ClearanceCookiesCaptured;

    public WebSignInWindow(IZhihuClient client, AppSettingsService settings, string? initialUrl = null,
        bool clearWebCookies = false, bool challengeOnly = false)
    {
        _client = client;
        _settings = settings;
        _initialUrl = string.IsNullOrWhiteSpace(initialUrl) ? DefaultSignInUrl : initialUrl;
        _clearWebCookies = clearWebCookies;
        _challengeOnly = challengeOnly;
        _sawChallengePage = _initialUrl.Contains("/account/unhuman", StringComparison.OrdinalIgnoreCase);

        InitializeComponent();
        Title = _challengeOnly ? "ZhihuFluent · 安全验证" : "ZhihuFluent · 网页辅助登录";
        TitleBarHintText.Text = _challengeOnly
            ? "完成一次人机验证后将自动返回客户端继续扫码登录"
            : "完成登录后将自动同步账号并返回客户端";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        ConfigureWindow();
        ApplyTheme();
        _settings.Changed += OnSettingsChanged;
        Closed += OnClosed;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;

        var widthPx = (int)Math.Round(960 * scale);
        var heightPx = (int)Math.Round(660 * scale);
        AppWindow.Resize(new SizeInt32(widthPx, heightPx));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Round(640 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(520 * scale);
        }
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
        if (area is { Width: > 0, Height: > 0 })
        {
            AppWindow.Move(new PointInt32(
                area.Value.X + Math.Max(0, (area.Value.Width - widthPx) / 2),
                area.Value.Y + Math.Max(0, (area.Value.Height - heightPx) / 2)));
        }
    }

    private async void RootGrid_Loaded(object sender, RoutedEventArgs args)
    {
        if (_started || _closed) return;
        _started = true;
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (_closed || _initializing) return;
        _initializing = true;
        _failedCookieState = null;
        NoticeBar.IsOpen = false;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingStatusText.Text = "正在初始化网页环境…";
        RefreshButton.IsEnabled = false;
        StopPolling();
        DestroyWebView();

        try
        {
            var webView = new WebView2();
            WebHost.Children.Add(webView);
            _webView = webView;

            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ZhihuFluent", "WebSignInCache");
            Directory.CreateDirectory(userDataDir);

            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(
                null, userDataDir, new CoreWebView2EnvironmentOptions());
            if (_closed || !ReferenceEquals(_webView, webView)) return;

            await webView.EnsureCoreWebView2Async(environment);
            if (_closed || !ReferenceEquals(_webView, webView) || webView.CoreWebView2 is null) return;

            webView.CoreWebView2.Settings.UserAgent = ZhihuClientConstants.DefaultUserAgent;
            webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            if (_clearWebCookies)
            {
                foreach (var c in await webView.CoreWebView2.CookieManager.GetCookiesAsync(""))
                {
                    if (IsZhihuDomain(c.Domain))
                        webView.CoreWebView2.CookieManager.DeleteCookie(c);
                }
            }
            webView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            webView.NavigationCompleted += OnNavigationCompleted;

            LoadingStatusText.Text = _challengeOnly ? "正在打开知乎安全验证…" : "正在加载知乎登录页…";
            webView.CoreWebView2.Navigate(_initialUrl);
            StartPolling();
        }
        catch (Exception ex) when (!_closed)
        {
            DestroyWebView();
            LoadingOverlay.Visibility = Visibility.Collapsed;
            ShowNotice($"无法启动网页辅助登录（请确认已安装 WebView2 运行时）：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _initializing = false;
            RefreshButton.IsEnabled = !_closed && !_completing;
        }
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (!_closed && !string.IsNullOrWhiteSpace(args.Uri))
            sender.Navigate(args.Uri);
    }

    private async void OnNavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_closed || !ReferenceEquals(sender, _webView)) return;
        LoadingOverlay.Visibility = Visibility.Collapsed;

        // Redirects (such as /signin -> /account/unhuman or SPA route transitions) cancel the
        // previous navigation cleanly and report OperationCanceled; ignore those.
        if (!args.IsSuccess)
        {
            if (args.WebErrorStatus is CoreWebView2WebErrorStatus.OperationCanceled
                or CoreWebView2WebErrorStatus.ConnectionAborted)
            {
                return;
            }
            ShowNotice($"页面加载异常（{args.WebErrorStatus}），请检查网络后点击刷新。", InfoBarSeverity.Warning);
            return;
        }

        var currentUrl = sender.CoreWebView2?.Source ?? "";
        if (currentUrl.Contains("/account/unhuman", StringComparison.OrdinalIgnoreCase))
            _sawChallengePage = true;

        if (!_completing)
            NoticeBar.IsOpen = false;
        await CheckForSignInAsync(retry: false);
    }

    private void StartPolling()
    {
        if (_closed || _completing) return;
        StopPolling();
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }

    private void StopPolling()
    {
        if (_pollTimer is null) return;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        _pollTimer = null;
    }

    private async void OnPollTick(object? sender, object args) => await CheckForSignInAsync(retry: false);

    private async Task CheckForSignInAsync(bool retry)
    {
        if (_closed || _checking || _completing || _webView?.CoreWebView2 is null) return;
        _checking = true;
        var token = _lifetime.Token;
        try
        {
            var currentUrl = _webView.CoreWebView2.Source ?? "";
            if (currentUrl.Contains("/account/unhuman", StringComparison.OrdinalIgnoreCase))
                _sawChallengePage = true;

            // Query all cookies (empty URI) and filter to *.zhihu.com so nothing on zhihu.com / www.zhihu.com / captcha.zhihu.com is missed.
            var cookies = await _webView.CoreWebView2.CookieManager.GetCookiesAsync("");
            if (_closed || token.IsCancellationRequested) return;

            var zhihuCookies = cookies
                .Where(c => IsZhihuDomain(c.Domain) && !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrEmpty(c.Value))
                .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(c => c.Domain.Equals("www.zhihu.com", StringComparison.OrdinalIgnoreCase) ? 1 : 0).First())
                .ToList();

            if (zhihuCookies.Count == 0) return;

            var cookieHeader = string.Join("; ", zhihuCookies.Select(c => $"{c.Name}={c.Value}"));
            var hasClearance = zhihuCookies.Any(c =>
                c.Name.Equals("BEC", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals("captcha_ticket_v2", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals("d_c0", StringComparison.OrdinalIgnoreCase));
            if (hasClearance)
                _lastClearanceCookieHeader = cookieHeader;

            // Priority 1: User completed full sign-in (z_c0 present) -> hand straight off to MainWindow.
            var zc0 = zhihuCookies.FirstOrDefault(c => c.Name.Equals("z_c0", StringComparison.OrdinalIgnoreCase))?.Value;
            if (!string.IsNullOrWhiteSpace(zc0))
            {
                var cookieState = string.Join(";", zhihuCookies
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(c => $"{c.Name}={c.Value}"));
                if (!retry && string.Equals(cookieState, _failedCookieState, StringComparison.Ordinal))
                    return;

                _completing = true;
                StopPolling();
                RefreshButton.IsEnabled = false;
                NoticeBar.IsOpen = false;
                LoadingStatusText.Text = "检测到已登录，正在同步账号信息…";
                LoadingOverlay.Visibility = Visibility.Visible;

                try
                {
                    var user = await _client.Auth.CompleteWebSignInAsync(cookieHeader, token);
                    if (_closed || token.IsCancellationRequested) return;
                    DestroyWebView();
                    Authenticated?.Invoke(this, user);
                    Close();
                }
                catch (Exception) when (_closed || token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    _failedCookieState = cookieState;
                    _completing = false;
                    LoadingOverlay.Visibility = Visibility.Collapsed;
                    RefreshButton.IsEnabled = true;
                    ShowNotice($"账号同步失败，请稍后重试。{ex.Message}", InfoBarSeverity.Error, canRetry: true);
                    StartPolling();
                }
                return;
            }

            // Priority 2: Challenge-only mode — user finished /account/unhuman and Zhihu redirected away with clearance cookies.
            if (_challengeOnly && _sawChallengePage && !_clearanceDelivered && hasClearance &&
                Uri.TryCreate(currentUrl, UriKind.Absolute, out var parsedUri) &&
                IsZhihuDomain(parsedUri.Host) &&
                !parsedUri.AbsolutePath.Contains("/account/unhuman", StringComparison.OrdinalIgnoreCase))
            {
                _clearanceDelivered = true;
                _completing = true;
                StopPolling();
                DestroyWebView();
                ClearanceCookiesCaptured?.Invoke(this, cookieHeader);
                Close();
            }
        }
        catch (Exception) when (_closed || token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowNotice($"暂时无法读取登录状态，请点击刷新重试。{ex.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            _checking = false;
        }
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
            if (webView.CoreWebView2 is not null)
                webView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
            webView.Close();
        }
        WebHost.Children.Clear();
    }

    private async void RetrySyncButton_Click(object sender, RoutedEventArgs args) => await CheckForSignInAsync(retry: true);

    private async void RefreshButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _completing || _initializing) return;
        _failedCookieState = null;
        NoticeBar.IsOpen = false;
        if (_webView?.CoreWebView2 is null)
        {
            await InitializeWebViewAsync();
            return;
        }
        try
        {
            LoadingStatusText.Text = "正在重新加载…";
            LoadingOverlay.Visibility = Visibility.Visible;
            _webView.CoreWebView2.Navigate(_initialUrl);
        }
        catch (Exception ex)
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            ShowNotice($"刷新失败：{ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void ShowNotice(string message, InfoBarSeverity severity, bool canRetry = false)
    {
        NoticeBar.Message = message;
        NoticeBar.Severity = severity;
        RetrySyncButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        NoticeBar.IsOpen = true;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_closed) ApplyTheme();
    });

    private void ApplyTheme() => RootGrid.RequestedTheme = _settings.Current.ThemeMode switch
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

        // Even if the user closed manually after passing verification, pass captured clearance cookies back.
        if (!_clearanceDelivered && !string.IsNullOrWhiteSpace(_lastClearanceCookieHeader))
        {
            _clearanceDelivered = true;
            ClearanceCookiesCaptured?.Invoke(this, _lastClearanceCookieHeader);
        }
    }
}
