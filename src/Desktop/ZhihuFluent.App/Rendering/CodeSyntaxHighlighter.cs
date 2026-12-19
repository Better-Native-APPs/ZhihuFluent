using Windows.UI;

namespace ZhihuFluent.App.Rendering;

public enum CodeTokenKind
{
    Plain,
    Keyword,
    Type,
    String,
    Comment,
    Number,
    Function,
    Attribute,
    Operator,
    Property,
    Tag,
    DiffAdded,
    DiffRemoved
}

public readonly record struct CodeToken(string Text, CodeTokenKind Kind);

/// <summary>
/// Fast, zero-dependency, single-pass multi-language syntax highlighter with Fluent Dark/Light palettes.
/// </summary>
public static class CodeSyntaxHighlighter
{
    private sealed record LanguageSpec(
        HashSet<string> Keywords,
        HashSet<string> Types,
        bool CaseInsensitive = false,
        bool SlashLineComment = true,
        bool HashLineComment = false,
        bool DashLineComment = false,
        bool SlashBlockComment = true,
        bool SingleQuoteString = true,
        bool BacktickString = false,
        bool TripleQuoteString = false,
        bool AtDecorator = false,
        bool HashPreprocessor = false,
        bool RustFeatures = false,
        bool CSharpFeatures = false,
        bool ShellFeatures = false,
        bool PascalCaseIsType = true);

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rust"] = "Rust",
        ["csharp"] = "C#",
        ["cpp"] = "C++",
        ["c"] = "C",
        ["python"] = "Python",
        ["typescript"] = "TypeScript",
        ["javascript"] = "JavaScript",
        ["go"] = "Go",
        ["java"] = "Java",
        ["kotlin"] = "Kotlin",
        ["swift"] = "Swift",
        ["sql"] = "SQL",
        ["bash"] = "Bash",
        ["powershell"] = "PowerShell",
        ["json"] = "JSON",
        ["yaml"] = "YAML",
        ["xml"] = "HTML / XML",
        ["css"] = "CSS",
        ["markdown"] = "Markdown",
        ["dockerfile"] = "Dockerfile",
        ["toml"] = "TOML",
        ["lua"] = "Lua",
        ["php"] = "PHP",
        ["ruby"] = "Ruby",
        ["dart"] = "Dart",
        ["r"] = "R",
        ["latex"] = "LaTeX",
        ["diff"] = "Diff"
    };

    private static readonly Dictionary<string, LanguageSpec> Specs = BuildSpecs();

    public static string GetDisplayName(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return "Code";
        var key = language.Trim();
        return DisplayNames.TryGetValue(key, out var display) ? display : key.ToUpperInvariant();
    }

    public static Color GetColor(CodeTokenKind kind, bool isDark) => isDark
        ? kind switch
        {
            CodeTokenKind.Keyword => Color.FromArgb(255, 255, 123, 114),     // #FF7B72 coral red
            CodeTokenKind.Type => Color.FromArgb(255, 255, 166, 87),         // #FFA657 warm amber
            CodeTokenKind.String => Color.FromArgb(255, 165, 214, 255),      // #A5D6FF soft sky blue
            CodeTokenKind.Comment => Color.FromArgb(255, 139, 148, 158),     // #8B949E muted slate
            CodeTokenKind.Number => Color.FromArgb(255, 121, 192, 255),      // #79C0FF bright azure
            CodeTokenKind.Function => Color.FromArgb(255, 210, 168, 255),    // #D2A8FF soft lavender
            CodeTokenKind.Attribute => Color.FromArgb(255, 255, 166, 87),    // #FFA657 amber
            CodeTokenKind.Operator => Color.FromArgb(255, 255, 123, 114),    // #FF7B72 subtle operator
            CodeTokenKind.Property => Color.FromArgb(255, 121, 192, 255),    // #79C0FF cyan-blue
            CodeTokenKind.Tag => Color.FromArgb(255, 126, 231, 135),         // #7EE787 mint green
            CodeTokenKind.DiffAdded => Color.FromArgb(255, 126, 231, 135),   // #7EE787 green
            CodeTokenKind.DiffRemoved => Color.FromArgb(255, 255, 123, 114), // #FF7B72 red
            _ => Color.FromArgb(255, 230, 237, 243)                          // #E6EDF3 primary
        }
        : kind switch
        {
            CodeTokenKind.Keyword => Color.FromArgb(255, 207, 34, 46),       // #CF222E crimson
            CodeTokenKind.Type => Color.FromArgb(255, 149, 56, 0),           // #953800 rust brown
            CodeTokenKind.String => Color.FromArgb(255, 10, 48, 105),        // #0A3069 deep navy
            CodeTokenKind.Comment => Color.FromArgb(255, 110, 119, 129),     // #6E7781 slate gray
            CodeTokenKind.Number => Color.FromArgb(255, 5, 80, 174),         // #0550AE cobalt blue
            CodeTokenKind.Function => Color.FromArgb(255, 130, 80, 223),     // #8250DF royal purple
            CodeTokenKind.Attribute => Color.FromArgb(255, 149, 56, 0),      // #953800 amber brown
            CodeTokenKind.Operator => Color.FromArgb(255, 207, 34, 46),      // #CF222E subtle operator
            CodeTokenKind.Property => Color.FromArgb(255, 5, 80, 174),       // #0550AE blue
            CodeTokenKind.Tag => Color.FromArgb(255, 17, 99, 41),            // #116329 forest green
            CodeTokenKind.DiffAdded => Color.FromArgb(255, 17, 99, 41),      // #116329 green
            CodeTokenKind.DiffRemoved => Color.FromArgb(255, 207, 34, 46),   // #CF222E red
            _ => Color.FromArgb(255, 31, 35, 40)                             // #1F2328 primary
        };

    public static Color GetSurfaceColor(bool isDark) => isDark
        ? Color.FromArgb(255, 24, 26, 31)
        : Color.FromArgb(255, 246, 248, 250);

    public static Color GetHeaderSurfaceColor(bool isDark) => isDark
        ? Color.FromArgb(255, 33, 36, 43)
        : Color.FromArgb(255, 238, 241, 245);

    public static Color GetGutterForegroundColor(bool isDark) => isDark
        ? Color.FromArgb(255, 110, 118, 129)
        : Color.FromArgb(255, 140, 149, 159);

    public static IReadOnlyList<IReadOnlyList<CodeToken>> Tokenize(string code, string? language)
    {
        var normalized = (code ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var lang = language?.Trim().ToLowerInvariant();

        return lang switch
        {
            "diff" => TokenizeDiff(lines),
            "json" => TokenizeJson(lines),
            "yaml" => TokenizeYaml(lines),
            "toml" => TokenizeToml(lines),
            "xml" => TokenizeXml(lines),
            "css" => TokenizeCss(lines),
            "latex" => TokenizeLatex(lines),
            "markdown" => TokenizeMarkdown(lines),
            _ when lang is not null && Specs.TryGetValue(lang, out var spec) => TokenizeGeneric(lines, spec),
            _ => lines.Select(line => (IReadOnlyList<CodeToken>)[new CodeToken(line, CodeTokenKind.Plain)]).ToArray()
        };
    }

    private enum MultiLineState
    {
        None,
        BlockComment,
        TripleDoubleString,
        TripleSingleString,
        BacktickString,
        RustRawString,
        XmlComment
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeGeneric(string[] lines, LanguageSpec spec)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        var state = MultiLineState.None;
        var rustRawHashes = 0;

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var i = 0;

            void Emit(string text, CodeTokenKind kind)
            {
                if (text.Length == 0)
                    return;
                if (tokens.Count > 0 && tokens[^1].Kind == kind)
                    tokens[^1] = new CodeToken(tokens[^1].Text + text, kind);
                else
                    tokens.Add(new CodeToken(text, kind));
            }

            // Continue active multi-line token from previous line
            if (state != MultiLineState.None)
            {
                if (state == MultiLineState.BlockComment)
                {
                    var end = line.IndexOf("*/", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        Emit(line[..(end + 2)], CodeTokenKind.Comment);
                        i = end + 2;
                        state = MultiLineState.None;
                    }
                    else
                    {
                        Emit(line, CodeTokenKind.Comment);
                        result[lineIdx] = tokens;
                        continue;
                    }
                }
                else if (state == MultiLineState.TripleDoubleString)
                {
                    var end = FindUnescapedSequence(line, 0, "\"\"\"");
                    if (end >= 0)
                    {
                        Emit(line[..(end + 3)], CodeTokenKind.String);
                        i = end + 3;
                        state = MultiLineState.None;
                    }
                    else
                    {
                        Emit(line, CodeTokenKind.String);
                        result[lineIdx] = tokens;
                        continue;
                    }
                }
                else if (state == MultiLineState.TripleSingleString)
                {
                    var end = FindUnescapedSequence(line, 0, "'''");
                    if (end >= 0)
                    {
                        Emit(line[..(end + 3)], CodeTokenKind.String);
                        i = end + 3;
                        state = MultiLineState.None;
                    }
                    else
                    {
                        Emit(line, CodeTokenKind.String);
                        result[lineIdx] = tokens;
                        continue;
                    }
                }
                else if (state == MultiLineState.BacktickString)
                {
                    var end = FindUnescapedChar(line, 0, '`');
                    if (end >= 0)
                    {
                        Emit(line[..(end + 1)], CodeTokenKind.String);
                        i = end + 1;
                        state = MultiLineState.None;
                    }
                    else
                    {
                        Emit(line, CodeTokenKind.String);
                        result[lineIdx] = tokens;
                        continue;
                    }
                }
                else if (state == MultiLineState.RustRawString)
                {
                    var closing = "\"" + new string('#', rustRawHashes);
                    var end = line.IndexOf(closing, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        Emit(line[..(end + closing.Length)], CodeTokenKind.String);
                        i = end + closing.Length;
                        state = MultiLineState.None;
                    }
                    else
                    {
                        Emit(line, CodeTokenKind.String);
                        result[lineIdx] = tokens;
                        continue;
                    }
                }
            }

            // Line-start C/C++ or C# preprocessor directives
            var trimmedStart = line.TrimStart();
            if (i == 0 && (spec.HashPreprocessor || spec.CSharpFeatures) && trimmedStart.StartsWith('#'))
            {
                var leading = line.Length - trimmedStart.Length;
                if (leading > 0)
                    Emit(line[..leading], CodeTokenKind.Plain);
                i = leading;
                var dirEnd = i + 1;
                while (dirEnd < line.Length && (char.IsLetterOrDigit(line[dirEnd]) || line[dirEnd] == '_'))
                    dirEnd++;
                Emit(line[i..dirEnd], CodeTokenKind.Attribute);
                i = dirEnd;

                // Highlight #include <header.h>
                if (spec.HashPreprocessor && line[leading..dirEnd].Equals("#include", StringComparison.Ordinal))
                {
                    var angleStart = line.IndexOf('<', i);
                    var angleEnd = angleStart >= 0 ? line.IndexOf('>', angleStart + 1) : -1;
                    if (angleStart >= 0 && angleEnd > angleStart)
                    {
                        Emit(line[i..angleStart], CodeTokenKind.Plain);
                        Emit(line[angleStart..(angleEnd + 1)], CodeTokenKind.String);
                        i = angleEnd + 1;
                    }
                }
            }

            // Rust attribute line: #[...] or #![...]
            if (i == 0 && spec.RustFeatures && (trimmedStart.StartsWith("#[", StringComparison.Ordinal) || trimmedStart.StartsWith("#![", StringComparison.Ordinal)))
            {
                var leading = line.Length - trimmedStart.Length;
                if (leading > 0)
                    Emit(line[..leading], CodeTokenKind.Plain);
                Emit(trimmedStart, CodeTokenKind.Attribute);
                result[lineIdx] = tokens;
                continue;
            }

            while (i < line.Length)
            {
                var ch = line[i];

                // Whitespace
                if (char.IsWhiteSpace(ch))
                {
                    var start = i;
                    while (i < line.Length && char.IsWhiteSpace(line[i]))
                        i++;
                    Emit(line[start..i], CodeTokenKind.Plain);
                    continue;
                }

                // Line comments
                if ((spec.SlashLineComment && ch == '/' && i + 1 < line.Length && line[i + 1] == '/') ||
                    (spec.HashLineComment && ch == '#') ||
                    (spec.DashLineComment && ch == '-' && i + 1 < line.Length && line[i + 1] == '-'))
                {
                    Emit(line[i..], CodeTokenKind.Comment);
                    break;
                }

                // Block comment /* ... */
                if (spec.SlashBlockComment && ch == '/' && i + 1 < line.Length && line[i + 1] == '*')
                {
                    var end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        Emit(line[i..(end + 2)], CodeTokenKind.Comment);
                        i = end + 2;
                    }
                    else
                    {
                        Emit(line[i..], CodeTokenKind.Comment);
                        state = MultiLineState.BlockComment;
                        break;
                    }
                    continue;
                }

                // Triple-quoted strings """...""" or '''...'''
                if (spec.TripleQuoteString &&
                    i + 2 < line.Length &&
                    ((ch == '"' && line[i + 1] == '"' && line[i + 2] == '"') ||
                     (ch == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')))
                {
                    var delim = ch == '"' ? "\"\"\"" : "'''";
                    var end = FindUnescapedSequence(line, i + 3, delim);
                    if (end >= 0)
                    {
                        Emit(line[i..(end + 3)], CodeTokenKind.String);
                        i = end + 3;
                    }
                    else
                    {
                        Emit(line[i..], CodeTokenKind.String);
                        state = ch == '"' ? MultiLineState.TripleDoubleString : MultiLineState.TripleSingleString;
                        break;
                    }
                    continue;
                }

                // Rust raw strings: r#"..."# / r"..." / br#"..."#
                if (spec.RustFeatures && (ch == 'r' || (ch == 'b' && i + 1 < line.Length && line[i + 1] == 'r')))
                {
                    var scan = ch == 'b' ? i + 2 : i + 1;
                    var hashes = 0;
                    while (scan < line.Length && line[scan] == '#')
                    {
                        hashes++;
                        scan++;
                    }
                    if (scan < line.Length && line[scan] == '"')
                    {
                        var closing = "\"" + new string('#', hashes);
                        var end = line.IndexOf(closing, scan + 1, StringComparison.Ordinal);
                        if (end >= 0)
                        {
                            Emit(line[i..(end + closing.Length)], CodeTokenKind.String);
                            i = end + closing.Length;
                        }
                        else
                        {
                            Emit(line[i..], CodeTokenKind.String);
                            rustRawHashes = hashes;
                            state = MultiLineState.RustRawString;
                            break;
                        }
                        continue;
                    }
                }

                // C# verbatim / interpolated strings: @"...", $"...", $@"...", @$"..."
                if (spec.CSharpFeatures && (ch == '@' || ch == '$'))
                {
                    var start = i;
                    var isVerbatim = false;
                    var scan = i;
                    while (scan < line.Length && (line[scan] == '@' || line[scan] == '$'))
                    {
                        if (line[scan] == '@')
                            isVerbatim = true;
                        scan++;
                    }
                    if (scan < line.Length && line[scan] == '"')
                    {
                        if (scan + 2 < line.Length && line[scan + 1] == '"' && line[scan + 2] == '"')
                        {
                            var endTriple = FindUnescapedSequence(line, scan + 3, "\"\"\"");
                            if (endTriple >= 0)
                            {
                                Emit(line[start..(endTriple + 3)], CodeTokenKind.String);
                                i = endTriple + 3;
                            }
                            else
                            {
                                Emit(line[start..], CodeTokenKind.String);
                                state = MultiLineState.TripleDoubleString;
                                break;
                            }
                            continue;
                        }

                        var end = isVerbatim
                            ? FindVerbatimStringEnd(line, scan + 1)
                            : FindUnescapedChar(line, scan + 1, '"');
                        var stop = end >= 0 ? end + 1 : line.Length;
                        Emit(line[start..stop], CodeTokenKind.String);
                        i = stop;
                        continue;
                    }
                }

                // Python string prefixes: f"...", r"...", b"...", u"...", fr"..."
                if (spec.TripleQuoteString && (ch is 'f' or 'F' or 'r' or 'R' or 'b' or 'B' or 'u' or 'U'))
                {
                    var scan = i;
                    while (scan < line.Length && scan - i < 2 && line[scan] is 'f' or 'F' or 'r' or 'R' or 'b' or 'B' or 'u' or 'U')
                        scan++;
                    if (scan < line.Length && (line[scan] == '"' || line[scan] == '\''))
                    {
                        var q = line[scan];
                        if (scan + 2 < line.Length && line[scan + 1] == q && line[scan + 2] == q)
                        {
                            var delim = new string(q, 3);
                            var endTriple = FindUnescapedSequence(line, scan + 3, delim);
                            if (endTriple >= 0)
                            {
                                Emit(line[i..(endTriple + 3)], CodeTokenKind.String);
                                i = endTriple + 3;
                            }
                            else
                            {
                                Emit(line[i..], CodeTokenKind.String);
                                state = q == '"' ? MultiLineState.TripleDoubleString : MultiLineState.TripleSingleString;
                                break;
                            }
                            continue;
                        }
                        var endStr = FindUnescapedChar(line, scan + 1, q);
                        var stop = endStr >= 0 ? endStr + 1 : line.Length;
                        Emit(line[i..stop], CodeTokenKind.String);
                        i = stop;
                        continue;
                    }
                }

                // Double-quoted strings
                if (ch == '"')
                {
                    var end = FindUnescapedChar(line, i + 1, '"');
                    var stop = end >= 0 ? end + 1 : line.Length;
                    Emit(line[i..stop], CodeTokenKind.String);
                    i = stop;
                    continue;
                }

                // Backtick strings (JS/TS template literals, Go raw strings, SQL identifiers)
                if (spec.BacktickString && ch == '`')
                {
                    var end = FindUnescapedChar(line, i + 1, '`');
                    if (end >= 0)
                    {
                        Emit(line[i..(end + 1)], CodeTokenKind.String);
                        i = end + 1;
                    }
                    else
                    {
                        Emit(line[i..], CodeTokenKind.String);
                        state = MultiLineState.BacktickString;
                        break;
                    }
                    continue;
                }

                // Rust lifetimes ('a, 'static) vs char literals ('x', '\n')
                if (spec.RustFeatures && ch == '\'')
                {
                    var charEnd = TryMatchCharLiteral(line, i);
                    if (charEnd > i)
                    {
                        Emit(line[i..charEnd], CodeTokenKind.String);
                        i = charEnd;
                        continue;
                    }
                    if (i + 1 < line.Length && (char.IsLetter(line[i + 1]) || line[i + 1] == '_'))
                    {
                        var end = i + 2;
                        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_'))
                            end++;
                        Emit(line[i..end], CodeTokenKind.Attribute);
                        i = end;
                        continue;
                    }
                }

                // Single-quoted strings / char literals
                if (spec.SingleQuoteString && ch == '\'')
                {
                    var end = FindUnescapedChar(line, i + 1, '\'');
                    var stop = end >= 0 ? end + 1 : line.Length;
                    Emit(line[i..stop], CodeTokenKind.String);
                    i = stop;
                    continue;
                }

                // Decorators / annotations (@decorator)
                if (spec.AtDecorator && ch == '@' && i + 1 < line.Length && (char.IsLetter(line[i + 1]) || line[i + 1] == '_'))
                {
                    var end = i + 2;
                    while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] is '_' or '.'))
                        end++;
                    Emit(line[i..end], CodeTokenKind.Attribute);
                    i = end;
                    continue;
                }

                // Shell variables ($VAR, ${VAR}, $1) and CLI flags (--flag)
                if (spec.ShellFeatures)
                {
                    if (ch == '$' && i + 1 < line.Length)
                    {
                        var end = i + 1;
                        if (line[end] == '{')
                        {
                            var close = line.IndexOf('}', end + 1);
                            end = close >= 0 ? close + 1 : line.Length;
                        }
                        else if (line[end] == '(')
                        {
                            Emit("$(", CodeTokenKind.Operator);
                            i += 2;
                            continue;
                        }
                        else
                        {
                            while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] is '_' or '?' or '@' or '#' or '*'))
                                end++;
                        }
                        Emit(line[i..end], CodeTokenKind.Property);
                        i = end;
                        continue;
                    }

                    if (ch == '-' && (i == 0 || char.IsWhiteSpace(line[i - 1])) &&
                        i + 1 < line.Length && (char.IsLetter(line[i + 1]) || line[i + 1] == '-'))
                    {
                        var end = i + 1;
                        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] is '-' or '_'))
                            end++;
                        Emit(line[i..end], CodeTokenKind.Attribute);
                        i = end;
                        continue;
                    }
                }

                // Numbers (hex, binary, octal, decimal, float, Rust/C# suffixes)
                if (char.IsDigit(ch) || (ch == '.' && i + 1 < line.Length && char.IsDigit(line[i + 1])))
                {
                    var start = i;
                    if (ch == '0' && i + 1 < line.Length && line[i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
                    {
                        i += 2;
                        while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                            i++;
                    }
                    else
                    {
                        while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_'))
                            i++;
                        if (i < line.Length && line[i] == '.' && i + 1 < line.Length && char.IsDigit(line[i + 1]))
                        {
                            i++;
                            while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_'))
                                i++;
                        }
                        if (i < line.Length && line[i] is 'e' or 'E')
                        {
                            i++;
                            if (i < line.Length && line[i] is '+' or '-')
                                i++;
                            while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_'))
                                i++;
                        }
                        // Numeric type suffixes (f32, u64, ul, m, d, etc.)
                        while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                            i++;
                    }
                    Emit(line[start..i], CodeTokenKind.Number);
                    continue;
                }

                // Identifiers, keywords, types, functions, Rust macros
                if (char.IsLetter(ch) || ch == '_')
                {
                    var start = i;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_' || (spec.ShellFeatures && line[i] == '-')))
                        i++;
                    var word = line[start..i];

                    // Rust macro call: println!(...)
                    if (spec.RustFeatures && i < line.Length && line[i] == '!' && (i + 1 >= line.Length || line[i + 1] != '='))
                    {
                        i++;
                        Emit(line[start..i], CodeTokenKind.Function);
                        continue;
                    }

                    // Peek next non-whitespace char for function call detection
                    var peek = i;
                    while (peek < line.Length && line[peek] == ' ')
                        peek++;
                    var followedByParen = peek < line.Length && line[peek] == '(';

                    CodeTokenKind kind;
                    if (spec.Keywords.Contains(word))
                        kind = CodeTokenKind.Keyword;
                    else if (spec.Types.Contains(word))
                        kind = CodeTokenKind.Type;
                    else if (followedByParen)
                        kind = CodeTokenKind.Function;
                    else if (spec.PascalCaseIsType && word.Length >= 2 && char.IsUpper(word[0]) && word.Any(char.IsLower))
                        kind = CodeTokenKind.Type;
                    else if (start > 0 && line[start - 1] == '.')
                        kind = CodeTokenKind.Property;
                    else
                        kind = CodeTokenKind.Plain;

                    Emit(word, kind);
                    continue;
                }

                // C# attribute brackets [Fact] / [Obsolete(...)]
                if (spec.CSharpFeatures && ch == '[' && i + 1 < line.Length && char.IsUpper(line[i + 1]) &&
                    trimmedStart.StartsWith('['))
                {
                    var close = line.IndexOf(']', i + 1);
                    if (close > i + 1)
                    {
                        Emit(line[i..(close + 1)], CodeTokenKind.Attribute);
                        i = close + 1;
                        continue;
                    }
                }

                // Operators
                if ("+-*/%=!<>&|^~?:".Contains(ch))
                {
                    var start = i;
                    while (i < line.Length && "+-*/%=!<>&|^~?:".Contains(line[i]) && i - start < 3)
                    {
                        // Do not swallow start of comments
                        if (line[i] == '/' && i + 1 < line.Length && (line[i + 1] == '/' || line[i + 1] == '*'))
                            break;
                        i++;
                    }
                    if (i == start)
                        i++;
                    Emit(line[start..i], CodeTokenKind.Operator);
                    continue;
                }

                Emit(line[i].ToString(), CodeTokenKind.Plain);
                i++;
            }

            result[lineIdx] = tokens;
        }

        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeDiff(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var kind =
                line.StartsWith("+++", StringComparison.Ordinal) ||
                line.StartsWith("---", StringComparison.Ordinal) ||
                line.StartsWith("diff ", StringComparison.Ordinal) ||
                line.StartsWith("index ", StringComparison.Ordinal)
                    ? CodeTokenKind.Attribute
                    : line.StartsWith("@@", StringComparison.Ordinal)
                        ? CodeTokenKind.Function
                        : line.StartsWith('+')
                            ? CodeTokenKind.DiffAdded
                            : line.StartsWith('-')
                                ? CodeTokenKind.DiffRemoved
                                : CodeTokenKind.Plain;
            result[i] = [new CodeToken(line, kind)];
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeJson(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var i = 0;

            while (i < line.Length)
            {
                var ch = line[i];
                if (ch == '/' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    tokens.Add(new CodeToken(line[i..], CodeTokenKind.Comment));
                    break;
                }
                if (ch == '"')
                {
                    var end = FindUnescapedChar(line, i + 1, '"');
                    var stop = end >= 0 ? end + 1 : line.Length;
                    var peek = stop;
                    while (peek < line.Length && char.IsWhiteSpace(line[peek]))
                        peek++;
                    var isKey = peek < line.Length && line[peek] == ':';
                    tokens.Add(new CodeToken(line[i..stop], isKey ? CodeTokenKind.Property : CodeTokenKind.String));
                    i = stop;
                    continue;
                }
                if (char.IsDigit(ch) || (ch == '-' && i + 1 < line.Length && char.IsDigit(line[i + 1])))
                {
                    var start = i++;
                    while (i < line.Length && (char.IsDigit(line[i]) || line[i] is '.' or 'e' or 'E' or '+' or '-'))
                        i++;
                    tokens.Add(new CodeToken(line[start..i], CodeTokenKind.Number));
                    continue;
                }
                if (char.IsLetter(ch))
                {
                    var start = i;
                    while (i < line.Length && char.IsLetter(line[i]))
                        i++;
                    var word = line[start..i];
                    var kind = word is "true" or "false" or "null" ? CodeTokenKind.Keyword : CodeTokenKind.Plain;
                    tokens.Add(new CodeToken(word, kind));
                    continue;
                }
                tokens.Add(new CodeToken(ch.ToString(), CodeTokenKind.Plain));
                i++;
            }

            result[lineIdx] = MergeAdjacent(tokens);
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeYaml(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var trimmed = line.Trim();

            if (trimmed.StartsWith('#'))
            {
                result[lineIdx] = [new CodeToken(line, CodeTokenKind.Comment)];
                continue;
            }
            if (trimmed is "---" or "...")
            {
                result[lineIdx] = [new CodeToken(line, CodeTokenKind.Operator)];
                continue;
            }

            var colon = FindYamlKeyColon(line);
            var start = 0;
            if (colon > 0)
            {
                var keyStart = 0;
                while (keyStart < colon && (line[keyStart] == ' ' || line[keyStart] == '-' || line[keyStart] == '\t'))
                    keyStart++;
                if (keyStart > 0)
                    tokens.Add(new CodeToken(line[..keyStart], CodeTokenKind.Plain));
                tokens.Add(new CodeToken(line[keyStart..colon], CodeTokenKind.Property));
                tokens.Add(new CodeToken(":", CodeTokenKind.Operator));
                start = colon + 1;
            }

            var rest = line[start..];
            var commentIdx = FindUnquotedChar(rest, '#');
            var valuePart = commentIdx >= 0 ? rest[..commentIdx] : rest;
            var commentPart = commentIdx >= 0 ? rest[commentIdx..] : "";

            var trimmedVal = valuePart.Trim();
            if (trimmedVal.Length > 0)
            {
                var valKind =
                    (trimmedVal.StartsWith('"') || trimmedVal.StartsWith('\'')) ? CodeTokenKind.String :
                    trimmedVal is "true" or "false" or "null" or "~" or "yes" or "no" ? CodeTokenKind.Keyword :
                    double.TryParse(trimmedVal, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _) ? CodeTokenKind.Number :
                    (trimmedVal.StartsWith('&') || trimmedVal.StartsWith('*') || trimmedVal.StartsWith('!')) ? CodeTokenKind.Attribute :
                    CodeTokenKind.String;
                tokens.Add(new CodeToken(valuePart, valKind));
            }
            else if (valuePart.Length > 0)
            {
                tokens.Add(new CodeToken(valuePart, CodeTokenKind.Plain));
            }

            if (commentPart.Length > 0)
                tokens.Add(new CodeToken(commentPart, CodeTokenKind.Comment));

            result[lineIdx] = MergeAdjacent(tokens);
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeToml(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#'))
            {
                result[lineIdx] = [new CodeToken(line, CodeTokenKind.Comment)];
                continue;
            }
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                result[lineIdx] = [new CodeToken(line, CodeTokenKind.Tag)];
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                var tokens = new List<CodeToken>
                {
                    new(line[..eq], CodeTokenKind.Property),
                    new("=", CodeTokenKind.Operator)
                };
                var rest = line[(eq + 1)..];
                var commentIdx = FindUnquotedChar(rest, '#');
                var valPart = commentIdx >= 0 ? rest[..commentIdx] : rest;
                var valTrim = valPart.Trim();
                var valKind = valTrim.StartsWith('"') || valTrim.StartsWith('\'') ? CodeTokenKind.String
                    : valTrim is "true" or "false" ? CodeTokenKind.Keyword
                    : double.TryParse(valTrim, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _) ? CodeTokenKind.Number
                    : CodeTokenKind.Plain;
                tokens.Add(new CodeToken(valPart, valKind));
                if (commentIdx >= 0)
                    tokens.Add(new CodeToken(rest[commentIdx..], CodeTokenKind.Comment));
                result[lineIdx] = MergeAdjacent(tokens);
                continue;
            }
            result[lineIdx] = [new CodeToken(line, CodeTokenKind.Plain)];
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeXml(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        var inComment = false;

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var i = 0;

            if (inComment)
            {
                var end = line.IndexOf("-->", StringComparison.Ordinal);
                if (end >= 0)
                {
                    tokens.Add(new CodeToken(line[..(end + 3)], CodeTokenKind.Comment));
                    i = end + 3;
                    inComment = false;
                }
                else
                {
                    result[lineIdx] = [new CodeToken(line, CodeTokenKind.Comment)];
                    continue;
                }
            }

            while (i < line.Length)
            {
                if (line.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
                {
                    var end = line.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        tokens.Add(new CodeToken(line[i..(end + 3)], CodeTokenKind.Comment));
                        i = end + 3;
                    }
                    else
                    {
                        tokens.Add(new CodeToken(line[i..], CodeTokenKind.Comment));
                        inComment = true;
                        break;
                    }
                    continue;
                }

                if (line[i] == '<')
                {
                    var tagClose = line.IndexOf('>', i + 1);
                    if (tagClose < 0)
                    {
                        tokens.Add(new CodeToken(line[i..], CodeTokenKind.Tag));
                        break;
                    }

                    // <!DOCTYPE ...> or <?xml ...?>
                    if (i + 1 < line.Length && (line[i + 1] == '!' || line[i + 1] == '?'))
                    {
                        tokens.Add(new CodeToken(line[i..(tagClose + 1)], CodeTokenKind.Attribute));
                        i = tagClose + 1;
                        continue;
                    }

                    var j = i + 1;
                    if (j < tagClose && line[j] == '/')
                        j++;
                    var nameStart = j;
                    while (j < tagClose && !char.IsWhiteSpace(line[j]) && line[j] != '/')
                        j++;
                    tokens.Add(new CodeToken(line[i..j], CodeTokenKind.Tag));

                    // Attributes inside tag
                    while (j < tagClose)
                    {
                        if (char.IsWhiteSpace(line[j]))
                        {
                            var wsStart = j;
                            while (j < tagClose && char.IsWhiteSpace(line[j]))
                                j++;
                            tokens.Add(new CodeToken(line[wsStart..j], CodeTokenKind.Plain));
                        }
                        else if (line[j] == '"' || line[j] == '\'')
                        {
                            var q = line[j];
                            var qEnd = line.IndexOf(q, j + 1);
                            var stop = qEnd >= 0 && qEnd < tagClose ? qEnd + 1 : tagClose;
                            tokens.Add(new CodeToken(line[j..stop], CodeTokenKind.String));
                            j = stop;
                        }
                        else if (line[j] == '=')
                        {
                            tokens.Add(new CodeToken("=", CodeTokenKind.Operator));
                            j++;
                        }
                        else if (line[j] == '/')
                        {
                            tokens.Add(new CodeToken("/", CodeTokenKind.Tag));
                            j++;
                        }
                        else
                        {
                            var attrStart = j;
                            while (j < tagClose && !char.IsWhiteSpace(line[j]) && line[j] is not ('=' or '/' or '"' or '\''))
                                j++;
                            tokens.Add(new CodeToken(line[attrStart..j], CodeTokenKind.Property));
                        }
                    }

                    tokens.Add(new CodeToken(">", CodeTokenKind.Tag));
                    i = tagClose + 1;
                    continue;
                }

                var nextTag = line.IndexOf('<', i);
                if (nextTag < 0)
                {
                    tokens.Add(new CodeToken(line[i..], CodeTokenKind.Plain));
                    break;
                }
                tokens.Add(new CodeToken(line[i..nextTag], CodeTokenKind.Plain));
                i = nextTag;
            }

            result[lineIdx] = MergeAdjacent(tokens);
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeCss(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        var inComment = false;
        var braceDepth = 0;

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var i = 0;

            if (inComment)
            {
                var end = line.IndexOf("*/", StringComparison.Ordinal);
                if (end >= 0)
                {
                    tokens.Add(new CodeToken(line[..(end + 2)], CodeTokenKind.Comment));
                    i = end + 2;
                    inComment = false;
                }
                else
                {
                    result[lineIdx] = [new CodeToken(line, CodeTokenKind.Comment)];
                    continue;
                }
            }

            while (i < line.Length)
            {
                var ch = line[i];
                if (ch == '/' && i + 1 < line.Length && line[i + 1] == '*')
                {
                    var end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        tokens.Add(new CodeToken(line[i..(end + 2)], CodeTokenKind.Comment));
                        i = end + 2;
                    }
                    else
                    {
                        tokens.Add(new CodeToken(line[i..], CodeTokenKind.Comment));
                        inComment = true;
                        break;
                    }
                    continue;
                }
                if (ch == '/' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    tokens.Add(new CodeToken(line[i..], CodeTokenKind.Comment));
                    break;
                }
                if (ch == '{') { braceDepth++; tokens.Add(new CodeToken("{", CodeTokenKind.Plain)); i++; continue; }
                if (ch == '}') { braceDepth = Math.Max(0, braceDepth - 1); tokens.Add(new CodeToken("}", CodeTokenKind.Plain)); i++; continue; }
                if (ch == '"' || ch == '\'')
                {
                    var end = FindUnescapedChar(line, i + 1, ch);
                    var stop = end >= 0 ? end + 1 : line.Length;
                    tokens.Add(new CodeToken(line[i..stop], CodeTokenKind.String));
                    i = stop;
                    continue;
                }
                if (ch == '@')
                {
                    var start = i++;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '-'))
                        i++;
                    tokens.Add(new CodeToken(line[start..i], CodeTokenKind.Keyword));
                    continue;
                }
                if (ch == '!' && line.AsSpan(i).StartsWith("!important", StringComparison.OrdinalIgnoreCase))
                {
                    tokens.Add(new CodeToken(line[i..(i + 10)], CodeTokenKind.Attribute));
                    i += 10;
                    continue;
                }
                if (braceDepth > 0 && ch == '#' && i + 1 < line.Length && Uri.IsHexDigit(line[i + 1]))
                {
                    var start = i++;
                    while (i < line.Length && Uri.IsHexDigit(line[i]))
                        i++;
                    tokens.Add(new CodeToken(line[start..i], CodeTokenKind.Number));
                    continue;
                }
                if (braceDepth > 0 && (char.IsDigit(ch) || (ch == '.' && i + 1 < line.Length && char.IsDigit(line[i + 1]))))
                {
                    var start = i++;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '.' or '%'))
                        i++;
                    tokens.Add(new CodeToken(line[start..i], CodeTokenKind.Number));
                    continue;
                }
                if (char.IsLetter(ch) || ch is '-' or '.' or '#')
                {
                    var start = i++;
                    while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '-' or '_'))
                        i++;
                    var word = line[start..i];
                    var peek = i;
                    while (peek < line.Length && line[peek] == ' ')
                        peek++;
                    var kind = braceDepth == 0
                        ? CodeTokenKind.Tag
                        : peek < line.Length && line[peek] == ':'
                            ? CodeTokenKind.Property
                            : peek < line.Length && line[peek] == '('
                                ? CodeTokenKind.Function
                                : CodeTokenKind.Plain;
                    tokens.Add(new CodeToken(word, kind));
                    continue;
                }
                tokens.Add(new CodeToken(ch.ToString(), CodeTokenKind.Plain));
                i++;
            }

            result[lineIdx] = MergeAdjacent(tokens);
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeLatex(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            var tokens = new List<CodeToken>();
            var i = 0;
            while (i < line.Length)
            {
                if (line[i] == '%')
                {
                    tokens.Add(new CodeToken(line[i..], CodeTokenKind.Comment));
                    break;
                }
                if (line[i] == '\\')
                {
                    var start = i++;
                    if (i < line.Length && char.IsLetter(line[i]))
                        while (i < line.Length && char.IsLetter(line[i])) i++;
                    else if (i < line.Length)
                        i++;
                    tokens.Add(new CodeToken(line[start..i], CodeTokenKind.Keyword));
                    continue;
                }
                if (line[i] == '$')
                {
                    tokens.Add(new CodeToken("$", CodeTokenKind.Operator));
                    i++;
                    continue;
                }
                tokens.Add(new CodeToken(line[i].ToString(), CodeTokenKind.Plain));
                i++;
            }
            result[lineIdx] = MergeAdjacent(tokens);
        }
        return result;
    }

    private static IReadOnlyList<IReadOnlyList<CodeToken>> TokenizeMarkdown(string[] lines)
    {
        var result = new IReadOnlyList<CodeToken>[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var kind =
                trimmed.StartsWith('#') ? CodeTokenKind.Keyword :
                trimmed.StartsWith('>') ? CodeTokenKind.Comment :
                trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal) ? CodeTokenKind.Attribute :
                trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal) ? CodeTokenKind.Tag :
                CodeTokenKind.Plain;
            result[i] = [new CodeToken(line, kind)];
        }
        return result;
    }

    private static int FindUnescapedChar(string text, int start, char target)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == target)
                return i;
        }
        return -1;
    }

    private static int FindVerbatimStringEnd(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                if (i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++; // escaped ""
                    continue;
                }
                return i;
            }
        }
        return -1;
    }

    private static int FindUnescapedSequence(string text, int start, string sequence)
    {
        for (var i = start; i <= text.Length - sequence.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text.AsSpan(i).StartsWith(sequence, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static int TryMatchCharLiteral(string text, int start)
    {
        if (start + 2 >= text.Length || text[start] != '\'')
            return -1;
        if (text[start + 1] == '\\')
        {
            var close = text.IndexOf('\'', start + 3);
            return close > start + 2 && close - start <= 10 ? close + 1 : -1;
        }
        return text[start + 2] == '\'' ? start + 3 : -1;
    }

    private static int FindYamlKeyColon(string line)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (!inSingle && !inDouble && ch == ':' && (i + 1 == line.Length || char.IsWhiteSpace(line[i + 1])))
                return i;
        }
        return -1;
    }

    private static int FindUnquotedChar(string text, char target)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (!inSingle && !inDouble && ch == target && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                return i;
        }
        return -1;
    }

    private static List<CodeToken> MergeAdjacent(List<CodeToken> tokens)
    {
        if (tokens.Count <= 1)
            return tokens;
        var merged = new List<CodeToken>(tokens.Count) { tokens[0] };
        for (var i = 1; i < tokens.Count; i++)
        {
            if (merged[^1].Kind == tokens[i].Kind)
                merged[^1] = new CodeToken(merged[^1].Text + tokens[i].Text, tokens[i].Kind);
            else
                merged.Add(tokens[i]);
        }
        return merged;
    }

    private static HashSet<string> Words(bool ignoreCase, params string[] items) =>
        new(items, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static Dictionary<string, LanguageSpec> BuildSpecs() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["rust"] = new LanguageSpec(
            Keywords: Words(false,
                "as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum",
                "extern", "false", "fn", "for", "if", "impl", "in", "let", "loop", "match", "mod",
                "move", "mut", "pub", "ref", "return", "self", "Self", "static", "struct", "super",
                "trait", "true", "type", "unsafe", "use", "where", "while", "yield",
                "requires", "ensures", "decreases", "ghost", "spec", "proof", "exec", "tracked"),
            Types: Words(false,
                "i8", "i16", "i32", "i64", "i128", "isize", "u8", "u16", "u32", "u64", "u128", "usize",
                "f32", "f64", "bool", "char", "str", "String", "Vec", "Option", "Result", "Box",
                "Rc", "Arc", "Cell", "RefCell", "Mutex", "RwLock", "HashMap", "HashSet", "BTreeMap",
                "BTreeSet", "Pin", "Future", "Cow", "Some", "None", "Ok", "Err", "PhantomData"),
            SingleQuoteString: false,
            RustFeatures: true),

        ["csharp"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "as", "async", "await", "base", "break", "case", "catch", "checked",
                "class", "const", "continue", "default", "delegate", "do", "else", "enum", "event",
                "explicit", "extern", "false", "file", "finally", "fixed", "for", "foreach", "get",
                "goto", "if", "implicit", "in", "init", "interface", "internal", "is", "lock",
                "namespace", "new", "null", "operator", "out", "override", "params", "partial",
                "private", "protected", "public", "readonly", "record", "ref", "required", "return",
                "scoped", "sealed", "set", "sizeof", "stackalloc", "static", "struct", "switch",
                "this", "throw", "true", "try", "typeof", "unchecked", "unsafe", "using", "var",
                "virtual", "void", "volatile", "when", "where", "while", "with", "yield", "and", "or", "not"),
            Types: Words(false,
                "bool", "byte", "sbyte", "char", "decimal", "double", "float", "int", "uint",
                "nint", "nuint", "long", "ulong", "short", "ushort", "object", "string", "dynamic",
                "Task", "ValueTask", "List", "Dictionary", "HashSet", "IEnumerable", "IReadOnlyList",
                "IReadOnlyDictionary", "Span", "ReadOnlySpan", "Memory", "CancellationToken",
                "Guid", "DateTime", "DateTimeOffset", "TimeSpan", "Action", "Func", "Exception",
                "Console", "Math", "StringBuilder"),
            TripleQuoteString: true,
            CSharpFeatures: true),

        ["cpp"] = new LanguageSpec(
            Keywords: Words(false,
                "alignas", "alignof", "auto", "break", "case", "catch", "class", "co_await",
                "co_return", "co_yield", "concept", "const", "consteval", "constexpr", "constinit",
                "const_cast", "continue", "decltype", "default", "delete", "do", "dynamic_cast",
                "else", "enum", "explicit", "export", "extern", "false", "final", "for", "friend",
                "goto", "if", "inline", "mutable", "namespace", "new", "noexcept", "nullptr", "NULL",
                "operator", "override", "private", "protected", "public", "register", "reinterpret_cast",
                "requires", "return", "sizeof", "static", "static_assert", "static_cast", "struct",
                "switch", "template", "this", "thread_local", "throw", "true", "try", "typedef",
                "typeid", "typename", "union", "using", "virtual", "volatile", "while"),
            Types: Words(false,
                "void", "bool", "char", "wchar_t", "char8_t", "char16_t", "char32_t", "short", "int",
                "long", "signed", "unsigned", "float", "double", "size_t", "ptrdiff_t", "int8_t",
                "int16_t", "int32_t", "int64_t", "uint8_t", "uint16_t", "uint32_t", "uint64_t",
                "std", "string", "string_view", "vector", "map", "unordered_map", "set", "pair",
                "tuple", "unique_ptr", "shared_ptr", "optional", "variant", "span", "array"),
            HashPreprocessor: true),

        ["c"] = new LanguageSpec(
            Keywords: Words(false,
                "auto", "break", "case", "const", "continue", "default", "do", "else", "enum",
                "extern", "for", "goto", "if", "inline", "register", "restrict", "return", "sizeof",
                "static", "struct", "switch", "typedef", "union", "volatile", "while", "NULL",
                "true", "false", "_Bool", "_Atomic", "_Static_assert"),
            Types: Words(false,
                "void", "bool", "char", "short", "int", "long", "signed", "unsigned", "float",
                "double", "size_t", "ssize_t", "ptrdiff_t", "int8_t", "int16_t", "int32_t",
                "int64_t", "uint8_t", "uint16_t", "uint32_t", "uint64_t", "FILE"),
            HashPreprocessor: true),

        ["python"] = new LanguageSpec(
            Keywords: Words(false,
                "False", "None", "True", "and", "as", "assert", "async", "await", "break", "case",
                "class", "continue", "def", "del", "elif", "else", "except", "finally", "for", "from",
                "global", "if", "import", "in", "is", "lambda", "match", "nonlocal", "not", "or",
                "pass", "raise", "return", "try", "while", "with", "yield", "self", "cls"),
            Types: Words(false,
                "int", "float", "str", "bool", "bytes", "list", "dict", "set", "tuple", "frozenset",
                "object", "type", "range", "slice", "Any", "Optional", "Union", "List", "Dict",
                "Tuple", "Set", "Callable", "Sequence", "Mapping", "Iterable", "Iterator",
                "Exception", "ValueError", "TypeError", "KeyError", "RuntimeError",
                "print", "len", "enumerate", "zip", "map", "filter", "sorted", "sum", "min", "max",
                "open", "isinstance", "issubclass", "super", "property", "staticmethod", "classmethod"),
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false,
            TripleQuoteString: true,
            AtDecorator: true),

        ["typescript"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "as", "async", "await", "break", "case", "catch", "class", "const",
                "continue", "debugger", "declare", "default", "delete", "do", "else", "enum",
                "export", "extends", "false", "finally", "for", "from", "function", "get", "if",
                "implements", "import", "in", "infer", "instanceof", "interface", "is", "keyof",
                "let", "module", "namespace", "new", "null", "of", "override", "private", "protected",
                "public", "readonly", "return", "satisfies", "set", "static", "super", "switch",
                "this", "throw", "true", "try", "type", "typeof", "undefined", "var", "void",
                "while", "with", "yield"),
            Types: Words(false,
                "string", "number", "boolean", "bigint", "symbol", "any", "unknown", "never",
                "object", "Array", "Promise", "Map", "Set", "WeakMap", "WeakSet", "Record",
                "Partial", "Required", "Pick", "Omit", "Readonly", "ReturnType", "Date", "RegExp",
                "Error", "JSON", "Math", "Object", "Number", "String", "Boolean", "Function",
                "console", "window", "document"),
            BacktickString: true,
            AtDecorator: true),

        ["javascript"] = new LanguageSpec(
            Keywords: Words(false,
                "async", "await", "break", "case", "catch", "class", "const", "continue", "debugger",
                "default", "delete", "do", "else", "export", "extends", "false", "finally", "for",
                "from", "function", "get", "if", "import", "in", "instanceof", "let", "new", "null",
                "of", "return", "set", "static", "super", "switch", "this", "throw", "true", "try",
                "typeof", "undefined", "var", "void", "while", "with", "yield"),
            Types: Words(false,
                "Array", "Promise", "Map", "Set", "WeakMap", "WeakSet", "Date", "RegExp", "Error",
                "JSON", "Math", "Object", "Number", "String", "Boolean", "Function", "Symbol",
                "BigInt", "console", "window", "document", "globalThis"),
            BacktickString: true,
            AtDecorator: true),

        ["go"] = new LanguageSpec(
            Keywords: Words(false,
                "break", "case", "chan", "const", "continue", "default", "defer", "else",
                "fallthrough", "for", "func", "go", "goto", "if", "import", "interface", "map",
                "package", "range", "return", "select", "struct", "switch", "type", "var",
                "true", "false", "nil", "iota"),
            Types: Words(false,
                "bool", "byte", "complex64", "complex128", "error", "float32", "float64", "int",
                "int8", "int16", "int32", "int64", "rune", "string", "uint", "uint8", "uint16",
                "uint32", "uint64", "uintptr", "any", "comparable", "append", "cap", "clear",
                "close", "copy", "delete", "len", "make", "max", "min", "new", "panic", "print",
                "println", "recover"),
            BacktickString: true),

        ["java"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "assert", "break", "case", "catch", "class", "const", "continue",
                "default", "do", "else", "enum", "extends", "false", "final", "finally", "for",
                "goto", "if", "implements", "import", "instanceof", "interface", "native", "new",
                "null", "package", "private", "protected", "public", "record", "return", "sealed",
                "static", "strictfp", "super", "switch", "synchronized", "this", "throw", "throws",
                "transient", "true", "try", "var", "void", "volatile", "while", "yield", "permits"),
            Types: Words(false,
                "boolean", "byte", "char", "double", "float", "int", "long", "short", "String",
                "Object", "List", "Map", "Set", "Optional", "Stream", "System", "Integer", "Long"),
            TripleQuoteString: true,
            AtDecorator: true),

        ["kotlin"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "actual", "annotation", "as", "break", "by", "catch", "class",
                "companion", "const", "constructor", "continue", "crossinline", "data", "delegate",
                "do", "else", "enum", "expect", "external", "false", "final", "finally", "for",
                "fun", "get", "if", "import", "in", "infix", "init", "inline", "inner", "interface",
                "internal", "is", "lateinit", "noinline", "null", "object", "open", "operator",
                "out", "override", "package", "private", "protected", "public", "reified", "return",
                "sealed", "set", "super", "suspend", "tailrec", "this", "throw", "true", "try",
                "typealias", "val", "var", "vararg", "when", "where", "while"),
            Types: Words(false,
                "Any", "Unit", "Nothing", "Boolean", "Byte", "Short", "Int", "Long", "Float",
                "Double", "Char", "String", "List", "MutableList", "Map", "Set", "Sequence", "Flow"),
            TripleQuoteString: true,
            AtDecorator: true),

        ["swift"] = new LanguageSpec(
            Keywords: Words(false,
                "actor", "as", "associatedtype", "async", "await", "break", "case", "catch", "class",
                "continue", "default", "defer", "deinit", "do", "else", "enum", "extension",
                "fallthrough", "false", "fileprivate", "for", "func", "guard", "if", "import", "in",
                "init", "inout", "internal", "is", "let", "nil", "open", "operator", "override",
                "private", "protocol", "public", "repeat", "rethrows", "return", "self", "Self",
                "some", "static", "struct", "subscript", "super", "switch", "throw", "throws",
                "true", "try", "typealias", "var", "where", "while"),
            Types: Words(false,
                "Int", "UInt", "Double", "Float", "Bool", "String", "Character", "Array",
                "Dictionary", "Set", "Optional", "Result", "Task", "Void", "Any", "AnyObject"),
            TripleQuoteString: true,
            AtDecorator: true),

        ["sql"] = new LanguageSpec(
            Keywords: Words(true,
                "SELECT", "FROM", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER",
                "CROSS", "ON", "AS", "AND", "OR", "NOT", "IN", "IS", "NULL", "TRUE", "FALSE",
                "LIKE", "ILIKE", "BETWEEN", "EXISTS", "GROUP", "BY", "HAVING", "ORDER", "ASC",
                "DESC", "LIMIT", "OFFSET", "UNION", "ALL", "DISTINCT", "INSERT", "INTO", "VALUES",
                "UPDATE", "SET", "DELETE", "CREATE", "ALTER", "DROP", "TABLE", "INDEX", "VIEW",
                "DATABASE", "SCHEMA", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "UNIQUE",
                "DEFAULT", "CHECK", "CONSTRAINT", "CASE", "WHEN", "THEN", "ELSE", "END", "WITH",
                "RECURSIVE", "EXPLAIN", "ANALYZE", "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION",
                "IF", "REPLACE", "TRUNCATE", "OVER", "PARTITION", "RETURNING", "CONFLICT"),
            Types: Words(true,
                "INT", "INTEGER", "BIGINT", "SMALLINT", "TINYINT", "VARCHAR", "NVARCHAR", "CHAR",
                "TEXT", "BOOLEAN", "BOOL", "DATE", "TIME", "TIMESTAMP", "DATETIME", "NUMERIC",
                "DECIMAL", "FLOAT", "DOUBLE", "REAL", "JSON", "JSONB", "UUID", "BLOB", "BYTEA",
                "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "CAST", "NOW"),
            CaseInsensitive: true,
            SlashLineComment: false,
            HashLineComment: true,
            DashLineComment: true,
            BacktickString: true,
            PascalCaseIsType: false),

        ["bash"] = new LanguageSpec(
            Keywords: Words(false,
                "if", "then", "else", "elif", "fi", "for", "in", "do", "done", "while", "until",
                "case", "esac", "function", "return", "local", "export", "unset", "readonly",
                "declare", "source", "exit", "break", "continue", "shift", "trap", "set", "eval",
                "exec", "true", "false"),
            Types: Words(false,
                "echo", "printf", "cd", "pwd", "ls", "cp", "mv", "rm", "mkdir", "rmdir", "cat",
                "grep", "rg", "sed", "awk", "find", "xargs", "sort", "uniq", "head", "tail", "wc",
                "cut", "tr", "tee", "chmod", "chown", "curl", "wget", "tar", "zip", "unzip", "ssh",
                "scp", "sudo", "git", "docker", "kubectl", "cargo", "rustc", "dotnet", "npm", "pnpm",
                "yarn", "node", "python", "python3", "pip", "uv", "make", "cmake", "apt", "brew"),
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false,
            BacktickString: true,
            ShellFeatures: true,
            PascalCaseIsType: false),

        ["powershell"] = new LanguageSpec(
            Keywords: Words(true,
                "begin", "break", "catch", "class", "continue", "data", "do", "else", "elseif",
                "end", "enum", "exit", "filter", "finally", "for", "foreach", "from", "function",
                "if", "in", "param", "process", "return", "switch", "throw", "trap", "try", "until",
                "using", "var", "while", "true", "false", "null"),
            Types: Words(true,
                "Get-ChildItem", "Get-Content", "Set-Content", "Write-Host", "Write-Output",
                "Select-Object", "Where-Object", "ForEach-Object", "Invoke-RestMethod",
                "Invoke-WebRequest", "Start-Process", "Stop-Process", "Test-Path", "New-Item"),
            CaseInsensitive: true,
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false,
            ShellFeatures: true,
            PascalCaseIsType: false),

        ["dockerfile"] = new LanguageSpec(
            Keywords: Words(true,
                "FROM", "AS", "RUN", "CMD", "LABEL", "MAINTAINER", "EXPOSE", "ENV", "ADD", "COPY",
                "ENTRYPOINT", "VOLUME", "USER", "WORKDIR", "ARG", "ONBUILD", "STOPSIGNAL",
                "HEALTHCHECK", "SHELL"),
            Types: Words(true),
            CaseInsensitive: true,
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false,
            ShellFeatures: true,
            PascalCaseIsType: false),

        ["lua"] = new LanguageSpec(
            Keywords: Words(false,
                "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto",
                "if", "in", "local", "nil", "not", "or", "repeat", "return", "then", "true",
                "until", "while"),
            Types: Words(false, "string", "table", "math", "io", "os", "coroutine", "print", "pairs", "ipairs", "require"),
            SlashLineComment: false,
            DashLineComment: true,
            SlashBlockComment: false,
            PascalCaseIsType: false),

        ["php"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "and", "array", "as", "break", "callable", "case", "catch", "class",
                "clone", "const", "continue", "declare", "default", "do", "echo", "else", "elseif",
                "empty", "enum", "extends", "false", "final", "finally", "fn", "for", "foreach",
                "function", "global", "if", "implements", "include", "instanceof", "interface",
                "isset", "match", "namespace", "new", "null", "or", "private", "protected", "public",
                "readonly", "require", "require_once", "return", "static", "switch", "throw", "trait",
                "true", "try", "unset", "use", "var", "while", "yield"),
            Types: Words(false, "int", "float", "string", "bool", "void", "mixed", "never", "object", "iterable"),
            HashLineComment: true,
            ShellFeatures: true),

        ["ruby"] = new LanguageSpec(
            Keywords: Words(false,
                "alias", "and", "begin", "break", "case", "class", "def", "defined?", "do", "else",
                "elsif", "end", "ensure", "false", "for", "if", "in", "module", "next", "nil", "not",
                "or", "redo", "rescue", "retry", "return", "self", "super", "then", "true", "undef",
                "unless", "until", "when", "while", "yield", "require", "include", "attr_accessor"),
            Types: Words(false, "String", "Integer", "Float", "Array", "Hash", "Symbol", "Range", "Regexp", "puts", "print"),
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false),

        ["dart"] = new LanguageSpec(
            Keywords: Words(false,
                "abstract", "as", "assert", "async", "await", "break", "case", "catch", "class",
                "const", "continue", "default", "deferred", "do", "dynamic", "else", "enum",
                "export", "extends", "extension", "external", "factory", "false", "final", "finally",
                "for", "get", "if", "implements", "import", "in", "interface", "is", "late", "library",
                "mixin", "new", "null", "on", "operator", "part", "required", "rethrow", "return",
                "sealed", "set", "show", "static", "super", "switch", "this", "throw", "true", "try",
                "typedef", "var", "void", "when", "while", "with", "yield"),
            Types: Words(false, "int", "double", "num", "bool", "String", "List", "Map", "Set", "Future", "Stream", "Widget", "BuildContext"),
            TripleQuoteString: true,
            AtDecorator: true),

        ["r"] = new LanguageSpec(
            Keywords: Words(false,
                "if", "else", "repeat", "while", "function", "for", "in", "next", "break", "TRUE",
                "FALSE", "NULL", "Inf", "NaN", "NA", "library", "require", "return"),
            Types: Words(false, "c", "list", "data.frame", "matrix", "vector", "factor", "summary", "print", "plot", "ggplot"),
            SlashLineComment: false,
            HashLineComment: true,
            SlashBlockComment: false,
            PascalCaseIsType: false)
    };
}
