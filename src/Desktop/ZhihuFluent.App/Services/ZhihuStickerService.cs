using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using ZhihuKernel.Abstractions;

namespace ZhihuFluent.App.Services;

/// <summary>Loads and caches Zhihu's official public sticker group for inline comment/article rendering.</summary>
public sealed class ZhihuStickerService : IDisposable
{
    private const string DefaultStickerGroupUrl = "https://www.zhihu.com/api/v4/sticker-groups/1114161698310770688";

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _urls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _inlineBytes = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private Task? _warmTask;
    private bool _disposed;

    public bool HasLoaded { get; private set; }

    public ZhihuStickerService()
    {
        _http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(ZhihuClientConstants.DefaultUserAgent);
        _http.DefaultRequestHeaders.Referrer = new Uri("https://www.zhihu.com/");
    }

    public Task WarmAsync(CancellationToken cancellationToken = default)
    {
        if (HasLoaded || _disposed)
            return Task.CompletedTask;

        Task inflight;
        lock (_gate)
        {
            if (HasLoaded || _disposed)
                return Task.CompletedTask;
            _warmTask ??= FetchStickersAsync();
            inflight = _warmTask;
        }

        return cancellationToken.CanBeCanceled ? inflight.WaitAsync(cancellationToken) : inflight;
    }

    public bool TryGetStickerUrl(string placeholder, out string url)
    {
        if (string.IsNullOrEmpty(placeholder))
        {
            url = "";
            return false;
        }
        return _urls.TryGetValue(placeholder, out url!);
    }

    internal bool TryGetStickerBytes(string placeholder, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(placeholder))
        {
            bytes = [];
            return false;
        }
        return _inlineBytes.TryGetValue(placeholder, out bytes!);
    }

    private async Task FetchStickersAsync()
    {
        var loadedAny = false;
        try
        {
            using var response = await _http.GetAsync(DefaultStickerGroupUrl).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return;

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            if (!TryGetStickersArray(doc.RootElement, out var stickersArray))
                return;

            foreach (var sticker in stickersArray.EnumerateArray())
            {
                if (!sticker.TryGetProperty("placeholder", out var placeholderEl) ||
                    placeholderEl.ValueKind != JsonValueKind.String)
                    continue;

                var placeholder = placeholderEl.GetString();
                if (string.IsNullOrWhiteSpace(placeholder))
                    continue;

                var staticUrl = ReadNonEmptyString(sticker, "static_image_url");
                var dynamicUrl = ReadNonEmptyString(sticker, "dynamic_image_url");
                var imageUrl = SelectBestStickerUrl(staticUrl, dynamicUrl);
                if (string.IsNullOrWhiteSpace(imageUrl))
                    continue;

                _urls[placeholder] = imageUrl;
                if (TryDecodeDataUri(imageUrl, out var decodedBytes))
                    _inlineBytes[placeholder] = decodedBytes;
                loadedAny = true;
            }

            if (loadedAny)
                HasLoaded = true;
        }
        catch
        {
            // Ignore transient network errors; callers fall back to plain placeholder text and may retry later.
        }
        finally
        {
            if (!loadedAny)
            {
                lock (_gate)
                {
                    if (!HasLoaded)
                        _warmTask = null;
                }
            }
        }
    }

    private static bool TryGetStickersArray(JsonElement root, out JsonElement stickersArray)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.Object &&
                dataEl.TryGetProperty("stickers", out stickersArray) &&
                stickersArray.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            if (root.TryGetProperty("stickers", out stickersArray) &&
                stickersArray.ValueKind == JsonValueKind.Array)
            {
                return true;
            }
        }

        stickersArray = default;
        return false;
    }

    private static string? SelectBestStickerUrl(string? staticUrl, string? dynamicUrl)
    {
        static bool IsHttpUrl(string? url) =>
            !string.IsNullOrWhiteSpace(url) &&
            (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("//", StringComparison.Ordinal));

        if (IsHttpUrl(staticUrl)) return staticUrl;
        if (IsHttpUrl(dynamicUrl)) return dynamicUrl;
        return staticUrl ?? dynamicUrl;
    }

    private static string? ReadNonEmptyString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String)
        {
            var value = el.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    internal static bool TryDecodeDataUri(string uri, out byte[] bytes)
    {
        bytes = [];
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        var markerIndex = uri.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
            return false;

        var payload = uri[(markerIndex + 8)..];
        if (payload.Length == 0)
            return false;

        try
        {
            bytes = Convert.FromBase64String(payload);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
    }
}
