using System.Net;
using System.Text;

namespace ZhihuKernel.Tests;

internal sealed record TestHttpRequest(
    HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string? Body, string? ContentType)
{
    internal Dictionary<string, string> FormFields => (Body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(formEntry => formEntry.Split('=', 2))
        .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair.Length > 1 ? pair[1] : ""));
}

internal sealed class TestHttpHandler(CookieContainer cookies, params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new(responses);
    internal List<TestHttpRequest> Requests { get; } = [];

    internal static HttpResponseMessage Response(int status, string body, string contentType = "application/json",
        params string[] setCookies)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType)
        };
        if (setCookies.Length > 0)
            response.Headers.TryAddWithoutValidation("Set-Cookie", setCookies);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        headers["Cookie"] = cookies.GetCookieHeader(request.RequestUri!);
        Requests.Add(new TestHttpRequest(request.Method, request.RequestUri!,
            headers,
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Content?.Headers.ContentType?.MediaType));
        var response = _responses.Dequeue();
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
                cookies.SetCookies(request.RequestUri!, value);
        return response;
    }
}
