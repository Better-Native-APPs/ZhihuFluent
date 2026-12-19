using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Core.Parsing;

/// <summary>Converts HTML to a native AST without loading any external resources.</summary>
public sealed class ZhihuHtmlDocumentParser : IZhihuDocumentParser
{
    public ZhihuDocument Parse(string html)
    {
        var document = new HtmlParser().ParseDocument(html ?? "");
        foreach (var element in document.QuerySelectorAll("script,style,iframe,noscript"))
            element.Remove();
        return new ZhihuDocument(ReadBlocks(document.Body!));
    }

    public string ExtractPlainText(string html, int maxLength = 220)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (maxLength == 0)
            return "";
        var output = new StringBuilder();
        AppendBlocks(Parse(html).Blocks, output);
        var text = Regex.Replace(output.ToString(), @"\s+", " ").Trim();
        if (text.Length <= maxLength)
            return text;
        // Do not split a UTF-16 surrogate pair at the truncation boundary.
        var length = maxLength;
        if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
            length--;
        return text[..length];
    }

    private static List<ZhihuBlock> ReadBlocks(INode parent)
    {
        var blocks = new List<ZhihuBlock>();
        var pending = new List<ZhihuInline>();
        void Flush()
        {
            if (pending.Count > 0 && pending.Any(i => i is not TextInline t || !string.IsNullOrWhiteSpace(t.Text)))
                blocks.Add(new ParagraphBlock(pending.ToArray()));
            pending.Clear();
        }
        foreach (var node in parent.ChildNodes)
        {
            if (node is not IElement element)
            {
                pending.AddRange(ReadInline(node));
                continue;
            }
            var tag = element.LocalName;
            var isBlock = tag is "p" or "blockquote" or "pre" or "ul" or "ol" or "figure" or "table" or "hr"
                || tag == "img" && !IsMath(element)
                || tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6'
                || IsLinkCard(element) || IsDisplayMath(element);
            if (!isBlock && !element.QuerySelectorAll("p,blockquote,pre,ul,ol,figure,table,hr,h1,h2,h3,h4,h5,h6,div,section").Any()
                && tag is not ("div" or "section" or "article" or "li"))
            {
                pending.AddRange(ReadInline(element));
                continue;
            }
            Flush();
            if (IsDisplayMath(element))
                blocks.Add(MathBlock(element));
            else if (IsLinkCard(element))
                blocks.Add(new LinkCardBlock(
                    element.QuerySelector(".link-card-title")?.TextContent.Trim() ?? element.TextContent.Trim(),
                    NormalizeUrl(element.GetAttribute("href") ?? ""),
                    element.QuerySelector(".link-card-desc")?.TextContent.Trim()));
            else if (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6')
                blocks.Add(new HeadingBlock(tag[1] - '0', ReadInlines(element)));
            else
                switch (tag)
                {
                    case "p":
                        var meaningful = element.ChildNodes.Where(n => n is not IText text || !string.IsNullOrWhiteSpace(text.Data)).ToArray();
                        if (meaningful.Length == 1 && meaningful[0] is IElement math && IsMath(math))
                            blocks.Add(MathBlock(math));
                        else
                            blocks.AddRange(ReadBlocks(element));
                        break;
                    case "blockquote":
                        blocks.Add(new QuoteBlock(ReadBlocks(element)));
                        break;
                    case "pre":
                        var code = element.QuerySelector("code") ?? element;
                        var language = code.ClassList.Concat(element.ClassList)
                            .FirstOrDefault(c => c.StartsWith("language-", StringComparison.Ordinal))?["language-".Length..];
                        blocks.Add(new CodeBlock(code.TextContent, language));
                        break;
                    case "ul":
                    case "ol":
                        blocks.Add(new ListBlock(tag == "ol", element.Children
                            .Where(e => e.LocalName == "li")
                            .Select(e => (IReadOnlyList<ZhihuBlock>)ReadBlocks(e)).ToArray()));
                        break;
                    case "figure":
                        var caption = element.QuerySelector("figcaption")?.TextContent.Trim();
                        foreach (var image in element.QuerySelectorAll("img"))
                            AddImage(blocks, image, caption);
                        break;
                    case "img":
                        if (IsMath(element))
                            blocks.Add(MathBlock(element));
                        else
                            AddImage(blocks, element, null);
                        break;
                    case "table":
                        var headers = new List<IReadOnlyList<string>>();
                        var rows = new List<IReadOnlyList<string>>();
                        foreach (var row in element.QuerySelectorAll("tr"))
                        {
                            var cells = row.Children.Where(c => c.LocalName is "td" or "th").ToArray();
                            if (cells.Length == 0)
                                continue;
                            var values = cells.Select(c => Regex.Replace(c.TextContent, @"\s+", " ").Trim()).ToArray();
                            if (row.ParentElement?.LocalName == "thead" || cells.All(c => c.LocalName == "th"))
                                headers.Add(values);
                            else
                                rows.Add(values);
                        }
                        blocks.Add(new TableBlock(headers, rows));
                        break;
                    case "hr":
                        blocks.Add(new DividerBlock());
                        break;
                    default:
                        // Unknown and advertising containers have no native representation; retain their readable children.
                        blocks.AddRange(ReadBlocks(element));
                        break;
                }
        }
        Flush();
        return blocks;
    }

    private static IReadOnlyList<ZhihuInline> ReadInlines(INode parent) =>
        parent.ChildNodes.SelectMany(ReadInline).ToArray();

    private static IEnumerable<ZhihuInline> ReadInline(INode node)
    {
        if (node is IText text)
        {
            yield return new TextInline(Regex.Replace(text.Data, @"\s+", " "));
            yield break;
        }
        if (node is not IElement element || element.LocalName is "script" or "style" or "iframe")
            yield break;
        if (IsMath(element))
        {
            var tex = element.GetAttribute("data-tex") ?? "";
            yield return new MathInline(tex, EquationUrl(tex));
            yield break;
        }
        var children = ReadInlines(element);
        switch (element.LocalName)
        {
            case "strong":
            case "b": yield return new BoldInline(children); break;
            case "em":
            case "i": yield return new ItalicInline(children); break;
            case "del":
            case "s": yield return new StrikethroughInline(children); break;
            case "code": yield return new CodeInline(element.TextContent); break;
            case "a": yield return new LinkInline(NormalizeUrl(element.GetAttribute("href") ?? ""), children); break;
            case "br": yield return new LineBreakInline(); break;
            case "img": break;
            default:
                foreach (var child in children)
                    yield return child;
                break;
        }
    }

    private static bool IsMath(IElement element) => element.ClassList.Contains("ztext-math") && element.HasAttribute("data-tex");
    private static bool IsDisplayMath(IElement element) => IsMath(element) &&
        (element.GetAttribute("data-display") == "block" || element.ClassList.Contains("ztext-math-block"));
    private static bool IsLinkCard(IElement element) => element.LocalName == "a" &&
        (element.ClassList.Contains("link-card") || element.GetAttribute("data-draft-type") == "link-card");
    private static string EquationUrl(string tex) => "https://www.zhihu.com/equation?tex=" + Uri.EscapeDataString(tex);
    private static MathBlock MathBlock(IElement element)
    {
        var tex = element.GetAttribute("data-tex") ?? "";
        return new MathBlock(tex, EquationUrl(tex));
    }
    private static string NormalizeUrl(string url) => url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;

    private static void AddImage(List<ZhihuBlock> blocks, IElement image, string? caption)
    {
        if (IsMath(image))
        {
            blocks.Add(MathBlock(image));
            return;
        }
        var url = new[] { "data-actualsrc", "data-original", "src" }
            .Select(image.GetAttribute)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) &&
                !value.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase));
        if (url is null)
            return;
        int.TryParse(image.GetAttribute("width"), out var width);
        int.TryParse(image.GetAttribute("height"), out var height);
        blocks.Add(new ImageBlock(NormalizeUrl(url), caption ?? image.GetAttribute("alt"), width, height));
    }

    private static void AppendBlocks(IEnumerable<ZhihuBlock> blocks, StringBuilder output)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ParagraphBlock p: AppendInlines(p.Inlines, output); break;
                case HeadingBlock h: AppendInlines(h.Inlines, output); break;
                case QuoteBlock q: AppendBlocks(q.Blocks, output); break;
                case CodeBlock c: output.Append(c.Code); break;
                case ListBlock l:
                    foreach (var item in l.Items) AppendBlocks(item, output);
                    break;
                case ImageBlock i: output.Append(i.Caption); break;
                case TableBlock t:
                    foreach (var row in t.Headers.Concat(t.Rows)) output.AppendJoin(' ', row).Append(' ');
                    break;
                case LinkCardBlock l: output.Append(l.Title); break;
                case MathBlock m: output.Append(m.Tex); break;
            }
            output.Append(' ');
        }
    }

    private static void AppendInlines(IEnumerable<ZhihuInline> inlines, StringBuilder output)
    {
        foreach (var inline in inlines)
            switch (inline)
            {
                case TextInline t: output.Append(t.Text); break;
                case BoldInline b: AppendInlines(b.Children, output); break;
                case ItalicInline i: AppendInlines(i.Children, output); break;
                case StrikethroughInline s: AppendInlines(s.Children, output); break;
                case LinkInline l: AppendInlines(l.Children, output); break;
                case CodeInline c: output.Append(c.Code); break;
                case MathInline m: output.Append(m.Tex); break;
                case LineBreakInline: output.Append(' '); break;
            }
    }
}
