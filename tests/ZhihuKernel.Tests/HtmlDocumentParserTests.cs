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

    [Theory]
    [InlineData("https://zhihu.com/video/123")]
    [InlineData("https://v.vzuu.com/video/123?preview=true")]
    [InlineData("//video.zhihu.com/video/123")]
    public void KeepsZhihuVideoIframesOnly(string url)
    {
        var document = _parser.Parse($"""
            <p>开始<iframe src="{url}" title="视频标题"></iframe>结束</p>
            <iframe src="https://not-zhihu.example/video/999">外部视频</iframe>
            """);
        var video = Assert.IsType<VideoBlock>(document.Blocks[1]);
        Assert.Equal(3, document.Blocks.Count);
        Assert.Equal("123", video.VideoId);
        Assert.Equal("视频标题", video.Title);
        Assert.Equal(url.StartsWith("//") ? "https:" + url : url, video.SourceUrl);
        Assert.Null(video.DirectPlayUrl);
    }

    [Fact]
    public void UsesVideoBoxMetadataAndPrefersLensId()
    {
        var video = Assert.IsType<VideoBlock>(Assert.Single(_parser.Parse("""
            <figure><div class="RichText-video"><a class="video-box" href="/zvideo/456" data-lens-id="123">
            <img class="thumbnail" data-original="//pic.zhimg.com/cover.jpg">
            <span class="video-box-title">视频标题</span></a></div></figure>
            """).Blocks));
        Assert.Equal(new VideoBlock("123", "视频标题", "https://pic.zhimg.com/cover.jpg",
            "https://www.zhihu.com/zvideo/456"), video);
    }

    [Fact]
    public void ParsesVideoLinksAndExplicitSources()
    {
        var document = _parser.Parse("""
            <a data-draft-type="video" href="/video/42">点击播放</a>
            <div class="RichText-video"><a data-video-id="43" data-name="编辑标题"></a></div>
            <video title="原生视频" poster="//pic.zhimg.com/cover.jpg">
              <source src="//video.example/video.mp4" type="video/mp4">
            </video>
            """);
        Assert.Equal(new VideoBlock("42", SourceUrl: "https://www.zhihu.com/video/42"), document.Blocks[0]);
        Assert.Equal(new VideoBlock("43", "编辑标题", SourceUrl: "https://www.zhihu.com/video/43"), document.Blocks[1]);
        Assert.Equal("https://video.example/video.mp4", Assert.IsType<VideoBlock>(document.Blocks[2]).DirectPlayUrl);
    }

    [Fact]
    public void ParsesCommentMentionsWithoutTurningEmailsOrExistingLinksIntoMentions()
    {
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(_parser.Parse("""
            <p><a class="comment_mention" href="/people/zhang"> @张三 </a>
              <a href="//www.zhihu.com/org/example">@机构</a>
              <a data-hash="abc" href="/profile/example">@用户2</a>
              你好，@某人·2 还有 @someone_3，邮件 user@example.com
              <a href="https://example.com"><b>@普通链接</b></a>
              @abcdefghijklmnopqrstuvwxyz</p>
            """).Blocks));
        Assert.Equal(new[]
        {
            new MentionInline("@张三", "https://www.zhihu.com/people/zhang"),
            new MentionInline("@机构", "https://www.zhihu.com/org/example"),
            new MentionInline("@用户2", "https://www.zhihu.com/profile/example"),
            new MentionInline("@某人·2"),
            new MentionInline("@someone_3")
        }, paragraph.Inlines.OfType<MentionInline>());
        Assert.Contains(paragraph.Inlines, inline => inline is TextInline text && text.Text.Contains("user@example.com"));
        var link = Assert.Single(paragraph.Inlines.OfType<LinkInline>());
        Assert.Equal("@普通链接", Assert.IsType<TextInline>(Assert.Single(
            Assert.IsType<BoldInline>(Assert.Single(link.Children)).Children)).Text);
    }

    [Fact]
    public void ParsesCommentPhotosAndStickersWithinInlineContent()
    {
        var document = _parser.Parse("""
            <p>图片 <strong><a class="comment_img" href="//pic.zhimg.com/photo.jpg">查看图片</a></strong>
              表情 <a class="comment_sticker" href="//pic.zhimg.com/sticker.webp" data-width="100" data-height="90">[捂脸]</a>
              <img data-actualsrc="//pic.zhimg.com/emoji.webp" alt="[doge]" width="40" height="40"></p>
            <a class="comment_img" data-original="//pic.zhimg.com/photo2.jpg">查看图片</a>
            """);
        var paragraph = Assert.IsType<ParagraphBlock>(document.Blocks[0]);
        Assert.Equal(new InlineImageInline("https://pic.zhimg.com/photo.jpg", "查看图片"),
            Assert.Single(Assert.Single(paragraph.Inlines.OfType<BoldInline>()).Children));
        Assert.Equal(new[]
        {
            new InlineImageInline("https://pic.zhimg.com/sticker.webp", "[捂脸]", true, 100, 90),
            new InlineImageInline("https://pic.zhimg.com/emoji.webp", "[doge]", true, 40, 40)
        }, paragraph.Inlines.OfType<InlineImageInline>());
        Assert.Equal(new InlineImageInline("https://pic.zhimg.com/photo2.jpg", "查看图片"),
            Assert.Single(Assert.IsType<ParagraphBlock>(document.Blocks[1]).Inlines.OfType<InlineImageInline>()));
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
