using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private readonly ZhihuZse96Signer _signer;
    private readonly Func<ZhihuHttpSession> _loginSessionFactory;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _cookieStoreGate = new(1, 1);
    private long _refreshVersion;
    private bool _lastRefreshResult;
    private ZhihuApiException? _lastRefreshFailure;
    private int _sessionInvalidated;
    private bool _disposed;
    private ZhihuHttpSession? _login;
    private ZhihuHttpSession? _passwordLogin;
    private ZhihuSessionCookies? _preLoginCookies;
    private string? _loginToken;
    public ZhihuUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public event EventHandler<ZhihuUser?>? AuthStateChanged;
    public event EventHandler? SessionExpired;

    public ZhihuAuthService(ZhihuHttpSession session, IZhihuCookieStore store,
        Func<ZhihuHttpSession>? loginSessionFactory = null, ZhihuZse96Signer? signer = null)
    {
        _session = session;
        _store = store;
        _signer = signer ?? new ZhihuZse96Signer();
        _loginSessionFactory = loginSessionFactory ?? (() => new ZhihuHttpSession());
        _session.CookiesUpdated += OnSessionCookiesUpdated;
        _session.SessionRefresher = RefreshSessionAsync;
    }

    public async Task<ZhihuUser?> TryRestoreSessionAsync(CancellationToken cancellationToken = default)
    {
        var cookies = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (cookies?.HasAuthToken != true)
            return null;
        ApplySessionCookies(cookies);
        var refreshVersion = Volatile.Read(ref _refreshVersion);
        try
        {
            await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
            return await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.Unauthorized)
        {
            if (_session.HasAuthToken && refreshVersion != Volatile.Read(ref _refreshVersion) &&
                _lastRefreshFailure is { } transientFailure)
                throw transientFailure;
            await InvalidateSessionAsync().ConfigureAwait(false);
            return null;
        }
    }

    public async Task<ZhihuUser> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        var result = await _session.GetJsonAsync(
            "/api/v4/me?include=follower_count,following_count,answer_count,articles_count,voteup_count,headline,avatar_url,avatar_url_template",
            cancellationToken).ConfigureAwait(false);
        var user = ZhihuJson.User(result);
        if (string.IsNullOrWhiteSpace(user.Id))
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "知乎登录会话无效，请重新登录。");
        SetCurrentUser(user);
        return user;
    }

    public async Task<bool> RefreshSessionAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.HasAuthToken)
            return false;
        var version = Volatile.Read(ref _refreshVersion);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_session.HasAuthToken)
                return false;
            if (version != Volatile.Read(ref _refreshVersion))
                return _lastRefreshResult;
            _lastRefreshResult = false;
            _lastRefreshFailure = null;
            Interlocked.Exchange(ref _sessionInvalidated, 0);
            try
            {
                _lastRefreshResult = await RefreshSessionCoreAsync(cancellationToken).ConfigureAwait(false);
                return _lastRefreshResult;
            }
            finally
            {
                Interlocked.Increment(ref _refreshVersion);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<bool> RefreshSessionCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var text = await _session.PostStringAsync("https://www.zhihu.com/api/account/prod/token/refresh",
                "", "application/x-www-form-urlencoded;charset=UTF-8", cancellationToken,
                PasswordLoginHeaders(), allowRefresh: false).ConfigureAwait(false);
            var refreshToken = ParseLoginResponse(text).Text("refresh_token");
            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                await InvalidateSessionAsync().ConfigureAwait(false);
                return false;
            }
            const string clientId = "c3cef7c66a1843f8b3a9e6a1e3160e20";
            const string source = "com.zhihu.web";
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            var signature = Convert.ToHexString(HMACSHA1.HashData(
                Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"),
                Encoding.UTF8.GetBytes($"refresh_token{clientId}{source}{timestamp}"))).ToLowerInvariant();
            var result = await PostOAuthAsync(_session, new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["timestamp"] = timestamp,
                ["source"] = source,
                ["signature"] = signature,
                ["refresh_token"] = refreshToken
            }, cancellationToken).ConfigureAwait(false);
            ApplyResponseCookies(_session, result);
            var accessToken = result.Text("access_token");
            if (!string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(result.Get("cookie").Text("z_c0")))
                _session.AddCookie("z_c0", accessToken);
            if (!_session.HasAuthToken)
            {
                await InvalidateSessionAsync().ConfigureAwait(false);
                return false;
            }
            await SaveCookiesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ZhihuApiException ex) when (ex.HttpStatusCode is 401 or 403 || ex.Kind == ZhihuErrorKind.Unauthorized)
        {
            await InvalidateSessionAsync().ConfigureAwait(false);
            return false;
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.Network || ex.HttpStatusCode >= 500)
        {
            _lastRefreshFailure = ex;
            return false;
        }
    }

    public void ApplyPreLoginCookies(string rawCookieHeader)
    {
        if (string.IsNullOrWhiteSpace(rawCookieHeader))
            return;
        var parsed = ZhihuCookieParser.Parse(rawCookieHeader);
        var mergedExtra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_preLoginCookies?.Extra is not null)
            foreach (var pair in _preLoginCookies.Extra)
                mergedExtra[pair.Key] = pair.Value;
        if (parsed.Extra is not null)
            foreach (var pair in parsed.Extra)
                if (!string.IsNullOrEmpty(pair.Value))
                    mergedExtra[pair.Key] = pair.Value;
        var dc0 = !string.IsNullOrWhiteSpace(parsed.Dc0) ? parsed.Dc0 : (_preLoginCookies?.Dc0 ?? "");
        var xsrf = !string.IsNullOrWhiteSpace(parsed.Xsrf) ? parsed.Xsrf : (_preLoginCookies?.Xsrf ?? "");
        _preLoginCookies = new ZhihuSessionCookies("", dc0, xsrf, mergedExtra);
        _passwordLogin?.Dispose();
        _passwordLogin = null;
    }

    public async Task<QrLoginSession> CreateQrLoginAsync(CancellationToken cancellationToken = default)
    {
        _login?.Dispose();
        _login = _loginSessionFactory();
        _loginToken = null;
        if (_preLoginCookies is not null)
            _login.MergeCookies(_preLoginCookies);
        if (_login.GetCookie("d_c0").Length == 0)
        {
            try
            {
                await _login.GetStringAsync("https://www.zhihu.com/signin", cancellationToken).ConfigureAwait(false);
            }
            catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
            {
                // The sign-in page itself may bounce to /account/unhuman on a flagged network,
                // but it still sets the anonymous cookies needed for the following endpoints.
            }
            await _login.PostStringAsync("https://www.zhihu.com/udid", "{}", "application/json", cancellationToken).ConfigureAwait(false);
        }
        try
        {
            await _login.GetStringAsync("/api/v3/oauth/captcha/v2?type=captcha_sign_in", cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException) { }
        var result = await _login.PostJsonAsync("/api/v3/account/api/login/qrcode",
            new { }, cancellationToken, QrCreateHeaders(), signFirst: true).ConfigureAwait(false);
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
                cancellationToken, LoginHeaders(), signFirst: true).ConfigureAwait(false);
            ApplyResponseCookies(_login, result);
            var accessToken = result.Text("access_token");
            if (accessToken.Length > 0 && !_login.HasAuthToken)
                _login.AddCookie("z_c0", accessToken);
            var status = result.Text("status");
            if (_login.HasAuthToken || accessToken.Length > 0 || result.Text("user_id").Length > 0 ||
                status is "5" or "success")
            {
                ApplySessionCookies(_login.ExportCookies());
                await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
                var user = await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
                return new(QrScanStatus.Confirmed, Cookies: _session.ExportCookies(), User: user);
            }
            return status switch
            {
                "1" or "scanned" => new(QrScanStatus.ScannedPendingConfirm, "已扫码，请在知乎 App 中确认登录。"),
                "2" or "3" or "-1" or "expired" => new(QrScanStatus.Expired, "二维码已过期，请重新获取。"),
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
        await login.GetJsonAsync("/api/v3/oauth/captcha?lang=en", cancellationToken, LoginHeaders(), signFirst: true).ConfigureAwait(false);
        var captcha = await login.PutJsonAsync("/api/v3/oauth/captcha?lang=en", new { }, cancellationToken, LoginHeaders(), signFirst: true).ConfigureAwait(false);
        var image = captcha.Text("img_base64");
        if (image.Length == 0)
            return null;
        try
        {
            return Convert.FromBase64String(image);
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
                cancellationToken, PasswordLoginHeaders(), signFirst: true).ConfigureAwait(false);
        }
        const string clientId = "c3cef7c66a1843f8b3a9e6a1e3160e20";
        const string grantType = "password";
        const string source = "com.zhihu.web";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToHexString(HMACSHA1.HashData(
            Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"),
            Encoding.UTF8.GetBytes(grantType + clientId + source + timestamp))).ToLowerInvariant();
        username = NormalizeAccount(username);
        var result = await PostOAuthAsync(login,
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
            }, cancellationToken, signFirst: true).ConfigureAwait(false);
        return await CompleteOAuthSignInAsync(login, result, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendSmsCodeAsync(string phoneNumber, string? captchaText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(phoneNumber);
        var login = await GetPasswordLoginSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(captchaText))
        {
            await login.PostFormAsync("/api/v3/oauth/captcha?lang=en",
                new Dictionary<string, string> { ["input_text"] = captchaText.Trim() },
                cancellationToken, PasswordLoginHeaders(), signFirst: true).ConfigureAwait(false);
        }
        var normalized = NormalizePhoneNumber(phoneNumber);
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["phone_no"] = normalized,
            ["sms_type"] = "text"
        });
        var formBody = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(PasswordLoginHeaders())
        {
            ["x-zse-83"] = "3_3.0"
        };
        await login.PostStringAsync("https://www.zhihu.com/api/v3/oauth/sms/digits",
            _signer.EncryptPayload(formBody), "application/x-www-form-urlencoded;charset=UTF-8",
            cancellationToken, headers, signFirst: true, allowRefresh: false).ConfigureAwait(false);
    }

    public async Task<ZhihuUser> SignInWithSmsAsync(string phoneNumber, string smsCode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(phoneNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(smsCode);
        var login = await GetPasswordLoginSessionAsync(cancellationToken).ConfigureAwait(false);
        const string clientId = "c3cef7c66a1843f8b3a9e6a1e3160e20";
        const string grantType = "digits";
        const string source = "com.zhihu.web";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToHexString(HMACSHA1.HashData(
            Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"),
            Encoding.UTF8.GetBytes(grantType + clientId + source + timestamp))).ToLowerInvariant();
        var result = await PostOAuthAsync(login,
            new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = grantType,
                ["timestamp"] = timestamp,
                ["source"] = source,
                ["signature"] = signature,
                ["username"] = NormalizePhoneNumber(phoneNumber),
                ["digits"] = smsCode.Trim(),
                ["lang"] = "en",
                ["utm_source"] = "",
                ["ref_source"] = "homepage"
            }, cancellationToken, signFirst: true).ConfigureAwait(false);
        return await CompleteOAuthSignInAsync(login, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ZhihuUser> CompleteOAuthSignInAsync(ZhihuHttpSession login, JsonElement result,
        CancellationToken cancellationToken)
    {
        ApplyResponseCookies(login, result);
        var accessToken = result.Text("access_token");
        if (!login.HasAuthToken && accessToken.Length > 0)
            login.AddCookie("z_c0", accessToken);
        if (!login.HasAuthToken)
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "知乎未返回登录令牌，请重新登录。");
        SetCurrentUser(null);
        ApplySessionCookies(login.ExportCookies());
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

    private static void ApplyResponseCookies(ZhihuHttpSession session, JsonElement result)
    {
        var cookieMap = result.Get("cookie");
        if (cookieMap.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in cookieMap.EnumerateObject())
        {
            var value = prop.Value.Text();
            if (!string.IsNullOrEmpty(value))
                session.AddCookie(prop.Name, value);
        }
    }

    private static string NormalizeAccount(string username)
    {
        username = username.Trim();
        return username.Length == 11 && username[0] == '1' && username.All(char.IsAsciiDigit)
            ? "+86" + username
            : username;
    }

    private static string NormalizePhoneNumber(string phoneNumber)
    {
        var compact = phoneNumber.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (compact.StartsWith('+'))
            return compact;
        return compact.Length == 11 && compact[0] == '1' && compact.All(char.IsAsciiDigit)
            ? "+86" + compact
            : "+" + compact;
    }

    private async Task<ZhihuHttpSession> GetPasswordLoginSessionAsync(CancellationToken cancellationToken)
    {
        if (_passwordLogin is not null)
            return _passwordLogin;
        var login = _loginSessionFactory();
        try
        {
            if (_preLoginCookies is not null)
                login.MergeCookies(_preLoginCookies);
            if (login.GetCookie("d_c0").Length == 0)
            {
                try
                {
                    await login.GetStringAsync("https://www.zhihu.com/signin", cancellationToken).ConfigureAwait(false);
                }
                catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge)
                {
                    // /signin can redirect to /account/unhuman on a flagged network while still setting cookies.
                }
                await login.PostStringAsync("https://www.zhihu.com/udid", "{}", "application/json", cancellationToken).ConfigureAwait(false);
            }
            _passwordLogin = login;
            return login;
        }
        catch
        {
            login.Dispose();
            throw;
        }
    }

    public Task<ZhihuUser> SignInWithCookieStringAsync(string rawCookieHeader, CancellationToken cancellationToken = default) =>
        CompleteWebSignInAsync(rawCookieHeader, cancellationToken);

    public async Task<ZhihuUser> CompleteWebSignInAsync(string rawCookieHeader, CancellationToken cancellationToken = default)
    {
        var cookies = ZhihuCookieParser.Parse(rawCookieHeader);
        if (!cookies.HasAuthToken)
            throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "尚未检测到知乎登录凭证 (z_c0)。");
        SetCurrentUser(null);
        ApplySessionCookies(cookies);
        try
        {
            await PopulateBrowserCookiesAsync(_session, cancellationToken).ConfigureAwait(false);
            return await CompleteLoginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.Unauthorized)
        {
            await InvalidateSessionAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ZhihuSessionCookies ExportCookies() => _session.ExportCookies();

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _sessionInvalidated, 1);
        _session.ClearCookies();
        _login?.Dispose();
        _login = null;
        _loginToken = null;
        _passwordLogin?.Dispose();
        _passwordLogin = null;
        SetCurrentUser(null);
        await ClearStoredCookiesAsync(cancellationToken).ConfigureAwait(false);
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
        await SaveCookiesAsync(cancellationToken).ConfigureAwait(false);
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
        ["x-requested-with"] = "fetch"
    };

    private async Task<JsonElement> PostOAuthAsync(ZhihuHttpSession session,
        IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken, bool signFirst = false)
    {
        using var content = new FormUrlEncodedContent(fields);
        var formBody = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(PasswordLoginHeaders())
        {
            ["x-zse-83"] = "3_3.0"
        };
        var text = await session.PostStringAsync("https://www.zhihu.com/api/v3/oauth/sign_in",
            _signer.EncryptPayload(formBody), "application/x-www-form-urlencoded;charset=UTF-8",
            cancellationToken, headers, signFirst, allowRefresh: false).ConfigureAwait(false);
        return ParseLoginResponse(text);
    }

    private static JsonElement ParseLoginResponse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ZhihuApiException(ZhihuErrorKind.ParseError, "知乎返回了无法解析的数据。", innerException: ex);
        }
    }

    private void OnSessionCookiesUpdated(ZhihuSessionCookies cookies) =>
        _ = PersistCookiesBestEffortAsync(cookies);

    private async Task PersistCookiesBestEffortAsync(ZhihuSessionCookies cookies)
    {
        try
        {
            await _cookieStoreGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Do not let queued rotations resurrect a signed-out or replaced session.
                if (!_disposed && _session.HasAuthToken && cookies.Zc0 == _session.GetCookie("z_c0") &&
                    cookies.Dc0 == _session.GetCookie("d_c0") && cookies.Xsrf == _session.GetCookie("_xsrf"))
                    await _store.SaveAsync(_session.ExportCookies()).ConfigureAwait(false);
            }
            finally { _cookieStoreGate.Release(); }
        }
        catch (Exception)
        {
            // Cookie rotation is best effort; failures must not fault an unobserved background task.
        }
    }

    private async Task SaveCookiesAsync(CancellationToken cancellationToken)
    {
        await _cookieStoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session.HasAuthToken)
                await _store.SaveAsync(_session.ExportCookies(), cancellationToken).ConfigureAwait(false);
        }
        finally { _cookieStoreGate.Release(); }
    }

    private async Task ClearStoredCookiesAsync(CancellationToken cancellationToken)
    {
        await _cookieStoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await _store.ClearAsync(cancellationToken).ConfigureAwait(false); }
        finally { _cookieStoreGate.Release(); }
    }

    private async Task InvalidateSessionAsync()
    {
        var notifyExpired = Interlocked.Exchange(ref _sessionInvalidated, 1) == 0;
        _session.ClearCookies();
        SetCurrentUser(null);
        try { await ClearStoredCookiesAsync(CancellationToken.None).ConfigureAwait(false); }
        finally
        {
            if (notifyExpired)
                SessionExpired?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplySessionCookies(ZhihuSessionCookies cookies)
    {
        Interlocked.Exchange(ref _sessionInvalidated, 0);
        _session.ApplyCookies(cookies);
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

    public void Dispose()
    {
        _disposed = true;
        _session.CookiesUpdated -= OnSessionCookiesUpdated;
        if (_session.SessionRefresher == RefreshSessionAsync)
            _session.SessionRefresher = null;
        _login?.Dispose();
        _passwordLogin?.Dispose();
    }
}
