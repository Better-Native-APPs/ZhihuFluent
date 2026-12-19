using System.Net;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using ZhihuKernel.Abstractions;

namespace ZhihuFluent.App.Rendering;

public static class ZhihuImageLoader
{
    private const int MaxCacheEntries = 96;
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, byte[]> Cache = new(StringComparer.Ordinal);
    private static readonly Queue<string> CacheOrder = new();

    public static async Task<ImageSource?> LoadAsync(string? url, int maxDecodeWidth = 0, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(url)) return null;
            var normalizedUrl = url.Trim();
            if (normalizedUrl.StartsWith("//", StringComparison.Ordinal))
                normalizedUrl = "https:" + normalizedUrl;
            else if (normalizedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                normalizedUrl = "https://" + normalizedUrl[7..];
            if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return null;
            normalizedUrl = uri.AbsoluteUri;
            var key = $"{normalizedUrl}@{maxDecodeWidth}";
            byte[]? bytes;
            lock (CacheLock) Cache.TryGetValue(key, out bytes);
            if (bytes is null)
            {
                var rawBytes = await Http.GetByteArrayAsync(uri, cancellationToken);
                bytes = await Task.Run(() => DecodeToPng(rawBytes, maxDecodeWidth), cancellationToken);
                if (bytes is null) return null;
                cancellationToken.ThrowIfCancellationRequested();
                lock (CacheLock)
                {
                    if (!Cache.ContainsKey(key))
                    {
                        if (Cache.Count >= MaxCacheEntries) Cache.Remove(CacheOrder.Dequeue());
                        Cache.Add(key, bytes);
                        CacheOrder.Enqueue(key);
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Only bytes are shared; WinUI bitmaps must be created on the caller's thread.
            var bitmap = await BitmapImageFactory.FromBytesAsync(bytes);
            cancellationToken.ThrowIfCancellationRequested();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.Referrer = new Uri("https://www.zhihu.com/");
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ZhihuClientConstants.DefaultUserAgent);
        return client;
    }

    private static byte[]? DecodeToPng(byte[] rawBytes, int maxDecodeWidth)
    {
        // Skia also handles Zhihu WebP responses that WinUI cannot decode directly.
        using var bitmap = SKBitmap.Decode(rawBytes);
        if (bitmap is null) return null;
        SKBitmap? resized = null;
        try
        {
            var target = bitmap;
            if (maxDecodeWidth > 0 && bitmap.Width > maxDecodeWidth)
            {
                var height = Math.Max(1, (int)Math.Round((double)bitmap.Height * maxDecodeWidth / bitmap.Width));
                resized = bitmap.Resize(new SKImageInfo(maxDecodeWidth, height),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is null) return null;
                target = resized;
            }
            using var image = SKImage.FromBitmap(target);
            using var png = image.Encode(SKEncodedImageFormat.Png, 90);
            return png?.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }
}
