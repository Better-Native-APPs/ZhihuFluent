using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core;

namespace ZhihuFluent.App;

public partial class App : Application
{
    public static new App Current => (App)Application.Current;
    public static ServiceProvider Services { get; private set; } = null!;
    public MainWindow? MainWindow { get; private set; }
    public bool IsExiting { get; private set; }

    public App()
    {
        InitializeComponent();
        var services = new ServiceCollection();
        services.AddZhihuKernel();
        services.AddSingleton<AppSettingsService>();
        services.AddSingleton<LocalBookmarkService>();
        services.AddSingleton<WindowsNotificationService>();
        services.AddSingleton<NativeMathSvgRasterizer>();
        services.AddSingleton<NativeZhihuDocumentRenderer>();
        Services = services.BuildServiceProvider();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new MainWindow();
        MainWindow.Activate();
        try
        {
            await Services.GetRequiredService<IZhihuAuthService>().TryRestoreSessionAsync();
        }
        catch (Exception ex)
        {
            MainWindow.ShowNotice("暂未恢复登录", ex.Message);
        }
        Services.GetRequiredService<WindowsNotificationService>().Start(MainWindow);
    }

    public void RequestExit()
    {
        if (IsExiting) return;
        IsExiting = true;
        Services.GetRequiredService<WindowsNotificationService>().Dispose();
        MainWindow?.DisposeTray();
        MainWindow?.Close();
        Services.Dispose();
        Exit();
    }
}
