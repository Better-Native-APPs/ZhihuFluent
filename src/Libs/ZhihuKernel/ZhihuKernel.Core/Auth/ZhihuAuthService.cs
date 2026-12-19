using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Services;
using ZhihuKernel.Core.Signing;
using ZhihuKernel.Core.Storage;

namespace ZhihuKernel.Core.Auth;

public sealed class ZhihuAuthService : IZhihuAuthService, IDisposable
{
    private const string RiskMessage = "知乎风控阻止了二维码登录。请在浏览器登录并完成安全验证，然后使用“导入 Cookie”登录。";
    private readonly ZhihuHttpSession _session;
    private readonly IZhihuCookieStore _store;
    private ZhihuHttpSession? _login;
    private string? _loginToken;
    public ZhihuUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public event EventHandler<ZhihuUser?>? AuthStateChanged;

    public ZhihuAuthService(ZhihuHttpSession session, IZhihuCookieStore store)
    {
        _session = session;
        _store = store;
    }

    public async Task<ZhihuUser?> TryRestoreSessionAsync(CancellationToken cancellationToken = default)
    {
        var cookies = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (cookies?.HasAuthToken != true)
            return null;
        _session.ApplyCookies(cookies);
        try
        {
            await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
            return await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.Unauthorized)
        {
            _session.ClearCookies();
            SetCurrentUser(null);
            await _store.ClearAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    public async Task<QrLoginSession> CreateQrLoginAsync(CancellationToken cancellationToken = default)
    {
        _login?.Dispose();
        _login = new ZhihuHttpSession();
        _loginToken = null;
        await _login.GetStringAsync("https://www.zhihu.com/signin", cancellationToken).ConfigureAwait(false);
        await _login.PostFormAsync("https://www.zhihu.com/udid", new Dictionary<string, string>(), cancellationToken).ConfigureAwait(false);
        await _login.GetJsonAsync("/api/v3/oauth/captcha/v2?type=captcha_sign_in", cancellationToken).ConfigureAwait(false);
        var result = await _login.PostFormAsync("/api/v3/account/api/login/qrcode",
            new Dictionary<string, string>(), cancellationToken, LoginHeaders()).ConfigureAwait(false);
        var token = ZhihuJson.First(result.Text("token"), result.Text("qrcode_token"));
        if (token.Length == 0)
            throw new ZhihuApiException(ZhihuErrorKind.ParseError, "知乎未返回二维码登录令牌。");
        _loginToken = token;
        var link = ZhihuJson.First(result.Text("url"), result.Text("link"), result.Text("login_link"),
            "https://www.zhihu.com/account/login/qr?token=" + Uri.EscapeDataString(token));
        return new QrLoginSession(token, link, DateTimeOffset.UtcNow);
    }

    public async Task<QrPollResult> PollQrLoginAsync(QrLoginSession session, CancellationToken cancellationToken = default)
    {
        if (_login is null || _loginToken != session.Token)
            return new(QrScanStatus.Expired, "二维码会话已失效，请重新获取二维码。");
        try
        {
            var result = await _login.GetJsonAsync("/api/v3/account/api/login/qrcode/" + Uri.EscapeDataString(session.Token) + "/scan_info",
                cancellationToken, LoginHeaders()).ConfigureAwait(false);
            if (result.Number("code") == 40352)
                return new(QrScanStatus.RiskBlocked, RiskMessage);
            var accessToken = result.Text("access_token");
            if (accessToken.Length > 0 && !_login.HasAuthToken)
                _login.AddCookie("z_c0", accessToken);
            if (_login.HasAuthToken || accessToken.Length > 0 || result.Text("user_id").Length > 0)
            {
                _session.ApplyCookies(_login.ExportCookies());
                await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
                var user = await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
                return new(QrScanStatus.Confirmed, Cookies: _session.ExportCookies(), User: user);
            }
            return result.Text("status") switch
            {
                "1" => new(QrScanStatus.ScannedPendingConfirm, "已扫码，请在知乎 App 中确认登录。"),
                "2" or "3" or "-1" => new(QrScanStatus.Expired, "二维码已过期，请重新获取。"),
                _ => new(QrScanStatus.Waiting, "等待扫码。")
            };
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
        {
            return new(QrScanStatus.RiskBlocked, RiskMessage);
        }
    }

    public async Task<ZhihuUser> SignInWithCookieStringAsync(string rawCookieHeader, CancellationToken cancellationToken = default)
    {
        var cookies = ZhihuCookieParser.Parse(rawCookieHeader);
        if (!cookies.HasAuthToken)
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "Cookie 中缺少 z_c0 登录令牌。");
        SetCurrentUser(null);
        _session.ApplyCookies(cookies);
        try
        {
            await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
            return await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _session.ClearCookies();
            throw;
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        _session.ClearCookies();
        _login?.Dispose();
        _login = null;
        _loginToken = null;
        SetCurrentUser(null);
        await _store.ClearAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task PopulateBrowserCookiesAsync(ZhihuHttpSession session, CancellationToken cancellationToken) =>
        session.HasAuthToken && (session.GetCookie("_xsrf").Length == 0 || session.GetCookie("d_c0").Length == 0)
            ? session.GetStringAsync("https://www.zhihu.com/", cancellationToken)
            : Task.CompletedTask;

    private async Task<ZhihuUser> CompleteLoginAsync(CancellationToken cancellationToken)
    {
        var result = await _session.GetJsonAsync("/api/v4/me", cancellationToken).ConfigureAwait(false);
        var user = ZhihuJson.User(result);
        if (string.IsNullOrWhiteSpace(user.Id))
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "知乎登录会话无效，请重新导入 Cookie。");
        await _store.SaveAsync(_session.ExportCookies(), cancellationToken).ConfigureAwait(false);
        SetCurrentUser(user);
        return user;
    }

    private static IReadOnlyDictionary<string, string> LoginHeaders() => new Dictionary<string, string>
    {
        ["Referer"] = "https://www.zhihu.com/signin?next=%2F",
        ["x-requested-with"] = "fetch",
        ["x-zse-93"] = ZhihuZse96Signer.Zse93
    };

    private void SetCurrentUser(ZhihuUser? user)
    {
        CurrentUser = user;
        AuthStateChanged?.Invoke(this, user);
    }

    public void Dispose() => _login?.Dispose();
}
