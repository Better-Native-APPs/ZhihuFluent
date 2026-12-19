using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Core.Parsing;

/// <summary>Converts HTML (or Markdown) to a native AST without loading any external resources.</summary>
public sealed class ZhihuHtmlDocumentParser : IZhihuDocumentParser
{
    private static readonly Regex HtmlBlockTagRegex = new(
        @"<(?:p|div|h[1-6]|ul|ol|pre|blockquote|figure|table|br)(?=[\s>/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkdownSyntaxRegex = new(
        @"(?:^\s*```|^\s*#{1,6}\s+\S|^\s*>\s+\S|^\s*[-*+]\s+\S|^\s*\d+\.\s+\S|\*\*[^*\r\n]+\*\*|`[^`\r\n]+`|\[[^\]\r\n]+\]\([^\s)\r\n]+\))",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex MarkdownHeadingRegex = new(
        @"^\s*(#{1,6})\s+(.+?)\s*#*\s*$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownUnorderedListRegex = new(
        @"^\s*[-*+]\s+(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownOrderedListRegex = new(
        @"^\s*\d+\.\s+(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownDividerRegex = new(
        @"^\s*(?:(?:\*\s*){3,}|(?:-\s*){3,}|(?:_\s*){3,})$",
        RegexOptions.Compiled);

    public ZhihuDocument Parse(string html)
    {
        var input = html ?? "";
        if (LooksLikeMarkdown(input))
            return new ZhihuDocument(ParseMarkdown(input));

        var document = new HtmlParser().ParseDocument(input);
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
                || IsLinkCard(element) || IsCommentImage(element) || IsDisplayMath(element) || IsHighlightCodeBlock(element);
            if (!isBlock && !element.QuerySelectorAll("p,blockquote,pre,ul,ol,figure,table,hr,h1,h2,h3,h4,h5,h6,div,section,a.comment_img").Any()
                && tag is not ("div" or "section" or "article" or "li"))
            {
                pending.AddRange(ReadInline(element));
                continue;
            }
            Flush();
            if (IsDisplayMath(element))
                blocks.Add(MathBlock(element));
            else if (IsCommentImage(element))
                AddCommentImage(blocks, element);
            else if (IsHighlightCodeBlock(element))
                blocks.Add(ReadHighlightCodeBlock(element));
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
                        blocks.Add(ReadPreCodeBlock(element));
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
            case "sub":
            case "sup":
            case "u":
            case "mark":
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
    private static bool IsCommentImage(IElement element) => element.LocalName == "a" &&
        element.ClassList.Contains("comment_img") &&
        !string.IsNullOrWhiteSpace(element.GetAttribute("href"));
    private static bool IsHighlightCodeBlock(IElement element) => element.LocalName == "div" &&
        element.ClassList.Contains("highlight") &&
        (element.QuerySelectorAll("pre").Length == 1 ||
         (element.QuerySelectorAll("pre").Length == 0 && element.QuerySelector("code") is not null));
    private static string EquationUrl(string tex) => "https://www.zhihu.com/equation?tex=" + Uri.EscapeDataString(tex);
    private static MathBlock MathBlock(IElement element)
    {
        var tex = element.GetAttribute("data-tex") ?? "";
        return new MathBlock(tex, EquationUrl(tex));
    }

    private static string NormalizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal))
            url = "https:" + url;
        if ((url.StartsWith("https://link.zhihu.com/", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("http://link.zhihu.com/", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(url, UriKind.Absolute, out var redirectUri))
        {
            var query = redirectUri.Query.TrimStart('?');
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx <= 0)
                    continue;
                if (part[..idx].Equals("target", StringComparison.OrdinalIgnoreCase))
                {
                    var decoded = Uri.UnescapeDataString(part[(idx + 1)..]);
                    if (!string.IsNullOrWhiteSpace(decoded))
                        url = decoded.StartsWith("//", StringComparison.Ordinal) ? "https:" + decoded : decoded;
                    break;
                }
            }
        }
        return url;
    }

    private static CodeBlock ReadPreCodeBlock(IElement preElement, IElement? container = null)
    {
        var code = preElement.QuerySelector("code") ?? preElement;
        var language = ExtractCodeLanguage(code, preElement, container);
        return new CodeBlock(ReadCodeText(code), language);
    }

    private static CodeBlock ReadHighlightCodeBlock(IElement highlightElement)
    {
        var pre = highlightElement.QuerySelector("pre");
        if (pre is not null)
            return ReadPreCodeBlock(pre, highlightElement);
        var code = highlightElement.QuerySelector("code") ?? highlightElement;
        var language = ExtractCodeLanguage(code, highlightElement, null);
        return new CodeBlock(ReadCodeText(code), language);
    }

    private static string? ExtractCodeLanguage(params IElement?[] elements)
    {
        foreach (var el in elements)
        {
            if (el is null)
                continue;
            var dataLang = el.GetAttribute("data-lang");
            if (!string.IsNullOrWhiteSpace(dataLang))
                return dataLang.Trim();
            foreach (var cls in el.ClassList)
            {
                if (cls.StartsWith("language-", StringComparison.OrdinalIgnoreCase) && cls.Length > "language-".Length)
                    return cls["language-".Length..];
                if (cls.StartsWith("lang-", StringComparison.OrdinalIgnoreCase) && cls.Length > "lang-".Length)
                    return cls["lang-".Length..];
            }
        }
        return null;
    }

    private static string ReadCodeText(INode node)
    {
        var sb = new StringBuilder();
        AppendCodeText(node, sb);
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static void AppendCodeText(INode node, StringBuilder sb)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is IText text)
            {
                sb.Append(text.Data);
            }
            else if (child is IElement el)
            {
                if (el.LocalName == "br")
                {
                    sb.Append('\n');
                }
                else if (el.LocalName is "div" or "p")
                {
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                    AppendCodeText(el, sb);
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                }
                else
                {
                    AppendCodeText(el, sb);
                }
            }
        }
    }

    private static void AddCommentImage(List<ZhihuBlock> blocks, IElement anchor)
    {
        var href = anchor.GetAttribute("href");
        if (string.IsNullOrWhiteSpace(href))
            return;
        var caption = anchor.TextContent.Trim();
        int.TryParse(anchor.GetAttribute("data-width") ?? anchor.GetAttribute("data-rawwidth") ?? anchor.GetAttribute("width"), out var width);
        int.TryParse(anchor.GetAttribute("data-height") ?? anchor.GetAttribute("data-rawheight") ?? anchor.GetAttribute("height"), out var height);
        blocks.Add(new ImageBlock(NormalizeUrl(href), string.IsNullOrWhiteSpace(caption) ? null : caption, width, height));
    }

    private static bool LooksLikeMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (HtmlBlockTagRegex.IsMatch(text))
            return false;
        return MarkdownSyntaxRegex.IsMatch(text);
    }

    private static List<ZhihuBlock> ParseMarkdown(string markdown)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return ParseMarkdownLines(normalized.Split('\n'));
    }

    private static List<ZhihuBlock> ParseMarkdownLines(string[] lines)
    {
        var blocks = new List<ZhihuBlock>();
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // Fenced code block (``` or ~~~)
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var fence = trimmed[..3];
                var language = trimmed[3..].Trim();
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length)
                    i++; // skip closing fence
                blocks.Add(new CodeBlock(string.Join("\n", codeLines), string.IsNullOrEmpty(language) ? null : language));
                continue;
            }

            // Horizontal divider
            if (MarkdownDividerRegex.IsMatch(trimmed))
            {
                blocks.Add(new DividerBlock());
                i++;
                continue;
            }

            // ATX Heading (# .. ######)
            var headingMatch = MarkdownHeadingRegex.Match(line);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups[1].Value.Length;
                var headingText = headingMatch.Groups[2].Value.Trim();
                blocks.Add(new HeadingBlock(level, ParseMarkdownInlines(headingText)));
                i++;
                continue;
            }

            // Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var stripped = lines[i].TrimStart()[1..];
                    if (stripped.StartsWith(' '))
                        stripped = stripped[1..];
                    quoteLines.Add(stripped);
                    i++;
                }
                blocks.Add(new QuoteBlock(ParseMarkdownLines(quoteLines.ToArray())));
                continue;
            }

            // Unordered list (- / * / +)
            var unorderedMatch = MarkdownUnorderedListRegex.Match(line);
            if (unorderedMatch.Success)
            {
                var items = new List<IReadOnlyList<ZhihuBlock>>();
                while (i < lines.Length)
                {
                    var itemMatch = MarkdownUnorderedListRegex.Match(lines[i]);
                    if (!itemMatch.Success)
                        break;
                    items.Add([new ParagraphBlock(ParseMarkdownInlines(itemMatch.Groups[1].Value.Trim()))]);
                    i++;
                }
                blocks.Add(new ListBlock(false, items));
                continue;
            }

            // Ordered list (1. / 2. / ...)
            var orderedMatch = MarkdownOrderedListRegex.Match(line);
            if (orderedMatch.Success)
            {
                var items = new List<IReadOnlyList<ZhihuBlock>>();
                while (i < lines.Length)
                {
                    var itemMatch = MarkdownOrderedListRegex.Match(lines[i]);
                    if (!itemMatch.Success)
                        break;
                    items.Add([new ParagraphBlock(ParseMarkdownInlines(itemMatch.Groups[1].Value.Trim()))]);
                    i++;
                }
                blocks.Add(new ListBlock(true, items));
                continue;
            }

            // Paragraph
            var paragraphLines = new List<string>();
            while (i < lines.Length)
            {
                var current = lines[i];
                var currentTrimmed = current.Trim();
                if (string.IsNullOrEmpty(currentTrimmed))
                    break;
                if (paragraphLines.Count > 0 && IsMarkdownBlockStart(current, currentTrimmed))
                    break;
                paragraphLines.Add(currentTrimmed);
                i++;
            }
            if (paragraphLines.Count > 0)
            {
                var inlines = ParseMarkdownInlines(string.Join(" ", paragraphLines));
                if (inlines.Count > 0)
                    blocks.Add(new ParagraphBlock(inlines));
            }
        }

        return blocks;
    }

    private static bool IsMarkdownBlockStart(string line, string trimmed) =>
        trimmed.StartsWith("```", StringComparison.Ordinal) ||
        trimmed.StartsWith("~~~", StringComparison.Ordinal) ||
        trimmed.StartsWith('>') ||
        MarkdownHeadingRegex.IsMatch(line) ||
        MarkdownUnorderedListRegex.IsMatch(line) ||
        MarkdownOrderedListRegex.IsMatch(line) ||
        MarkdownDividerRegex.IsMatch(trimmed);

    private static IReadOnlyList<ZhihuInline> ParseMarkdownInlines(string text)
    {
        var inlines = new List<ZhihuInline>();
        var buffer = new StringBuilder();

        void FlushText()
        {
            if (buffer.Length > 0)
            {
                inlines.Add(new TextInline(buffer.ToString()));
                buffer.Clear();
            }
        }

        var i = 0;
        while (i < text.Length)
        {
            // Backslash escape
            if (text[i] == '\\' && i + 1 < text.Length && "\\`*_{}[]()#+-.!$~".Contains(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Inline code: `...`
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushText();
                    inlines.Add(new CodeInline(text[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
            }

            // Link: [label](url)
            if (text[i] == '[')
            {
                var closeBracket = FindClosingBracket(text, i);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    var closeParen = FindClosingParen(text, closeBracket + 1);
                    if (closeParen > closeBracket + 2)
                    {
                        var label = text[(i + 1)..closeBracket];
                        var url = text[(closeBracket + 2)..closeParen].Trim();
                        if (!string.IsNullOrEmpty(url))
                        {
                            FlushText();
                            inlines.Add(new LinkInline(NormalizeUrl(url), ParseMarkdownInlines(label)));
                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // Bold: **...**
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushText();
                    inlines.Add(new BoldInline(ParseMarkdownInlines(text[(i + 2)..end])));
                    i = end + 2;
                    continue;
                }
            }

            // Strikethrough: ~~...~~
            if (text[i] == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushText();
                    inlines.Add(new StrikethroughInline(ParseMarkdownInlines(text[(i + 2)..end])));
                    i = end + 2;
                    continue;
                }
            }

            // Italic: *...*
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] != '*' && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = FindSingleAsterisk(text, i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]))
                {
                    FlushText();
                    inlines.Add(new ItalicInline(ParseMarkdownInlines(text[(i + 1)..end])));
                    i = end + 1;
                    continue;
                }
            }

            // Inline math: $...$
            if (text[i] == '$' && (i == 0 || text[i - 1] != '$') && i + 1 < text.Length &&
                text[i + 1] != '$' && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = text.IndexOf('$', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]) &&
                    (end + 1 >= text.Length || text[end + 1] != '$'))
                {
                    var tex = text[(i + 1)..end];
                    FlushText();
                    inlines.Add(new MathInline(tex, EquationUrl(tex)));
                    i = end + 1;
                    continue;
                }
            }

            buffer.Append(text[i]);
            i++;
        }

        FlushText();
        return inlines;
    }

    private static int FindClosingBracket(string text, int openIndex)
    {
        var depth = 0;
        for (var j = openIndex; j < text.Length; j++)
        {
            if (text[j] == '\\' && j + 1 < text.Length)
            {
                j++;
                continue;
            }
            if (text[j] == '[')
                depth++;
            else if (text[j] == ']')
            {
                depth--;
                if (depth == 0)
                    return j;
            }
        }
        return -1;
    }

    private static int FindClosingParen(string text, int openIndex)
    {
        var depth = 0;
        for (var j = openIndex; j < text.Length; j++)
        {
            if (text[j] == '\\' && j + 1 < text.Length)
            {
                j++;
                continue;
            }
            if (text[j] == '(')
                depth++;
            else if (text[j] == ')')
            {
                depth--;
                if (depth == 0)
                    return j;
            }
        }
        return -1;
    }

    private static int FindSingleAsterisk(string text, int start)
    {
        for (var j = start; j < text.Length; j++)
        {
            if (text[j] == '\\' && j + 1 < text.Length)
            {
                j++;
                continue;
            }
            if (text[j] == '*')
            {
                var prevStar = j > start && text[j - 1] == '*';
                var nextStar = j + 1 < text.Length && text[j + 1] == '*';
                if (!prevStar && !nextStar)
                    return j;
            }
        }
        return -1;
    }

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
