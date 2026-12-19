using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QRCoder;
using ZhihuFluent.App.Rendering;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Dialogs;

public sealed partial class LoginDialog : ContentDialog
{
    private readonly IZhihuAuthService _auth;
    private CancellationTokenSource? _qrCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _opened;

    public LoginDialog()
    {
        InitializeComponent();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
    }

    private async void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _opened = true;
        await StartQrAsync();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _opened = false;
        _lifetime.Cancel();
        _qrCancellation?.Cancel();
        _qrCancellation?.Dispose();
        _lifetime.Dispose();
        CookieText.Text = "";
    }

    private async void LoginMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_opened) return;
        var qr = LoginMode.SelectedIndex == 0;
        QrPanel.Visibility = qr ? Visibility.Visible : Visibility.Collapsed;
        CookiePanel.Visibility = qr ? Visibility.Collapsed : Visibility.Visible;
        if (qr) await StartQrAsync();
        else _qrCancellation?.Cancel();
    }

    private async void RefreshQr_Click(object sender, RoutedEventArgs args) => await StartQrAsync();

    private async Task StartQrAsync()
    {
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
                        QrStatus.Text = "扫码登录暂不可用";
                        ShowError("知乎风控 (40352)", "请切换到「Cookie 导入」，从已登录的知乎浏览器会话复制 Cookie 后验证。");
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                QrStatus.Text = "二维码获取失败，可刷新或使用 Cookie 导入";
                ShowError("扫码登录", ex.Message);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) QrBusy.IsActive = false;
        }
    }

    private async void CookieLogin_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(CookieText.Text))
        {
            ShowError("请粘贴 Cookie", "Cookie 请求头需要包含 z_c0。");
            return;
        }
        CookieLoginButton.IsEnabled = false;
        try
        {
            await _auth.SignInWithCookieStringAsync(CookieText.Text.Trim(), _lifetime.Token);
            if (_opened) Hide();
        }
        catch (OperationCanceledException) when (!_opened) { }
        catch (Exception ex) { if (_opened) ShowError("验证失败", ex.Message); }
        finally { if (_opened) CookieLoginButton.IsEnabled = true; }
    }

    private void ShowError(string title, string message)
    {
        LoginNotice.Title = title;
        LoginNotice.Message = message;
        LoginNotice.IsOpen = true;
    }
}
