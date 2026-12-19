using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QRCoder;
using Windows.System;
using ZhihuFluent.App.Rendering;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Dialogs;

public sealed partial class LoginDialog : ContentDialog
{
    private readonly IZhihuAuthService _auth;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _qrCancellation;
    private CancellationTokenSource? _accountCancellation;
    private string? _verificationUrl;
    private bool _opened;
    private bool _signingIn;
    private bool _captchaLoading;
    private bool _captchaRequired;

    public LoginDialog()
    {
        InitializeComponent();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _opened = true;
        await StartAccountAsync();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _opened = false;
        _lifetime.Cancel();
        _qrCancellation?.Cancel();
        _accountCancellation?.Cancel();
        _qrCancellation?.Dispose();
        _accountCancellation?.Dispose();
        _lifetime.Dispose();
        PasswordText.Password = "";
        CaptchaText.Text = "";
    }

    private async void LoginMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_opened) return;
        var qr = LoginMode.SelectedIndex == 1;
        AccountPanel.Visibility = qr ? Visibility.Collapsed : Visibility.Visible;
        QrPanel.Visibility = qr ? Visibility.Visible : Visibility.Collapsed;
        LoginNotice.IsOpen = false;
        if (qr)
        {
            _accountCancellation?.Cancel();
            await StartQrAsync();
        }
        else
        {
            _qrCancellation?.Cancel();
            await StartAccountAsync();
        }
    }

    private async Task StartAccountAsync()
    {
        if (!_opened) return;
        _accountCancellation?.Cancel();
        _accountCancellation?.Dispose();
        _accountCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _captchaLoading = false;
        _captchaRequired = false;
        CaptchaPanel.Visibility = Visibility.Collapsed;
        CaptchaImage.Source = null;
        CaptchaText.Text = "";
        await RefreshCaptchaAsync();
    }

    private async Task RefreshCaptchaAsync(bool required = false)
    {
        if (!_opened || LoginMode.SelectedIndex != 0 || _accountCancellation is null || _captchaLoading) return;
        var token = _accountCancellation.Token;
        _captchaRequired |= required;
        _captchaLoading = true;
        PasswordLoginButton.IsEnabled = false;
        RefreshCaptchaButton.IsEnabled = false;
        try
        {
            var bytes = await _auth.GetSignInCaptchaImageAsync(token);
            token.ThrowIfCancellationRequested();
            var bitmap = bytes is { Length: > 0 } ? await BitmapImageFactory.FromBytesAsync(bytes) : null;
            token.ThrowIfCancellationRequested();
            CaptchaImage.Source = bitmap;
            CaptchaText.Text = "";
            CaptchaPanel.Visibility = bytes is { Length: > 0 } || _captchaRequired ? Visibility.Visible : Visibility.Collapsed;
            if (_captchaRequired && bytes is not { Length: > 0 })
                ShowError("需要图形验证码", "请刷新验证码，完成后再次登录。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ZhihuApiException ex) when (IsRiskChallenge(ex))
        {
            if (!token.IsCancellationRequested) ShowRiskChallenge(ex.RedirectUrl);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                CaptchaPanel.Visibility = Visibility.Visible;
                ShowError("验证码暂不可用", ex.Message);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _captchaLoading = false;
                PasswordLoginButton.IsEnabled = !_signingIn;
                RefreshCaptchaButton.IsEnabled = !_signingIn;
            }
        }
    }

    private async void RefreshCaptcha_Click(object sender, RoutedEventArgs args) => await RefreshCaptchaAsync();
    private async void PasswordLogin_Click(object sender, RoutedEventArgs args) => await SignInAsync();

    private async void PasswordText_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter) return;
        args.Handled = true;
        await SignInAsync();
    }

    private async Task SignInAsync()
    {
        if (!_opened || _signingIn || _captchaLoading || LoginMode.SelectedIndex != 0 || _accountCancellation is null) return;
        if (string.IsNullOrWhiteSpace(UsernameText.Text) || string.IsNullOrEmpty(PasswordText.Password))
        {
            ShowError("请填写登录信息", "请输入手机号或邮箱，以及知乎密码。");
            return;
        }
        if (CaptchaPanel.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(CaptchaText.Text))
        {
            ShowError("请填写图形验证码", "输入图片中的验证码后再登录。");
            CaptchaText.Focus(FocusState.Programmatic);
            return;
        }
        var token = _accountCancellation.Token;
        var captchaRequired = false;
        _signingIn = true;
        LoginNotice.IsOpen = false;
        LoginMode.IsEnabled = false;
        PasswordLoginButton.IsEnabled = false;
        RefreshCaptchaButton.IsEnabled = false;
        PasswordBusy.Visibility = Visibility.Visible;
        PasswordBusy.IsActive = true;
        try
        {
            await _auth.SignInWithPasswordAsync(UsernameText.Text.Trim(), PasswordText.Password,
                CaptchaPanel.Visibility == Visibility.Visible ? CaptchaText.Text.Trim() : null, token);
            token.ThrowIfCancellationRequested();
            if (_opened) Hide();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ZhihuApiException ex) when (IsRiskChallenge(ex))
        {
            if (!token.IsCancellationRequested) ShowRiskChallenge(ex.RedirectUrl);
        }
        catch (ZhihuApiException ex)
        {
            if (!token.IsCancellationRequested)
            {
                captchaRequired = ex.Message.Contains("captcha", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("验证码");
                ShowError(captchaRequired ? "请完成图形验证码" : "登录失败", ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowError("登录失败", ex.Message);
        }
        finally
        {
            _signingIn = false;
            if (_opened)
            {
                LoginMode.IsEnabled = true;
                PasswordLoginButton.IsEnabled = true;
                RefreshCaptchaButton.IsEnabled = true;
                PasswordBusy.IsActive = false;
                PasswordBusy.Visibility = Visibility.Collapsed;
            }
        }
        if (captchaRequired && _opened)
        {
            CaptchaPanel.Visibility = Visibility.Visible;
            await RefreshCaptchaAsync(required: true);
            if (_opened) CaptchaText.Focus(FocusState.Programmatic);
        }
    }

    private async void RefreshQr_Click(object sender, RoutedEventArgs args) => await StartQrAsync();

    private async Task StartQrAsync()
    {
        if (!_opened || LoginMode.SelectedIndex != 1) return;
        _qrCancellation?.Cancel();
        _qrCancellation?.Dispose();
        _qrCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _qrCancellation.Token;
        QrBusy.IsActive = true;
        QrImage.Source = null;
        QrStatus.Text = "正在获取二维码…";
        LoginNotice.IsOpen = false;
        try
        {
            var session = await _auth.CreateQrLoginAsync(token);
            token.ThrowIfCancellationRequested();
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(session.LoginLink, QRCodeGenerator.ECCLevel.Q);
            using var qrCode = new PngByteQRCode(data);
            var bitmap = await BitmapImageFactory.FromBytesAsync(qrCode.GetGraphic(8));
            token.ThrowIfCancellationRequested();
            QrImage.Source = bitmap;
            QrBusy.IsActive = false;
            QrStatus.Text = "请使用知乎 App 扫码";
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(token))
            {
                var result = await _auth.PollQrLoginAsync(session, token);
                token.ThrowIfCancellationRequested();
                switch (result.Status)
                {
                    case QrScanStatus.Waiting:
                        QrStatus.Text = "请使用知乎 App 扫码";
                        break;
                    case QrScanStatus.ScannedPendingConfirm:
                        QrStatus.Text = "已扫码，请在手机上确认";
                        break;
                    case QrScanStatus.Confirmed:
                        QrStatus.Text = "登录成功";
                        Hide();
                        return;
                    case QrScanStatus.Expired:
                        QrStatus.Text = "二维码已过期，请刷新";
                        return;
                    case QrScanStatus.RiskBlocked:
                        QrStatus.Text = "请先完成知乎安全验证，再刷新二维码";
                        ShowRiskChallenge(result.RedirectUrl);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ZhihuApiException ex) when (IsRiskChallenge(ex))
        {
            if (!token.IsCancellationRequested)
            {
                QrStatus.Text = "请先完成知乎安全验证，再刷新二维码";
                ShowRiskChallenge(ex.RedirectUrl);
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                QrStatus.Text = "二维码获取失败，请刷新重试";
                ShowError("扫码登录", ex.Message);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) QrBusy.IsActive = false;
        }
    }

    private async void Verify_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (!await Launcher.LaunchUriAsync(new Uri(_verificationUrl ?? "https://www.zhihu.com/signin")))
                ShowVerificationLaunchError();
        }
        catch (Exception)
        {
            ShowVerificationLaunchError();
        }
    }

    private void ShowVerificationLaunchError()
    {
        LoginNotice.Message = "无法打开系统浏览器。请在浏览器访问知乎登录页完成安全验证，再返回重试。";
        LoginNotice.IsOpen = true;
    }

    private void ShowRiskChallenge(string? redirectUrl)
    {
        _verificationUrl = redirectUrl;
        LoginNotice.Title = "需要完成知乎安全验证 (40352)";
        LoginNotice.Message = "当前网络触发了知乎的人机验证。请在系统浏览器完成安全验证，再返回重试登录。";
        VerifyButton.Visibility = Visibility.Visible;
        LoginNotice.IsOpen = true;
    }

    private void ShowError(string title, string message)
    {
        VerifyButton.Visibility = Visibility.Collapsed;
        LoginNotice.Title = title;
        LoginNotice.Message = message;
        LoginNotice.IsOpen = true;
    }

    private static bool IsRiskChallenge(ZhihuApiException exception) =>
        exception.Kind == ZhihuErrorKind.RiskControlChallenge || exception.ZhihuErrorCode == 40352;
}
