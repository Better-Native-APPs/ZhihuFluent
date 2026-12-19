using System.Net;
using System.Text;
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
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));
        var result = await session.GetJsonAsync("/api/v4/me");
        Assert.Equal("1", result.GetProperty("id").GetString());
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(handler.Requests[0].Headers.ContainsKey("x-zse-96"));
        Assert.Equal(ZhihuZse96Signer.Zse93, handler.Requests[1].Headers["x-zse-93"]);
        Assert.Equal(new ZhihuZse96Signer().SignUrl("/api/v4/me", "device"), handler.Requests[1].Headers["x-zse-96"]);
        Assert.Equal("csrf", handler.Requests[0].Headers["x-xsrftoken"]);
        Assert.Contains("Chrome/145", handler.Requests[0].Headers["User-Agent"]);
        Assert.Equal("zh-CN", handler.Requests[0].Headers["Accept-Language"]);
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
        await Assert.ThrowsAsync<ZhihuApiException>(() => session.PostJsonAsync("/api/v4/answers/1/voters", new { type = "up" }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DeleteDoesNotRetryMessageOnlyRejection()
    {
        var handler = new RecordingHandler(Response(403, """{"error":{"message":"请求参数异常"}}"""));
        using var session = new ZhihuHttpSession(new CookieContainer(), new ZhihuZse96Signer(), handler);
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
        var error = await Assert.ThrowsAsync<ZhihuApiException>(() => session.GetJsonAsync("/api/v4/me"));
        Assert.Equal(expected, error.Kind);
        Assert.Equal(status, error.HttpStatusCode);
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
