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
        AccountCard.Header = user?.Name ?? "我的账号";
        var status = _auth.IsAuthenticated ? "会话状态：已登录" : "会话状态：需要重新登录";
        AccountCard.Description = string.IsNullOrWhiteSpace(user?.Headline)
            ? status : $"{user.Headline}\n{status}";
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

    private async void RefreshSession_Click(object sender, RoutedEventArgs args)
    {
        RefreshSessionButton.IsEnabled = false;
        SignOutButton.IsEnabled = false;
        try
        {
            var refreshed = await _auth.RefreshSessionAsync();
            UpdateAccount();
            SettingsNotice.Severity = refreshed ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
            SettingsNotice.Title = "登录状态";
            SettingsNotice.Message = refreshed ? "登录状态已刷新并安全保存" : "登录状态未能刷新，请重新登录。";
            SettingsNotice.IsOpen = true;
        }
        catch (Exception ex) { ShowError("登录状态刷新失败", ex.Message); }
        finally
        {
            RefreshSessionButton.IsEnabled = true;
            SignOutButton.IsEnabled = true;
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs args)
    {
        SignOutButton.IsEnabled = false;
        RefreshSessionButton.IsEnabled = false;
        try
        {
            await _auth.SignOutAsync();
            App.Current.SwitchToStartup(clearWebCookies: true);
        }
        catch (Exception ex) { ShowError("退出登录失败", ex.Message); }
        finally
        {
            SignOutButton.IsEnabled = true;
            RefreshSessionButton.IsEnabled = true;
        }
    }

    private void TestNotification_Click(object sender, RoutedEventArgs args) =>
        App.Services.GetRequiredService<WindowsNotificationService>().SendTestNotification();

    private void ShowError(string title, string message)
    {
        SettingsNotice.Severity = InfoBarSeverity.Error;
        SettingsNotice.Title = title;
        SettingsNotice.Message = message;
        SettingsNotice.IsOpen = true;
    }
}
