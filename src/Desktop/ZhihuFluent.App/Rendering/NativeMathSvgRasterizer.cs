using System.Collections.Concurrent;
using System.Xml;
using System.Xml.Linq;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Svg.Skia;
using Windows.UI;

namespace ZhihuFluent.App.Rendering;

public sealed record NativeMathImage(BitmapImage Bitmap, double Width, double Height);

public sealed class NativeMathSvgRasterizer : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ConcurrentDictionary<string, RasterizedEquation> _cache = new();
    private sealed record RasterizedEquation(byte[] Png, double Width, double Height);

    public NativeMathSvgRasterizer()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ZhihuFluent/0.1");
    }

    public async Task<NativeMathImage> RenderAsync(string tex, string? equationSvgUrl, Color foreground,
        double rasterizationScale, double fontSize, CancellationToken cancellationToken = default)
    {
        var uri = new Uri($"https://www.zhihu.com/equation?tex={Uri.EscapeDataString(tex)}");
        if (Uri.TryCreate(equationSvgUrl, UriKind.Absolute, out var supplied) &&
            supplied.Scheme == "https" && supplied.Host.Equals("www.zhihu.com", StringComparison.OrdinalIgnoreCase) &&
            supplied.AbsolutePath == "/equation")
            uri = supplied;
        var scale = Math.Clamp(rasterizationScale, 1, 4);
        var key = FormattableString.Invariant($"{uri}|{foreground.R:X2}{foreground.G:X2}{foreground.B:X2}|{scale:F2}|{fontSize:F1}");
        if (!_cache.TryGetValue(key, out var raster))
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > 1_000_000)
                throw new InvalidDataException("公式 SVG 超出大小限制。");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var bytes = new byte[8192];
            int read;
            while ((read = await input.ReadAsync(bytes, cancellationToken)) > 0)
            {
                if (buffer.Length + read > 1_000_000) throw new InvalidDataException("公式 SVG 超出大小限制。");
                buffer.Write(bytes, 0, read);
            }
            buffer.Position = 0;
            var sanitized = Sanitize(buffer, foreground);
            raster = await Task.Run(() => Rasterize(sanitized, scale, fontSize), cancellationToken);
            if (_cache.Count >= 128) _cache.Clear();
            _cache.TryAdd(key, raster);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var bitmap = await BitmapImageFactory.FromBytesAsync(raster.Png);
        return new NativeMathImage(bitmap, raster.Width, raster.Height);
    }

    private static string Sanitize(Stream input, Color foreground)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000
        });
        var document = XDocument.Load(reader);
        if (document.Root?.Name.LocalName != "svg") throw new InvalidDataException("公式响应不是 SVG。");
        HashSet<string> elements = ["svg", "g", "defs", "path", "line", "polyline", "polygon",
            "rect", "circle", "ellipse", "use", "symbol", "clipPath", "text", "tspan"];
        HashSet<string> attributes = ["id", "viewBox", "width", "height", "x", "y", "x1", "y1", "x2", "y2",
            "cx", "cy", "r", "rx", "ry", "d", "points", "transform", "fill", "stroke", "stroke-width",
            "fill-rule", "clip-rule", "clip-path", "href", "font-size", "font-family", "text-anchor",
            "preserveAspectRatio", "opacity", "stroke-linecap", "stroke-linejoin"];
        var color = $"#{foreground.R:X2}{foreground.G:X2}{foreground.B:X2}";
        foreach (var element in document.Root.DescendantsAndSelf().ToArray())
        {
            if (!elements.Contains(element.Name.LocalName)) { element.Remove(); continue; }
            foreach (var attribute in element.Attributes().ToArray())
            {
                if (attribute.IsNamespaceDeclaration) continue;
                var name = attribute.Name.LocalName;
                if (!attributes.Contains(name) ||
                    (name == "href" && !attribute.Value.StartsWith('#')) ||
                    (attribute.Value.Contains("url(", StringComparison.OrdinalIgnoreCase) &&
                     !attribute.Value.StartsWith("url(#", StringComparison.Ordinal)))
                {
                    attribute.Remove();
                    continue;
                }
                if (name is "fill" or "stroke" && attribute.Value != "none") attribute.Value = color;
            }
        }
        document.Root.SetAttributeValue("fill", color);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static RasterizedEquation Rasterize(string sanitized, double scale, double fontSize)
    {
        using var svg = new SKSvg();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sanitized));
        var picture = svg.Load(stream) ?? throw new InvalidDataException("无法解析公式 SVG。");
        var bounds = picture.CullRect;
        if (bounds.Width <= 0 || bounds.Height <= 0 || !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height))
            throw new InvalidDataException("公式 SVG 尺寸无效。");
        var factor = fontSize / 18;
        var width = bounds.Width * factor;
        var height = bounds.Height * factor;
        if (width * scale > 4096 || height * scale > 4096)
            throw new InvalidDataException("公式 SVG 尺寸超出限制。");
        using var surface = SKSurface.Create(new SKImageInfo(
            Math.Max(1, (int)Math.Ceiling(width * scale)),
            Math.Max(1, (int)Math.Ceiling(height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("无法创建公式位图。");
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale((float)(factor * scale));
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return new RasterizedEquation(png.ToArray(), width, height);
    }

    public void Dispose() => _http.Dispose();
}
