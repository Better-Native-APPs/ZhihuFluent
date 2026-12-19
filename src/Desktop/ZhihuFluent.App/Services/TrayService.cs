using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml.Controls;

namespace ZhihuFluent.App.Services;

public sealed class TrayService : IDisposable
{
    private TaskbarIcon? _icon;
    private System.Drawing.Icon? _nativeIcon;
    public bool IsAvailable => _icon is not null;

    public void Initialize(MainWindow window, WindowsNotificationService notifications)
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) _nativeIcon = new System.Drawing.Icon(iconPath);
        var menu = new MenuFlyout();
        var open = new MenuFlyoutItem { Text = "打开 ZhihuFluent" };
        open.Click += (_, _) => window.RestoreWindow();
        var refresh = new MenuFlyoutItem { Text = "刷新通知" };
        refresh.Click += async (_, _) =>
        {
            try { await notifications.RefreshAsync(); }
            catch (Exception ex) { window.ShowNotice("通知刷新失败", ex.Message); }
        };
        var exit = new MenuFlyoutItem { Text = "退出" };
        exit.Click += (_, _) => App.Current.RequestExit();
        menu.Items.Add(open);
        menu.Items.Add(refresh);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(exit);
        _icon = new TaskbarIcon
        {
            ToolTipText = "ZhihuFluent",
            ContextFlyout = menu,
            ContextMenuMode = ContextMenuMode.SecondWindow,
            LeftClickCommand = new RelayCommand(window.RestoreWindow),
            DoubleClickCommand = new RelayCommand(window.RestoreWindow),
            NoLeftClickDelay = true
        };
        if (_nativeIcon is not null) _icon.Icon = _nativeIcon;
        _icon.ForceCreate();
    }

    public void Dispose()
    {
        _icon?.Dispose();
        _icon = null;
        _nativeIcon?.Dispose();
        _nativeIcon = null;
    }
}
