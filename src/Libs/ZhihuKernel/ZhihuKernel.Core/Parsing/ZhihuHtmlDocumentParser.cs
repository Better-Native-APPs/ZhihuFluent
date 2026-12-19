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
        @"<(?:p|div|h[1-6]|ul|ol|pre|blockquote|figure|table|br|details|section|article|hr|a|img|iframe|video)(?=[\s>/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string VideoSelector = "video,iframe,a.video-box,[data-draft-type='video'],[data-lens-id],[data-video-id],.RichText-video";
    private static readonly Uri ZhihuWebRoot = new("https://www.zhihu.com/");
    private static readonly Regex VideoPathRegex = new(@"/(?:video|zvideo)/([0-9]+)(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MentionRegex = new(
        @"(?:^|(?<=[\s、。，！？；：〈〉《》「」『』【】（）“”‘’…—]))@[\p{L}\p{N}_\-·]{1,24}(?![\p{L}\p{N}_\-·])",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownSyntaxRegex = new(
        @"(?:^\s*(?:```|~~~)|^\s*#{1,6}\s+\S|^\s*>\s*\S|^\s*[-*+]\s+\S|^\s*\d+\.\s+\S|^\s*\$\$|^\[\^[^\s\]]+\]:\s+\S|^\s*(?:(?:\*\s*){3,}|(?:-\s*){3,}|(?:_\s*){3,})$|^\s*\|?.+\|.+\r?\n\s*\|?[\s:]*-{1,}[\s:]*(?:\|[\s:]*-{1,}[\s:]*)+\|?\s*$|\*\*[^*\r\n]+\*\*|(?<![\p{L}\p{N}])__[^_\r\n]+__(?![\p{L}\p{N}])|~~[^~\r\n]+~~|==[^=\r\n]+==|`[^`\r\n]+`|!?\[[^\]\r\n]+\]\([^\s)\r\n]+\)|\[\^[^\s\]]+\]|\$[^\s$\r\n][^$\r\n]*\$)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex EmbeddedMarkdownRegex = new(
        @"(?:^\s*(?:```|~~~)|^\s*#{1,6}\s+\S|^\s*>\s*\[!(?:NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]|^\s*>\s+\S|^\s*[-*+]\s+\[[ xX]\]\s+\S|^\s*\$\$|^\[\^[^\s\]]+\]:\s+\S|^\s*\|?.+\|.+\r?\n\s*\|?[\s:]*-{1,}[\s:]*(?:\|[\s:]*-{1,}[\s:]*)+\|?\s*$|\*\*[^*\r\n]+\*\*|~~[^~\r\n]+~~|==[^=\r\n]+==|`[^`\r\n]+`|!?\[[^\]\r\n]+\]\([^\s)\r\n]+\)|\[\^[^\s\]]+\])",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkdownFenceOpenRegex = new(
        @"^[ \t]*(`{3,}|~{3,})(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownHeadingRegex = new(
        @"^[ \t]*(#{1,6})[ \t]+(.+?)[ \t]*#*[ \t]*$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownUnorderedListRegex = new(
        @"^([ \t]*)[-*+][ \t]+(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownOrderedListRegex = new(
        @"^([ \t]*)(\d+)\.[ \t]+(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownTaskPrefixRegex = new(
        @"^\[([ xX])\][ \t]+(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownDividerRegex = new(
        @"^[ \t]*(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,})$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownCalloutHeaderRegex = new(
        @"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\](?:[ \t]+(.*))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MarkdownFootnoteDefRegex = new(
        @"^\[\^([^\s\]]+)\]:[ \t]*(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex MarkdownStandaloneImageRegex = new(
        @"^!\[([^\]]*)\]\(([^)\s]+)(?:\s+""[^""]*"")?\)$",
        RegexOptions.Compiled);

    private static readonly Regex BareUrlRegex = new(
        @"^https?://[^\s<>""'\u3000-\u303F\uFF00-\uFFEF]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TableSeparatorCellRegex = new(
        @"^\s*:?-{1,}:?\s*$",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, string?> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rs"] = "rust",
        ["rust"] = "rust",
        ["cs"] = "csharp",
        ["csharp"] = "csharp",
        ["c#"] = "csharp",
        ["c-sharp"] = "csharp",
        ["dotnet"] = "csharp",
        ["py"] = "python",
        ["python"] = "python",
        ["python3"] = "python",
        ["py3"] = "python",
        ["pycon"] = "python",
        ["ipython"] = "python",
        ["ts"] = "typescript",
        ["tsx"] = "typescript",
        ["typescript"] = "typescript",
        ["js"] = "javascript",
        ["jsx"] = "javascript",
        ["javascript"] = "javascript",
        ["mjs"] = "javascript",
        ["cjs"] = "javascript",
        ["node"] = "javascript",
        ["ecmascript"] = "javascript",
        ["cpp"] = "cpp",
        ["c++"] = "cpp",
        ["cc"] = "cpp",
        ["cxx"] = "cpp",
        ["hpp"] = "cpp",
        ["hxx"] = "cpp",
        ["hh"] = "cpp",
        ["cplusplus"] = "cpp",
        ["c"] = "c",
        ["h"] = "c",
        ["objc"] = "c",
        ["objective-c"] = "c",
        ["go"] = "go",
        ["golang"] = "go",
        ["java"] = "java",
        ["kt"] = "kotlin",
        ["kts"] = "kotlin",
        ["kotlin"] = "kotlin",
        ["swift"] = "swift",
        ["sh"] = "bash",
        ["bash"] = "bash",
        ["zsh"] = "bash",
        ["shell"] = "bash",
        ["shellsession"] = "bash",
        ["console"] = "bash",
        ["fish"] = "bash",
        ["ksh"] = "bash",
        ["ps1"] = "powershell",
        ["powershell"] = "powershell",
        ["pwsh"] = "powershell",
        ["posh"] = "powershell",
        ["sql"] = "sql",
        ["mysql"] = "sql",
        ["postgresql"] = "sql",
        ["postgres"] = "sql",
        ["pgsql"] = "sql",
        ["sqlite"] = "sql",
        ["tsql"] = "sql",
        ["plsql"] = "sql",
        ["mariadb"] = "sql",
        ["json"] = "json",
        ["jsonc"] = "json",
        ["json5"] = "json",
        ["jsonl"] = "json",
        ["yml"] = "yaml",
        ["yaml"] = "yaml",
        ["html"] = "xml",
        ["htm"] = "xml",
        ["xml"] = "xml",
        ["xaml"] = "xml",
        ["xhtml"] = "xml",
        ["svg"] = "xml",
        ["csproj"] = "xml",
        ["props"] = "xml",
        ["targets"] = "xml",
        ["plist"] = "xml",
        ["css"] = "css",
        ["scss"] = "css",
        ["sass"] = "css",
        ["less"] = "css",
        ["md"] = "markdown",
        ["markdown"] = "markdown",
        ["mdx"] = "markdown",
        ["dockerfile"] = "dockerfile",
        ["docker"] = "dockerfile",
        ["toml"] = "toml",
        ["ini"] = "toml",
        ["cfg"] = "toml",
        ["conf"] = "toml",
        ["lua"] = "lua",
        ["php"] = "php",
        ["rb"] = "ruby",
        ["ruby"] = "ruby",
        ["dart"] = "dart",
        ["r"] = "r",
        ["rlang"] = "r",
        ["latex"] = "latex",
        ["tex"] = "latex",
        ["diff"] = "diff",
        ["patch"] = "diff",
        ["text"] = null,
        ["plaintext"] = null,
        ["plain"] = null,
        ["txt"] = null,
        ["none"] = null,
        ["nohighlight"] = null
    };

    private sealed class FootnoteContext
    {
        public Dictionary<string, string> MarkdownDefinitions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> DefinitionOrder { get; } = [];
        private readonly Dictionary<string, FootnoteEntry> _entriesById = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<FootnoteEntry> _orderedEntries = [];
        private int _nextNumber = 1;

        public FootnoteRefInline RegisterMarkdownRef(string id)
        {
            var key = id.Trim();
            if (!_entriesById.TryGetValue(key, out var entry))
            {
                var label = int.TryParse(key, out _) ? key : (_nextNumber++).ToString();
                if (int.TryParse(key, out var numeric) && numeric >= _nextNumber)
                    _nextNumber = numeric + 1;

                MarkdownDefinitions.TryGetValue(key, out var rawDef);
                rawDef ??= "";
                var (inlines, plainText, url) = ParseFootnoteDefinitionBody(rawDef, this);
                entry = new FootnoteEntry(key, label, inlines, url);
                _entriesById[key] = entry;
                _orderedEntries.Add(entry);
            }

            var citationPlain = ToPlainText(entry.Inlines);
            return new FootnoteRefInline(
                entry.Id,
                entry.Label,
                string.IsNullOrWhiteSpace(citationPlain) ? null : citationPlain,
                entry.Url);
        }

        public FootnoteRefInline RegisterHtmlReference(string? numero, string? citationText, string? url)
        {
            var cleanNumero = string.IsNullOrWhiteSpace(numero) ? (_nextNumber++).ToString() : numero.Trim();
            if (int.TryParse(cleanNumero, out var numeric) && numeric >= _nextNumber)
                _nextNumber = numeric + 1;

            var normalizedUrl = string.IsNullOrWhiteSpace(url) ? null : NormalizeUrl(url);
            var cleanCitation = string.IsNullOrWhiteSpace(citationText) ? null : Regex.Replace(citationText, @"\s+", " ").Trim();
            var id = $"ref-{cleanNumero}";

            if (!_entriesById.TryGetValue(id, out var entry))
            {
                IReadOnlyList<ZhihuInline> inlines;
                if (!string.IsNullOrWhiteSpace(cleanCitation) && !string.IsNullOrWhiteSpace(normalizedUrl))
                    inlines = [new LinkInline(normalizedUrl, [new TextInline(cleanCitation)])];
                else if (!string.IsNullOrWhiteSpace(cleanCitation))
                    inlines = [new TextInline(cleanCitation)];
                else if (!string.IsNullOrWhiteSpace(normalizedUrl))
                    inlines = [new LinkInline(normalizedUrl, [new TextInline(normalizedUrl)])];
                else
                    inlines = [new TextInline($"注释 {cleanNumero}")];

                entry = new FootnoteEntry(id, cleanNumero, inlines, normalizedUrl);
                _entriesById[id] = entry;
                _orderedEntries.Add(entry);
            }

            return new FootnoteRefInline(
                entry.Id,
                entry.Label,
                cleanCitation ?? normalizedUrl,
                normalizedUrl ?? entry.Url);
        }

        public void FlushUnreferencedMarkdownDefinitions()
        {
            foreach (var key in DefinitionOrder)
            {
                if (_entriesById.ContainsKey(key))
                    continue;
                RegisterMarkdownRef(key);
            }
        }

        public FootnotesBlock? BuildFootnotesBlock() =>
            _orderedEntries.Count == 0 ? null : new FootnotesBlock(_orderedEntries.ToArray());
    }

    public ZhihuDocument Parse(string html)
    {
        var input = html ?? "";
        if (LooksLikeMarkdown(input))
            return new ZhihuDocument(ParseMarkdown(input));

        var document = new HtmlParser().ParseDocument(input);
        foreach (var element in document.QuerySelectorAll("script,style,iframe,noscript"))
            if (element.LocalName != "iframe" || !TryGetZhihuVideoLink(element.GetAttribute("src"), out _, out _))
                element.Remove();

        var footnotes = new FootnoteContext();
        var blocks = ReadBlocks(document.Body!, footnotes);
        footnotes.FlushUnreferencedMarkdownDefinitions();
        if (footnotes.BuildFootnotesBlock() is { } footnotesBlock)
            blocks.Add(footnotesBlock);
        return new ZhihuDocument(blocks);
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

    /// <summary>Normalizes a raw language tag or infers a language from code content when unlabeled.</summary>
    public static string? NormalizeCodeLanguage(string? rawLanguage, string? code = null)
    {
        if (!string.IsNullOrWhiteSpace(rawLanguage))
        {
            var token = rawLanguage.Trim();
            var sep = token.IndexOfAny([' ', '\t', ',', '{', ';', '(']);
            if (sep > 0)
                token = token[..sep];
            token = token.Trim().TrimStart('.');

            if (token.StartsWith("language-", StringComparison.OrdinalIgnoreCase))
                token = token["language-".Length..];
            else if (token.StartsWith("lang-", StringComparison.OrdinalIgnoreCase))
                token = token["lang-".Length..];
            else if (token.StartsWith("highlight-source-", StringComparison.OrdinalIgnoreCase))
                token = token["highlight-source-".Length..];
            else if (token.StartsWith("brush:", StringComparison.OrdinalIgnoreCase))
                token = token["brush:".Length..];

            token = token.Trim();
            if (LanguageAliases.TryGetValue(token, out var canonical))
                return canonical;
            if (!string.IsNullOrEmpty(token))
                return token.ToLowerInvariant();
        }

        return string.IsNullOrWhiteSpace(code) ? null : DetectCodeLanguage(code);
    }

    /// <summary>Lightweight heuristic language detector for unlabeled code snippets.</summary>
    public static string? DetectCodeLanguage(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        var trimmed = code.Trim();
        if (trimmed.Length < 6)
            return null;

        var lines = trimmed.Split('\n');

        // Diff / patch
        if (trimmed.StartsWith("diff --git ", StringComparison.Ordinal) ||
            (Regex.IsMatch(trimmed, @"^@@\s+-\d+", RegexOptions.Multiline) &&
             lines.Any(l => l.StartsWith('+')) &&
             lines.Any(l => l.StartsWith('-'))))
        {
            return "diff";
        }

        // JSON
        if (((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
             (trimmed.StartsWith('[') && trimmed.EndsWith(']'))) &&
            Regex.IsMatch(trimmed, @"""[^""\\]*(?:\\.[^""\\]*)*""\s*:"))
        {
            return "json";
        }

        // XML / HTML / XAML
        if (trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            (trimmed.StartsWith('<') && trimmed.EndsWith('>') &&
             Regex.IsMatch(trimmed, @"^<[A-Za-z][\w:-]*(?:\s+[^>]*)?(?:/>|>[\s\S]*</[A-Za-z][\w:-]*>)$")))
        {
            return "xml";
        }

        // SQL
        if (Regex.IsMatch(trimmed,
                @"\b(?:SELECT\b[\s\S]+\bFROM\b|INSERT\s+INTO\b|CREATE\s+(?:OR\s+REPLACE\s+)?(?:TABLE|INDEX|VIEW|DATABASE)\b|ALTER\s+TABLE\b|UPDATE\s+\w+\s+SET\b|DELETE\s+FROM\b)",
                RegexOptions.IgnoreCase))
        {
            return "sql";
        }

        // Rust
        if (Regex.IsMatch(trimmed,
                @"(?:\bfn\s+[a-zA-Z_]\w*\s*(?:<[^>]*>)?\s*\([^)]*\)\s*(?:->|\{)|\bpub(?:\s*\([^)]*\))?\s+(?:fn|struct|enum|trait|mod|use|type|const)\b|\bimpl(?:<[^>]*>)?\s+[A-Za-z_]\w*|\buse\s+(?:std|core|alloc|crate|super)::|(?:\blet\s+mut\s+\w+)|\b(?:println|eprintln|format|vec|assert_eq)!\s*\()"))
        {
            return "rust";
        }

        // C#
        if (Regex.IsMatch(trimmed,
                @"(?:^\s*using\s+System(?:\.\w+)*\s*;|^\s*namespace\s+[\w.]+\s*[;{]|\b(?:public|private|internal|protected)\s+(?:sealed\s+|static\s+|abstract\s+|partial\s+|async\s+)*(?:class|record|struct|interface)\s+\w+|\bConsole\.WriteLine\s*\()",
                RegexOptions.Multiline))
        {
            return "csharp";
        }

        // C / C++
        if (Regex.IsMatch(trimmed,
                @"(?:^\s*#include\s*[<""][^>"">]+[>""]|\bstd::\w+|\btemplate\s*<|\bnullptr\b|\bconstexpr\b)",
                RegexOptions.Multiline))
        {
            var isCpp = Regex.IsMatch(trimmed,
                @"\b(?:std::|template\s*<|nullptr|constexpr|namespace\s+\w+|class\s+\w+|iostream|vector|string|unique_ptr|shared_ptr)\b");
            return isCpp ? "cpp" : "c";
        }

        // Go
        if (Regex.IsMatch(trimmed,
                @"(?:^\s*package\s+[a-zA-Z_]\w*\s*$|\bfunc\s+(?:\([^)]+\)\s+)?[A-Za-z_]\w*\s*\([^)]*\)\s*(?:\([^)]*\)|[A-Za-z_*\[\]]+)?\s*\{)",
                RegexOptions.Multiline) &&
            (trimmed.Contains("package ", StringComparison.Ordinal) ||
             trimmed.Contains(":=", StringComparison.Ordinal) ||
             trimmed.Contains("fmt.", StringComparison.Ordinal) ||
             trimmed.Contains("go ", StringComparison.Ordinal)))
        {
            return "go";
        }

        // Python
        if (Regex.IsMatch(trimmed,
                @"(?:^\s*(?:async\s+)?def\s+[a-zA-Z_]\w*\s*\([^)]*\)\s*(?:->\s*[^:\r\n]+)?:\s*$|^\s*class\s+[A-Za-z_]\w*(?:\([^)]*\))?:\s*$|^\s*from\s+[\w.]+\s+import\s+\w+|^\s*import\s+[\w.]+(?:\s+as\s+\w+)?\s*$|\bif\s+__name__\s*==\s*['""]__main__['""]\s*:)",
                RegexOptions.Multiline))
        {
            return "python";
        }

        // Java
        if (Regex.IsMatch(trimmed, @"\b(?:public\s+static\s+void\s+main\s*\(|System\.out\.println\s*\()"))
            return "java";

        // TypeScript
        if (Regex.IsMatch(trimmed,
                @"(?:\binterface\s+[A-Za-z_]\w*\s*(?:<[^>]*>)?\s*\{|\btype\s+[A-Za-z_]\w*\s*(?:<[^>]*>)?\s*=|\b(?:const|let|function)\s+\w+\s*:\s*(?:string|number|boolean|void|unknown|never|Record<|Promise<))"))
        {
            return "typescript";
        }

        // JavaScript
        if (Regex.IsMatch(trimmed,
                @"(?:\b(?:const|let|var)\s+[A-Za-z_$]\w*\s*=|\bfunction\s+[A-Za-z_$]\w*\s*\(|\bconsole\.log\s*\(|\bexport\s+(?:default\s+)?(?:function|const|class)\b)"))
        {
            return "javascript";
        }

        // Bash / Shell
        if (trimmed.StartsWith("#!/bin/", StringComparison.Ordinal) ||
            trimmed.StartsWith("#!/usr/bin/env ", StringComparison.Ordinal) ||
            Regex.IsMatch(trimmed, @"^\s*(?:sudo|export|apt|apt-get|brew|cargo|dotnet|git|docker|kubectl|npm|pnpm|yarn|pip|curl|wget)\s+\S+", RegexOptions.Multiline))
        {
            return "bash";
        }

        // Dockerfile
        if (Regex.IsMatch(trimmed, @"^\s*FROM\s+\S+", RegexOptions.Multiline) &&
            Regex.IsMatch(trimmed, @"^\s*(?:RUN|COPY|WORKDIR|CMD|ENTRYPOINT|EXPOSE)\s+", RegexOptions.Multiline))
        {
            return "dockerfile";
        }

        // CSS
        if (Regex.IsMatch(trimmed, @"[.#@]?[a-zA-Z_-][\w-]*\s*\{[^}]*[a-zA-Z-]+\s*:\s*[^;{}]+;[^}]*\}"))
            return "css";

        // YAML (multi-line key: value pairs without braces/semicolons)
        if (lines.Length >= 2 &&
            !trimmed.Contains('{') &&
            !trimmed.Contains(';') &&
            lines.Count(l => Regex.IsMatch(l, @"^\s*[A-Za-z_][\w.-]*:\s*(?:\S.*)?$")) >= 2)
        {
            return "yaml";
        }

        return null;
    }

    private static List<ZhihuBlock> ReadBlocks(INode parent, FootnoteContext footnotes, string? paragraphId = null, bool inlineImages = false)
    {
        var blocks = new List<ZhihuBlock>();
        var pending = new List<ZhihuInline>();

        void Flush()
        {
            if (pending.Count > 0 && pending.Any(i => i is not TextInline t || !string.IsNullOrWhiteSpace(t.Text)))
                blocks.Add(new ParagraphBlock(pending.ToArray(), paragraphId));
            pending.Clear();
        }

        var children = parent.ChildNodes.ToArray();
        for (var idx = 0; idx < children.Length; idx++)
        {
            var node = children[idx];
            if (node is not IElement element)
            {
                pending.AddRange(ReadInline(node, footnotes));
                continue;
            }

            var tag = element.LocalName;
            if (ReadVideoBlock(element) is { } video)
            {
                Flush();
                blocks.Add(video);
                continue;
            }

            var isBlock = tag is "p" or "blockquote" or "pre" or "ul" or "ol" or "figure" or "table" or "hr" or "details"
                || (tag == "img" && !IsMath(element) && !inlineImages && !IsStickerImage(element, ReadImageDimension(element, "width")))
                || (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6')
                || IsLinkCard(element) || IsDisplayMath(element) || IsHighlightCodeBlock(element);

            if (!isBlock &&
                element.QuerySelector($"p,blockquote,pre,ul,ol,figure,table,hr,details,h1,h2,h3,h4,h5,h6,div,section,{VideoSelector}") is null &&
                tag is not ("div" or "section" or "article" or "li"))
            {
                pending.AddRange(ReadInline(element, footnotes));
                continue;
            }

            Flush();

            if (IsDisplayMath(element))
                blocks.Add(MathBlock(element));
            else if (IsHighlightCodeBlock(element))
                blocks.Add(ReadHighlightCodeBlock(element));
            else if (IsLinkCard(element))
                blocks.Add(new LinkCardBlock(
                    element.QuerySelector(".link-card-title")?.TextContent.Trim() ?? element.TextContent.Trim(),
                    NormalizeUrl(element.GetAttribute("href") ?? ""),
                    element.QuerySelector(".link-card-desc")?.TextContent.Trim()));
            else if (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6')
                blocks.Add(new HeadingBlock(tag[1] - '0', ReadInlines(element, footnotes)));
            else
                switch (tag)
                {
                    case "p":
                        var paragraphPid = element.GetAttribute("data-pid")?.Trim();
                        if (string.IsNullOrEmpty(paragraphPid))
                            paragraphPid = null;

                        var meaningful = element.ChildNodes.Where(n => n is not IText text || !string.IsNullOrWhiteSpace(text.Data)).ToArray();
                        if (meaningful.Length == 1 && meaningful[0] is IElement math && IsMath(math))
                        {
                            blocks.Add(MathBlock(math));
                            break;
                        }

                        // Handle Markdown embedded inside plain-text <p> blocks (including multi-<p> fenced code blocks)
                        if (IsPlainTextParagraph(element))
                        {
                            var pText = ExtractParagraphTextWithLineBreaks(element);
                            var fenceOpen = MarkdownFenceOpenRegex.Match(pText.Trim());
                            if (fenceOpen.Success && !pText.Contains('\n'))
                            {
                                var fenceChar = fenceOpen.Groups[1].Value[0];
                                var fenceLen = fenceOpen.Groups[1].Value.Length;
                                var rawLang = fenceOpen.Groups[2].Value.Trim();
                                var codeLines = new List<string>();
                                var scan = idx + 1;
                                var closed = false;
                                while (scan < children.Length)
                                {
                                    if (children[scan] is IText ws && string.IsNullOrWhiteSpace(ws.Data))
                                    {
                                        scan++;
                                        continue;
                                    }
                                    if (children[scan] is IElement nextEl && nextEl.LocalName == "p" && IsPlainTextParagraph(nextEl))
                                    {
                                        var nextText = ExtractParagraphTextWithLineBreaks(nextEl);
                                        if (IsClosingFence(nextText.Trim(), fenceChar, fenceLen))
                                        {
                                            closed = true;
                                            idx = scan;
                                            break;
                                        }
                                        codeLines.Add(nextText);
                                        scan++;
                                        continue;
                                    }
                                    break;
                                }
                                if (closed)
                                {
                                    var codeStr = string.Join("\n", codeLines);
                                    blocks.Add(new CodeBlock(codeStr, NormalizeCodeLanguage(rawLang, codeStr)));
                                    break;
                                }
                            }

                            if (EmbeddedMarkdownRegex.IsMatch(pText))
                            {
                                var mdBlocks = ParseMarkdownWithContext(pText, footnotes);
                                if (paragraphPid is not null && mdBlocks.Count == 1 && mdBlocks[0] is ParagraphBlock singlePara)
                                    mdBlocks[0] = singlePara with { ParagraphId = paragraphPid };
                                blocks.AddRange(mdBlocks);
                                break;
                            }
                        }

                        blocks.AddRange(ReadBlocks(element, footnotes, paragraphPid, inlineImages: meaningful.Length > 1));
                        break;
                    case "blockquote":
                        blocks.Add(ReadHtmlBlockquote(element, footnotes));
                        break;
                    case "pre":
                        blocks.Add(ReadPreCodeBlock(element));
                        break;
                    case "ul":
                    case "ol":
                        blocks.Add(ReadHtmlList(element, tag == "ol", footnotes));
                        break;
                    case "details":
                        blocks.Add(ReadHtmlDetails(element, footnotes));
                        break;
                    case "figure":
                        var caption = element.QuerySelector("figcaption")?.TextContent.Trim();
                        var images = element.QuerySelectorAll("img").ToArray();
                        if (images.Length > 0)
                        {
                            foreach (var image in images)
                                AddImage(blocks, image, caption);
                        }
                        else
                        {
                            foreach (var child in element.Children.Where(c => c.LocalName != "figcaption"))
                                blocks.AddRange(ReadBlocks(child, footnotes));
                        }
                        break;
                    case "img":
                        if (IsMath(element))
                            blocks.Add(MathBlock(element));
                        else
                            AddImage(blocks, element, null);
                        break;
                    case "table":
                        blocks.Add(ReadHtmlTable(element, footnotes));
                        break;
                    case "hr":
                        blocks.Add(new DividerBlock());
                        break;
                    default:
                        // Unknown and advertising containers have no native representation; retain their readable children.
                        blocks.AddRange(ReadBlocks(element, footnotes));
                        break;
                }
        }

        Flush();
        return blocks;
    }

    private static bool IsPlainTextParagraph(IElement element) =>
        element.ChildNodes.All(n => n is IText || (n is IElement el && el.LocalName == "br"));

    private static string ExtractParagraphTextWithLineBreaks(IElement element)
    {
        var sb = new StringBuilder();
        foreach (var child in element.ChildNodes)
        {
            if (child is IText text)
                sb.Append(text.Data);
            else if (child is IElement el && el.LocalName == "br")
                sb.Append('\n');
        }
        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static ZhihuBlock ReadHtmlBlockquote(IElement element, FootnoteContext footnotes)
    {
        var innerBlocks = ReadBlocks(element, footnotes);
        if (innerBlocks.Count > 0 && innerBlocks[0] is ParagraphBlock firstPara && firstPara.Inlines.Count > 0)
        {
            var firstText = ToPlainText(firstPara.Inlines).Trim();
            var match = MarkdownCalloutHeaderRegex.Match(firstText);
            if (match.Success)
            {
                var kind = ParseCalloutKind(match.Groups[1].Value);
                var title = match.Groups[2].Success && !string.IsNullOrWhiteSpace(match.Groups[2].Value)
                    ? match.Groups[2].Value.Trim()
                    : null;
                return new CalloutBlock(kind, title, innerBlocks.Skip(1).ToArray());
            }
        }
        return new QuoteBlock(innerBlocks);
    }

    private static ZhihuBlock ReadHtmlList(IElement listElement, bool ordered, FootnoteContext footnotes)
    {
        var liElements = listElement.Children.Where(e => e.LocalName == "li").ToArray();
        var hasCheckbox = liElements.Any(li => li.QuerySelector(":scope > input[type='checkbox'], :scope > p > input[type='checkbox']") is not null);

        if (hasCheckbox)
        {
            var taskItems = new List<TaskListItem>();
            foreach (var li in liElements)
            {
                var checkbox = li.QuerySelector(":scope > input[type='checkbox'], :scope > p > input[type='checkbox']");
                bool? isChecked = checkbox is null ? null : checkbox.HasAttribute("checked");
                checkbox?.Remove();
                taskItems.Add(new TaskListItem(isChecked, ReadBlocks(li, footnotes), IndentLevel: 0));
            }
            return new TaskListBlock(taskItems);
        }

        var items = liElements
            .Select(e => (IReadOnlyList<ZhihuBlock>)ReadBlocks(e, footnotes))
            .ToArray();

        if (ordered && int.TryParse(listElement.GetAttribute("start"), out var startNumber) && startNumber != 1)
            return new OrderedListBlock(startNumber, items);

        return new ListBlock(ordered, items);
    }

    private static DetailsBlock ReadHtmlDetails(IElement detailsElement, FootnoteContext footnotes)
    {
        var summaryElement = detailsElement.Children.FirstOrDefault(c => c.LocalName == "summary");
        IReadOnlyList<ZhihuInline> summary = summaryElement is not null
            ? ReadInlines(summaryElement, footnotes)
            : [new TextInline("详情")];

        var bodyBlocks = new List<ZhihuBlock>();
        var pending = new List<ZhihuInline>();

        void Flush()
        {
            if (pending.Count > 0 && pending.Any(i => i is not TextInline t || !string.IsNullOrWhiteSpace(t.Text)))
                bodyBlocks.Add(new ParagraphBlock(pending.ToArray()));
            pending.Clear();
        }

        foreach (var child in detailsElement.ChildNodes)
        {
            if (ReferenceEquals(child, summaryElement))
                continue;
            if (child is IElement el)
            {
                Flush();
                var tag = el.LocalName;
                if (ReadVideoBlock(el) is { } video)
                    bodyBlocks.Add(video);
                else if (tag is "p" or "div" or "ul" or "ol" or "pre" or "blockquote" or "table" or "figure" or "hr" or "details" or "section"
                    || (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6'))
                {
                    foreach (var b in ReadElementAsBlocks(el, footnotes))
                        bodyBlocks.Add(b);
                }
                else
                {
                    pending.AddRange(ReadInline(el, footnotes));
                }
            }
            else
            {
                pending.AddRange(ReadInline(child, footnotes));
            }
        }
        Flush();

        return new DetailsBlock(summary, bodyBlocks, detailsElement.HasAttribute("open"));
    }

    private static List<ZhihuBlock> ReadElementAsBlocks(IElement element, FootnoteContext footnotes)
    {
        var container = element.Owner!.CreateElement("div");
        container.AppendChild(element.Clone(true));
        return ReadBlocks(container, footnotes);
    }

    private static ZhihuBlock ReadHtmlTable(IElement element, FootnoteContext footnotes)
    {
        var plainHeaders = new List<IReadOnlyList<string>>();
        var plainRows = new List<IReadOnlyList<string>>();
        var richHeaders = new List<IReadOnlyList<RichTableCell>>();
        var richRows = new List<IReadOnlyList<RichTableCell>>();
        var alignments = new List<ZhihuTableAlignment>();
        var hasRichFormatting = false;
        var hasAlignment = false;

        foreach (var row in element.QuerySelectorAll("tr"))
        {
            var cells = row.Children.Where(c => c.LocalName is "td" or "th").ToArray();
            if (cells.Length == 0)
                continue;

            var plainValues = new string[cells.Length];
            var richValues = new RichTableCell[cells.Length];

            for (var c = 0; c < cells.Length; c++)
            {
                var cell = cells[c];
                var inlines = TrimInlineList(ReadInlines(cell, footnotes));
                var plain = Regex.Replace(cell.TextContent, @"\s+", " ").Trim();
                plainValues[c] = plain;
                richValues[c] = new RichTableCell(inlines, plain);

                if (inlines.Any(i => i is not TextInline))
                    hasRichFormatting = true;

                var cellAlign = ExtractCellAlignment(cell);
                if (cellAlign != ZhihuTableAlignment.Default)
                {
                    hasAlignment = true;
                    while (alignments.Count <= c)
                        alignments.Add(ZhihuTableAlignment.Default);
                    if (alignments[c] == ZhihuTableAlignment.Default)
                        alignments[c] = cellAlign;
                }
            }

            if (row.ParentElement?.LocalName == "thead" || cells.All(c => c.LocalName == "th"))
            {
                plainHeaders.Add(plainValues);
                richHeaders.Add(richValues);
            }
            else
            {
                plainRows.Add(plainValues);
                richRows.Add(richValues);
            }
        }

        if (hasRichFormatting || hasAlignment)
            return new RichTableBlock(richHeaders, richRows, alignments);

        return new TableBlock(plainHeaders, plainRows);
    }

    private static ZhihuTableAlignment ExtractCellAlignment(IElement cell)
    {
        var align = cell.GetAttribute("align")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(align))
        {
            var style = cell.GetAttribute("style");
            if (!string.IsNullOrEmpty(style))
            {
                var m = Regex.Match(style, @"text-align\s*:\s*(left|center|right)", RegexOptions.IgnoreCase);
                if (m.Success)
                    align = m.Groups[1].Value.ToLowerInvariant();
            }
        }

        return align switch
        {
            "left" => ZhihuTableAlignment.Left,
            "center" => ZhihuTableAlignment.Center,
            "right" => ZhihuTableAlignment.Right,
            _ => ZhihuTableAlignment.Default
        };
    }

    private static IReadOnlyList<ZhihuInline> ReadInlines(INode parent, FootnoteContext footnotes, bool allowMentions = true) =>
        parent.ChildNodes.SelectMany(n => ReadInline(n, footnotes, allowMentions)).ToArray();

    private static IEnumerable<ZhihuInline> ReadInline(INode node, FootnoteContext footnotes, bool allowMentions = true)
    {
        if (node is IText text)
        {
            var normalized = Regex.Replace(text.Data, @"\s+", " ");
            var start = 0;
            if (allowMentions && normalized.Contains('@'))
            {
                foreach (Match mention in MentionRegex.Matches(normalized))
                {
                    if (mention.Index > start)
                        yield return new TextInline(normalized[start..mention.Index]);
                    yield return new MentionInline(mention.Value);
                    start = mention.Index + mention.Length;
                }
            }
            if (start < normalized.Length || normalized.Length == 0)
                yield return new TextInline(normalized[start..]);
            yield break;
        }
        if (node is not IElement element || element.LocalName is "script" or "style" or "iframe" or "video")
            yield break;
        if (IsMath(element))
        {
            var tex = element.GetAttribute("data-tex") ?? "";
            yield return new MathInline(tex, EquationUrl(tex));
            yield break;
        }

        // Zhihu citation reference: <sup data-text="..." data-url="..." data-numero="1" class="reference">
        if (IsZhihuReferenceSup(element))
        {
            var numero = element.GetAttribute("data-numero");
            if (string.IsNullOrWhiteSpace(numero))
            {
                var textMatch = Regex.Match(element.TextContent, @"\d+");
                if (textMatch.Success)
                    numero = textMatch.Value;
            }
            var dataText = element.GetAttribute("data-text");
            var dataUrl = element.GetAttribute("data-url");
            if (string.IsNullOrWhiteSpace(dataUrl))
            {
                var href = element.QuerySelector("a")?.GetAttribute("href");
                if (!string.IsNullOrWhiteSpace(href) && !href.StartsWith('#'))
                    dataUrl = href;
            }
            yield return footnotes.RegisterHtmlReference(numero, dataText, dataUrl);
            yield break;
        }

        if (element.LocalName == "a")
        {
            var href = element.GetAttribute("href");
            var displayText = element.TextContent.Trim();
            var url = NormalizeWebResource(href);
            if (allowMentions && displayText.Length > 0 &&
                (element.ClassList.Contains("comment_mention") ||
                 (displayText.StartsWith('@') && (element.HasAttribute("data-hash") || IsProfileLink(url)))))
            {
                yield return new MentionInline(displayText, url);
                yield break;
            }

            var isSticker = element.ClassList.Contains("comment_sticker");
            if ((isSticker || element.ClassList.Contains("comment_img")) &&
                (NormalizeWebResource(element.GetAttribute("data-original")) ?? url) is { } imageUrl)
            {
                var alt = FirstNonBlank(element.GetAttribute("alt"), element.GetAttribute("title"),
                    element.QuerySelector("img")?.GetAttribute("alt"), displayText);
                yield return new InlineImageInline(imageUrl, alt, isSticker,
                    ReadImageDimension(element, "width"), ReadImageDimension(element, "height"));
                yield break;
            }

            yield return new LinkInline(NormalizeUrl(href ?? ""), ReadInlines(element, footnotes, allowMentions: false));
            yield break;
        }

        if (element.LocalName == "img")
        {
            if (ReadImageResource(element) is { } url)
            {
                var width = ReadImageDimension(element, "width");
                yield return new InlineImageInline(url, element.GetAttribute("alt"), IsStickerImage(element, width),
                    width, ReadImageDimension(element, "height"));
            }
            yield break;
        }

        var children = ReadInlines(element, footnotes, allowMentions);
        switch (element.LocalName)
        {
            case "strong":
            case "b": yield return new BoldInline(children); break;
            case "em":
            case "i": yield return new ItalicInline(children); break;
            case "del":
            case "s": yield return new StrikethroughInline(children); break;
            case "mark": yield return new HighlightInline(children); break;
            case "u": yield return new UnderlineInline(children); break;
            case "sup": yield return new SuperscriptInline(children); break;
            case "sub": yield return new SubscriptInline(children); break;
            case "kbd": yield return new KeyboardInline(element.TextContent.Trim()); break;
            case "code": yield return new CodeInline(element.TextContent); break;
            case "br": yield return new LineBreakInline(); break;
            default:
                foreach (var child in children)
                    yield return child;
                break;
        }
    }

    private static bool IsZhihuReferenceSup(IElement element) =>
        element.LocalName == "sup" &&
        (element.ClassList.Contains("reference") ||
         element.HasAttribute("data-text") ||
         element.HasAttribute("data-url") ||
         string.Equals(element.GetAttribute("data-draft-type"), "reference", StringComparison.OrdinalIgnoreCase));

    private static bool IsMath(IElement element) => element.ClassList.Contains("ztext-math") && element.HasAttribute("data-tex");
    private static bool IsDisplayMath(IElement element) => IsMath(element) &&
        (element.GetAttribute("data-display") == "block" || element.ClassList.Contains("ztext-math-block"));
    private static bool IsLinkCard(IElement element) => element.LocalName == "a" &&
        (element.ClassList.Contains("link-card") || element.GetAttribute("data-draft-type") == "link-card");
    private static bool IsProfileLink(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.AbsolutePath.StartsWith("/people/", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.StartsWith("/org/", StringComparison.OrdinalIgnoreCase));

    private static bool IsStickerImage(IElement element, int width) => width is > 0 and <= 64 ||
        element.ClassList.Contains("sticker") || element.ClassList.Contains("comment_sticker") ||
        element.ClassList.Contains("ztext-gif");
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

    private static string? NormalizeWebResource(string? value)
    {
        var normalized = NormalizeUrl(value ?? "");
        return normalized.Length > 0 && !normalized.StartsWith('#') &&
            Uri.TryCreate(ZhihuWebRoot, normalized, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri : null;
    }

    private static string? ReadImageResource(IElement image) =>
        NormalizeWebResource(image.GetAttribute("data-original")) ??
        NormalizeWebResource(image.GetAttribute("data-actualsrc")) ??
        NormalizeWebResource(image.GetAttribute("src"));

    private static int ReadImageDimension(IElement element, string name) =>
        int.TryParse(FirstNonBlank(element.GetAttribute($"data-{name}"),
            element.GetAttribute($"data-raw{name}"), element.GetAttribute(name)), out var size) && size > 0 ? size : 0;

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static bool TryGetZhihuVideoLink(string? raw, out string id, out string? url)
    {
        id = "";
        url = NormalizeWebResource(raw);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !(uri.Host.Equals("v.vzuu.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals("zhihu.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".zhihu.com", StringComparison.OrdinalIgnoreCase)))
            return false;

        var match = VideoPathRegex.Match(uri.AbsolutePath);
        if (!match.Success)
            return false;
        id = match.Groups[1].Value;
        return true;
    }

    private static VideoBlock? ReadVideoBlock(IElement element)
    {
        if (element.LocalName != "figure" && !element.ClassList.Contains("RichText-video"))
            return ReadVideoElement(element);

        var wrapper = ReadVideoElement(element);
        foreach (var child in element.QuerySelectorAll($"{VideoSelector},a[href]"))
        {
            if (ReadVideoElement(child, inVideoWrapper: true) is not { } video)
                continue;
            return new VideoBlock(
                FirstNonBlank(wrapper?.VideoId, video.VideoId) ?? "",
                wrapper?.Title ?? video.Title,
                wrapper?.PosterUrl ?? video.PosterUrl,
                video.SourceUrl ?? wrapper?.SourceUrl,
                video.DirectPlayUrl);
        }
        return wrapper;
    }

    private static VideoBlock? ReadVideoElement(IElement element, bool inVideoWrapper = false)
    {
        var isVideo = element.LocalName == "video";
        var isFrame = element.LocalName == "iframe";
        var marked = element.ClassList.Contains("video-box") || element.ClassList.Contains("RichText-video") ||
            string.Equals(element.GetAttribute("data-draft-type"), "video", StringComparison.OrdinalIgnoreCase) ||
            element.HasAttribute("data-lens-id") || element.HasAttribute("data-video-id");
        if (!isVideo && !isFrame && !marked && !(inVideoWrapper && element.LocalName == "a"))
            return null;

        var rawLink = element.GetAttribute(isFrame ? "src" : "href");
        var hasVideoLink = TryGetZhihuVideoLink(rawLink, out var urlId, out var link);
        if (isFrame && !hasVideoLink)
            return null;

        var id = isFrame ? urlId : FirstNonBlank(element.GetAttribute("data-lens-id"), element.GetAttribute("data-video-id"), urlId);
        var direct = isVideo
            ? NormalizeWebResource(element.GetAttribute("src")) ?? element.QuerySelectorAll("source[src]")
                .Select(source => NormalizeWebResource(source.GetAttribute("src"))).FirstOrDefault(url => url is not null)
            : null;
        if (id is null && direct is null)
            return null;

        var title = new[]
        {
            element.GetAttribute("data-name"), element.QuerySelector(".video-box-title")?.TextContent,
            element.GetAttribute("title"), element.LocalName == "a" ? element.TextContent : null
        }.Select(value => value?.Trim()).FirstOrDefault(value => !string.IsNullOrEmpty(value) &&
            value != "点击播放" && value != rawLink?.Trim() && !value.StartsWith("//", StringComparison.Ordinal) &&
            !(Uri.TryCreate(value, UriKind.Absolute, out var titleUri) && titleUri.Scheme is "http" or "https"));
        var thumbnail = element.QuerySelector("img.thumbnail");
        var poster = NormalizeWebResource(element.GetAttribute("data-poster")) ??
            (thumbnail is null ? null : ReadImageResource(thumbnail)) ??
            NormalizeWebResource(element.GetAttribute("poster"));
        var sourceUrl = link ?? (id is null ? direct : $"https://www.zhihu.com/video/{Uri.EscapeDataString(id)}");
        return new VideoBlock(id ?? "", title, poster, sourceUrl, direct);
    }

    private static CodeBlock ReadPreCodeBlock(IElement preElement, IElement? container = null)
    {
        var code = preElement.QuerySelector("code") ?? preElement;
        var text = ReadCodeText(code);
        var rawLanguage = ExtractCodeLanguage(code, preElement, container);
        return new CodeBlock(text, NormalizeCodeLanguage(rawLanguage, text));
    }

    private static CodeBlock ReadHighlightCodeBlock(IElement highlightElement)
    {
        var pre = highlightElement.QuerySelector("pre");
        if (pre is not null)
            return ReadPreCodeBlock(pre, highlightElement);
        var code = highlightElement.QuerySelector("code") ?? highlightElement;
        var text = ReadCodeText(code);
        var rawLanguage = ExtractCodeLanguage(code, highlightElement, null);
        return new CodeBlock(text, NormalizeCodeLanguage(rawLanguage, text));
    }

    private static string? ExtractCodeLanguage(params IElement?[] elements)
    {
        foreach (var el in elements)
        {
            if (el is null)
                continue;
            var dataLang = el.GetAttribute("data-lang") ?? el.GetAttribute("data-language") ?? el.GetAttribute("lang");
            if (!string.IsNullOrWhiteSpace(dataLang))
                return dataLang.Trim();
            foreach (var cls in el.ClassList)
            {
                if (cls.StartsWith("language-", StringComparison.OrdinalIgnoreCase) && cls.Length > "language-".Length)
                    return cls["language-".Length..];
                if (cls.StartsWith("lang-", StringComparison.OrdinalIgnoreCase) && cls.Length > "lang-".Length)
                    return cls["lang-".Length..];
                if (cls.StartsWith("highlight-source-", StringComparison.OrdinalIgnoreCase) && cls.Length > "highlight-source-".Length)
                    return cls["highlight-source-".Length..];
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
        var footnotes = new FootnoteContext();
        var blocks = ParseMarkdownWithContext(markdown, footnotes);
        footnotes.FlushUnreferencedMarkdownDefinitions();
        if (footnotes.BuildFootnotesBlock() is { } footnotesBlock)
            blocks.Add(footnotesBlock);
        return blocks;
    }

    private static List<ZhihuBlock> ParseMarkdownWithContext(string markdown, FootnoteContext footnotes)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var filteredLines = ExtractMarkdownFootnoteDefinitions(rawLines, footnotes);
        return ParseMarkdownLines(filteredLines, footnotes);
    }

    private static string[] ExtractMarkdownFootnoteDefinitions(string[] lines, FootnoteContext footnotes)
    {
        var kept = new List<string>(lines.Length);
        char? inFenceChar = null;
        var inFenceLen = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (inFenceChar.HasValue)
            {
                kept.Add(line);
                if (IsClosingFence(trimmed, inFenceChar.Value, inFenceLen))
                    inFenceChar = null;
                continue;
            }

            var fenceOpen = MarkdownFenceOpenRegex.Match(line);
            if (fenceOpen.Success)
            {
                inFenceChar = fenceOpen.Groups[1].Value[0];
                inFenceLen = fenceOpen.Groups[1].Value.Length;
                kept.Add(line);
                continue;
            }

            var defMatch = MarkdownFootnoteDefRegex.Match(line);
            if (defMatch.Success)
            {
                var id = defMatch.Groups[1].Value.Trim();
                var body = new StringBuilder(defMatch.Groups[2].Value.Trim());
                while (i + 1 < lines.Length && (lines[i + 1].StartsWith("  ", StringComparison.Ordinal) || lines[i + 1].StartsWith('\t')))
                {
                    var cont = lines[i + 1].Trim();
                    if (string.IsNullOrEmpty(cont))
                        break;
                    if (body.Length > 0)
                        body.Append(' ');
                    body.Append(cont);
                    i++;
                }

                if (!footnotes.MarkdownDefinitions.ContainsKey(id))
                    footnotes.DefinitionOrder.Add(id);
                footnotes.MarkdownDefinitions[id] = body.ToString();
                continue;
            }

            kept.Add(line);
        }

        return kept.ToArray();
    }

    private static List<ZhihuBlock> ParseMarkdownLines(string[] lines, FootnoteContext footnotes)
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
            var fenceOpen = MarkdownFenceOpenRegex.Match(line);
            if (fenceOpen.Success)
            {
                var fenceChar = fenceOpen.Groups[1].Value[0];
                var fenceLen = fenceOpen.Groups[1].Value.Length;
                var rawLang = fenceOpen.Groups[2].Value.Trim();
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !IsClosingFence(lines[i].Trim(), fenceChar, fenceLen))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length)
                    i++; // skip closing fence
                var codeText = string.Join("\n", codeLines);
                blocks.Add(new CodeBlock(codeText, NormalizeCodeLanguage(rawLang, codeText)));
                continue;
            }

            // Block math ($$...$$ single-line or multi-line)
            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                if (trimmed.Length > 4 && trimmed.EndsWith("$$", StringComparison.Ordinal))
                {
                    var tex = trimmed[2..^2].Trim();
                    blocks.Add(new MathBlock(tex, EquationUrl(tex)));
                    i++;
                    continue;
                }

                var mathLines = new List<string>();
                var afterOpen = trimmed[2..].Trim();
                if (!string.IsNullOrEmpty(afterOpen))
                    mathLines.Add(afterOpen);
                i++;
                while (i < lines.Length)
                {
                    var currentTrimmed = lines[i].Trim();
                    if (currentTrimmed.EndsWith("$$", StringComparison.Ordinal))
                    {
                        var beforeClose = currentTrimmed[..^2].Trim();
                        if (!string.IsNullOrEmpty(beforeClose))
                            mathLines.Add(beforeClose);
                        i++;
                        break;
                    }
                    mathLines.Add(lines[i]);
                    i++;
                }
                var fullTex = string.Join("\n", mathLines).Trim();
                blocks.Add(new MathBlock(fullTex, EquationUrl(fullTex)));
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
                blocks.Add(new HeadingBlock(level, ParseMarkdownInlines(headingText, footnotes)));
                i++;
                continue;
            }

            // GFM Table
            if (i + 1 < lines.Length && TryParseGfmTable(lines, ref i, footnotes, out var tableBlock))
            {
                blocks.Add(tableBlock);
                continue;
            }

            // Blockquote & GitHub-style Callout (> [!NOTE] ...)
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

                if (quoteLines.Count > 0)
                {
                    var calloutMatch = MarkdownCalloutHeaderRegex.Match(quoteLines[0].Trim());
                    if (calloutMatch.Success)
                    {
                        var kind = ParseCalloutKind(calloutMatch.Groups[1].Value);
                        var customTitle = calloutMatch.Groups[2].Success && !string.IsNullOrWhiteSpace(calloutMatch.Groups[2].Value)
                            ? calloutMatch.Groups[2].Value.Trim()
                            : null;
                        var innerBlocks = ParseMarkdownLines(quoteLines.Skip(1).ToArray(), footnotes);
                        blocks.Add(new CalloutBlock(kind, customTitle, innerBlocks));
                        continue;
                    }
                }

                blocks.Add(new QuoteBlock(ParseMarkdownLines(quoteLines.ToArray(), footnotes)));
                continue;
            }

            // Lists (unordered, ordered, task list, nested)
            if (TryMatchListLine(line, out var baseIndent, out var isOrdered, out _, out _))
            {
                blocks.Add(ParseMarkdownList(lines, ref i, baseIndent, isOrdered, footnotes));
                continue;
            }

            // Standalone image line: ![alt](url)
            var standaloneImg = MarkdownStandaloneImageRegex.Match(trimmed);
            if (standaloneImg.Success)
            {
                var alt = standaloneImg.Groups[1].Value.Trim();
                var url = NormalizeUrl(standaloneImg.Groups[2].Value.Trim());
                blocks.Add(new ImageBlock(url, string.IsNullOrWhiteSpace(alt) ? null : alt));
                i++;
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
                if (paragraphLines.Count > 0 && IsMarkdownBlockStart(lines, i))
                    break;
                paragraphLines.Add(currentTrimmed);
                i++;
            }
            if (paragraphLines.Count > 0)
            {
                var inlines = ParseMarkdownInlines(string.Join(" ", paragraphLines), footnotes);
                if (inlines.Count > 0)
                    blocks.Add(new ParagraphBlock(inlines));
            }
        }

        return blocks;
    }

    private static bool IsClosingFence(string trimmed, char fenceChar, int minLength)
    {
        if (trimmed.Length < minLength)
            return false;
        var count = 0;
        while (count < trimmed.Length && trimmed[count] == fenceChar)
            count++;
        return count >= minLength && count == trimmed.Length;
    }

    private static ZhihuCalloutKind ParseCalloutKind(string raw) => raw.ToUpperInvariant() switch
    {
        "TIP" => ZhihuCalloutKind.Tip,
        "IMPORTANT" => ZhihuCalloutKind.Important,
        "WARNING" => ZhihuCalloutKind.Warning,
        "CAUTION" => ZhihuCalloutKind.Caution,
        _ => ZhihuCalloutKind.Note
    };

    private static bool TryParseGfmTable(
        string[] lines,
        ref int index,
        FootnoteContext footnotes,
        out RichTableBlock table)
    {
        table = null!;
        var headerLine = lines[index].Trim();
        var sepLine = lines[index + 1].Trim();

        if (!headerLine.Contains('|') || !sepLine.Contains('|'))
            return false;

        var sepCells = SplitTableRow(sepLine);
        if (sepCells.Count == 0 || !sepCells.All(c => TableSeparatorCellRegex.IsMatch(c)))
            return false;

        var headerRawCells = SplitTableRow(headerLine);
        if (headerRawCells.Count == 0)
            return false;

        var alignments = sepCells.Select(ParseTableAlignment).ToArray();
        var colCount = Math.Max(headerRawCells.Count, alignments.Length);

        RichTableCell[] BuildRow(List<string> rawCells)
        {
            var result = new RichTableCell[colCount];
            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < rawCells.Count ? rawCells[c].Trim() : "";
                var inlines = ParseMarkdownInlines(cellText, footnotes);
                result[c] = new RichTableCell(inlines, ToPlainText(inlines));
            }
            return result;
        }

        var headers = new List<IReadOnlyList<RichTableCell>> { BuildRow(headerRawCells) };
        var rows = new List<IReadOnlyList<RichTableCell>>();

        index += 2;
        while (index < lines.Length)
        {
            var rowLine = lines[index].Trim();
            if (string.IsNullOrEmpty(rowLine) || !rowLine.Contains('|'))
                break;
            if (MarkdownFenceOpenRegex.IsMatch(lines[index]) ||
                MarkdownHeadingRegex.IsMatch(lines[index]) ||
                rowLine.StartsWith('>'))
                break;

            rows.Add(BuildRow(SplitTableRow(rowLine)));
            index++;
        }

        var paddedAlignments = new ZhihuTableAlignment[colCount];
        for (var c = 0; c < colCount; c++)
            paddedAlignments[c] = c < alignments.Length ? alignments[c] : ZhihuTableAlignment.Default;

        table = new RichTableBlock(headers, rows, paddedAlignments);
        return true;
    }

    private static List<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith(@"\|", StringComparison.Ordinal))
            trimmed = trimmed[..^1];

        var cells = new List<string>();
        var current = new StringBuilder();
        var inCode = false;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (ch == '`')
            {
                inCode = !inCode;
                current.Append(ch);
                continue;
            }
            if (ch == '|' && !inCode)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(ch);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static ZhihuTableAlignment ParseTableAlignment(string sepCell)
    {
        var t = sepCell.Trim();
        var left = t.StartsWith(':');
        var right = t.EndsWith(':');
        return (left, right) switch
        {
            (true, true) => ZhihuTableAlignment.Center,
            (true, false) => ZhihuTableAlignment.Left,
            (false, true) => ZhihuTableAlignment.Right,
            _ => ZhihuTableAlignment.Default
        };
    }

    private static int GetIndentWidth(string whitespace)
    {
        var width = 0;
        foreach (var ch in whitespace)
            width += ch == '\t' ? 4 : 1;
        return width;
    }

    private static bool TryMatchListLine(
        string line,
        out int indent,
        out bool ordered,
        out int orderNumber,
        out string content)
    {
        var unordered = MarkdownUnorderedListRegex.Match(line);
        if (unordered.Success)
        {
            indent = GetIndentWidth(unordered.Groups[1].Value);
            ordered = false;
            orderNumber = 0;
            content = unordered.Groups[2].Value;
            return true;
        }

        var orderedMatch = MarkdownOrderedListRegex.Match(line);
        if (orderedMatch.Success)
        {
            indent = GetIndentWidth(orderedMatch.Groups[1].Value);
            ordered = true;
            int.TryParse(orderedMatch.Groups[2].Value, out orderNumber);
            content = orderedMatch.Groups[3].Value;
            return true;
        }

        indent = 0;
        ordered = false;
        orderNumber = 0;
        content = "";
        return false;
    }

    private static ZhihuBlock ParseMarkdownList(
        string[] lines,
        ref int index,
        int baseIndent,
        bool ordered,
        FootnoteContext footnotes)
    {
        var rawItems = new List<(bool? IsChecked, List<ZhihuBlock> Blocks)>();
        var firstOrderNumber = 1;
        var hasFirstOrder = false;

        while (index < lines.Length)
        {
            var current = lines[index];
            if (string.IsNullOrWhiteSpace(current))
            {
                // Peek next non-blank line: continue list only if it's a nested item or same-type item at baseIndent
                var peek = index + 1;
                while (peek < lines.Length && string.IsNullOrWhiteSpace(lines[peek]))
                    peek++;
                if (peek < lines.Length &&
                    TryMatchListLine(lines[peek], out var peekIndent, out var peekOrdered, out _, out var peekContent) &&
                    (peekIndent > baseIndent ||
                     (peekIndent == baseIndent &&
                      peekOrdered == ordered &&
                      (rawItems.Count == 0 ||
                       rawItems.Any(it => it.IsChecked.HasValue) == MarkdownTaskPrefixRegex.IsMatch(peekContent.TrimStart())))))
                {
                    index = peek;
                    continue;
                }
                break;
            }

            if (TryMatchListLine(current, out var itemIndent, out var itemOrdered, out var itemNumber, out var itemContent))
            {
                if (itemIndent < baseIndent)
                    break;

                if (itemIndent > baseIndent)
                {
                    var nestedList = ParseMarkdownList(lines, ref index, itemIndent, itemOrdered, footnotes);
                    if (rawItems.Count > 0)
                        rawItems[^1].Blocks.Add(nestedList);
                    else
                        rawItems.Add((null, [nestedList]));
                    continue;
                }

                // Same indent level: stop if list type switches (e.g. unordered -> ordered)
                if (itemOrdered != ordered)
                    break;

                if (ordered && !hasFirstOrder)
                {
                    firstOrderNumber = itemNumber;
                    hasFirstOrder = true;
                }

                bool? isChecked = null;
                var taskMatch = MarkdownTaskPrefixRegex.Match(itemContent.TrimStart());
                if (taskMatch.Success)
                {
                    isChecked = taskMatch.Groups[1].Value is "x" or "X";
                    itemContent = taskMatch.Groups[2].Value;
                }

                var itemBlocks = new List<ZhihuBlock>
                {
                    new ParagraphBlock(ParseMarkdownInlines(itemContent.Trim(), footnotes))
                };
                rawItems.Add((isChecked, itemBlocks));
                index++;
                continue;
            }

            // Indented continuation line belonging to current list item
            var leadingSpaces = current.Length - current.TrimStart(' ', '\t').Length;
            var contIndent = GetIndentWidth(current[..leadingSpaces]);
            if (contIndent > baseIndent && rawItems.Count > 0)
            {
                var contTrimmed = current.Trim();
                if (rawItems[^1].Blocks.Count > 0 && rawItems[^1].Blocks[^1] is ParagraphBlock lastPara)
                {
                    var merged = new List<ZhihuInline>(lastPara.Inlines) { new TextInline(" ") };
                    merged.AddRange(ParseMarkdownInlines(contTrimmed, footnotes));
                    rawItems[^1].Blocks[^1] = new ParagraphBlock(merged);
                }
                else
                {
                    rawItems[^1].Blocks.Add(new ParagraphBlock(ParseMarkdownInlines(contTrimmed, footnotes)));
                }
                index++;
                continue;
            }

            break;
        }

        if (rawItems.Any(item => item.IsChecked.HasValue))
        {
            return new TaskListBlock(rawItems
                .Select(item => new TaskListItem(item.IsChecked, item.Blocks, IndentLevel: baseIndent / 2))
                .ToArray());
        }

        var blockItems = rawItems
            .Select(item => (IReadOnlyList<ZhihuBlock>)item.Blocks)
            .ToArray();

        if (ordered && firstOrderNumber != 1)
            return new OrderedListBlock(firstOrderNumber, blockItems);

        return new ListBlock(ordered, blockItems);
    }

    private static bool IsMarkdownBlockStart(string[] lines, int index)
    {
        var line = lines[index];
        var trimmed = line.Trim();
        if (MarkdownFenceOpenRegex.IsMatch(line) ||
            trimmed.StartsWith("$$", StringComparison.Ordinal) ||
            trimmed.StartsWith('>') ||
            MarkdownHeadingRegex.IsMatch(line) ||
            MarkdownUnorderedListRegex.IsMatch(line) ||
            MarkdownOrderedListRegex.IsMatch(line) ||
            MarkdownDividerRegex.IsMatch(trimmed) ||
            MarkdownStandaloneImageRegex.IsMatch(trimmed))
        {
            return true;
        }

        if (index + 1 < lines.Length &&
            trimmed.Contains('|') &&
            lines[index + 1].Trim().Contains('|') &&
            SplitTableRow(lines[index + 1].Trim()).All(c => TableSeparatorCellRegex.IsMatch(c)))
        {
            return true;
        }

        return false;
    }

    private static IReadOnlyList<ZhihuInline> ParseMarkdownInlines(string text, FootnoteContext footnotes)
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
            if (text[i] == '\\' && i + 1 < text.Length && "\\`*_{}[]()#+-.!$~=<>|".Contains(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Inline code: `...` or ``code with `tick` ``
            if (text[i] == '`')
            {
                var tickCount = 1;
                while (i + tickCount < text.Length && text[i + tickCount] == '`')
                    tickCount++;

                var closeIdx = FindClosingBackticks(text, i + tickCount, tickCount);
                if (closeIdx >= 0)
                {
                    var codeContent = text[(i + tickCount)..closeIdx];
                    if (codeContent.Length >= 2 &&
                        codeContent[0] == ' ' &&
                        codeContent[^1] == ' ' &&
                        codeContent.Any(c => c != ' '))
                    {
                        codeContent = codeContent[1..^1];
                    }
                    FlushText();
                    inlines.Add(new CodeInline(codeContent));
                    i = closeIdx + tickCount;
                    continue;
                }
            }

            // Inline image: ![alt](url)
            if (text[i] == '!' && i + 1 < text.Length && text[i + 1] == '[')
            {
                var closeBracket = FindClosingBracket(text, i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    var closeParen = FindClosingParen(text, closeBracket + 1);
                    if (closeParen > closeBracket + 2)
                    {
                        var alt = text[(i + 2)..closeBracket];
                        var rawTarget = ExtractLinkDestination(text[(closeBracket + 2)..closeParen]);
                        if (!string.IsNullOrEmpty(rawTarget))
                        {
                            FlushText();
                            inlines.Add(new ImageInline(NormalizeUrl(rawTarget), string.IsNullOrWhiteSpace(alt) ? null : alt));
                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // Footnote reference: [^id]
            if (text[i] == '[' && i + 2 < text.Length && text[i + 1] == '^')
            {
                var closeBracket = text.IndexOf(']', i + 2);
                if (closeBracket > i + 2)
                {
                    var footnoteId = text[(i + 2)..closeBracket];
                    if (!footnoteId.Any(char.IsWhiteSpace) &&
                        (closeBracket + 1 >= text.Length || text[closeBracket + 1] != '('))
                    {
                        FlushText();
                        inlines.Add(footnotes.RegisterMarkdownRef(footnoteId));
                        i = closeBracket + 1;
                        continue;
                    }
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
                        var url = ExtractLinkDestination(text[(closeBracket + 2)..closeParen]);
                        if (!string.IsNullOrEmpty(url))
                        {
                            FlushText();
                            inlines.Add(new LinkInline(NormalizeUrl(url), ParseMarkdownInlines(label, footnotes)));
                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // Bare URL auto-link: https://... or http://...
            if ((text[i] == 'h' || text[i] == 'H') &&
                (i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                (text.AsSpan(i).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 text.AsSpan(i).StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                var urlMatch = BareUrlRegex.Match(text[i..]);
                if (urlMatch.Success)
                {
                    var rawUrl = TrimTrailingUrlPunctuation(urlMatch.Value);
                    if (rawUrl.Length > 8)
                    {
                        FlushText();
                        inlines.Add(new LinkInline(NormalizeUrl(rawUrl), [new TextInline(rawUrl)]));
                        i += rawUrl.Length;
                        continue;
                    }
                }
            }

            // Bold + Italic: ***...***
            if (text[i] == '*' && i + 2 < text.Length && text[i + 1] == '*' && text[i + 2] == '*')
            {
                var end = text.IndexOf("***", i + 3, StringComparison.Ordinal);
                if (end > i + 3)
                {
                    FlushText();
                    inlines.Add(new BoldInline([new ItalicInline(ParseMarkdownInlines(text[(i + 3)..end], footnotes))]));
                    i = end + 3;
                    continue;
                }
            }

            // Bold + Italic: ___...___ (word boundary safe)
            if (text[i] == '_' && i + 2 < text.Length && text[i + 1] == '_' && text[i + 2] == '_' &&
                (i == 0 || !IsWordChar(text[i - 1])))
            {
                var end = text.IndexOf("___", i + 3, StringComparison.Ordinal);
                if (end > i + 3 && (end + 3 >= text.Length || !IsWordChar(text[end + 3])))
                {
                    FlushText();
                    inlines.Add(new BoldInline([new ItalicInline(ParseMarkdownInlines(text[(i + 3)..end], footnotes))]));
                    i = end + 3;
                    continue;
                }
            }

            // Bold: **...**
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushText();
                    inlines.Add(new BoldInline(ParseMarkdownInlines(text[(i + 2)..end], footnotes)));
                    i = end + 2;
                    continue;
                }
            }

            // Bold: __...__ (word boundary safe)
            if (text[i] == '_' && i + 1 < text.Length && text[i + 1] == '_' &&
                (i == 0 || !IsWordChar(text[i - 1])))
            {
                var end = text.IndexOf("__", i + 2, StringComparison.Ordinal);
                if (end > i + 2 && (end + 2 >= text.Length || !IsWordChar(text[end + 2])))
                {
                    FlushText();
                    inlines.Add(new BoldInline(ParseMarkdownInlines(text[(i + 2)..end], footnotes)));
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
                    inlines.Add(new StrikethroughInline(ParseMarkdownInlines(text[(i + 2)..end], footnotes)));
                    i = end + 2;
                    continue;
                }
            }

            // Highlight: ==...==
            if (text[i] == '=' && i + 1 < text.Length && text[i + 1] == '=')
            {
                var end = text.IndexOf("==", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushText();
                    inlines.Add(new HighlightInline(ParseMarkdownInlines(text[(i + 2)..end], footnotes)));
                    i = end + 2;
                    continue;
                }
            }

            // Italic: *...*
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] != '*' && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = FindSingleDelimiter(text, i + 1, '*');
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]))
                {
                    FlushText();
                    inlines.Add(new ItalicInline(ParseMarkdownInlines(text[(i + 1)..end], footnotes)));
                    i = end + 1;
                    continue;
                }
            }

            // Italic: _..._ (word boundary safe so snake_case is preserved)
            if (text[i] == '_' && i + 1 < text.Length && text[i + 1] != '_' && !char.IsWhiteSpace(text[i + 1]) &&
                (i == 0 || !IsWordChar(text[i - 1])))
            {
                var end = FindSingleDelimiter(text, i + 1, '_');
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]) &&
                    (end + 1 >= text.Length || !IsWordChar(text[end + 1])))
                {
                    FlushText();
                    inlines.Add(new ItalicInline(ParseMarkdownInlines(text[(i + 1)..end], footnotes)));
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

    private static (IReadOnlyList<ZhihuInline> Inlines, string PlainText, string? Url) ParseFootnoteDefinitionBody(
        string rawDef,
        FootnoteContext footnotes)
    {
        if (string.IsNullOrWhiteSpace(rawDef))
            return ([], "", null);

        var inlines = ParseMarkdownInlines(rawDef, footnotes);
        var plain = ToPlainText(inlines);
        string? url = null;
        foreach (var inline in inlines)
        {
            if (inline is LinkInline link && !string.IsNullOrWhiteSpace(link.Url))
            {
                url = link.Url;
                break;
            }
        }
        return (inlines, plain, url);
    }

    private static string ExtractLinkDestination(string insideParens)
    {
        var trimmed = insideParens.Trim();
        if (trimmed.StartsWith('<'))
        {
            var closeAngle = trimmed.IndexOf('>');
            if (closeAngle > 1)
                return trimmed[1..closeAngle].Trim();
        }
        // Strip optional title after whitespace: url "title"
        var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        return spaceIdx > 0 ? trimmed[..spaceIdx].Trim() : trimmed;
    }

    private static string TrimTrailingUrlPunctuation(string url)
    {
        while (url.Length > 0)
        {
            var last = url[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
            {
                url = url[..^1];
                continue;
            }
            if (last == ')' && url.Count(c => c == ')') > url.Count(c => c == '('))
            {
                url = url[..^1];
                continue;
            }
            if (last == ']' && url.Count(c => c == ']') > url.Count(c => c == '['))
            {
                url = url[..^1];
                continue;
            }
            break;
        }
        return url;
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static int FindClosingBackticks(string text, int start, int count)
    {
        for (var j = start; j <= text.Length - count; j++)
        {
            if (text[j] != '`')
                continue;
            var run = 1;
            while (j + run < text.Length && text[j + run] == '`')
                run++;
            if (run == count)
                return j;
            j += run - 1;
        }
        return -1;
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

    private static int FindSingleDelimiter(string text, int start, char delimiter)
    {
        for (var j = start; j < text.Length; j++)
        {
            if (text[j] == '\\' && j + 1 < text.Length)
            {
                j++;
                continue;
            }
            if (text[j] == delimiter)
            {
                var prevSame = j > start && text[j - 1] == delimiter;
                var nextSame = j + 1 < text.Length && text[j + 1] == delimiter;
                if (!prevSame && !nextSame)
                    return j;
            }
        }
        return -1;
    }

    private static IReadOnlyList<ZhihuInline> TrimInlineList(IReadOnlyList<ZhihuInline> inlines)
    {
        if (inlines.Count == 0)
            return inlines;

        var list = inlines.ToList();
        if (list[0] is TextInline first)
        {
            var trimmed = first.Text.TrimStart();
            if (trimmed.Length == 0)
                list.RemoveAt(0);
            else
                list[0] = new TextInline(trimmed);
        }
        if (list.Count > 0 && list[^1] is TextInline last)
        {
            var trimmed = last.Text.TrimEnd();
            if (trimmed.Length == 0)
                list.RemoveAt(list.Count - 1);
            else
                list[^1] = new TextInline(trimmed);
        }
        return list;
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

    private static string ToPlainText(IEnumerable<ZhihuInline> inlines)
    {
        var sb = new StringBuilder();
        AppendInlines(inlines, sb);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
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
                case CalloutBlock co:
                    if (!string.IsNullOrWhiteSpace(co.Title))
                        output.Append(co.Title).Append(' ');
                    AppendBlocks(co.Blocks, output);
                    break;
                case CodeBlock c: output.Append(c.Code); break;
                case ListBlock l:
                    foreach (var item in l.Items) AppendBlocks(item, output);
                    break;
                case OrderedListBlock ol:
                    foreach (var item in ol.Items) AppendBlocks(item, output);
                    break;
                case TaskListBlock tl:
                    foreach (var item in tl.Items) AppendBlocks(item.Blocks, output);
                    break;
                case ImageBlock i: output.Append(i.Caption); break;
                case VideoBlock v: output.Append(v.Title); break;
                case TableBlock t:
                    foreach (var row in t.Headers.Concat(t.Rows)) output.AppendJoin(' ', row).Append(' ');
                    break;
                case RichTableBlock rt:
                    foreach (var row in rt.Headers.Concat(rt.Rows))
                        output.AppendJoin(' ', row.Select(c => c.PlainText)).Append(' ');
                    break;
                case LinkCardBlock l: output.Append(l.Title); break;
                case MathBlock m: output.Append(m.Tex); break;
                case DetailsBlock d:
                    AppendInlines(d.Summary, output);
                    output.Append(' ');
                    AppendBlocks(d.Blocks, output);
                    break;
                case FootnotesBlock fn:
                    foreach (var entry in fn.Entries)
                    {
                        AppendInlines(entry.Inlines, output);
                        output.Append(' ');
                    }
                    break;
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
                case HighlightInline h: AppendInlines(h.Children, output); break;
                case UnderlineInline u: AppendInlines(u.Children, output); break;
                case SuperscriptInline sup: AppendInlines(sup.Children, output); break;
                case SubscriptInline sub: AppendInlines(sub.Children, output); break;
                case KeyboardInline k: output.Append(k.Key); break;
                case LinkInline l: AppendInlines(l.Children, output); break;
                case MentionInline mention: output.Append(mention.DisplayText); break;
                case InlineImageInline image: output.Append(image.AltText); break;
                case CodeInline c: output.Append(c.Code); break;
                case MathInline m: output.Append(m.Tex); break;
                case FootnoteRefInline f: output.Append('[').Append(f.Label).Append(']'); break;
                case ImageInline img:
                    if (!string.IsNullOrWhiteSpace(img.Alt))
                        output.Append(img.Alt);
                    break;
                case LineBreakInline: output.Append(' '); break;
            }
    }
}
