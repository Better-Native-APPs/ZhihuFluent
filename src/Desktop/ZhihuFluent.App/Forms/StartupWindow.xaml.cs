using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FluentSymbol = FluentIcons.Common.Symbol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QRCoder;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Forms;

public sealed partial class StartupWindow : Window
{
    private const double NarrowBreakpoint = 680;
    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly bool _autoRestore;
    private readonly bool _clearWebCookies;
    private readonly string? _initialNotice;
    private readonly CancellationTokenSource _lifetime = new();

    private CancellationTokenSource? _signInCts;
    private CancellationTokenSource? _qrCts;
    private DispatcherTimer? _smsCountdownTimer;
    private WebSignInWindow? _webSignInWindow;

    private QrLoginSession? _qrSession;
    private string? _pendingChallengeUrl;
    private bool _qrMaskOpensWeb;
    private bool _isSmsMode;
    private bool _isNarrow;
    private bool _showQrOnlyInNarrow;
    private bool _isBusy;
    private int _smsCooldownSeconds;
    private bool _started;
    private bool _closed;

    public event EventHandler<ZhihuUser>? Authenticated;

    public StartupWindow(bool autoRestore, bool clearWebCookies = false, string? notice = null)
    {
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _autoRestore = autoRestore;
        _clearWebCookies = clearWebCookies;
        _initialNotice = notice;

        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(StartupTitleBar);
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

        var widthPx = (int)Math.Round(780 * scale);
        var heightPx = (int)Math.Round(520 * scale);
        AppWindow.Resize(new SizeInt32(widthPx, heightPx));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Round(460 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(480 * scale);
        }
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
        if (area is { Width: > 0, Height: > 0 })
        {
            AppWindow.Move(new PointInt32(
                area.Value.X + Math.Max(0, (area.Value.Width - widthPx) / 2),
                area.Value.Y + Math.Max(0, (area.Value.Height - heightPx) / 2)));
        }
    }

    private async void StartupRoot_Loaded(object sender, RoutedEventArgs args)
    {
        if (_started || _closed) return;
        _started = true;
        UpdateResponsiveLayout(StartupRoot.ActualWidth);
        if (!_autoRestore)
        {
            EnterNativeSignIn(_initialNotice);
            return;
        }
        await RestoreSessionAsync();
    }

    private void StartupRoot_SizeChanged(object sender, SizeChangedEventArgs args)
        => UpdateResponsiveLayout(args.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        _isNarrow = width < NarrowBreakpoint;
        if (!_isNarrow)
            _showQrOnlyInNarrow = false;

        if (_isNarrow)
        {
            DividerColumn.Width = new GridLength(0);
            CenterDivider.Visibility = Visibility.Collapsed;
            if (_showQrOnlyInNarrow)
            {
                FormColumn.Width = new GridLength(0);
                QrColumn.Width = new GridLength(1, GridUnitType.Star);
                FormPane.Visibility = Visibility.Collapsed;
                QrPane.Visibility = Visibility.Visible;
                QrBackButton.Visibility = Visibility.Visible;
            }
            else
            {
                FormColumn.Width = new GridLength(1, GridUnitType.Star);
                QrColumn.Width = new GridLength(0);
                FormPane.Visibility = Visibility.Visible;
                QrPane.Visibility = Visibility.Collapsed;
                QrBackButton.Visibility = Visibility.Collapsed;
            }
            QrEntryButton.Visibility = Visibility.Visible;
        }
        else
        {
            FormColumn.Width = new GridLength(1, GridUnitType.Star);
            DividerColumn.Width = new GridLength(1);
            QrColumn.Width = new GridLength(300);
            FormPane.Visibility = Visibility.Visible;
            CenterDivider.Visibility = Visibility.Visible;
            QrPane.Visibility = Visibility.Visible;
            QrEntryButton.Visibility = Visibility.Collapsed;
            QrBackButton.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RestoreSessionAsync()
    {
        if (_closed) return;
        RestorePanel.Visibility = Visibility.Visible;
        SignInPanel.Visibility = Visibility.Collapsed;
        RestoreNotice.IsOpen = false;
        RestoreProgress.IsActive = true;
        RestoreProgress.Visibility = Visibility.Visible;
        RestoreStatus.Text = "正在验证登录状态…";

        try
        {
            var user = await _client.Auth.TryRestoreSessionAsync(_lifetime.Token);
            if (_closed) return;
            if (user is not null)
            {
                AccessibilityAnnouncer.Announce(StartupRoot, $"登录状态已恢复，欢迎回来 {user.Name}", "ZhihuFluent.SignInComplete");
                Authenticated?.Invoke(this, user);
                return;
            }
            EnterNativeSignIn();
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            RestoreProgress.IsActive = false;
            RestoreProgress.Visibility = Visibility.Collapsed;
            RestoreStatus.Text = "暂时无法连接到知乎，已保留本地登录状态。";
            RestoreNotice.Message = ex.Message;
            RestoreNotice.IsOpen = true;
            AccessibilityAnnouncer.Announce(RestoreStatus, $"{RestoreStatus.Text} {ex.Message}", "ZhihuFluent.RestoreError");
        }
    }

    private static readonly string ClearancePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZhihuFluent", "clearance.dat");

    private void EnterNativeSignIn(string? notice = null)
    {
        if (_closed) return;
        LoadSavedClearanceCookies();
        RestoreProgress.IsActive = false;
        RestorePanel.Visibility = Visibility.Collapsed;
        SignInPanel.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(notice))
            ShowMessage(notice, InfoBarSeverity.Informational);
        else
            ClearMessage();
        _ = StartQrFlowAsync();
    }

    private void LoadSavedClearanceCookies()
    {
        try
        {
            if (!File.Exists(ClearancePath)) return;
            var encrypted = File.ReadAllBytes(ClearancePath);
            var raw = Encoding.UTF8.GetString(ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser));
            if (!string.IsNullOrWhiteSpace(raw))
                _client.Auth.ApplyPreLoginCookies(raw);
        }
        catch { }
    }

    private static void SaveClearanceCookies(string rawCookieHeader)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rawCookieHeader)) return;
            var dir = Path.GetDirectoryName(ClearancePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(rawCookieHeader), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(ClearancePath, encrypted);
        }
        catch { }
    }

    private void ModeSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _isSmsMode = sender.SelectedItem == SmsModeItem;
        PasswordFieldsPanel.Visibility = _isSmsMode ? Visibility.Collapsed : Visibility.Visible;
        SmsFieldsPanel.Visibility = _isSmsMode ? Visibility.Visible : Visibility.Collapsed;
        ClearMessage();
        AccessibilityAnnouncer.Announce(ModeSelector, _isSmsMode ? "已切换到短信登录" : "已切换到密码登录", "ZhihuFluent.SignInMode");
    }

    private void AccountBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            PasswordInput.Focus(FocusState.Programmatic);
        }
    }

    private void PasswordInput_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            if (CaptchaPanel.Visibility == Visibility.Visible)
                CaptchaBox.Focus(FocusState.Programmatic);
            else
                _ = SubmitCredentialsAsync();
        }
    }

    private void PhoneBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            SmsCodeBox.Focus(FocusState.Programmatic);
        }
    }

    private void SmsCodeBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            _ = SubmitCredentialsAsync();
        }
    }

    private void CaptchaBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            _ = SubmitCredentialsAsync();
        }
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs args)
        => await SubmitCredentialsAsync();

    private void CancelSignInButton_Click(object sender, RoutedEventArgs args)
        => _signInCts?.Cancel();

    private async void SendSmsButton_Click(object sender, RoutedEventArgs args)
        => await SendSmsCodeAsync();

    private async void RefreshCaptchaButton_Click(object sender, RoutedEventArgs args)
        => await LoadCaptchaImageAsync();

    private string GetFullPhoneNumber()
    {
        var code = (CountryCodeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "+86";
        var raw = PhoneBox.Text.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (raw.StartsWith('+')) return raw;
        return code + raw;
    }

    private async Task SendSmsCodeAsync()
    {
        if (_closed || _isBusy || _smsCooldownSeconds > 0) return;
        var rawPhone = PhoneBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(rawPhone))
        {
            ShowMessage("请先输入手机号。", InfoBarSeverity.Warning);
            PhoneBox.Focus(FocusState.Programmatic);
            return;
        }

        ClearMessage();
        SetBusy(true, "正在发送短信验证码…");
        var cts = ReplaceSignInCts();
        try
        {
            var captcha = CaptchaPanel.Visibility == Visibility.Visible ? CaptchaBox.Text.Trim() : null;
            await _client.Auth.SendSmsCodeAsync(GetFullPhoneNumber(), captcha, cts.Token);
            if (_closed || cts.IsCancellationRequested) return;
            CaptchaPanel.Visibility = Visibility.Collapsed;
            CaptchaBox.Text = "";
            StartSmsCooldown();
            ShowMessage("短信验证码已发送，请注意查收。", InfoBarSeverity.Success);
            SmsCodeBox.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _closed) { }
        catch (ZhihuApiException ex)
        {
            await HandleAuthErrorAsync(ex);
        }
        catch (Exception ex)
        {
            ShowMessage($"发送验证码失败：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SubmitCredentialsAsync()
    {
        if (_closed || _isBusy) return;
        ClearMessage();

        if (_isSmsMode)
        {
            if (string.IsNullOrWhiteSpace(PhoneBox.Text))
            {
                ShowMessage("请输入手机号。", InfoBarSeverity.Warning);
                PhoneBox.Focus(FocusState.Programmatic);
                return;
            }
            if (string.IsNullOrWhiteSpace(SmsCodeBox.Text))
            {
                ShowMessage("请输入短信验证码。", InfoBarSeverity.Warning);
                SmsCodeBox.Focus(FocusState.Programmatic);
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(AccountBox.Text))
            {
                ShowMessage("请输入手机号或邮箱。", InfoBarSeverity.Warning);
                AccountBox.Focus(FocusState.Programmatic);
                return;
            }
            if (string.IsNullOrWhiteSpace(PasswordInput.Password))
            {
                ShowMessage("请输入密码。", InfoBarSeverity.Warning);
                PasswordInput.Focus(FocusState.Programmatic);
                return;
            }
        }

        SetBusy(true, "正在登录知乎…");
        var cts = ReplaceSignInCts();
        try
        {
            ZhihuUser user;
            if (_isSmsMode)
            {
                user = await _client.Auth.SignInWithSmsAsync(GetFullPhoneNumber(), SmsCodeBox.Text.Trim(), cts.Token);
            }
            else
            {
                var captcha = CaptchaPanel.Visibility == Visibility.Visible ? CaptchaBox.Text.Trim() : null;
                user = await _client.Auth.SignInWithPasswordAsync(AccountBox.Text.Trim(), PasswordInput.Password, captcha, cts.Token);
            }

            if (_closed || cts.IsCancellationRequested) return;
            StopQrFlow();
            AccessibilityAnnouncer.Announce(StartupRoot, $"登录成功，欢迎回来 {user.Name}", "ZhihuFluent.SignInComplete");
            Authenticated?.Invoke(this, user);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _closed) { }
        catch (ZhihuApiException ex)
        {
            await HandleAuthErrorAsync(ex);
        }
        catch (Exception ex)
        {
            ShowMessage($"登录失败：{ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task HandleAuthErrorAsync(ZhihuApiException ex)
    {
        if (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
        {
            _pendingChallengeUrl = ex.RedirectUrl;
            ShowMessage("知乎触发安全验证，可点击右侧按钮完成验证后自动登录。", InfoBarSeverity.Warning, showWebAction: true);
            return;
        }

        var needsCaptcha = ex.ZhihuErrorCode is 120001 or 120002 or 120005 ||
                           ex.Message.Contains("验证码", StringComparison.Ordinal);
        if (needsCaptcha)
        {
            await LoadCaptchaImageAsync();
            ShowMessage(string.IsNullOrWhiteSpace(ex.Message) ? "请输入图形验证码后重试。" : ex.Message, InfoBarSeverity.Warning);
            return;
        }

        ShowMessage(string.IsNullOrWhiteSpace(ex.Message) ? "登录失败，请检查账号信息。" : ex.Message, InfoBarSeverity.Error);
    }

    private async Task LoadCaptchaImageAsync()
    {
        if (_closed) return;
        try
        {
            var bytes = await _client.Auth.GetSignInCaptchaImageAsync(_lifetime.Token);
            if (_closed) return;
            if (bytes is { Length: > 0 })
            {
                CaptchaImage.Source = await BitmapImageFactory.FromBytesAsync(bytes);
                CaptchaPanel.Visibility = Visibility.Visible;
                CaptchaBox.Focus(FocusState.Programmatic);
            }
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
        {
            _pendingChallengeUrl = ex.RedirectUrl;
            ShowMessage("知乎要求进行安全验证，请通过网页辅助验证完成登录。", InfoBarSeverity.Warning, showWebAction: true);
        }
        catch (Exception) when (!_closed) { }
    }

    // ─── Native QR Code Sign-In ──────────────────────────────────────────────

    private async Task StartQrFlowAsync()
    {
        if (_closed || _webSignInWindow is not null) return;
        StopQrFlow();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _qrCts = cts;
        var token = cts.Token;

        QrMaskContainer.Visibility = Visibility.Collapsed;
        QrCodeImage.Source = null;
        QrLoadingPanel.Visibility = Visibility.Visible;
        QrLoadingRing.IsActive = true;
        RefreshQrButton.IsEnabled = false;
        QrStatusCaption.Text = "正在获取登录二维码…";

        try
        {
            var session = await _client.Auth.CreateQrLoginAsync(token);
            if (_closed || token.IsCancellationRequested) return;
            _qrSession = session;

            // Pre-flight scan_info check BEFORE revealing the QR image so the user never scans
            // a QR code whose polling session is blocked by 40352 anti-crawl verification.
            var initialPoll = await _client.Auth.PollQrLoginAsync(session, token);
            if (_closed || token.IsCancellationRequested) return;

            if (initialPoll.Status == QrScanStatus.Confirmed && initialPoll.User is not null)
            {
                StopQrFlow();
                AccessibilityAnnouncer.Announce(StartupRoot, $"扫码登录成功，欢迎回来 {initialPoll.User.Name}", "ZhihuFluent.SignInComplete");
                Authenticated?.Invoke(this, initialPoll.User);
                return;
            }
            if (initialPoll.Status == QrScanStatus.RiskBlocked)
            {
                _pendingChallengeUrl = initialPoll.RedirectUrl;
                ShowQrMask(FluentSymbol.ShieldTask, "当前网络需完成一次安全验证", "完成安全验证", opensWeb: true);
                QrStatusCaption.Text = "验证通过后将自动展示可扫码二维码";
                return;
            }
            if (initialPoll.Status == QrScanStatus.Expired)
            {
                ShowQrMask(FluentSymbol.Clock, "二维码已失效，请重新获取", "重新获取", opensWeb: false);
                QrStatusCaption.Text = "点击刷新获取新的二维码";
                return;
            }

            var pngBytes = RenderQrPng(session.LoginLink);
            QrCodeImage.Source = await BitmapImageFactory.FromBytesAsync(pngBytes);
            if (_closed || token.IsCancellationRequested) return;

            QrLoadingRing.IsActive = false;
            QrLoadingPanel.Visibility = Visibility.Collapsed;
            RefreshQrButton.IsEnabled = true;
            QrStatusCaption.Text = "打开知乎 App 扫码快速登录";

            await PollQrLoopAsync(session, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _closed) { }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
        {
            _pendingChallengeUrl = ex.RedirectUrl;
            ShowQrMask(FluentSymbol.ShieldTask, "当前网络需完成一次安全验证", "完成安全验证", opensWeb: true);
            QrStatusCaption.Text = "验证通过后将自动展示可扫码二维码";
        }
        catch (Exception) when (!_closed && !token.IsCancellationRequested)
        {
            ShowQrMask(FluentSymbol.Warning, "二维码暂时无法获取，请重试", "重新获取", opensWeb: false);
            QrStatusCaption.Text = "请检查网络连接";
        }
        finally
        {
            if (!_closed)
            {
                QrLoadingRing.IsActive = false;
                QrLoadingPanel.Visibility = Visibility.Collapsed;
                RefreshQrButton.IsEnabled = true;
            }
        }
    }

    private async Task PollQrLoopAsync(QrLoginSession session, CancellationToken token)
    {
        var scanned = false;
        while (!_closed && !token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(scanned ? 800 : 1400), token);
            if (_closed || token.IsCancellationRequested) return;

            QrPollResult poll;
            try
            {
                poll = await _client.Auth.PollQrLoginAsync(session, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || _closed)
            {
                return;
            }
            catch
            {
                continue;
            }

            if (_closed || token.IsCancellationRequested) return;

            switch (poll.Status)
            {
                case QrScanStatus.Waiting:
                    QrStatusCaption.Text = "打开知乎 App 扫码快速登录";
                    break;
                case QrScanStatus.ScannedPendingConfirm:
                    scanned = true;
                    ShowQrMask(FluentSymbol.CheckmarkCircle, "已扫码，请在知乎 App 中确认登录", "刷新二维码", opensWeb: false);
                    QrStatusCaption.Text = "等待手机端确认…";
                    break;
                case QrScanStatus.Confirmed when poll.User is not null:
                    StopQrFlow();
                    AccessibilityAnnouncer.Announce(StartupRoot, $"扫码登录成功，欢迎回来 {poll.User.Name}", "ZhihuFluent.SignInComplete");
                    Authenticated?.Invoke(this, poll.User);
                    return;
                case QrScanStatus.Expired:
                    ShowQrMask(FluentSymbol.Clock, "二维码已过期", "刷新二维码", opensWeb: false);
                    QrStatusCaption.Text = "点击刷新获取新的二维码";
                    return;
                case QrScanStatus.RiskBlocked:
                    _pendingChallengeUrl = poll.RedirectUrl;
                    ShowQrMask(FluentSymbol.ShieldTask, "当前网络需完成一次安全验证", "完成安全验证", opensWeb: true);
                    QrStatusCaption.Text = "验证通过后将自动展示可扫码二维码";
                    return;
            }
        }
    }

    private static byte[] RenderQrPng(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        return png.GetGraphic(8, darkColorRgba: [24, 24, 27, 255], lightColorRgba: [255, 255, 255, 255], drawQuietZones: true);
    }

    private void ShowQrMask(FluentSymbol symbol, string text, string actionText, bool opensWeb)
    {
        _qrMaskOpensWeb = opensWeb;
        QrMaskIcon.Symbol = symbol;
        QrMaskText.Text = text;
        QrMaskActionButton.Content = actionText;
        AutomationProperties.SetName(QrMaskActionButton, actionText);
        QrMaskContainer.Visibility = Visibility.Visible;
        AccessibilityAnnouncer.Announce(QrMaskText, text, "ZhihuFluent.QrStatus");
    }

    private void StopQrFlow()
    {
        var old = _qrCts;
        _qrCts = null;
        if (old is not null)
        {
            old.Cancel();
            old.Dispose();
        }
        _qrSession = null;
    }

    private void RefreshQrButton_Click(object sender, RoutedEventArgs args) => _ = StartQrFlowAsync();

    private void QrMaskActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_qrMaskOpensWeb)
            OpenWebSignInWindow(_pendingChallengeUrl, challengeOnly: true);
        else
            _ = StartQrFlowAsync();
    }

    private void QrEntryButton_Click(object sender, RoutedEventArgs args)
    {
        _showQrOnlyInNarrow = true;
        UpdateResponsiveLayout(StartupRoot.ActualWidth);
    }

    private void QrBackButton_Click(object sender, RoutedEventArgs args)
    {
        _showQrOnlyInNarrow = false;
        UpdateResponsiveLayout(StartupRoot.ActualWidth);
    }

    // ─── On-Demand Secondary Web Sign-In Fallback ────────────────────────────

    private void OpenWebSignIn_Click(object sender, RoutedEventArgs args)
    {
        var isChallengeAction = ReferenceEquals(sender, SignInMessageActionButton) && !string.IsNullOrWhiteSpace(_pendingChallengeUrl);
        OpenWebSignInWindow(isChallengeAction ? _pendingChallengeUrl : null, challengeOnly: isChallengeAction);
    }

    private void OpenWebSignInWindow(string? initialUrl, bool challengeOnly)
    {
        if (_closed) return;
        if (_webSignInWindow is not null)
        {
            _webSignInWindow.Activate();
            return;
        }

        StopQrFlow();
        _signInCts?.Cancel();

        var webWindow = new WebSignInWindow(_client, _settings, initialUrl, _clearWebCookies, challengeOnly);
        _webSignInWindow = webWindow;
        webWindow.Authenticated += OnWebSignInAuthenticated;
        webWindow.ClearanceCookiesCaptured += OnClearanceCookiesCaptured;
        webWindow.Closed += OnWebSignInClosed;
        webWindow.Activate();
    }

    private void OnClearanceCookiesCaptured(object? sender, string cookieHeader)
    {
        _client.Auth.ApplyPreLoginCookies(cookieHeader);
        SaveClearanceCookies(cookieHeader);
    }

    private void OnWebSignInAuthenticated(object? sender, ZhihuUser user)
    {
        if (_closed) return;
        AccessibilityAnnouncer.Announce(StartupRoot, $"网页验证登录成功，欢迎回来 {user.Name}", "ZhihuFluent.SignInComplete");
        Authenticated?.Invoke(this, user);
    }

    private void OnWebSignInClosed(object sender, WindowEventArgs args)
    {
        if (sender is WebSignInWindow webWindow)
        {
            webWindow.Authenticated -= OnWebSignInAuthenticated;
            webWindow.ClearanceCookiesCaptured -= OnClearanceCookiesCaptured;
            webWindow.Closed -= OnWebSignInClosed;
            if (ReferenceEquals(_webSignInWindow, webWindow))
                _webSignInWindow = null;
        }
        if (!_closed && !_client.Auth.IsAuthenticated)
            _ = StartQrFlowAsync();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private void SetBusy(bool busy, string? statusText = null)
    {
        _isBusy = busy;
        ModeSelector.IsEnabled = !busy;
        AccountBox.IsEnabled = !busy;
        PasswordInput.IsEnabled = !busy;
        CountryCodeBox.IsEnabled = !busy;
        PhoneBox.IsEnabled = !busy;
        SmsCodeBox.IsEnabled = !busy;
        CaptchaBox.IsEnabled = !busy;
        RefreshCaptchaButton.IsEnabled = !busy;
        SignInButton.IsEnabled = !busy;
        SendSmsButton.IsEnabled = !busy && _smsCooldownSeconds <= 0;
        CancelSignInButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInBusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInBusyRing.IsActive = busy;
        SignInBusyText.Text = statusText ?? "";
    }

    private void ShowMessage(string message, InfoBarSeverity severity, bool showWebAction = false)
    {
        SignInMessageBar.Message = message;
        SignInMessageBar.Severity = severity;
        SignInMessageActionButton.Visibility = showWebAction ? Visibility.Visible : Visibility.Collapsed;
        SignInMessageBar.IsOpen = true;
        AccessibilityAnnouncer.Announce(SignInMessageBar, message, "ZhihuFluent.SignInMessage");
    }

    private void ClearMessage()
    {
        SignInMessageBar.IsOpen = false;
        SignInMessageActionButton.Visibility = Visibility.Collapsed;
    }

    private CancellationTokenSource ReplaceSignInCts()
    {
        _signInCts?.Cancel();
        _signInCts?.Dispose();
        _signInCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        return _signInCts;
    }

    private void StartSmsCooldown()
    {
        _smsCooldownSeconds = 60;
        SendSmsButton.IsEnabled = false;
        SendSmsButton.Content = $"{_smsCooldownSeconds}s 后重试";
        AutomationProperties.SetName(SendSmsButton, $"{_smsCooldownSeconds} 秒后可重新获取短信验证码");
        _smsCountdownTimer ??= CreateSmsCooldownTimer();
        _smsCountdownTimer.Start();
    }

    private DispatcherTimer CreateSmsCooldownTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (_closed) { timer.Stop(); return; }
            _smsCooldownSeconds--;
            if (_smsCooldownSeconds <= 0)
            {
                timer.Stop();
                SendSmsButton.Content = "获取验证码";
                AutomationProperties.SetName(SendSmsButton, "获取短信验证码");
                SendSmsButton.IsEnabled = !_isBusy;
            }
            else
            {
                SendSmsButton.Content = $"{_smsCooldownSeconds}s 后重试";
                AutomationProperties.SetName(SendSmsButton, $"{_smsCooldownSeconds} 秒后可重新获取短信验证码");
            }
        };
        return timer;
    }

    private async void RetryRestore_Click(object sender, RoutedEventArgs args) => await RestoreSessionAsync();
    private void UseSignIn_Click(object sender, RoutedEventArgs args) => EnterNativeSignIn();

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
        _smsCountdownTimer?.Stop();
        StopQrFlow();
        _signInCts?.Cancel();
        _signInCts?.Dispose();
        _signInCts = null;
        if (_webSignInWindow is not null)
        {
            var web = _webSignInWindow;
            _webSignInWindow = null;
            web.Close();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
