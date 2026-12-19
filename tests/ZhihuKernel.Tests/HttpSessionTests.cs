using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Signing;
using Microsoft.Extensions.DependencyInjection;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Tests;

public sealed class HttpSessionTests
{
    [Fact]
    public async Task WebGetSignsOnlyAfterExplicitRejection()
    {
        var handler = new RecordingHandler(
            Response(403, """{"error":{"code":10003,"message":"请求参数异常"}}"""), Response(200, """{"id":"1"}"""));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("", "device", "csrf"));
        var result = await session.GetJsonAsync("/api/v4/me");
        Assert.Equal("1", result.GetProperty("id").GetString());
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(handler.Requests[0].Headers.ContainsKey("x-zse-96"));
        Assert.Equal(ZhihuZse96Signer.Zse93, handler.Requests[1].Headers["x-zse-93"]);
        Assert.Equal(new ZhihuZse96Signer().SignUrl("/api/v4/me", "device"), handler.Requests[1].Headers["x-zse-96"]);
        Assert.Equal("csrf", handler.Requests[0].Headers["x-xsrftoken"]);
        Assert.Contains("Chrome/131.0.0.0", handler.Requests[0].Headers["User-Agent"]);
        Assert.Contains("\"Chromium\";v=\"131\"", handler.Requests[0].Headers["sec-ch-ua"]);
        Assert.Contains("\"Google Chrome\";v=\"131\"", handler.Requests[0].Headers["sec-ch-ua"]);
        Assert.Equal("?0", handler.Requests[0].Headers["sec-ch-ua-mobile"]);
        Assert.Equal("\"Windows\"", handler.Requests[0].Headers["sec-ch-ua-platform"]);
        Assert.Equal("zh-CN,zh;q=0.9,en;q=0.8", handler.Requests[0].Headers["Accept-Language"].Replace(" ", ""));
    }

    [Theory]
    [InlineData("/api/v4/answers/1")]
    [InlineData("/api/v4/recommend_feeds")]
    [InlineData("/api/v4/search_v3")]
    public async Task AuthenticatedWebGetSignsTheFirstAttempt(string url)
    {
        var handler = new RecordingHandler(Response(200, "{}"));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));
        await session.GetJsonAsync(url);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(ZhihuZse96Signer.Zse93, request.Headers["x-zse-93"]);
        Assert.Equal(new ZhihuZse96Signer().SignUrl(url, "device"), request.Headers["x-zse-96"]);
        Assert.Equal(ZhihuClientConstants.DefaultUserAgent, ZhihuHttpSession.UserAgent);
    }

    [Fact]
    public async Task AuthenticatedPostSignsFirstWhenExplicitlyRequested()
    {
        var handler = new RecordingHandler(Response(200, "{}"));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));
        await session.PostJsonAsync("/api/v4/answers/1/voters", new { type = "up" }, signFirst: true);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(new ZhihuZse96Signer().SignUrl("/api/v4/answers/1/voters", "device", request.Body),
            request.Headers["x-zse-96"]);
    }

    [Fact]
    public async Task AppChannelDoesNotAttachOrRetryWebSignature()
    {
        var handler = new RecordingHandler(Response(403, """{"error":{"code":10003}}"""));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("https://api.zhihu.com/topstory/recommend"));
        var request = Assert.Single(handler.Requests);
        Assert.False(request.Headers.ContainsKey("x-zse-93"));
        Assert.False(request.Headers.ContainsKey("x-zse-96"));
        Assert.False(request.Headers.ContainsKey("sec-ch-ua"));
        Assert.False(request.Headers.ContainsKey("sec-ch-ua-mobile"));
        Assert.False(request.Headers.ContainsKey("sec-ch-ua-platform"));
    }

    [Fact]
    public async Task PostRetriesExplicitUnsignedRejectionWithIdenticalBody()
    {
        var handler = new RecordingHandler(Response(403, """{"error":{"code":10003}}"""), Response(200, "{}"));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("", "ABC|123", ""));
        await session.PostJsonAsync("/api/v4/answers/987654/voters", new { type = "up" });
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("""{"type":"up"}""", handler.Requests[0].Body);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.Equal("2.0_ZkHtlxpMIijee57aYKk1u9+k9o1d+W8lN9dyeSQTpoV3fmgSOMQhjAQNZG/8rQ7N",
            handler.Requests[1].Headers["x-zse-96"]);
    }

    [Theory]
    [InlineData(403, """{"error":{"message":"请求参数异常"}}""")]
    [InlineData(500, """{"error":{"code":10003}}""")]
    [InlineData(502, "{}")]
    public async Task WritesDoNotRetryAmbiguousFailures(int status, string body)
    {
        var handler = new RecordingHandler(Response(status, body));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.PostJsonAsync("/api/v4/answers/1/voters", new { type = "up" }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DeleteDoesNotRetryMessageOnlyRejection()
    {
        var handler = new RecordingHandler(Response(403, """{"error":{"message":"请求参数异常"}}"""));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.DeleteAsync("/api/v4/members/member/followers"));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(401, "{}", ZhihuErrorKind.Unauthorized)]
    [InlineData(404, "{}", ZhihuErrorKind.NotFound)]
    [InlineData(403, """{"error":{"code":40352}}""", ZhihuErrorKind.RiskControlChallenge)]
    [InlineData(200, """{"error":{"code":40362}}""", ZhihuErrorKind.RateOrAnomalyLimited)]
    [InlineData(403, """{"error":{"message":"https://www.zhihu.com/account/unhuman"}}""", ZhihuErrorKind.RiskControlChallenge)]
    [InlineData(429, "{}", ZhihuErrorKind.RateOrAnomalyLimited)]
    public async Task MapsApiErrors(int status, string body, ZhihuErrorKind expected)
    {
        var handler = new RecordingHandler(Response(status, body));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(expected, error.Kind);
        Assert.Equal(status, error.HttpStatusCode);
    }

    [Fact]
    public async Task PostStringPreservesPlainTextResponse()
    {
        const string udid = "29OYnK5cYx2PTiJzJyB8bIMzlpB0TJuUo9Q=";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, udid, "text/plain"));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        Assert.Equal(udid, await session.PostStringAsync("/udid", "{}", "application/json"));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("{}", request.Body);
        Assert.Equal("application/json", request.ContentType);
    }

    [Fact]
    public async Task AnonymousWebApiDoesNotBootstrapCookiesImplicitly()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(200, """{"data":[]}"""),
            TestHttpHandler.Response(200, """{"data":[]}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        await session.GetJsonAsync("/api/v4/search_v3");
        await session.GetJsonAsync("/api/v4/search_v3");
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("/api/v4/search_v3", request.Uri.AbsolutePath);
            Assert.False(request.Headers.ContainsKey("x-zse-96"));
        });
        Assert.Equal("", session.GetCookie("d_c0"));
    }

    [Fact]
    public async Task AnonymousCookiesCanBeBootstrappedExplicitly()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(200, "<title>安全验证</title>", "text/html", "_xsrf=csrf; Path=/; Secure"),
            TestHttpHandler.Response(200, "plain-text-device", "text/plain", "d_c0=device; Path=/; Secure"));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        await session.EnsureAnonymousCookiesAsync();
        await session.EnsureAnonymousCookiesAsync();
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/signin", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/udid", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("csrf", session.GetCookie("_xsrf"));
        Assert.Equal("device", session.GetCookie("d_c0"));
    }

    [Fact]
    public async Task AnonymousCookieInitializationIgnoresNonFatalApiErrors()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(503, "{}"),
            TestHttpHandler.Response(503, "{}"), TestHttpHandler.Response(200, """{"data":[]}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        await session.EnsureAnonymousCookiesAsync();
        await session.GetJsonAsync("/api/v4/search_v3");
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(403)]
    public async Task RiskChallengePreservesRedirectWithoutRetry(int status)
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual&next=%2Fsignin";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(status,
            JsonSerializer.Serialize(new { error = new { code = 40352, message = "请求参数异常", redirect } })));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(ZhihuErrorKind.RiskControlChallenge, error.Kind);
        Assert.Equal(40352, error.ZhihuErrorCode);
        Assert.Equal(redirect, error.RedirectUrl);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task VerificationRedirectIsPreservedEvenWithSignatureErrorCode()
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(403,
            JsonSerializer.Serialize(new { error = new { code = 10003, redirect } })));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(ZhihuErrorKind.RiskControlChallenge, error.Kind);
        Assert.Equal(redirect, error.RedirectUrl);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AnonymousCookieInitializationSurfacesManualVerification()
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(403,
            JsonSerializer.Serialize(new { error = new { code = 40352, redirect } })));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.EnsureAnonymousCookiesAsync());
        Assert.Equal(redirect, error.RedirectUrl);
        Assert.DoesNotContain("Cookie", error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task HttpVerificationLocationIsExposed()
    {
        const string redirect = "https://www.zhihu.com/account/unhuman?token=manual";
        var response = TestHttpHandler.Response(302, "");
        response.Headers.Location = new Uri(redirect);
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, response);
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(ZhihuErrorKind.RiskControlChallenge, error.Kind);
        Assert.Equal(redirect, error.RedirectUrl);
    }

    [Fact]
    public async Task SuccessfulRefreshRetriesOnlyOnce()
    {
        var handler = new RecordingHandler(Response(401, "{}"), Response(401, "{}"));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));
        var refreshes = 0;
        session.SessionRefresher = _ =>
        {
            refreshes++;
            return Task.FromResult(true);
        };
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(1, refreshes);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RefreshInternalPostDoesNotInvokeRefresher()
    {
        var handler = new RecordingHandler(Response(401, "{}"));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
        session.AddCookie("z_c0", "session");
        session.SessionRefresher = _ => throw new InvalidOperationException("Refresh recursion.");
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.PostStringAsync("/api/v3/oauth/sign_in",
            "encrypted", "application/x-www-form-urlencoded;charset=UTF-8", allowRefresh: false));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnchangedOrAnonymousCookiesDoNotRaiseRotationEvent()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, Response(200, "{}"),
            TestHttpHandler.Response(200, "{}", "application/json", "d_c0=anonymous-device; Path=/; Secure"));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        var updates = 0;
        session.CookiesUpdated += _ => updates++;
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));
        await session.GetJsonAsync("/api/v4/me");
        session.ClearCookies();
        await session.GetJsonAsync("/api/v4/search_v3");
        Assert.Equal(0, updates);
    }

    [Fact]
    public void DependencyInjectionResolvesSharedSdk()
    {
        using var provider = new ServiceCollection().AddZhihuKernel().BuildServiceProvider();
        var client = provider.GetRequiredService<IZhihuClient>();
        Assert.Same(provider.GetRequiredService<IZhihuAuthService>(), client.Auth);
        Assert.Same(provider.GetRequiredService<IZhihuDocumentParser>(), client.DocumentParser);
        Assert.NotNull(client.Feed);
        Assert.NotNull(client.Hot);
        Assert.NotNull(client.Content);
        Assert.NotNull(client.Comments);
        Assert.NotNull(client.Search);
        Assert.NotNull(client.Collections);
        Assert.NotNull(client.Notifications);
    }

    private static HttpResponseMessage Response(int status, string body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record RequestSnapshot(Dictionary<string, string> Headers, string? Body);

    private sealed class RecordingHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        internal List<RequestSnapshot> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RequestSnapshot(request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return _responses.Dequeue();
        }
    }
}
