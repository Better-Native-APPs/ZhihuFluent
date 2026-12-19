using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Auth;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Signing;
using ZhihuKernel.Core.Storage;

namespace ZhihuKernel.Tests;

public sealed class AuthServiceTests
{
    private const string QrResponse = """{"token":"qr-token","link":"https://www.zhihu.com/account/scan/login/qr-token"}""";
    private const string MeResponse = """{"id":"user-id","url_token":"anonymous","name":"匿名用户"}""";

    [Theory]
    [InlineData(200, "{}")]
    [InlineData(403, """{"error":{"code":40362}}""")]
    [InlineData(200, "not-json")]
    public async Task CreateQrUsesPlainTextUdidAndJsonBody(int captchaStatus, string captchaResponse)
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(captchaStatus, captchaResponse), TestHttpHandler.Response(200, QrResponse));
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(), () => CreateSession(cookies, handler));

        var qr = await auth.CreateQrLoginAsync();

        Assert.Equal("qr-token", qr.Token);
        Assert.Equal("https://www.zhihu.com/account/scan/login/qr-token", qr.LoginLink);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/signin", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("/udid", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("{}", handler.Requests[1].Body);
        Assert.Equal("application/json", handler.Requests[1].ContentType);
        Assert.Equal("/api/v3/oauth/captcha/v2?type=captcha_sign_in", handler.Requests[2].Uri.PathAndQuery);
        var request = handler.Requests[3];
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/v3/account/api/login/qrcode", request.Uri.AbsolutePath);
        Assert.Equal("{}", request.Body);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal("https://www.zhihu.com", request.Headers["Origin"]);
        Assert.Equal("https://www.zhihu.com/signin", request.Headers["Referer"]);
        Assert.Equal("fetch", request.Headers["x-requested-with"]);
        Assert.Equal("csrf", request.Headers["x-xsrftoken"]);
        Assert.Equal("device", cookies.GetCookies(new Uri("https://www.zhihu.com/"))["d_c0"]?.Value);
    }

    [Fact]
    public async Task CreateQrSurfacesSignInNetworkFailure()
    {
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(),
            () => CreateSession(new CookieContainer(), new NetworkFailureHandler()));
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => auth.CreateQrLoginAsync());
        Assert.Equal(ZhihuErrorKind.Network, error.Kind);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(403)]
    public async Task PollQrReturnsManualVerificationRedirect(int status)
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual&next=%2Fsignin";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, "{}"), TestHttpHandler.Response(200, QrResponse),
            TestHttpHandler.Response(status, JsonSerializer.Serialize(new { error = new { code = 40352, redirect } })));
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(), () => CreateSession(cookies, handler));

        var result = await auth.PollQrLoginAsync(await auth.CreateQrLoginAsync());

        Assert.Equal(QrScanStatus.RiskBlocked, result.Status);
        Assert.Equal(redirect, result.RedirectUrl);
        Assert.Equal("知乎要求进行安全验证（40352），请手动在浏览器完成验证后再试。", result.Message);
        Assert.DoesNotContain("Cookie", result.Message!);
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Theory]
    [InlineData("10000000000", "+8610000000000")]
    [InlineData("+8610000000000", "+8610000000000")]
    [InlineData("anonymous", "anonymous")]
    public async Task PasswordLoginSendsValidOAuthFormAndCompletesLogin(string username, string expectedUsername)
    {
        var loginCookies = new CookieContainer();
        var loginHandler = new TestHttpHandler(loginCookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, """{"access_token":"auth-token"}"""));
        var sessionCookies = new CookieContainer();
        var sessionHandler = new TestHttpHandler(sessionCookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(sessionCookies, sessionHandler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store, () => CreateSession(loginCookies, loginHandler));
        var notifications = new List<ZhihuUser?>();
        auth.AuthStateChanged += (_, user) => notifications.Add(user);
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var user = await auth.SignInWithPasswordAsync(username, "test-password");

        var request = loginHandler.Requests[2];
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/v3/oauth/sign_in", request.Uri.AbsolutePath);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
        Assert.Equal("101_3_3.0", request.Headers["x-zse-93"]);
        Assert.StartsWith("2.0_", request.Headers["x-zse-96"]);
        Assert.Equal("3_3.0", request.Headers["x-zse-83"]);
        Assert.Equal("fetch", request.Headers["x-requested-with"]);
        Assert.Equal("https://www.zhihu.com/signin", request.Headers["Referer"]);
        Assert.Equal("https://www.zhihu.com", request.Headers["Origin"]);
        await AssertEncryptedOAuthFormAsync(request, "password", before, new Dictionary<string, string>
        {
            ["username"] = expectedUsername,
            ["password"] = "test-password",
            ["captcha"] = "",
            ["lang"] = "en",
            ["utm_source"] = "",
            ["ref_source"] = "homepage"
        });
        Assert.Equal("user-id", user.Id);
        Assert.Same(user, auth.CurrentUser);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("auth-token", session.GetCookie("z_c0"));
        Assert.Equal("device", store.Saved?.Dc0);
        Assert.Equal("csrf", store.Saved?.Xsrf);
        Assert.Equal("auth-token", store.Saved?.Zc0);
        Assert.Equal("/api/v4/me", Assert.Single(sessionHandler.Requests).Uri.AbsolutePath);
        Assert.Same(user, notifications.Last());
    }

    [Fact]
    public async Task HumanCaptchaImageAndInputReuseTheCleanPasswordSession()
    {
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2nWQAAAAASUVORK5CYII=");
        var loginCookies = new CookieContainer();
        var loginHandler = new TestHttpHandler(loginCookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, """{"show_captcha":true}"""),
            TestHttpHandler.Response(200, JsonSerializer.Serialize(new { img_base64 = Convert.ToBase64String(png) })),
            TestHttpHandler.Response(200, """{"success":true}"""),
            TestHttpHandler.Response(200, "{}", "application/json", "z_c0=cookie-token; Path=/; Secure"));
        var sessionCookies = new CookieContainer();
        var sessionHandler = new TestHttpHandler(sessionCookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(sessionCookies, sessionHandler);
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(), () => CreateSession(loginCookies, loginHandler));

        Assert.Equal(png, await auth.GetSignInCaptchaImageAsync());
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await auth.SignInWithPasswordAsync("anonymous", "test-password", " abCD ");

        Assert.Equal(6, loginHandler.Requests.Count);
        Assert.Equal(HttpMethod.Put, loginHandler.Requests[3].Method);
        Assert.Equal("/api/v3/oauth/captcha?lang=en", loginHandler.Requests[3].Uri.PathAndQuery);
        Assert.Equal("application/json", loginHandler.Requests[3].ContentType);
        Assert.Equal(HttpMethod.Post, loginHandler.Requests[4].Method);
        Assert.Equal("/api/v3/oauth/captcha?lang=en", loginHandler.Requests[4].Uri.PathAndQuery);
        Assert.Single(loginHandler.Requests[4].FormFields);
        Assert.Equal("abCD", loginHandler.Requests[4].FormFields["input_text"]);
        await AssertEncryptedOAuthFormAsync(loginHandler.Requests[5], "password", before, new Dictionary<string, string>
        {
            ["username"] = "anonymous",
            ["password"] = "test-password",
            ["captcha"] = " abCD ",
            ["lang"] = "en",
            ["utm_source"] = "",
            ["ref_source"] = "homepage"
        });
        Assert.Equal("cookie-token", session.GetCookie("z_c0"));
    }

    [Fact]
    public async Task CaptchaImageIsNullWhenNoGraphicalCaptchaIsRequired()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, """{"show_captcha":false}"""),
            TestHttpHandler.Response(200, """{}"""));
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(), () => CreateSession(cookies, handler));
        Assert.Null(await auth.GetSignInCaptchaImageAsync());
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(HttpMethod.Put, handler.Requests[3].Method);
        Assert.Equal("/api/v3/oauth/captcha?lang=en", handler.Requests[3].Uri.PathAndQuery);
    }

    [Fact]
    public async Task PasswordLoginSurfacesManualVerificationWithoutSaving()
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(403, JsonSerializer.Serialize(new { error = new { code = 40352, redirect } })));
        using var session = new ZhihuHttpSession();
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store, () => CreateSession(cookies, handler));
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => auth.SignInWithPasswordAsync("anonymous", "test-password"));
        Assert.Equal(ZhihuErrorKind.RiskControlChallenge, error.Kind);
        Assert.Equal(redirect, error.RedirectUrl);
        Assert.DoesNotContain("Cookie", error.Message);
        Assert.False(auth.IsAuthenticated);
        Assert.Null(store.Saved);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData("", "test-password")]
    [InlineData(" ", "test-password")]
    [InlineData("anonymous", "")]
    [InlineData("anonymous", " ")]
    public async Task PasswordLoginRejectsEmptyCredentials(string username, string password)
    {
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(),
            () => throw new InvalidOperationException("An HTTP session must not be created for empty credentials."));
        await Assert.ThrowsAsync<ArgumentException>(() => auth.SignInWithPasswordAsync(username, password));
    }

    [Fact]
    public async Task SmsSendAndSignInPostsEncryptedFormAndSavesValidatedUser()
    {
        var loginCookies = new CookieContainer();
        var loginHandler = new TestHttpHandler(loginCookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, """{"success":true}"""),
            TestHttpHandler.Response(200, """{"access_token":"sms-token"}"""));
        var mainCookies = new CookieContainer();
        var mainHandler = new TestHttpHandler(mainCookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(mainCookies, mainHandler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store, () => CreateSession(loginCookies, loginHandler));

        await auth.SendSmsCodeAsync("13800138000");
        var user = await auth.SignInWithSmsAsync("13800138000", "123456");

        Assert.Equal("user-id", user.Id);
        Assert.Equal("sms-token", store.Saved?.Zc0);
        Assert.Equal("/api/v3/oauth/sms/digits", loginHandler.Requests[2].Uri.AbsolutePath);
        Assert.Equal("3_3.0", loginHandler.Requests[2].Headers["x-zse-83"]);
        Assert.Equal("/api/v3/oauth/sign_in", loginHandler.Requests[3].Uri.AbsolutePath);
        Assert.Equal("3_3.0", loginHandler.Requests[3].Headers["x-zse-83"]);
        Assert.Single(mainHandler.Requests);
        Assert.Equal("/api/v4/me", mainHandler.Requests[0].Uri.AbsolutePath);
    }

    [Theory]
    [InlineData("", "123456")]
    [InlineData("13800138000", "")]
    public async Task SmsSignInRejectsEmptyInput(string phone, string code)
    {
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(),
            () => throw new InvalidOperationException("An HTTP session must not be created for empty SMS input."));
        await Assert.ThrowsAsync<ArgumentException>(() => auth.SignInWithSmsAsync(phone, code));
    }

    [Fact]
    public async Task PreLoginClearanceCookiesAreSeededIntoQrSessionAndExtractJsonCookieObject()
    {
        var loginCookies = new CookieContainer();
        var loginHandler = new TestHttpHandler(loginCookies,
            TestHttpHandler.Response(200, """{"script":[]}"""),
            TestHttpHandler.Response(200, """{"token":"qr-tok","link":"https://www.zhihu.com/account/scan/login/qr-tok"}"""),
            TestHttpHandler.Response(200, """{"user_id":42,"cookie":{"z_c0":"cookie-map-zc0"}}"""));
        var mainCookies = new CookieContainer();
        var mainHandler = new TestHttpHandler(mainCookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(mainCookies, mainHandler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store, () => CreateSession(loginCookies, loginHandler));

        auth.ApplyPreLoginCookies("d_c0=pre-device; _xsrf=pre-csrf; BEC=clearance,token; captcha_ticket_v2=ticket; z_c0=ignored");
        var qr = await auth.CreateQrLoginAsync();
        var poll = await auth.PollQrLoginAsync(qr);

        Assert.Equal(QrScanStatus.Confirmed, poll.Status);
        Assert.Equal("cookie-map-zc0", store.Saved?.Zc0);
        Assert.Equal("pre-device", store.Saved?.Dc0);
        Assert.Equal("/api/v3/account/api/login/qrcode", loginHandler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("/api/v3/account/api/login/qrcode/qr-tok/scan_info", loginHandler.Requests[2].Uri.AbsolutePath);
    }

    [Fact]
    public async Task CompleteWebSignInToleratesCommaContainingExtraCookies()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);

        var user = await auth.CompleteWebSignInAsync("z_c0=web-token; d_c0=device; _xsrf=csrf; BEC=abc,def; Hm_lvt_1=1700000000,1700000001");

        Assert.Equal("user-id", user.Id);
        Assert.Equal("web-token", store.Saved?.Zc0);
    }

    [Fact]
    public async Task CompleteWebSignInRejectsMissingAuthTokenWithoutNetworkCalls()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies);
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);

        var error = await Assert.ThrowsAsync<ZhihuApiException>(() =>
            auth.CompleteWebSignInAsync("d_c0=device; _xsrf=csrf"));

        Assert.Equal(ZhihuErrorKind.Unauthorized, error.Kind);
        Assert.Equal("尚未检测到知乎登录凭证 (z_c0)。", error.Message);
        Assert.Empty(handler.Requests);
        Assert.Null(store.Saved);
    }

    [Theory]
    [InlineData("z_c0=web-token; d_c0=device; _xsrf=csrf", false)]
    [InlineData("z_c0=web-token", true)]
    public async Task CompleteWebSignInReplacesStaleCookiesAndSavesValidatedUser(string rawCookies, bool populate)
    {
        var cookies = new CookieContainer();
        var responses = new List<HttpResponseMessage>();
        if (populate)
            responses.Add(TestHttpHandler.Response(200, "<html></html>", "text/html",
                "d_c0=device; Path=/; Secure", "_xsrf=csrf; Path=/; Secure"));
        responses.Add(TestHttpHandler.Response(200, MeResponse));
        var handler = new TestHttpHandler(cookies, responses.ToArray());
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("stale", "stale-device", "stale-csrf",
            new Dictionary<string, string> { ["stale_extra"] = "stale" }));
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);
        var notifications = new List<ZhihuUser?>();
        auth.AuthStateChanged += (_, user) => notifications.Add(user);

        var user = await auth.CompleteWebSignInAsync(rawCookies);

        Assert.Equal("user-id", user.Id);
        Assert.Same(user, auth.CurrentUser);
        Assert.Same(user, notifications.Last());
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("web-token", store.Saved?.Zc0);
        Assert.Equal("device", store.Saved?.Dc0);
        Assert.Equal("csrf", store.Saved?.Xsrf);
        Assert.Equal("", session.GetCookie("stale_extra"));
        Assert.Equal(populate ? 2 : 1, handler.Requests.Count);
        Assert.Equal("/api/v4/me", handler.Requests.Last().Uri.AbsolutePath);
        Assert.StartsWith("2.0_", handler.Requests.Last().Headers["x-zse-96"]);
        if (populate)
            Assert.Equal("/", handler.Requests[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task CompleteWebSignInPersistsDpapiProtectedCookies()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(cookies, handler);
        var store = new DpapiZhihuCookieStore(Path.Combine(AppContext.BaseDirectory,
            "test-session-" + Guid.NewGuid().ToString("N") + ".dat"));
        using var auth = new ZhihuAuthService(session, store);
        try
        {
            await auth.CompleteWebSignInAsync("z_c0=web-token; d_c0=device; _xsrf=csrf");
            var persisted = await store.LoadAsync();
            Assert.Equal("web-token", persisted?.Zc0);
            Assert.Equal("device", persisted?.Dc0);
            Assert.Equal("csrf", persisted?.Xsrf);
        }
        finally
        {
            await store.ClearAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshSessionUsesEncryptedOAuthAndPersistsRotatedToken(bool accessTokenInBody)
    {
        var cookies = new CookieContainer();
        var oauthResponse = accessTokenInBody
            ? TestHttpHandler.Response(200, """{"access_token":"rotated-token"}""")
            : TestHttpHandler.Response(200, "{}", "application/json", "z_c0=rotated-token; Path=/; Secure");
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(200, """{"refresh_token":"refresh+token/value"}"""), oauthResponse);
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("expired-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        await store.SaveAsync(session.ExportCookies());
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.True(await auth.RefreshSessionAsync());

        Assert.Equal(2, handler.Requests.Count);
        var refresh = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, refresh.Method);
        Assert.Equal("/api/account/prod/token/refresh", refresh.Uri.AbsolutePath);
        Assert.Equal("", refresh.Body);
        Assert.Equal("application/x-www-form-urlencoded", refresh.ContentType);
        Assert.Equal("https://www.zhihu.com", refresh.Headers["Origin"]);
        Assert.Equal("https://www.zhihu.com/signin", refresh.Headers["Referer"]);
        Assert.Equal("fetch", refresh.Headers["x-requested-with"]);
        var oauth = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, oauth.Method);
        Assert.Equal("/api/v3/oauth/sign_in", oauth.Uri.AbsolutePath);
        Assert.Equal("3_3.0", oauth.Headers["x-zse-83"]);
        Assert.Equal("application/x-www-form-urlencoded", oauth.ContentType);
        await AssertEncryptedOAuthFormAsync(oauth, "refresh_token", before,
            new Dictionary<string, string> { ["refresh_token"] = "refresh+token/value" });
        Assert.Equal("rotated-token", session.GetCookie("z_c0"));
        Assert.Equal("rotated-token", store.Saved?.Zc0);
        Assert.Equal(0, expired);
    }

    [Fact]
    public async Task UnauthorizedApiGetRefreshesOnceAndRetriesWithRotatedCookie()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(401, "{}"),
            TestHttpHandler.Response(200, """{"refresh_token":"refresh-token"}"""),
            TestHttpHandler.Response(200, "{}", "application/json", "z_c0=rotated-token; Path=/; Secure"),
            TestHttpHandler.Response(200, """{"id":"answer-id"}"""));
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("expired-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);

        var result = await session.GetJsonAsync("/api/v4/answers/1");

        Assert.Equal("answer-id", result.GetProperty("id").GetString());
        Assert.Equal(new[] { "/api/v4/answers/1", "/api/account/prod/token/refresh",
            "/api/v3/oauth/sign_in", "/api/v4/answers/1" }, handler.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.Contains("z_c0=expired-token", handler.Requests[0].Headers["Cookie"]);
        Assert.Contains("z_c0=rotated-token", handler.Requests[3].Headers["Cookie"]);
        Assert.Equal("rotated-token", store.Saved?.Zc0);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(401, true)]
    [InlineData(403, true)]
    public async Task FailedRefreshInvalidatesCookiesStoreAndUserAndRaisesSessionExpired(int status, bool oauthFailure)
    {
        var cookies = new CookieContainer();
        var responses = new List<HttpResponseMessage> { TestHttpHandler.Response(200, MeResponse) };
        if (oauthFailure)
            responses.Add(TestHttpHandler.Response(200, """{"refresh_token":"refresh-token"}"""));
        responses.Add(TestHttpHandler.Response(status, "{}"));
        var handler = new TestHttpHandler(cookies, responses.ToArray());
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);
        await auth.CompleteWebSignInAsync("z_c0=expired-token; d_c0=device; _xsrf=csrf");
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        Assert.False(await auth.RefreshSessionAsync());

        Assert.False(session.HasAuthToken);
        Assert.Equal("", session.GetCookie("d_c0"));
        Assert.Null(store.Saved);
        Assert.Null(auth.CurrentUser);
        Assert.False(auth.IsAuthenticated);
        Assert.Equal(1, expired);
        Assert.Equal(oauthFailure ? 3 : 2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRefreshTokenInvalidatesSessionEvenWhenResponseDeletesAuthCookie(bool deletesAuthCookie)
    {
        var cookies = new CookieContainer();
        var response = deletesAuthCookie
            ? TestHttpHandler.Response(200, "{}", "application/json",
                "z_c0=deleted; Domain=.zhihu.com; Path=/; Max-Age=0; Secure")
            : TestHttpHandler.Response(200, "{}");
        var handler = new TestHttpHandler(cookies, response);
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("expired-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        await store.SaveAsync(session.ExportCookies());
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        Assert.False(await auth.RefreshSessionAsync());

        Assert.False(session.HasAuthToken);
        Assert.Null(store.Saved);
        Assert.Equal(1, expired);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RefreshWithoutAuthTokenMakesNoNetworkCalls()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies);
        using var session = CreateSession(cookies, handler);
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore());
        Assert.False(await auth.RefreshSessionAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TransientRefreshNetworkFailurePreservesSavedSession()
    {
        var cookies = new CookieContainer();
        using var session = CreateSession(cookies, new NetworkFailureHandler());
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        await store.SaveAsync(session.ExportCookies());
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        Assert.False(await auth.RefreshSessionAsync());

        Assert.Equal("saved-token", session.GetCookie("z_c0"));
        Assert.Equal("saved-token", store.Saved?.Zc0);
        Assert.Equal(0, expired);
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(503, false)]
    [InlineData(502, true)]
    public async Task TransientRefreshServerFailurePreservesSavedSession(int status, bool oauthFailure)
    {
        var cookies = new CookieContainer();
        var responses = new List<HttpResponseMessage>();
        if (oauthFailure)
            responses.Add(TestHttpHandler.Response(200, """{"refresh_token":"refresh-token"}"""));
        responses.Add(TestHttpHandler.Response(status, "{}"));
        var handler = new TestHttpHandler(cookies, responses.ToArray());
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        await store.SaveAsync(session.ExportCookies());
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        Assert.False(await auth.RefreshSessionAsync());

        Assert.Equal("saved-token", store.Saved?.Zc0);
        Assert.Equal("saved-token", session.GetCookie("z_c0"));
        Assert.Equal(0, expired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentRefreshCallsShareOneAttempt(bool succeeds)
    {
        var cookies = new CookieContainer();
        var handler = new CoordinatedRefreshHandler(cookies, succeeds);
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore());
        var first = auth.RefreshSessionAsync();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = auth.RefreshSessionAsync();
        var third = auth.RefreshSessionAsync();
        handler.Continue.SetResult();

        Assert.All(await Task.WhenAll(first, second, third), result => Assert.Equal(succeeds, result));
        Assert.Equal(1, handler.RefreshCalls);
        Assert.Equal(succeeds ? 1 : 0, handler.OAuthCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("d_c0=device; _xsrf=csrf")]
    public async Task RestoreWithoutSavedAuthTokenMakesNoNetworkCalls(string? rawCookies)
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies);
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        if (rawCookies is not null)
            await store.SaveAsync(ZhihuCookieParser.Parse(rawCookies));
        using var auth = new ZhihuAuthService(session, store);

        Assert.Null(await auth.TryRestoreSessionAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RestoreExpiredSessionRefreshesAndSavesValidatedUser()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(401, "{}"),
            TestHttpHandler.Response(200, """{"refresh_token":"refresh-token"}"""),
            TestHttpHandler.Response(200, """{"access_token":"rotated-token"}"""),
            TestHttpHandler.Response(200, MeResponse));
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        await store.SaveAsync(new ZhihuSessionCookies("expired-token", "device", "csrf"));
        using var auth = new ZhihuAuthService(session, store);

        var user = await auth.TryRestoreSessionAsync();

        Assert.Equal("user-id", user?.Id);
        Assert.Same(user, auth.CurrentUser);
        Assert.Equal("rotated-token", store.Saved?.Zc0);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("/api/v4/me", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/api/v4/me", handler.Requests[3].Uri.AbsolutePath);
    }

    [Fact]
    public async Task RestoreUnauthorizedSessionClearsSavedCookies()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(401, "{}"),
            TestHttpHandler.Response(403, "{}"));
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        await store.SaveAsync(new ZhihuSessionCookies("expired-token", "device", "csrf"));
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        Assert.Null(await auth.TryRestoreSessionAsync());

        Assert.False(session.HasAuthToken);
        Assert.Null(store.Saved);
        Assert.Null(auth.CurrentUser);
        Assert.Equal(1, expired);
    }

    [Fact]
    public async Task OfflineRestorePreservesSavedCookiesAndPropagatesNetworkFailure()
    {
        using var session = CreateSession(new CookieContainer(), new NetworkFailureHandler());
        var store = new MemoryCookieStore();
        await store.SaveAsync(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        using var auth = new ZhihuAuthService(session, store);

        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => auth.TryRestoreSessionAsync());

        Assert.Equal(ZhihuErrorKind.Network, error.Kind);
        Assert.Equal("saved-token", store.Saved?.Zc0);
        Assert.Equal("saved-token", session.GetCookie("z_c0"));
    }

    [Fact]
    public async Task RestoreTransientRefreshFailurePreservesSavedSession()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(401, "{}"),
            TestHttpHandler.Response(503, "{}"));
        using var session = CreateSession(cookies, handler);
        var store = new MemoryCookieStore();
        await store.SaveAsync(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        using var auth = new ZhihuAuthService(session, store);
        var expired = 0;
        auth.SessionExpired += (_, _) => expired++;

        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => auth.TryRestoreSessionAsync());

        Assert.Equal(503, error.HttpStatusCode);
        Assert.Equal("saved-token", store.Saved?.Zc0);
        Assert.Equal("saved-token", session.GetCookie("z_c0"));
        Assert.Equal(0, expired);
    }

    [Theory]
    [InlineData("z_c0", "rotated-token")]
    [InlineData("d_c0", "rotated-device")]
    [InlineData("_xsrf", "rotated-csrf")]
    public async Task NormalApiCookieRotationRaisesEventAndPersistsCookies(string cookieName, string value)
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, "{}", "application/json",
            $"{cookieName}={value}; Path=/; Secure"));
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        var store = new MemoryCookieStore();
        using var auth = new ZhihuAuthService(session, store);
        var updates = new List<ZhihuSessionCookies>();
        session.CookiesUpdated += updates.Add;

        await session.GetJsonAsync("/api/v4/recommend_feeds");
        await store.SaveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var update = Assert.Single(updates);
        Assert.Equal(session.GetCookie("z_c0"), update.Zc0);
        Assert.Equal(session.GetCookie("d_c0"), update.Dc0);
        Assert.Equal(session.GetCookie("_xsrf"), update.Xsrf);
        Assert.Equal(cookieName == "z_c0" ? value : "saved-token", store.Saved?.Zc0);
        Assert.Equal(cookieName == "d_c0" ? value : "device", store.Saved?.Dc0);
        Assert.Equal(cookieName == "_xsrf" ? value : "csrf", store.Saved?.Xsrf);
    }

    [Fact]
    public async Task RotationStoreFailureDoesNotFailNormalApiCall()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, "{}", "application/json",
            "z_c0=rotated-token; Path=/; Secure"));
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        var store = new FailingCookieStore();
        using var auth = new ZhihuAuthService(session, store);

        await session.GetJsonAsync("/api/v4/recommend_feeds");
        await store.SaveAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("rotated-token", session.GetCookie("z_c0"));
    }

    [Fact]
    public async Task ConcurrentRotationSavesAreSerializedAndCannotResurrectSignedOutSession()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(200, "{}", "application/json", "z_c0=first-token; Path=/; Secure"),
            TestHttpHandler.Response(200, "{}", "application/json", "z_c0=second-token; Path=/; Secure"));
        using var session = CreateSession(cookies, handler);
        session.ApplyCookies(new ZhihuSessionCookies("saved-token", "device", "csrf"));
        var store = new DelayedCookieStore();
        using var auth = new ZhihuAuthService(session, store);

        await session.GetJsonAsync("/api/v4/recommend_feeds");
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.GetJsonAsync("/api/v4/recommend_feeds");
        var signOut = auth.SignOutAsync();
        Assert.False(signOut.IsCompleted);
        store.Continue.SetResult();
        await signOut.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, store.SaveCalls);
        Assert.Null(store.Saved);
        Assert.False(session.HasAuthToken);
    }

    private static async Task AssertEncryptedOAuthFormAsync(TestHttpRequest request, string grantType,
        long earliestTimestamp, IReadOnlyDictionary<string, string> extraFields)
    {
        Assert.NotNull(request.Body);
        Assert.DoesNotContain("grant_type=", request.Body);
        var latestTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var signer = new ZhihuZse96Signer();
        for (var timestamp = earliestTimestamp; timestamp <= latestTimestamp; timestamp++)
        {
            var fields = new Dictionary<string, string>
            {
                ["client_id"] = "c3cef7c66a1843f8b3a9e6a1e3160e20",
                ["grant_type"] = grantType,
                ["timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture),
                ["source"] = "com.zhihu.web"
            };
            fields["signature"] = Convert.ToHexString(HMACSHA1.HashData(
                Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"),
                Encoding.UTF8.GetBytes(grantType + fields["client_id"] + fields["source"] + fields["timestamp"])))
                .ToLowerInvariant();
            foreach (var pair in extraFields)
                fields.Add(pair.Key, pair.Value);
            using var form = new FormUrlEncodedContent(fields);
            if (signer.EncryptPayload(await form.ReadAsStringAsync()) == request.Body)
                return;
        }
        Assert.Fail("The encrypted OAuth body did not match the expected form fields and HMAC signature.");
    }

    private static ZhihuHttpSession CreateSession(CookieContainer cookies, HttpMessageHandler handler) =>
        new(cookies, new ZhihuZse96Signer(), handler);

    private static HttpResponseMessage SignInResponse() =>
        TestHttpHandler.Response(200, "<html><title>安全验证</title></html>", "text/html", "_xsrf=csrf; Path=/; Secure");

    private static HttpResponseMessage UdidResponse() =>
        TestHttpHandler.Response(200, "29OYnK5cYx2PTiJzJyB8bIMzlpB0TJuUo9Q=", "text/plain", "d_c0=device; Path=/; Secure");

    private sealed class MemoryCookieStore : IZhihuCookieStore
    {
        internal ZhihuSessionCookies? Saved { get; private set; }
        internal TaskCompletionSource SaveCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
        {
            Saved = cookies;
            SaveCompleted.TrySetResult();
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            Saved = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingCookieStore : IZhihuCookieStore
    {
        internal TaskCompletionSource SaveAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ZhihuSessionCookies?>(null);
        public Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
        {
            SaveAttempted.TrySetResult();
            throw new IOException("Simulated cookie store failure.");
        }
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DelayedCookieStore : IZhihuCookieStore
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ZhihuSessionCookies? Saved { get; private set; }
        internal int SaveCalls { get; private set; }
        public Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public async Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            Started.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
            Saved = cookies;
        }
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            Saved = null;
            return Task.CompletedTask;
        }
    }

    private sealed class CoordinatedRefreshHandler(CookieContainer cookies, bool succeeds) : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int RefreshCalls { get; private set; }
        internal int OAuthCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/account/prod/token/refresh")
            {
                RefreshCalls++;
                Started.TrySetResult();
                await Continue.Task.WaitAsync(cancellationToken);
                return succeeds ? TestHttpHandler.Response(200, """{"refresh_token":"refresh-token"}""")
                    : TestHttpHandler.Response(503, "{}");
            }
            Assert.Equal("/api/v3/oauth/sign_in", request.RequestUri.AbsolutePath);
            OAuthCalls++;
            cookies.SetCookies(request.RequestUri, "z_c0=rotated-token; Path=/; Secure");
            return TestHttpHandler.Response(200, "{}");
        }
    }

    private sealed class NetworkFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Simulated network failure.");
    }
}
