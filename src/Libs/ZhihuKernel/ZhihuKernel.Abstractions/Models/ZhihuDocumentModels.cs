namespace ZhihuKernel.Abstractions.Models;

/// <summary>
/// Pure native document AST parsed from Zhihu HTML (zero WebView2 required).
/// </summary>
public sealed record ZhihuDocument(IReadOnlyList<ZhihuBlock> Blocks);

public abstract record ZhihuBlock;

public sealed record ParagraphBlock(IReadOnlyList<ZhihuInline> Inlines, string? ParagraphId = null) : ZhihuBlock;

public sealed record HeadingBlock(int Level, IReadOnlyList<ZhihuInline> Inlines) : ZhihuBlock;

public sealed record QuoteBlock(IReadOnlyList<ZhihuBlock> Blocks) : ZhihuBlock;

public sealed record CodeBlock(string Code, string? Language) : ZhihuBlock;

public sealed record ListBlock(bool Ordered, IReadOnlyList<IReadOnlyList<ZhihuBlock>> Items) : ZhihuBlock;

public sealed record ImageBlock(string Url, string? Caption, int Width = 0, int Height = 0) : ZhihuBlock;

public sealed record VideoBlock(string VideoId, string? Title = null, string? PosterUrl = null, string? SourceUrl = null, string? DirectPlayUrl = null) : ZhihuBlock;

public sealed record TableBlock(
    IReadOnlyList<IReadOnlyList<string>> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows) : ZhihuBlock;

public sealed record LinkCardBlock(string Title, string Url, string? Subtitle = null) : ZhihuBlock;

public sealed record MathBlock(string Tex, string? EquationSvgUrl = null) : ZhihuBlock;

public sealed record DividerBlock() : ZhihuBlock;

public abstract record ZhihuInline;

public sealed record TextInline(string Text) : ZhihuInline;

public sealed record BoldInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record ItalicInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record StrikethroughInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record CodeInline(string Code) : ZhihuInline;

public sealed record LinkInline(string Url, IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record MentionInline(string DisplayText, string? Url = null) : ZhihuInline;

public sealed record InlineImageInline(string Url, string? AltText = null, bool IsSticker = false, int Width = 0, int Height = 0) : ZhihuInline;

public sealed record MathInline(string Tex, string? EquationSvgUrl = null) : ZhihuInline;

public sealed record LineBreakInline() : ZhihuInline;
