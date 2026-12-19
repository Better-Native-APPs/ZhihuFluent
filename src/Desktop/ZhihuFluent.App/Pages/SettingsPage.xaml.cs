using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly AppSettingsService _settings;
    private readonly IZhihuAuthService _auth;
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthChanged;
        ReadSettings();
        UpdateAccount();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ReadSettings);
    private void OnAuthChanged(object? sender, ZhihuUser? user) => DispatcherQueue.TryEnqueue(UpdateAccount);

    private void ReadSettings()
    {
        _loading = true;
        var settings = _settings.Current;
        LayoutCombo.SelectedIndex = (int)settings.ReadLayoutMode;
        ThemeCombo.SelectedIndex = (int)settings.ThemeMode;
        FontSizeBox.Value = settings.FontSize;
        LineHeightBox.Value = settings.LineHeight;
        ReadingWidthBox.Value = settings.ReadingWidth;
        SerifSwitch.IsOn = settings.UseSerifFont;
        CollapseImagesSwitch.IsOn = settings.CollapseImagesByDefault;
        TraySwitch.IsOn = settings.MinimizeToTrayOnClose;
        ToastSwitch.IsOn = settings.EnableToastNotifications;
        PollIntervalBox.Value = settings.PollIntervalMinutes;
        _loading = false;
    }

    private void UpdateAccount()
    {
        var user = _auth.CurrentUser;
        AccountCard.Header = user?.Name ?? "尚未登录";
        AccountCard.Description = user?.Headline ?? "无需登录即可浏览热榜";
        LoginButton.Visibility = user is null ? Visibility.Visible : Visibility.Collapsed;
        SignOutButton.Visibility = user is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs args) => SaveSettings();
    private void NumberBox_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => SaveSettings();

    private void SaveSettings()
    {
        if (_loading || LayoutCombo.SelectedIndex < 0 || ThemeCombo.SelectedIndex < 0 ||
            !double.IsFinite(FontSizeBox.Value) || !double.IsFinite(LineHeightBox.Value) ||
            !double.IsFinite(ReadingWidthBox.Value) || !double.IsFinite(PollIntervalBox.Value)) return;
        try
        {
            _settings.Update(_settings.Current with
            {
                ReadLayoutMode = (ReadLayoutMode)LayoutCombo.SelectedIndex,
                ThemeMode = (ThemeMode)ThemeCombo.SelectedIndex,
                FontSize = FontSizeBox.Value,
                LineHeight = LineHeightBox.Value,
                ReadingWidth = ReadingWidthBox.Value,
                UseSerifFont = SerifSwitch.IsOn,
                CollapseImagesByDefault = CollapseImagesSwitch.IsOn,
                MinimizeToTrayOnClose = TraySwitch.IsOn,
                EnableToastNotifications = ToastSwitch.IsOn,
                PollIntervalMinutes = (int)PollIntervalBox.Value
            });
            SettingsNotice.IsOpen = false;
        }
        catch (Exception ex) { ShowError("设置未保存", ex.Message); }
    }

    private async void Login_Click(object sender, RoutedEventArgs args)
    {
        try { if (App.Current.MainWindow is { } window) await window.ShowLoginAsync(); }
        catch (Exception ex) { ShowError("登录失败", ex.Message); }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs args)
    {
        SignOutButton.IsEnabled = false;
        try { await _auth.SignOutAsync(); }
        catch (Exception ex) { ShowError("退出登录失败", ex.Message); }
        finally { SignOutButton.IsEnabled = true; }
    }

    private void TestNotification_Click(object sender, RoutedEventArgs args) =>
        App.Services.GetRequiredService<WindowsNotificationService>().SendTestNotification();

    private void ShowError(string title, string message)
    {
        SettingsNotice.Title = title;
        SettingsNotice.Message = message;
        SettingsNotice.IsOpen = true;
    }
}
