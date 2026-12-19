using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    private const string RiskMessage = "知乎要求进行安全验证（40352），请手动在浏览器完成验证后再试。";
    private readonly ZhihuHttpSession _session;
    private readonly IZhihuCookieStore _store;
    private readonly Func<ZhihuHttpSession> _loginSessionFactory;
    private ZhihuHttpSession? _login;
    private ZhihuHttpSession? _passwordLogin;
    private string? _loginToken;
    public ZhihuUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public event EventHandler<ZhihuUser?>? AuthStateChanged;

    public ZhihuAuthService(ZhihuHttpSession session, IZhihuCookieStore store,
        Func<ZhihuHttpSession>? loginSessionFactory = null)
    {
        _session = session;
        _store = store;
        _loginSessionFactory = loginSessionFactory ?? (() => new ZhihuHttpSession());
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
        _login = _loginSessionFactory();
        _loginToken = null;
        await _login.GetStringAsync("https://www.zhihu.com/signin", cancellationToken).ConfigureAwait(false);
        await _login.PostStringAsync("https://www.zhihu.com/udid", "{}", "application/json", cancellationToken).ConfigureAwait(false);
        try
        {
            await _login.GetStringAsync("/api/v3/oauth/captcha/v2?type=captcha_sign_in", cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException) { }
        var result = await _login.PostJsonAsync("/api/v3/account/api/login/qrcode",
            new { }, cancellationToken, QrCreateHeaders()).ConfigureAwait(false);
        var token = ZhihuJson.First(result.Text("token"), result.Text("qrcode_token"));
        if (token.Length == 0)
            throw new ZhihuApiException(ZhihuErrorKind.ParseError, "知乎未返回二维码登录令牌。");
        _loginToken = token;
        var link = ZhihuJson.First(result.Text("link"), result.Text("url"), result.Text("login_link"),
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
            return new(QrScanStatus.RiskBlocked, RiskMessage, RedirectUrl: ex.RedirectUrl);
        }
    }

    public async Task<byte[]?> GetSignInCaptchaImageAsync(CancellationToken cancellationToken = default)
    {
        var login = await GetPasswordLoginSessionAsync(cancellationToken).ConfigureAwait(false);
        var result = await login.GetJsonAsync("/api/v3/oauth/captcha?lang=en", cancellationToken).ConfigureAwait(false);
        if (!result.Flag("show_captcha"))
            return null;
        var captcha = await login.PutJsonAsync("/api/v3/oauth/captcha?lang=en", new { }, cancellationToken).ConfigureAwait(false);
        try
        {
            return Convert.FromBase64String(captcha.Text("img_base64"));
        }
        catch (FormatException ex)
        {
            throw new ZhihuApiException(ZhihuErrorKind.ParseError, "知乎返回了无法解析的验证码图片。", innerException: ex);
        }
    }

    public async Task<ZhihuUser> SignInWithPasswordAsync(string username, string password, string? captchaText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        var login = await GetPasswordLoginSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(captchaText))
        {
            await login.PostFormAsync("/api/v3/oauth/captcha?lang=en",
                new Dictionary<string, string> { ["input_text"] = captchaText.Trim() },
                cancellationToken, PasswordLoginHeaders()).ConfigureAwait(false);
        }
        const string clientId = "c3cef7c66a1843f8b3a9e6a1e3160e20";
        const string grantType = "password";
        const string source = "com.zhihu.web";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToHexString(HMACSHA1.HashData(
            Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"),
            Encoding.UTF8.GetBytes(grantType + clientId + source + timestamp))).ToLowerInvariant();
        username = username.Trim();
        if (username.Length == 11 && username[0] == '1' && username.All(char.IsAsciiDigit))
            username = "+86" + username;
        var result = await login.PostFormAsync("https://www.zhihu.com/api/v3/oauth/sign_in",
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = grantType,
                ["timestamp"] = timestamp,
                ["source"] = source,
                ["signature"] = signature,
                ["username"] = username,
                ["password"] = password,
                ["captcha"] = captchaText ?? "",
                ["lang"] = "en",
                ["utm_source"] = "",
                ["ref_source"] = "homepage"
            }, cancellationToken, PasswordLoginHeaders()).ConfigureAwait(false);
        var accessToken = result.Text("access_token");
        if (!login.HasAuthToken && accessToken.Length > 0)
            login.AddCookie("z_c0", accessToken);
        if (!login.HasAuthToken)
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "知乎未返回登录令牌，请重新登录。");
        SetCurrentUser(null);
        _session.ApplyCookies(login.ExportCookies());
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

    private async Task<ZhihuHttpSession> GetPasswordLoginSessionAsync(CancellationToken cancellationToken)
    {
        if (_passwordLogin is not null)
            return _passwordLogin;
        var login = _loginSessionFactory();
        try
        {
            await login.GetStringAsync("https://www.zhihu.com/signin", cancellationToken).ConfigureAwait(false);
            await login.PostStringAsync("https://www.zhihu.com/udid", "{}", "application/json", cancellationToken).ConfigureAwait(false);
            _passwordLogin = login;
            return login;
        }
        catch
        {
            login.Dispose();
            throw;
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
        _passwordLogin?.Dispose();
        _passwordLogin = null;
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
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "知乎登录会话无效，请重新登录。");
        await _store.SaveAsync(_session.ExportCookies(), cancellationToken).ConfigureAwait(false);
        SetCurrentUser(user);
        return user;
    }

    private static IReadOnlyDictionary<string, string> QrCreateHeaders() => new Dictionary<string, string>
    {
        ["Origin"] = "https://www.zhihu.com",
        ["Referer"] = "https://www.zhihu.com/signin",
        ["x-requested-with"] = "fetch"
    };

    private static IReadOnlyDictionary<string, string> PasswordLoginHeaders() => new Dictionary<string, string>
    {
        ["Origin"] = "https://www.zhihu.com",
        ["Referer"] = "https://www.zhihu.com/signin",
        ["x-requested-with"] = "fetch",
        ["x-zse-83"] = "3_2.0"
    };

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

    public void Dispose()
    {
        _login?.Dispose();
        _passwordLogin?.Dispose();
    }
}
