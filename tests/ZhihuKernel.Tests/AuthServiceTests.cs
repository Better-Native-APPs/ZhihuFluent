using System.Net;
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
        Assert.Equal("3_2.0", request.Headers["x-zse-83"]);
        Assert.Equal("fetch", request.Headers["x-requested-with"]);
        Assert.Equal("https://www.zhihu.com/signin", request.Headers["Referer"]);
        Assert.Equal("https://www.zhihu.com", request.Headers["Origin"]);
        var fields = request.FormFields;
        Assert.Equal(11, fields.Count);
        Assert.Equal("c3cef7c66a1843f8b3a9e6a1e3160e20", fields["client_id"]);
        Assert.Equal("password", fields["grant_type"]);
        Assert.Equal("com.zhihu.web", fields["source"]);
        Assert.InRange(long.Parse(fields["timestamp"]), before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.Matches("^[0-9a-f]{40}$", fields["signature"]);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes("d1b964811afb40118a12068ff74a12f4"));
        var expectedSignature = Convert.ToHexString(hmac.ComputeHash(
            Encoding.UTF8.GetBytes(fields["grant_type"] + fields["client_id"] + fields["source"] + fields["timestamp"]))).ToLowerInvariant();
        Assert.Equal(expectedSignature, fields["signature"]);
        Assert.Equal(expectedUsername, fields["username"]);
        Assert.Equal("test-password", fields["password"]);
        Assert.Equal("", fields["captcha"]);
        Assert.Equal("en", fields["lang"]);
        Assert.Equal("", fields["utm_source"]);
        Assert.Equal("homepage", fields["ref_source"]);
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
        await auth.SignInWithPasswordAsync("anonymous", "test-password", " abCD ");

        Assert.Equal(6, loginHandler.Requests.Count);
        Assert.Equal(HttpMethod.Put, loginHandler.Requests[3].Method);
        Assert.Equal("/api/v3/oauth/captcha?lang=en", loginHandler.Requests[3].Uri.PathAndQuery);
        Assert.Equal("application/json", loginHandler.Requests[3].ContentType);
        Assert.Equal(HttpMethod.Post, loginHandler.Requests[4].Method);
        Assert.Equal("/api/v3/oauth/captcha?lang=en", loginHandler.Requests[4].Uri.PathAndQuery);
        Assert.Single(loginHandler.Requests[4].FormFields);
        Assert.Equal("abCD", loginHandler.Requests[4].FormFields["input_text"]);
        Assert.Equal(" abCD ", loginHandler.Requests[5].FormFields["captcha"]);
        Assert.Equal("cookie-token", session.GetCookie("z_c0"));
    }

    [Fact]
    public async Task CaptchaImageIsNullWhenNoGraphicalCaptchaIsRequired()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, SignInResponse(), UdidResponse(),
            TestHttpHandler.Response(200, """{"show_captcha":false}"""));
        using var session = new ZhihuHttpSession();
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore(), () => CreateSession(cookies, handler));
        Assert.Null(await auth.GetSignInCaptchaImageAsync());
        Assert.Equal(3, handler.Requests.Count);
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

    private static ZhihuHttpSession CreateSession(CookieContainer cookies, HttpMessageHandler handler) =>
        new(cookies, new ZhihuZse96Signer(), handler);

    private static HttpResponseMessage SignInResponse() =>
        TestHttpHandler.Response(200, "<html><title>安全验证</title></html>", "text/html", "_xsrf=csrf; Path=/; Secure");

    private static HttpResponseMessage UdidResponse() =>
        TestHttpHandler.Response(200, "29OYnK5cYx2PTiJzJyB8bIMzlpB0TJuUo9Q=", "text/plain", "d_c0=device; Path=/; Secure");

    private sealed class MemoryCookieStore : IZhihuCookieStore
    {
        internal ZhihuSessionCookies? Saved { get; private set; }
        public Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
        {
            Saved = cookies;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            Saved = null;
            return Task.CompletedTask;
        }
    }

    private sealed class NetworkFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Simulated network failure.");
    }
}
