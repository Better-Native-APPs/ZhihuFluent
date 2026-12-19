using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ZhihuFluent.App.Forms;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core;

namespace ZhihuFluent.App;

public partial class App : Application
{
    public static new App Current => (App)Application.Current;
    public static ServiceProvider Services { get; private set; } = null!;
    public StartupWindow? StartupWindow { get; private set; }
    public MainWindow? MainWindow { get; private set; }
    public bool IsExiting { get; private set; }
    private readonly IZhihuAuthService _auth;
    private DispatcherQueue? _dispatcher;
    private bool _transitioning;

    public App()
    {
        UnhandledException += (_, args) =>
        {
            LogCrash($"[WinUI] {args.Message}", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("[AppDomain]", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("[UnobservedTask]", args.Exception);
            args.SetObserved();
        };
        InitializeComponent();
        var services = new ServiceCollection();
        services.AddZhihuKernel();
        services.AddSingleton<AppSettingsService>();
        services.AddSingleton<PinnedItemsService>();
        services.AddSingleton<LocalBookmarkService>();
        services.AddSingleton<LocalHistoryService>();
        services.AddSingleton<ZhihuStickerService>();
        services.AddSingleton<WindowsNotificationService>();
        services.AddSingleton<NativeMathSvgRasterizer>();
        services.AddSingleton<NativeZhihuDocumentRenderer>();
        Services = services.BuildServiceProvider();
        _ = Services.GetRequiredService<ZhihuStickerService>().WarmAsync();
        _auth = Services.GetRequiredService<IZhihuAuthService>();
        _auth.SessionExpired += OnSessionExpired;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        OpenStartup(autoRestore: true, clearWebCookies: false);
    }

    private void OpenStartup(bool autoRestore, bool clearWebCookies, string? notice = null)
    {
        var startup = new StartupWindow(autoRestore, clearWebCookies, notice);
        StartupWindow = startup;
        startup.Authenticated += OnAuthenticated;
        startup.Closed += OnStartupClosed;
        startup.Activate();
    }

    private void OnAuthenticated(object? sender, ZhihuUser user)
    {
        if (IsExiting || _transitioning || sender is not StartupWindow startup ||
            !ReferenceEquals(startup, StartupWindow)) return;
        _transitioning = true;
        try
        {
            var main = new MainWindow();
            MainWindow = main;
            main.Closed += OnMainClosed;
            main.Activate();
            Services.GetRequiredService<WindowsNotificationService>().Start(main);
            StartupWindow = null;
            startup.Authenticated -= OnAuthenticated;
            startup.Close();
        }
        finally { _transitioning = false; }
    }

    private void OnSessionExpired(object? sender, EventArgs args) => _dispatcher?.TryEnqueue(() =>
    {
        if (!IsExiting && MainWindow is not null)
            SwitchToStartup(clearWebCookies: true, notice: "登录状态已过期，请重新登录知乎。");
    });

    public void SwitchToStartup(bool clearWebCookies, string? notice = null)
    {
        if (IsExiting || _transitioning) return;
        _transitioning = true;
        try
        {
            Services.GetRequiredService<WindowsNotificationService>().Stop();
            var main = MainWindow;
            var startup = StartupWindow;
            MainWindow = null;
            StartupWindow = null;
            main?.DisposeTray();
            // Activate the replacement before closing the last existing window.
            OpenStartup(autoRestore: false, clearWebCookies: clearWebCookies, notice: notice);
            main?.Close();
            if (startup is not null)
            {
                startup.Authenticated -= OnAuthenticated;
                startup.Close();
            }
        }
        finally { _transitioning = false; }
    }

    private void OnStartupClosed(object sender, WindowEventArgs args)
    {
        var wasCurrent = ReferenceEquals(sender, StartupWindow);
        if (sender is StartupWindow startup)
        {
            startup.Authenticated -= OnAuthenticated;
            startup.Closed -= OnStartupClosed;
            if (ReferenceEquals(startup, StartupWindow)) StartupWindow = null;
        }
        if (wasCurrent && !_transitioning && !IsExiting) RequestExit();
    }

    private void OnMainClosed(object sender, WindowEventArgs args)
    {
        var wasCurrent = ReferenceEquals(sender, MainWindow);
        if (sender is MainWindow main)
        {
            main.Closed -= OnMainClosed;
            if (ReferenceEquals(main, MainWindow)) MainWindow = null;
        }
        if (wasCurrent && !_transitioning && !IsExiting) RequestExit();
    }

    public void RequestExit()
    {
        if (IsExiting) return;
        IsExiting = true;
        _auth.SessionExpired -= OnSessionExpired;
        try
        {
            Services.GetRequiredService<WindowsNotificationService>().Stop();
            var main = MainWindow;
            var startup = StartupWindow;
            MainWindow = null;
            StartupWindow = null;
            main?.DisposeTray();
            main?.Close();
            startup?.Close();
        }
        finally
        {
            Services.Dispose();
            Exit();
        }
    }

    private static void LogCrash(string tag, Exception? ex)
    {
        try
        {
            var log = Path.Combine(Path.GetTempPath(), "ZhihuFluent-crash.log");
            File.AppendAllText(log, $"[{DateTimeOffset.Now:O}] {tag}\n{ex}\n\n");
        }
        catch { }
    }
}
