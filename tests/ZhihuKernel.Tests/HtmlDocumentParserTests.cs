using Xunit;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Parsing;

namespace ZhihuKernel.Tests;

public sealed class HtmlDocumentParserTests
{
    private readonly ZhihuHtmlDocumentParser _parser = new();

    [Fact]
    public void ParsesParagraphsAndHeadings()
    {
        var document = _parser.Parse("<h2>标题</h2><p>第一段</p><p>第二段</p>");
        Assert.Equal(3, document.Blocks.Count);
        var heading = Assert.IsType<HeadingBlock>(document.Blocks[0]);
        Assert.Equal(2, heading.Level);
        Assert.Equal("标题", Assert.IsType<TextInline>(Assert.Single(heading.Inlines)).Text);
        Assert.IsType<ParagraphBlock>(document.Blocks[1]);
        Assert.IsType<ParagraphBlock>(document.Blocks[2]);
    }

    [Fact]
    public void PreservesInlineFormattingAndLinks()
    {
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(_parser.Parse(
            "<p><strong>粗体</strong><em>斜体</em><del>删除</del><code>x</code><a href=\"//www.zhihu.com/question/1\">链接</a><br></p>").Blocks));
        Assert.IsType<BoldInline>(paragraph.Inlines[0]);
        Assert.IsType<ItalicInline>(paragraph.Inlines[1]);
        Assert.IsType<StrikethroughInline>(paragraph.Inlines[2]);
        Assert.Equal("x", Assert.IsType<CodeInline>(paragraph.Inlines[3]).Code);
        Assert.Equal("https://www.zhihu.com/question/1", Assert.IsType<LinkInline>(paragraph.Inlines[4]).Url);
        Assert.IsType<LineBreakInline>(paragraph.Inlines[5]);
    }

    [Fact]
    public void ExtractsCodeLanguageAndWhitespace()
    {
        var code = Assert.IsType<CodeBlock>(Assert.Single(_parser.Parse(
            "<pre><code class=\"language-csharp\">var x = 1;\n  x++;</code></pre>").Blocks));
        Assert.Equal("csharp", code.Language);
        Assert.Equal("var x = 1;\n  x++;", code.Code);
    }

    [Fact]
    public void ParsesTableHeadersAndBody()
    {
        var table = Assert.IsType<TableBlock>(Assert.Single(_parser.Parse(
            "<table><thead><tr><th>名称</th><th>值</th></tr></thead><tbody><tr><td>A</td><td>1</td></tr></tbody></table>").Blocks));
        Assert.Equal(new[] { "名称", "值" }, Assert.Single(table.Headers));
        Assert.Equal(new[] { "A", "1" }, Assert.Single(table.Rows));
    }

    [Fact]
    public void ParsesNestedBlockquoteAndLists()
    {
        var quote = Assert.IsType<QuoteBlock>(Assert.Single(_parser.Parse(
            "<blockquote><p>引用</p><ol><li>一</li><li><p>二</p><ul><li>子项</li></ul></li></ol></blockquote>").Blocks));
        Assert.IsType<ParagraphBlock>(quote.Blocks[0]);
        var list = Assert.IsType<ListBlock>(quote.Blocks[1]);
        Assert.True(list.Ordered);
        Assert.Equal(2, list.Items.Count);
        Assert.False(Assert.IsType<ListBlock>(list.Items[1][1]).Ordered);
    }

    [Fact]
    public void UsesActualImageSourceAndCaption()
    {
        var image = Assert.IsType<ImageBlock>(Assert.Single(_parser.Parse(
            "<figure><img src=\"data:image/svg+xml;base64,placeholder\" data-original=\"https://pic.zhimg.com/old.jpg\" data-actualsrc=\"//pic.zhimg.com/actual.jpg\" width=\"640\" height=\"480\"><figcaption>说明</figcaption></figure>").Blocks));
        Assert.Equal("https://pic.zhimg.com/actual.jpg", image.Url);
        Assert.Equal("说明", image.Caption);
        Assert.Equal(640, image.Width);
        Assert.Equal(480, image.Height);
    }

    [Theory]
    [InlineData("data-original")]
    [InlineData("src")]
    public void SupportsImageSourceFallback(string attribute)
    {
        var image = Assert.IsType<ImageBlock>(Assert.Single(_parser.Parse($"<img {attribute}=\"//pic.zhimg.com/image.jpg\">").Blocks));
        Assert.Equal("https://pic.zhimg.com/image.jpg", image.Url);
    }

    [Fact]
    public void DropsSvgPlaceholder() =>
        Assert.Empty(_parser.Parse("<figure><img src=\"data:image/svg+xml;base64,placeholder\"></figure>").Blocks);

    [Fact]
    public void ParsesStandaloneMathImage()
    {
        var math = Assert.IsType<MathBlock>(Assert.Single(_parser.Parse("<p><img class=\"ztext-math\" data-tex=\"E=mc^2\"></p>").Blocks));
        Assert.Equal("E=mc^2", math.Tex);
        Assert.Equal("https://www.zhihu.com/equation?tex=E%3Dmc%5E2", math.EquationSvgUrl);
    }

    [Theory]
    [InlineData("span")]
    [InlineData("img")]
    public void ParsesInlineMath(string tag)
    {
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(_parser.Parse(
            $"<p>公式：<{tag} class=\"ztext-math\" data-tex=\"x+y\"></{tag}>。</p>").Blocks));
        var math = Assert.IsType<MathInline>(paragraph.Inlines[1]);
        Assert.Equal("x+y", math.Tex);
        Assert.Equal("https://www.zhihu.com/equation?tex=x%2By", math.EquationSvgUrl);
    }

    [Fact]
    public void ParsesLinkCardsAndDivider()
    {
        var document = _parser.Parse("<a data-draft-type=\"link-card\" href=\"https://www.zhihu.com/question/1\"><span class=\"link-card-title\">问题</span></a><hr>");
        Assert.Equal("问题", Assert.IsType<LinkCardBlock>(document.Blocks[0]).Title);
        Assert.IsType<DividerBlock>(document.Blocks[1]);
    }

    [Fact]
    public void StripsActiveContentAndUnwrapsUnknownContainers()
    {
        const string html = "<script>secret()</script><style>.bad{}</style><iframe>hidden</iframe><div class=\"ad-wrapper\"><unknown>可读文本</unknown></div>";
        Assert.Equal("可读文本", _parser.ExtractPlainText(html));
    }

    [Fact]
    public void ExtractsNormalizedPlainTextAndHonorsMaximumLength()
    {
        const string html = "<h1>标题</h1><p>甲 <b>乙</b> &amp; 丙<br>丁</p><script>bad()</script>";
        Assert.Equal("标题 甲 乙 & 丙 丁", _parser.ExtractPlainText(html));
        Assert.Equal("标题 甲", _parser.ExtractPlainText(html, 4));
        Assert.Equal("", _parser.ExtractPlainText(html, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _parser.ExtractPlainText(html, -1));
    }
}
