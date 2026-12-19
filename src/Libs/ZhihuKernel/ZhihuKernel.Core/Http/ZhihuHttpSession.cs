using System.Net;
using System.Text;
using System.Text.Json;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Core.Http;

public sealed class ZhihuHttpSession : IDisposable
{
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";
    private static readonly Uri WebRoot = new("https://www.zhihu.com/");
    private readonly HttpClient _client;
    private readonly ZhihuZse96Signer _signer;
    public CookieContainer Cookies { get; }
    public bool HasAuthToken => !string.IsNullOrWhiteSpace(GetCookie("z_c0"));

    public ZhihuHttpSession() : this(new CookieContainer(), new ZhihuZse96Signer()) { }

    public ZhihuHttpSession(CookieContainer cookies, ZhihuZse96Signer signer, HttpMessageHandler? handler = null)
    {
        Cookies = cookies;
        _signer = signer;
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All
        });
    }

    public string GetCookie(string name) => Cookies.GetCookies(WebRoot)[name]?.Value ?? "";

    public ZhihuSessionCookies ExportCookies()
    {
        var extra = Cookies.GetCookies(WebRoot).Cast<Cookie>()
            .Where(c => c.Name is not ("z_c0" or "d_c0" or "_xsrf"))
            .GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        return new(GetCookie("z_c0"), GetCookie("d_c0"), GetCookie("_xsrf"), extra);
    }

    public void ApplyCookies(ZhihuSessionCookies cookies)
    {
        ClearCookies();
        AddCookie("z_c0", cookies.Zc0);
        AddCookie("d_c0", cookies.Dc0);
        AddCookie("_xsrf", cookies.Xsrf);
        if (cookies.Extra is not null)
            foreach (var pair in cookies.Extra)
                AddCookie(pair.Key, pair.Value);
    }

    public void AddCookie(string name, string value)
    {
        if (!string.IsNullOrEmpty(value))
            Cookies.Add(new Cookie(name, value, "/", ".zhihu.com") { Secure = true });
    }

    public void ClearCookies()
    {
        foreach (Cookie cookie in Cookies.GetAllCookies())
            cookie.Expired = true;
    }

    public async Task<JsonElement> GetJsonAsync(string url, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null) =>
        ParseJson(await SendAsync(HttpMethod.Get, url, null, null, headers, cancellationToken).ConfigureAwait(false));

    public Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null) =>
        SendAsync(HttpMethod.Get, url, null, null, headers, cancellationToken);

    public async Task<JsonElement> PostJsonAsync(string url, object? payload, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null) =>
        ParseJson(await SendAsync(HttpMethod.Post, url, JsonSerializer.Serialize(payload),
            "application/json", headers, cancellationToken).ConfigureAwait(false));

    public async Task<JsonElement> PostFormAsync(string url, IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var content = new FormUrlEncodedContent(fields);
        var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseJson(await SendAsync(HttpMethod.Post, url, body,
            "application/x-www-form-urlencoded", headers, cancellationToken).ConfigureAwait(false));
    }

    public async Task DeleteAsync(string url, CancellationToken cancellationToken = default) =>
        _ = await SendAsync(HttpMethod.Delete, url, null, null, null, cancellationToken).ConfigureAwait(false);

    private async Task<string> SendAsync(HttpMethod method, string url, string? body, string? contentType,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        var uri = new Uri(WebRoot, url);
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".zhihu.com", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Only HTTPS Zhihu endpoints are supported.", nameof(url));
        var webApi = uri.Host == "www.zhihu.com" &&
            (uri.AbsolutePath.StartsWith("/api/v4/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/api/v3/", StringComparison.Ordinal));
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN");
                request.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"145\", \"Google Chrome\";v=\"145\", \"Not_A Brand\";v=\"99\"");
                request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
                request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
                request.Headers.Referrer = WebRoot;
                var xsrf = GetCookie("_xsrf");
                if (xsrf.Length > 0)
                    request.Headers.TryAddWithoutValidation("x-xsrftoken", xsrf.Trim('"'));
                if (headers is not null)
                    foreach (var pair in headers)
                    {
                        request.Headers.Remove(pair.Key);
                        request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                    }
                if (body is not null)
                    request.Content = new StringContent(body, Encoding.UTF8, contentType!);
                if (attempt == 1)
                {
                    request.Headers.Remove("x-zse-93");
                    request.Headers.TryAddWithoutValidation("x-zse-93", ZhihuZse96Signer.Zse93);
                    request.Headers.TryAddWithoutValidation("x-zse-96", _signer.SignUrl(uri.AbsoluteUri, GetCookie("d_c0"), body));
                }
                using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var (code, message, hasError) = ReadError(text);
                var safeRejection = code == 10003 ||
                    (method == HttpMethod.Get && message.Contains("请求参数异常", StringComparison.Ordinal));
                if (attempt == 0 && webApi && response.StatusCode == HttpStatusCode.Forbidden && safeRejection)
                    continue;
                var challenged = response.RequestMessage?.RequestUri?.AbsolutePath.Contains("/account/unhuman", StringComparison.Ordinal) == true ||
                    response.Headers.Location?.ToString().Contains("/account/unhuman", StringComparison.Ordinal) == true ||
                    ((!response.IsSuccessStatusCode || hasError) && text.Contains("/account/unhuman", StringComparison.Ordinal));
                if (!response.IsSuccessStatusCode || hasError || challenged)
                    throw MapError((int)response.StatusCode, code, message, challenged);
                return text;
            }
            throw new InvalidOperationException("The signature retry was exhausted.");
        }
        catch (HttpRequestException ex)
        {
            throw new ZhihuApiException(ZhihuErrorKind.Network, "无法连接知乎，请检查网络连接。", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ZhihuApiException(ZhihuErrorKind.Network, "知乎请求超时。", innerException: ex);
        }
    }

    private static JsonElement ParseJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ZhihuApiException(ZhihuErrorKind.ParseError, "知乎返回了无法解析的数据。", innerException: ex);
        }
    }

    private static (int? Code, string Message, bool HasError) ReadError(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "", false);
            var hasError = root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            var source = hasError && error.ValueKind == JsonValueKind.Object ? error : root;
            int? code = null;
            if (source.TryGetProperty("code", out var value) && int.TryParse(value.ToString(), out var number))
                code = number;
            var message = source.TryGetProperty("message", out var msg) ? msg.ToString() : "";
            return (code, message, hasError || code is 10003 or 40352 or 40362 or 401 or 404);
        }
        catch (JsonException) { return (null, "", false); }
    }

    private static ZhihuApiException MapError(int status, int? code, string message, bool challenged)
    {
        var kind = challenged || code == 40352 ? ZhihuErrorKind.RiskControlChallenge
            : code == 40362 || status == 429 ? ZhihuErrorKind.RateOrAnomalyLimited
            : status == 401 || code == 401 ? ZhihuErrorKind.Unauthorized
            : status == 404 || code == 404 ? ZhihuErrorKind.NotFound
            : code == 10003 || message.Contains("请求参数异常", StringComparison.Ordinal) ? ZhihuErrorKind.SignatureRequired
            : ZhihuErrorKind.Unknown;
        if (string.IsNullOrWhiteSpace(message))
            message = kind == ZhihuErrorKind.RiskControlChallenge
                ? "知乎要求安全验证，请在浏览器完成验证后导入 Cookie。"
                : $"知乎请求失败（HTTP {status}）。";
        return new ZhihuApiException(kind, message, status, code);
    }

    public void Dispose() => _client.Dispose();
}
