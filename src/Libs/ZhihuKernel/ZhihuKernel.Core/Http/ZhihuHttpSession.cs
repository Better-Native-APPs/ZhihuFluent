using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Core.Http;

public sealed class ZhihuHttpSession : IDisposable
{
    public const string UserAgent = ZhihuClientConstants.DefaultUserAgent;
    private static readonly Uri WebRoot = new("https://www.zhihu.com/");
    private readonly HttpClient _client;
    private readonly ZhihuZse96Signer _signer;
    private readonly SemaphoreSlim _anonymousCookieGate = new(1, 1);
    public CookieContainer Cookies { get; }
    public bool HasAuthToken => !string.IsNullOrWhiteSpace(GetCookie("z_c0"));
    public event Action<ZhihuSessionCookies>? CookiesUpdated;
    public Func<CancellationToken, Task<bool>>? SessionRefresher { get; set; }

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

    public void MergeCookies(ZhihuSessionCookies cookies)
    {
        AddCookie("z_c0", cookies.Zc0);
        AddCookie("d_c0", cookies.Dc0);
        AddCookie("_xsrf", cookies.Xsrf);
        if (cookies.Extra is not null)
            foreach (var pair in cookies.Extra)
                AddCookie(pair.Key, pair.Value);
    }

    public void AddCookie(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(value))
            return;
        name = name.Trim();
        var sanitized = value.Trim();
        if (sanitized.Contains('\r') || sanitized.Contains('\n'))
            return;
        // .NET CookieContainer rejects unquoted commas or semicolons in cookie values (common in BEC/analytics cookies).
        if ((sanitized.Contains(',') || sanitized.Contains(';')) &&
            !(sanitized.Length >= 2 && sanitized[0] == '"' && sanitized[^1] == '"'))
        {
            sanitized = "\"" + sanitized.Replace("\"", "", StringComparison.Ordinal) + "\"";
        }
        try
        {
            Cookies.Add(new Cookie(name, sanitized, "/", ".zhihu.com") { Secure = true });
        }
        catch (CookieException)
        {
            // Ignore malformed non-essential third-party cookies instead of aborting sign-in.
        }
    }

    public void ClearCookies()
    {
        foreach (Cookie cookie in Cookies.GetAllCookies())
            cookie.Expired = true;
    }

    public async Task<JsonElement> GetJsonAsync(string url, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null, bool signFirst = false) =>
        ParseJson(await SendAsync(HttpMethod.Get, url, null, null, headers, cancellationToken, signFirst).ConfigureAwait(false));

    public Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null, bool signFirst = false) =>
        SendAsync(HttpMethod.Get, url, null, null, headers, cancellationToken, signFirst);

    public async Task<JsonElement> PostJsonAsync(string url, object? payload, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null, bool signFirst = false) =>
        ParseJson(await SendAsync(HttpMethod.Post, url, JsonSerializer.Serialize(payload),
            "application/json", headers, cancellationToken, signFirst).ConfigureAwait(false));

    public Task<string> PostStringAsync(string url, string body, string contentType,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, string>? headers = null,
        bool signFirst = false, bool allowRefresh = true) =>
        SendAsync(HttpMethod.Post, url, body, contentType, headers, cancellationToken, signFirst, allowRefresh);

    public async Task<JsonElement> PutJsonAsync(string url, object? payload, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null, bool signFirst = false) =>
        ParseJson(await SendAsync(HttpMethod.Put, url, JsonSerializer.Serialize(payload),
            "application/json", headers, cancellationToken, signFirst).ConfigureAwait(false));

    public async Task<JsonElement> PostFormAsync(string url, IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<string, string>? headers = null,
        bool signFirst = false)
    {
        using var content = new FormUrlEncodedContent(fields);
        var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseJson(await SendAsync(HttpMethod.Post, url, body,
            "application/x-www-form-urlencoded", headers, cancellationToken, signFirst).ConfigureAwait(false));
    }

    public async Task DeleteAsync(string url, CancellationToken cancellationToken = default) =>
        _ = await SendAsync(HttpMethod.Delete, url, null, null, null, cancellationToken).ConfigureAwait(false);

    public async Task<JsonElement> DeleteJsonAsync(string url, object? payload, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null, bool signFirst = false) =>
        ParseJson(await SendAsync(HttpMethod.Delete, url, JsonSerializer.Serialize(payload),
            "application/json", headers, cancellationToken, signFirst).ConfigureAwait(false));

    public async Task EnsureAnonymousCookiesAsync(CancellationToken cancellationToken = default)
    {
        if (GetCookie("d_c0").Length > 0)
            return;
        await _anonymousCookieGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (GetCookie("d_c0").Length > 0)
                return;
            ZhihuApiException? challenge = null;
            try
            {
                await GetStringAsync("/signin", cancellationToken).ConfigureAwait(false);
            }
            catch (ZhihuApiException ex) when (ex.Kind != ZhihuErrorKind.RiskControlChallenge) { }
            catch (ZhihuApiException ex) { challenge = ex; }
            if (challenge is null)
            {
                try
                {
                    await PostStringAsync("/udid", "{}", "application/json", cancellationToken).ConfigureAwait(false);
                }
                catch (ZhihuApiException ex) when (ex.Kind != ZhihuErrorKind.RiskControlChallenge) { }
                catch (ZhihuApiException ex) { challenge = ex; }
            }
            if (challenge is not null)
                throw challenge;
        }
        finally { _anonymousCookieGate.Release(); }
    }

    private async Task<string> SendAsync(HttpMethod method, string url, string? body, string? contentType,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken, bool signFirst = false,
        bool allowRefresh = true)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url[7..];
        var uri = new Uri(WebRoot, url);
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".zhihu.com", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Only HTTPS Zhihu endpoints are supported.", nameof(url));
        if (uri.Host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            uri = new Uri(WebRoot, uri.PathAndQuery + uri.Fragment);
        }
        var isWebHost = uri.Host.Equals("www.zhihu.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase);
        var webApi = isWebHost &&
            (uri.AbsolutePath.StartsWith("/api/v4/", StringComparison.Ordinal) ||
             uri.AbsolutePath.StartsWith("/api/v3/", StringComparison.Ordinal));
        try
        {
            var refreshed = false;
            var signatureRetried = false;
            while (true)
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                if (isWebHost)
                {
                    request.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"131\", \"Google Chrome\";v=\"131\", \"Not_A Brand\";v=\"24\"");
                    request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
                    request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
                    if (webApi)
                    {
                        request.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
                        request.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
                        request.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
                    }
                }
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
                {
                    request.Content = new StringContent(body, Encoding.UTF8);
                    request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType!);
                    request.Content.Headers.ContentType.CharSet ??= "utf-8";
                }
                var dc0 = GetCookie("d_c0");
                var signed = signatureRetried || (isWebHost && dc0.Length > 0 &&
                    (signFirst || (webApi && HasAuthToken && method == HttpMethod.Get)));
                if (signed)
                {
                    request.Headers.Remove("x-zse-93");
                    request.Headers.TryAddWithoutValidation("x-zse-93", ZhihuZse96Signer.Zse93);
                    request.Headers.Remove("x-zse-96");
                    request.Headers.TryAddWithoutValidation("x-zse-96", _signer.SignUrl(uri.AbsoluteUri, dc0, body));
                }
                var before = (GetCookie("z_c0"), GetCookie("d_c0"), GetCookie("_xsrf"));
                using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (HasAuthToken && before != (GetCookie("z_c0"), GetCookie("d_c0"), GetCookie("_xsrf")))
                    CookiesUpdated?.Invoke(ExportCookies());
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized && allowRefresh &&
                    HasAuthToken && SessionRefresher is { } refresher && !refreshed)
                {
                    // Another in-flight request may already have refreshed the token.
                    var ok = before.Item1 != GetCookie("z_c0") ||
                        await refresher(cancellationToken).ConfigureAwait(false);
                    if (ok)
                    {
                        refreshed = true;
                        continue;
                    }
                }
                var (code, message, hasError, redirect) = ReadError(text);
                var challenged = uri.AbsolutePath.Contains("/account/unhuman", StringComparison.Ordinal) ||
                    response.RequestMessage?.RequestUri?.AbsolutePath.Contains("/account/unhuman", StringComparison.Ordinal) == true ||
                    response.Headers.Location?.ToString().Contains("/account/unhuman", StringComparison.Ordinal) == true ||
                    redirect?.Contains("/account/unhuman", StringComparison.Ordinal) == true ||
                    ((!response.IsSuccessStatusCode || hasError) && text.Contains("/account/unhuman", StringComparison.Ordinal));
                if (challenged && redirect is null)
                {
                    redirect = response.Headers.Location?.ToString();
                    if (redirect is null && response.RequestMessage?.RequestUri?.AbsolutePath.Contains("/account/unhuman", StringComparison.Ordinal) == true)
                        redirect = response.RequestMessage.RequestUri.AbsoluteUri;
                }
                var safeRejection = code == 10003 ||
                    (method == HttpMethod.Get && message.Contains("请求参数异常", StringComparison.Ordinal));
                if (!signed && !signatureRetried && webApi && response.StatusCode == HttpStatusCode.Forbidden &&
                    safeRejection && !challenged && code != 40352)
                {
                    signatureRetried = true;
                    continue;
                }
                if (!response.IsSuccessStatusCode || hasError || challenged)
                    throw MapError((int)response.StatusCode, code, message, challenged, redirect);
                return text;
            }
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

    private static (int? Code, string Message, bool HasError, string? Redirect) ReadError(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "", false, null);
            var hasError = root.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False);
            var source = hasError && error.ValueKind == JsonValueKind.Object ? error : root;
            int? code = null;
            if (source.TryGetProperty("code", out var value) && int.TryParse(value.ToString(), out var number))
                code = number;
            var message = source.TryGetProperty("message", out var msg) ? msg.ToString() : "";
            var redirect = source.TryGetProperty("redirect", out var target) && target.ValueKind == JsonValueKind.String
                ? target.GetString() : null;
            return (code, message, hasError || code is 10003 or 40352 or 40362 or 401 or 404, redirect);
        }
        catch (JsonException) { return (null, "", false, null); }
    }

    private static ZhihuApiException MapError(int status, int? code, string message, bool challenged, string? redirect)
    {
        var kind = challenged || code == 40352 ? ZhihuErrorKind.RiskControlChallenge
            : code == 40362 || status == 429 ? ZhihuErrorKind.RateOrAnomalyLimited
            : status == 401 || code == 401 ? ZhihuErrorKind.Unauthorized
            : status == 404 || code == 404 ? ZhihuErrorKind.NotFound
            : code == 10003 || message.Contains("请求参数异常", StringComparison.Ordinal) ? ZhihuErrorKind.SignatureRequired
            : ZhihuErrorKind.Unknown;
        if (string.IsNullOrWhiteSpace(message))
            message = kind == ZhihuErrorKind.RiskControlChallenge
                ? "知乎要求安全验证，请手动在浏览器完成验证后再试。"
                : $"知乎请求失败（HTTP {status}）。";
        return new ZhihuApiException(kind, message, status, code, redirectUrl: redirect);
    }

    public void Dispose()
    {
        _client.Dispose();
        _anonymousCookieGate.Dispose();
    }
}
