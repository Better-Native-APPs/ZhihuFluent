using System.Collections.Concurrent;
using System.Text.Json;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuFluent.App.Services;

/// <summary>Loads and caches official Zhihu sticker groups using the active session.</summary>
public sealed class ZhihuStickerService : IDisposable
{
    private const string StickerGroupsUrl = "/api/v4/sticker-groups";
    private const string DefaultStickerGroupUrl = StickerGroupsUrl + "/1114161698310770688";

    private readonly ZhihuHttpSession _session;
    private readonly IZhihuAuthService _auth;
    private readonly ConcurrentDictionary<string, string> _urls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _inlineBytes = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private Task<bool>? _warmTask;
    private bool _warmWithAuth;
    private bool _disposed;

    public bool HasLoaded => !_urls.IsEmpty;

    public ZhihuStickerService(ZhihuHttpSession session, IZhihuAuthService auth)
    {
        _session = session;
        _auth = auth;
        _auth.AuthStateChanged += OnAuthStateChanged;
    }

    public Task WarmAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;

        Task inflight;
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;
            var authenticated = _auth.IsAuthenticated;
            if (_warmTask is null || (_warmTask.IsCompletedSuccessfully && !_warmTask.Result) ||
                (authenticated && !_warmWithAuth))
            {
                _warmTask = FetchStickersAsync(_warmTask);
                _warmWithAuth = authenticated;
            }
            inflight = _warmTask;
        }

        return cancellationToken.CanBeCanceled ? inflight.WaitAsync(cancellationToken) : inflight;
    }

    private void OnAuthStateChanged(object? sender, ZhihuUser? user)
    {
        if (user is not null)
            _ = WarmAsync();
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

    private async Task<bool> FetchStickersAsync(Task? previousFetch)
    {
        if (previousFetch is not null)
            await previousFetch.ConfigureAwait(false);

        var loadedGroups = await FetchGroupAsync(StickerGroupsUrl).ConfigureAwait(false);
        var loadedDefault = await FetchGroupAsync(DefaultStickerGroupUrl).ConfigureAwait(false);
        return loadedGroups || loadedDefault;
    }

    private async Task<bool> FetchGroupAsync(string path)
    {
        try
        {
            var root = await _session.GetJsonAsync(path, signFirst: true).ConfigureAwait(false);
            var loadedAny = false;

            foreach (var sticker in EnumerateStickers(root))
            {
                var placeholder = ReadNonEmptyString(sticker, "placeholder");
                if (placeholder is null)
                    continue;

                var staticUrl = ReadNonEmptyString(sticker, "static_image_url");
                var dynamicUrl = ReadNonEmptyString(sticker, "dynamic_image_url");
                var imageUrl = SelectBestStickerUrl(staticUrl, dynamicUrl);
                if (string.IsNullOrWhiteSpace(imageUrl))
                    continue;

                if (TryDecodeDataUri(imageUrl, out var decodedBytes))
                    _inlineBytes[placeholder] = decodedBytes;
                else
                    _inlineBytes.TryRemove(placeholder, out _);
                _urls[placeholder] = imageUrl;
                loadedAny = true;
            }
            return loadedAny;
        }
        catch (ZhihuApiException)
        {
            // The other endpoint can still succeed; otherwise keep placeholder text and retry on the next warm.
            return false;
        }
    }

    private static IEnumerable<JsonElement> EnumerateStickers(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (var sticker in ReadGroupStickers(root))
            yield return sticker;

        if (!root.TryGetProperty("data", out var data))
            yield break;

        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in data.EnumerateArray())
                foreach (var sticker in ReadGroupStickers(group))
                    yield return sticker;
        }
        else
        {
            foreach (var sticker in ReadGroupStickers(data))
                yield return sticker;
        }
    }

    private static IEnumerable<JsonElement> ReadGroupStickers(JsonElement group) =>
        group.ValueKind == JsonValueKind.Object && group.TryGetProperty("stickers", out var stickers) &&
            stickers.ValueKind == JsonValueKind.Array ? stickers.EnumerateArray() : Enumerable.Empty<JsonElement>();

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
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String)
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
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _auth.AuthStateChanged -= OnAuthStateChanged;
        }
    }
}
