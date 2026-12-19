using System.Net;
using System.Text.Json;
using Xunit;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Auth;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Parsing;
using ZhihuKernel.Core.Services;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Tests;

public sealed class EnhancementTests
{
    [Fact]
    public void FigureDropsNoscriptFallbackWithoutDuplicatingImages()
    {
        const string html = """
            <figure>
              <img data-actualsrc="//pic1.zhimg.com/image.jpg" width="640" height="480">
              <noscript><img src="//pic1.zhimg.com/image.jpg">备用图片</noscript>
              <figcaption>图片说明</figcaption>
            </figure>
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var image = Assert.IsType<ImageBlock>(Assert.Single(parser.Parse(html).Blocks));

        Assert.Equal("https://pic1.zhimg.com/image.jpg", image.Url);
        Assert.Equal("图片说明", image.Caption);
        Assert.Equal(640, image.Width);
        Assert.Equal(480, image.Height);
        Assert.DoesNotContain("备用图片", parser.ExtractPlainText(html));
    }

    [Theory]
    [InlineData("feed_advert")]
    [InlineData("ad")]
    [InlineData("zvideo")]
    public async Task RecommendFeedFiltersUnsupportedEntryAndTargetTypes(string type)
    {
        var json = $$$$"""
            {
              "data": [
                {"type":"{{{{type}}}}","target":{"type":"answer","id":"outer","question":{"title":"应过滤的条目"}}},
                {"type":"feed","target":{"type":"{{{{type}}}}","id":"nested","title":"应过滤的目标"}},
                {"type":"feed","target":{"type":"answer","id":"answer-id","question":{"id":"question-id","title":"正常回答"}}},
                {"type":"article","id":"article-id","title":"正常文章"}
              ],
              "paging":{"is_end":true}
            }
            """;
        using var session = CreateSession(out _, json);

        var page = await new ZhihuFeedService(session, new ZhihuHtmlDocumentParser()).GetRecommendFeedAsync();

        Assert.Collection(page.Items,
            answer =>
            {
                Assert.Equal("answer-id", answer.TargetId);
                Assert.Equal("正常回答", answer.Title);
                Assert.Equal(ZhihuContentKind.Answer, answer.Kind);
            },
            article =>
            {
                Assert.Equal("article-id", article.TargetId);
                Assert.Equal("正常文章", article.Title);
                Assert.Equal(ZhihuContentKind.Article, article.Kind);
            });
    }

    [Fact]
    public async Task RecommendFeedFiltersMissingEmptyAndWhitespaceTitles()
    {
        const string json = """
            {
              "data":[
                {},
                {"type":"answer","id":"empty-answer","question":{"title":""}},
                {"type":"feed","target":{"type":"article","id":"empty-article","title":" \t "}}
              ],
              "paging":{"is_end":true}
            }
            """;
        using var session = CreateSession(out _, json);

        var page = await new ZhihuFeedService(session, new ZhihuHtmlDocumentParser()).GetRecommendFeedAsync();

        Assert.Empty(page.Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeedExtractsFirstThumbnailInfoUrlAndUpgradesHttp(bool thumbnailOnEntry)
    {
        var target = new Dictionary<string, object>
        {
            ["type"] = "answer",
            ["id"] = "answer-id",
            ["question"] = new { id = "question-id", title = "带缩略图的回答" }
        };
        var entry = new Dictionary<string, object> { ["type"] = "feed", ["target"] = target };
        var thumbnailOwner = thumbnailOnEntry ? entry : target;
        thumbnailOwner["thumbnail_info"] = new
        {
            thumbnails = new[]
            {
                new { url = "http://pic1.zhimg.com/first.jpg" },
                new { url = "https://pic1.zhimg.com/second.jpg" }
            }
        };
        var json = JsonSerializer.Serialize(new { data = new[] { entry }, paging = new { is_end = true } });
        using var session = CreateSession(out _, json);

        var page = await new ZhihuFeedService(session, new ZhihuHtmlDocumentParser()).GetRecommendFeedAsync();

        Assert.Equal("https://pic1.zhimg.com/first.jpg", Assert.Single(page.Items).ThumbnailUrl);
    }

    [Fact]
    public async Task FeedPageUpgradesHttpNextUrlAndPreservesPagingMetadata()
    {
        const string json = """
            {
              "data":[],
              "paging":{
                "is_end":false,
                "next":"http://www.zhihu.com/api/v3/moments?offset=15&limit=15",
                "totals":42
              }
            }
            """;
        using var session = CreateSession(out _, json);

        var page = await new ZhihuFeedService(session, new ZhihuHtmlDocumentParser()).GetFollowingFeedAsync();

        Assert.Equal("https://www.zhihu.com/api/v3/moments?offset=15&limit=15", page.NextUrl);
        Assert.False(page.IsEnd);
        Assert.Equal(42, page.TotalCount);
    }

    [Fact]
    public async Task GetQuestionParsesDetailDocumentCountsAndTopics()
    {
        const string json = """
            {
              "id":42,"title":"测试问题","detail":"<p>问题 <strong>说明</strong> &amp; 内容</p>",
              "answer_count":12,"follower_count":34,"visit_count":56,
              "topics":[{"name":"技术"},"阅读"]
            }
            """;
        using var session = CreateSession(out var handler, json);

        var question = await new ZhihuContentService(session, new ZhihuHtmlDocumentParser()).GetQuestionAsync("42");

        Assert.Equal("42", question.Id);
        Assert.Equal("测试问题", question.Title);
        Assert.Equal("<p>问题 <strong>说明</strong> &amp; 内容</p>", question.DetailHtml);
        var paragraph = Assert.IsType<ParagraphBlock>(Assert.Single(question.DetailDocument.Blocks));
        Assert.IsType<BoldInline>(paragraph.Inlines[1]);
        Assert.Equal(12, question.AnswerCount);
        Assert.Equal(34, question.FollowerCount);
        Assert.Equal(56, question.VisitCount);
        Assert.Equal(new[] { "技术", "阅读" }, question.Topics);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/v4/questions/42", request.Uri.AbsolutePath);
        Assert.Contains("include=detail,answer_count,follower_count,visit_count,topics",
            Uri.UnescapeDataString(request.Uri.Query));
    }

    [Fact]
    public async Task GetMemberAnswersParsesAnswerFeedAndRequestParameters()
    {
        const string json = """
            {
              "data":[{
                "type":"answer","id":"answer-id","question":{"id":"question-id","title":"<b>回答标题</b>"},
                "excerpt":"<p>回答 &amp; 摘要</p>","content":"<p>完整回答</p>",
                "author":{"id":"author-id","url_token":"reader","name":"测试用户"},
                "voteup_count":7,"comment_count":3,
                "thumbnail_info":{"thumbnails":[{"url":"http://pic1.zhimg.com/answer.jpg"}]}
              }],
              "paging":{"is_end":true,"totals":1}
            }
            """;
        using var session = CreateSession(out var handler, json);

        var page = await new ZhihuContentService(session, new ZhihuHtmlDocumentParser())
            .GetMemberAnswersAsync("reader", offset: 5, limit: 2);

        var answer = Assert.Single(page.Items);
        Assert.Equal(ZhihuContentKind.Answer, answer.Kind);
        Assert.Equal("answer-id", answer.TargetId);
        Assert.Equal("question-id", answer.QuestionId);
        Assert.Equal("回答标题", answer.Title);
        Assert.Equal("回答 & 摘要", answer.Excerpt);
        Assert.Equal("<p>完整回答</p>", answer.RawHtml);
        Assert.Equal("author-id", answer.Author.Id);
        Assert.Equal(7, answer.VoteupCount);
        Assert.Equal(3, answer.CommentCount);
        Assert.Equal("https://pic1.zhimg.com/answer.jpg", answer.ThumbnailUrl);
        Assert.True(page.IsEnd);
        Assert.Equal(1, page.TotalCount);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/v4/members/reader/answers", request.Uri.AbsolutePath);
        Assert.Contains("thumbnail_info", Uri.UnescapeDataString(request.Uri.Query));
        Assert.Contains("offset=5&limit=2&sort_by=created", request.Uri.Query);
    }

    [Fact]
    public async Task GetMemberArticlesParsesArticleFeedAndRequestParameters()
    {
        const string json = """
            {
              "data":[{
                "type":"article","id":"article-id","title":"<em>文章标题</em>",
                "excerpt":"<p>文章摘要</p>","content":"<p>完整文章</p>",
                "author":{"id":"author-id","url_token":"reader","name":"测试用户"},
                "image_url":"http://pic1.zhimg.com/article.jpg","voteup_count":9,"comment_count":4
              }],
              "paging":{
                "is_end":false,"totals":8,
                "next":"http://www.zhihu.com/api/v4/members/reader/articles?offset=3&limit=2"
              }
            }
            """;
        using var session = CreateSession(out var handler, json);

        var page = await new ZhihuContentService(session, new ZhihuHtmlDocumentParser())
            .GetMemberArticlesAsync("reader", offset: 1, limit: 2);

        var article = Assert.Single(page.Items);
        Assert.Equal(ZhihuContentKind.Article, article.Kind);
        Assert.Equal("article-id", article.TargetId);
        Assert.Equal("文章标题", article.Title);
        Assert.Equal("文章摘要", article.Excerpt);
        Assert.Equal("<p>完整文章</p>", article.RawHtml);
        Assert.Equal("author-id", article.Author.Id);
        Assert.Equal(9, article.VoteupCount);
        Assert.Equal(4, article.CommentCount);
        Assert.Equal("https://pic1.zhimg.com/article.jpg", article.ThumbnailUrl);
        Assert.False(page.IsEnd);
        Assert.Equal(8, page.TotalCount);
        Assert.Equal("https://www.zhihu.com/api/v4/members/reader/articles?offset=3&limit=2", page.NextUrl);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/v4/members/reader/articles", request.Uri.AbsolutePath);
        Assert.Contains("image_url", Uri.UnescapeDataString(request.Uri.Query));
        Assert.Contains("offset=1&limit=2&sort_by=created", request.Uri.Query);
    }

    [Fact]
    public async Task GetCurrentUserRequestsStatsAndReplacesCurrentUser()
    {
        const string firstJson = """{"id":"user-id","url_token":"reader","name":"测试用户","follower_count":1}""";
        const string refreshedJson = """
            {
              "id":"user-id","url_token":"reader","name":"测试用户","headline":"测试简介",
              "avatar_url":"http://pic1.zhimg.com/avatar.jpg",
              "follower_count":11,"following_count":12,"answer_count":13,"articles_count":14,"voteup_count":15
            }
            """;
        using var session = CreateSession(out var handler, firstJson, refreshedJson);
        using var auth = new ZhihuAuthService(session, new MemoryCookieStore());
        var notifications = new List<ZhihuUser?>();
        auth.AuthStateChanged += (_, user) => notifications.Add(user);

        var first = await auth.GetCurrentUserAsync();
        var refreshed = await auth.GetCurrentUserAsync();

        Assert.NotSame(first, refreshed);
        Assert.Same(refreshed, auth.CurrentUser);
        Assert.True(auth.IsAuthenticated);
        Assert.Equal("user-id", refreshed.Id);
        Assert.Equal("测试简介", refreshed.Headline);
        Assert.Equal("https://pic1.zhimg.com/avatar.jpg", refreshed.AvatarUrl);
        Assert.Equal(11, refreshed.FollowerCount);
        Assert.Equal(12, refreshed.FollowingCount);
        Assert.Equal(13, refreshed.AnswerCount);
        Assert.Equal(14, refreshed.ArticlesCount);
        Assert.Equal(15, refreshed.VoteupCount);
        Assert.Equal(2, notifications.Count);
        Assert.Same(refreshed, notifications.Last());
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v4/me", request.Uri.AbsolutePath);
            var query = Uri.UnescapeDataString(request.Uri.Query.TrimStart('?'));
            Assert.StartsWith("include=", query);
            var fields = query["include=".Length..].Split(',');
            foreach (var stat in new[] { "follower_count", "following_count", "answer_count", "articles_count", "voteup_count" })
                Assert.Contains(stat, fields);
        });
    }

    [Fact]
    public async Task HttpSessionSignsAndNormalizesApexZhihuApiHost()
    {
        const string apexUrl = "https://zhihu.com/api/v4/comment_v5/answers/123/root_comment?order_by=score&limit=20&offset=abc";
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, """{"data":[],"paging":{"is_end":true}}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.ApplyCookies(new ZhihuSessionCookies("session", "device", "csrf"));

        await session.GetJsonAsync(apexUrl, signFirst: true);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("www.zhihu.com", request.Uri.Host);
        Assert.Equal("/api/v4/comment_v5/answers/123/root_comment", request.Uri.AbsolutePath);
        Assert.Equal("?order_by=score&limit=20&offset=abc", request.Uri.Query);
        Assert.Equal(ZhihuZse96Signer.Zse93, request.Headers["x-zse-93"]);
        Assert.Equal(new ZhihuZse96Signer().SignUrl(request.Uri.AbsoluteUri, "device"), request.Headers["x-zse-96"]);
        Assert.True(request.Headers.ContainsKey("sec-ch-ua"));
        Assert.Equal("cors", request.Headers["sec-fetch-mode"]);
        Assert.Equal("same-origin", request.Headers["sec-fetch-site"]);
    }

    [Fact]
    public async Task CommentServiceParsesV5IpLocationRawHtmlVoteCountAndSkipsInvalidChildItems()
    {
        const string json = """
            {
              "data": [
                {
                  "id": "c-1",
                  "author": { "member": { "id": "u-1", "name": "评论者A", "url_token": "user-a" } },
                  "content": "<p>支持 <b>观点</b> <a class=\"comment_img\" href=\"https://pic1.zhimg.com/c.jpg\">查看图片</a></p>",
                  "vote_count": 18,
                  "liked": true,
                  "created_time": 1700000000,
                  "child_comment_count": 1,
                  "comment_tag": [
                    { "type": "author_tag", "text": "作者" },
                    { "type": "ip_info", "text": "IP 属地上海" }
                  ],
                  "child_comments": [
                    "non-object-sentinel",
                    {
                      "id": "c-2",
                      "author": { "id": "u-2", "name": "回复者B", "url_token": "user-b" },
                      "content": "同意",
                      "like_count": 3,
                      "is_liked": false,
                      "created_time": 1700000100,
                      "reply_to_author": { "member": { "name": "评论者A" } }
                    }
                  ]
                }
              ],
              "paging": {
                "is_end": false,
                "next": "https://zhihu.com/api/v4/comment_v5/answers/42/root_comment?offset=next1",
                "totals": 10
              }
            }
            """;
        using var session = CreateSession(out var handler, json, """{"data":[],"paging":{"is_end":true}}""");
        var service = new ZhihuCommentService(session, new ZhihuHtmlDocumentParser());

        var first = await service.GetCommentsAsync(ZhihuContentKind.Answer, "42", orderBy: "ts");
        var comment = Assert.Single(first.Items);
        Assert.Equal("c-1", comment.Id);
        Assert.Equal("评论者A", comment.Author.Name);
        Assert.Equal(18, comment.LikeCount);
        Assert.True(comment.IsLiked);
        Assert.Equal("IP 属地上海", comment.IpLocation);
        Assert.Contains("comment_img", comment.RawHtml);
        Assert.Contains("支持 观点", comment.Content);
        var child = Assert.Single(comment.ChildComments!);
        Assert.Equal("c-2", child.Id);
        Assert.Equal("回复者B", child.Author.Name);
        Assert.Equal("评论者A", child.ReplyToAuthor);
        Assert.Equal(3, child.LikeCount);

        var second = await service.GetCommentsAsync(ZhihuContentKind.Answer, "42", nextUrl: first.NextUrl);
        Assert.True(second.IsEnd);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/api/v4/comment_v5/answers/42/root_comment", handler.Requests[0].Uri.AbsolutePath);
        Assert.Contains("order_by=ts", handler.Requests[0].Uri.Query);
        Assert.True(handler.Requests[0].Headers.ContainsKey("x-zse-96"));
        Assert.Equal("www.zhihu.com", handler.Requests[1].Uri.Host);
        Assert.True(handler.Requests[1].Headers.ContainsKey("x-zse-96"));
    }

    [Fact]
    public async Task CommentServiceFallsBackThroughV5RootCommentsAndLegacyCommentsEndpoints()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(403, """{"error":{"code":10003,"message":"请求参数异常"}}"""),
            TestHttpHandler.Response(400, """{"error":{"code":400,"message":"bad request"}}"""),
            TestHttpHandler.Response(200, """
                {
                  "data": [
                    {
                      "id": "legacy-1",
                      "author": { "id": "u-9", "name": "用户C" },
                      "content": "<p>兜底评论</p>",
                      "vote_count": 5,
                      "voting": true,
                      "created_time": 1700000200
                    }
                  ],
                  "paging": { "is_end": true }
                }
                """));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var service = new ZhihuCommentService(session, new ZhihuHtmlDocumentParser());

        var page = await service.GetCommentsAsync(ZhihuContentKind.Pin, "999", limit: 10);

        var item = Assert.Single(page.Items);
        Assert.Equal("legacy-1", item.Id);
        Assert.Equal("兜底评论", item.Content);
        Assert.Equal(5, item.LikeCount);
        Assert.True(item.IsLiked);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("/api/v4/comment_v5/pins/999/root_comment", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/api/v4/pins/999/root_comments", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("/api/v4/pins/999/comments", handler.Requests[2].Uri.AbsolutePath);
    }

    [Fact]
    public async Task CommentServiceGetChildCommentsFallsBackOn404AndSupportsQuestions()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(404, """{"error":{"code":404,"message":"not found"}}"""),
            TestHttpHandler.Response(200, """
                {
                  "data": [
                    {
                      "id": "child-10",
                      "author": { "id": "u-10", "name": "子评论作者" },
                      "content": "<p>子评论内容</p>",
                      "like_count": 2,
                      "created_time": 1700000300
                    }
                  ],
                  "paging": { "is_end": true }
                }
                """),
            TestHttpHandler.Response(200, """{"data":[],"paging":{"is_end":true}}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var service = new ZhihuCommentService(session, new ZhihuHtmlDocumentParser());

        var children = await service.GetChildCommentsAsync("root-77", limit: 15);
        var child = Assert.Single(children.Items);
        Assert.Equal("child-10", child.Id);
        Assert.Equal("子评论内容", child.Content);
        Assert.Equal("/api/v4/comment_v5/comment/root-77/child_comment", handler.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/api/v4/comments/root-77/child_comments", handler.Requests[1].Uri.AbsolutePath);

        var questionComments = await service.GetCommentsAsync(ZhihuContentKind.Question, "1001");
        Assert.Empty(questionComments.Items);
        Assert.Equal("/api/v4/comment_v5/questions/1001/root_comment", handler.Requests[2].Uri.AbsolutePath);
    }

    [Fact]
    public async Task NotificationServicePreservesRawHtml()
    {
        const string json = """
            {
              "data": [
                {
                  "id": "n-1",
                  "type": "comment",
                  "title": "新回复",
                  "content": { "html": "<p>提到了 <strong>你</strong></p>", "text": "提到了 你" },
                  "target": { "id": "123", "type": "answer", "url": "https://www.zhihu.com/answer/123" },
                  "created_time": 1700000000,
                  "is_read": false
                }
              ],
              "paging": { "is_end": true }
            }
            """;
        using var session = CreateSession(out _, json);
        var service = new ZhihuNotificationService(session, new ZhihuHtmlDocumentParser());

        var page = await service.GetRecentNotificationsAsync();
        var item = Assert.Single(page.Items);
        Assert.Equal("提到了 你", item.Summary);
        Assert.Equal("<p>提到了 <strong>你</strong></p>", item.RawHtml);
    }

    [Fact]
    public void ParserUnwrapsZhihuRedirectLinksAndParsesCommentImagesAndHighlightCode()
    {
        const string html = """
            <p>访问 <a href="https://link.zhihu.com/?target=https%3A%2F%2Fexample.com%2Fdocs%3Fa%3D1%26b%3D2">文档</a>
            和 <a href="http://link.zhihu.com/?target=https%3A%2F%2Fgithub.com%2Fdotnet">仓库</a>，
            H<sub>2</sub>O<sup>+</sup> <u>重点</u> <mark>高亮</mark>
            <a class="comment_img" href="//pic1.zhimg.com/comment-pic.jpg" data-width="320" data-height="240">查看图片</a></p>
            <div class="highlight"><pre><code class="language-python">def hello():
                return 42</code></pre></div>
            """;
        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(html);

        var paragraph = Assert.IsType<ParagraphBlock>(doc.Blocks[0]);
        var links = paragraph.Inlines.OfType<LinkInline>().ToArray();
        Assert.Equal(2, links.Length);
        Assert.Equal("https://example.com/docs?a=1&b=2", links[0].Url);
        Assert.Equal("https://github.com/dotnet", links[1].Url);
        var plain = parser.ExtractPlainText(html);
        Assert.Contains("H2O+", plain);
        Assert.Contains("重点", plain);
        Assert.Contains("高亮", plain);

        var image = Assert.Single(paragraph.Inlines.OfType<InlineImageInline>());
        Assert.Equal("https://pic1.zhimg.com/comment-pic.jpg", image.Url);
        Assert.Equal("查看图片", image.AltText);
        Assert.False(image.IsSticker);
        Assert.Equal(320, image.Width);
        Assert.Equal(240, image.Height);

        var code = Assert.IsType<CodeBlock>(doc.Blocks[1]);
        Assert.Equal("python", code.Language);
        Assert.Equal("def hello():\n    return 42", code.Code);
    }

    [Fact]
    public void ParserAutoDetectsMarkdownAndPreservesPlainTextParagraph()
    {
        const string markdown = """
            ## 核心结论

            这是一段包含 **加粗**、*斜体*、`inline()`、[外部链接](https://link.zhihu.com/?target=https%3A%2F%2Fexample.org%2Fpage) 和 $E=mc^2$ 的段落。

            > 引用一条说明

            - 第一项
            - 第二项

            1. 有序一
            2. 有序二

            ```csharp
            var x = 1;
              x++;
            ```
            """;
        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(markdown);

        Assert.Equal(6, doc.Blocks.Count);

        var heading = Assert.IsType<HeadingBlock>(doc.Blocks[0]);
        Assert.Equal(2, heading.Level);
        Assert.Equal("核心结论", Assert.IsType<TextInline>(Assert.Single(heading.Inlines)).Text);

        var paragraph = Assert.IsType<ParagraphBlock>(doc.Blocks[1]);
        Assert.Contains(paragraph.Inlines, i => i is BoldInline);
        Assert.Contains(paragraph.Inlines, i => i is ItalicInline);
        Assert.Contains(paragraph.Inlines, i => i is CodeInline c && c.Code == "inline()");
        Assert.Contains(paragraph.Inlines, i => i is LinkInline l && l.Url == "https://example.org/page");
        Assert.Contains(paragraph.Inlines, i => i is MathInline m && m.Tex == "E=mc^2");

        var quote = Assert.IsType<QuoteBlock>(doc.Blocks[2]);
        Assert.IsType<ParagraphBlock>(Assert.Single(quote.Blocks));

        var bulletList = Assert.IsType<ListBlock>(doc.Blocks[3]);
        Assert.False(bulletList.Ordered);
        Assert.Equal(2, bulletList.Items.Count);

        var orderedList = Assert.IsType<ListBlock>(doc.Blocks[4]);
        Assert.True(orderedList.Ordered);
        Assert.Equal(2, orderedList.Items.Count);

        var code = Assert.IsType<CodeBlock>(doc.Blocks[5]);
        Assert.Equal("csharp", code.Language);
        Assert.Equal("var x = 1;\n  x++;", code.Code);

        // Plain text without Markdown syntax stays a normal ParagraphBlock.
        var plainDoc = parser.Parse("普通纯文本，没有标记语法。");
        var plainParagraph = Assert.IsType<ParagraphBlock>(Assert.Single(plainDoc.Blocks));
        Assert.Equal("普通纯文本，没有标记语法。", Assert.IsType<TextInline>(Assert.Single(plainParagraph.Inlines)).Text);
    }

    [Fact]
    public async Task GetQuestionAnswersSupportsSortByUpdatedAndParsesAuthorStatsIpInfoAndIsThanked()
    {
        const string json = """
            {
              "data": [
                {
                  "id": "ans-101",
                  "content": "<p>回答正文</p>",
                  "voteup_count": 88,
                  "comment_count": 12,
                  "created_time": 1700000000,
                  "updated_time": 1700001000,
                  "ip_info": "IP 属地北京",
                  "question": { "id": "q-101", "title": "测试问题标题", "answer_count": 25 },
                  "author": {
                    "id": "u-101",
                    "url_token": "author-token",
                    "name": "知乎答主",
                    "headline": "简介",
                    "follower_count": 1234,
                    "answer_count": 56,
                    "articles_count": 19
                  },
                  "relationship": { "voting": 1, "is_thanked": true }
                }
              ],
              "paging": { "is_end": true, "totals": 1 }
            }
            """;
        using var session = CreateSession(out var handler, json);
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        var page = await service.GetQuestionAnswersAsync("q-101", offset: 10, limit: 5, sortBy: "updated");

        var answer = Assert.Single(page.Items);
        Assert.Equal("ans-101", answer.Id);
        Assert.Equal("北京", answer.IpInfo);
        Assert.True(answer.IsThanked);
        Assert.Equal(ZhihuVoteType.Up, answer.UserVote);
        Assert.Equal(1234, answer.Author.FollowerCount);
        Assert.Equal(56, answer.Author.AnswerCount);
        Assert.Equal(19, answer.Author.ArticlesCount);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/v4/questions/q-101/answers", request.Uri.AbsolutePath);
        var query = Uri.UnescapeDataString(request.Uri.Query);
        Assert.Contains("sort_by=updated", query);
        Assert.Contains("offset=10&limit=5", query);
        foreach (var field in new[]
        {
            "author.follower_count",
            "author.answer_count",
            "author.articles_count",
            "ip_info",
            "thanks_count",
            "relationship.is_thanked",
            "relationship.voting",
            "relationship.is_nothelp"
        })
        {
            Assert.Contains(field, query);
        }
    }

    [Fact]
    public async Task GetAnswerQuestionAndArticleParseIpInfoCommentCountIsFollowingAndIsLiked()
    {
        const string answerJson = """
            {
              "id": "ans-202",
              "content": "<p>单条回答</p>",
              "voteup_count": 10,
              "comment_count": 2,
              "ip_info": "上海",
              "question": { "id": "q-202", "title": "问题", "answer_count": 5 },
              "author": { "id": "u-1", "url_token": "u1", "name": "用户1", "articles_count": 7 },
              "relationship": { "voting": 0, "is_thanked": true }
            }
            """;
        const string questionJson = """
            {
              "id": "q-202",
              "title": "关注的问题",
              "detail": "<p>详情</p>",
              "answer_count": 5,
              "follower_count": 20,
              "visit_count": 300,
              "comment_count": 9,
              "topics": [{ "name": "科学" }],
              "relationship": { "is_following": true }
            }
            """;
        const string articleJson = """
            {
              "id": "art-202",
              "title": "专栏文章",
              "content": "<p>文章内容</p>",
              "voteup_count": 40,
              "comment_count": 6,
              "created": 1700000000,
              "updated": 1700000500,
              "ip_info": "IP属地：广东",
              "voting": 1,
              "author": { "id": "u-2", "url_token": "u2", "name": "作者2", "articles_count": 12 }
            }
            """;
        using var session = CreateSession(out var handler, answerJson, questionJson, articleJson);
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        var answer = await service.GetAnswerAsync("ans-202");
        Assert.Equal("上海", answer.IpInfo);
        Assert.True(answer.IsThanked);
        Assert.Equal(7, answer.Author.ArticlesCount);
        var answerQuery = Uri.UnescapeDataString(handler.Requests[0].Uri.Query);
        Assert.Contains("author.articles_count", answerQuery);
        Assert.Contains("ip_info", answerQuery);
        Assert.Contains("relationship.is_thanked", answerQuery);

        var question = await service.GetQuestionAsync("q-202");
        Assert.Equal(9, question.CommentCount);
        Assert.True(question.IsFollowing);
        var questionQuery = Uri.UnescapeDataString(handler.Requests[1].Uri.Query);
        Assert.Contains("comment_count", questionQuery);
        Assert.Contains("relationship.is_following", questionQuery);

        var article = await service.GetArticleAsync("art-202");
        Assert.Equal("广东", article.IpInfo);
        Assert.True(article.IsLiked);
        Assert.Equal(12, article.Author.ArticlesCount);
    }

    [Fact]
    public async Task ContentServiceInteractionsSendPostAndDeleteToExpectedEndpoints()
    {
        using var session = CreateSession(out var handler, "{}", "", "{}", "", "{}", "");
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        Assert.True(await service.ThankAnswerAsync("ans-9", thank: true));
        Assert.True(await service.ThankAnswerAsync("ans-9", thank: false));
        Assert.True(await service.SetFollowQuestionAsync("q-9", follow: true));
        Assert.True(await service.SetFollowQuestionAsync("q-9", follow: false));
        Assert.True(await service.VoteGoodQuestionAsync("q-9", good: true));
        Assert.True(await service.VoteGoodQuestionAsync("q-9", good: false));

        Assert.Equal(6, handler.Requests.Count);
        Assert.Equal((HttpMethod.Post, "/api/v4/answers/ans-9/thankers"), (handler.Requests[0].Method, handler.Requests[0].Uri.AbsolutePath));
        Assert.Equal((HttpMethod.Delete, "/api/v4/answers/ans-9/thankers"), (handler.Requests[1].Method, handler.Requests[1].Uri.AbsolutePath));
        Assert.Equal((HttpMethod.Post, "/api/v4/questions/q-9/followers"), (handler.Requests[2].Method, handler.Requests[2].Uri.AbsolutePath));
        Assert.Equal((HttpMethod.Delete, "/api/v4/questions/q-9/followers"), (handler.Requests[3].Method, handler.Requests[3].Uri.AbsolutePath));
        Assert.Equal((HttpMethod.Post, "/api/v4/questions/q-9/good_question"), (handler.Requests[4].Method, handler.Requests[4].Uri.AbsolutePath));
        Assert.Equal((HttpMethod.Delete, "/api/v4/questions/q-9/good_question"), (handler.Requests[5].Method, handler.Requests[5].Uri.AbsolutePath));
    }

    [Fact]
    public void ParserSupportsCompleteInlineMarkdownAndEscapesAndBlockMath()
    {
        const string markdown = """
            # 一级标题
            ###### 六级标题

            支持 ***粗斜体***、__双下划线加粗__、_斜体_、~~删除线~~、==高亮重点==、``带 `反引号` 的代码``、
            转义 \*星号\* 和 snake_case_identifier，还有自动链接 https://example.com/docs/page。

            $$
            \int_0^1 x^2 \, dx = \frac{1}{3}
            $$
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(markdown);

        Assert.Equal(4, doc.Blocks.Count);
        Assert.Equal(1, Assert.IsType<HeadingBlock>(doc.Blocks[0]).Level);
        Assert.Equal(6, Assert.IsType<HeadingBlock>(doc.Blocks[1]).Level);

        var para = Assert.IsType<ParagraphBlock>(doc.Blocks[2]);
        Assert.Contains(para.Inlines, i => i is BoldInline b && b.Children.OfType<ItalicInline>().Any());
        Assert.Contains(para.Inlines, i => i is BoldInline b && b.Children.OfType<TextInline>().Any(t => t.Text == "双下划线加粗"));
        Assert.Contains(para.Inlines, i => i is ItalicInline it && it.Children.OfType<TextInline>().Any(t => t.Text == "斜体"));
        Assert.Contains(para.Inlines, i => i is StrikethroughInline);
        Assert.Contains(para.Inlines, i => i is HighlightInline h && h.Children.OfType<TextInline>().Any(t => t.Text == "高亮重点"));
        Assert.Contains(para.Inlines, i => i is CodeInline c && c.Code == "带 `反引号` 的代码");
        Assert.Contains(para.Inlines, i => i is LinkInline l && l.Url == "https://example.com/docs/page");
        var plain = parser.ExtractPlainText(markdown, 500);
        Assert.Contains("*星号*", plain);
        Assert.Contains("snake_case_identifier", plain);

        var math = Assert.IsType<MathBlock>(doc.Blocks[3]);
        Assert.Contains(@"\int_0^1", math.Tex);
    }

    [Theory]
    [InlineData("rs", "rust")]
    [InlineData("c#", "csharp")]
    [InlineData("py3", "python")]
    [InlineData("tsx", "typescript")]
    [InlineData("jsx", "javascript")]
    [InlineData("c++", "cpp")]
    [InlineData("golang", "go")]
    [InlineData("zsh", "bash")]
    [InlineData("pwsh", "powershell")]
    [InlineData("postgresql", "sql")]
    [InlineData("yml", "yaml")]
    [InlineData("xaml", "xml")]
    [InlineData("patch", "diff")]
    [InlineData("rust,no_run", "rust")]
    public void ParserNormalizesFencedAndHtmlCodeLanguageAliases(string rawTag, string expected)
    {
        var parser = new ZhihuHtmlDocumentParser();

        var md = $"```{rawTag}\nvalue = 1\n```";
        var mdCode = Assert.IsType<CodeBlock>(Assert.Single(parser.Parse(md).Blocks));
        Assert.Equal(expected, mdCode.Language);

        var html = $"<div class=\"highlight\"><pre lang=\"{rawTag}\"><code>value = 1</code></pre></div>";
        var htmlCode = Assert.IsType<CodeBlock>(Assert.Single(parser.Parse(html).Blocks));
        Assert.Equal(expected, htmlCode.Language);
    }

    [Fact]
    public void ParserAutoDetectsLanguageForUnlabeledCodeBlocks()
    {
        var parser = new ZhihuHtmlDocumentParser();

        const string rustCode = "use std::collections::HashMap;\npub fn solve(n: usize) -> i32 { println!(\"{}\", n); 0 }";
        const string pythonCode = "from pathlib import Path\ndef load(path: str) -> str:\n    return Path(path).read_text()";
        const string csharpCode = "using System;\npublic sealed record User(string Name);";
        const string sqlCode = "SELECT id, name FROM users WHERE active = 1 ORDER BY created_at DESC;";
        const string jsonCode = "{\"name\": \"ZhihuFluent\", \"version\": 2, \"native\": true}";

        Assert.Equal("rust", Assert.IsType<CodeBlock>(Assert.Single(parser.Parse($"```\n{rustCode}\n```").Blocks)).Language);
        Assert.Equal("python", Assert.IsType<CodeBlock>(Assert.Single(parser.Parse($"~~~\n{pythonCode}\n~~~").Blocks)).Language);
        Assert.Equal("csharp", Assert.IsType<CodeBlock>(Assert.Single(parser.Parse($"<pre><code>{csharpCode}</code></pre>").Blocks)).Language);
        Assert.Equal("sql", Assert.IsType<CodeBlock>(Assert.Single(parser.Parse($"<pre><code>{sqlCode}</code></pre>").Blocks)).Language);
        Assert.Equal("json", Assert.IsType<CodeBlock>(Assert.Single(parser.Parse($"```\n{jsonCode}\n```").Blocks)).Language);
    }

    [Fact]
    public void ParserParsesGfmTablesWithColumnAlignmentsAndInlineFormatting()
    {
        const string markdown = """
            | 语言 | 性能 | 备注 |
            | :--- | :---: | ---: |
            | **Rust** | `O(1)` | ==零成本抽象== |
            | [Python](https://python.org) | *高可读* | `a | b` 管道 |
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var table = Assert.IsType<RichTableBlock>(Assert.Single(parser.Parse(markdown).Blocks));

        Assert.Equal(
            new[] { ZhihuTableAlignment.Left, ZhihuTableAlignment.Center, ZhihuTableAlignment.Right },
            table.Alignments);
        Assert.Single(table.Headers);
        Assert.Equal(new[] { "语言", "性能", "备注" }, table.Headers[0].Select(c => c.PlainText));
        Assert.Equal(2, table.Rows.Count);

        Assert.IsType<BoldInline>(Assert.Single(table.Rows[0][0].Inlines));
        Assert.Equal("O(1)", Assert.IsType<CodeInline>(Assert.Single(table.Rows[0][1].Inlines)).Code);
        Assert.IsType<HighlightInline>(Assert.Single(table.Rows[0][2].Inlines));
        Assert.Equal("https://python.org", Assert.IsType<LinkInline>(Assert.Single(table.Rows[1][0].Inlines)).Url);
        Assert.Contains(table.Rows[1][2].Inlines, i => i is CodeInline c && c.Code == "a | b");
    }

    [Fact]
    public void ParserParsesTaskListsAndNestedLists()
    {
        const string markdown = """
            - [x] 完成语法高亮
              - [x] Rust 与 Python
              - [ ] 更多主题
            - [ ] 发布版本

            - 外层条目
              - 嵌套条目 A
              - 嵌套条目 B
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(markdown);

        Assert.Equal(2, doc.Blocks.Count);

        var tasks = Assert.IsType<TaskListBlock>(doc.Blocks[0]);
        Assert.Equal(2, tasks.Items.Count);
        Assert.True(tasks.Items[0].IsChecked);
        Assert.False(tasks.Items[1].IsChecked);
        var nestedTasks = Assert.IsType<TaskListBlock>(tasks.Items[0].Blocks[1]);
        Assert.Equal(2, nestedTasks.Items.Count);
        Assert.True(nestedTasks.Items[0].IsChecked);
        Assert.False(nestedTasks.Items[1].IsChecked);

        var nestedList = Assert.IsType<ListBlock>(doc.Blocks[1]);
        Assert.Single(nestedList.Items);
        var childList = Assert.IsType<ListBlock>(nestedList.Items[0][1]);
        Assert.Equal(2, childList.Items.Count);
    }

    [Fact]
    public void ParserParsesGitHubCalloutBlockquotes()
    {
        const string markdown = """
            > [!NOTE]
            > 这是一条**提示**说明。

            > [!WARNING] 注意事项
            > 请勿在生产环境关闭校验。
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(markdown);

        Assert.Equal(2, doc.Blocks.Count);
        var note = Assert.IsType<CalloutBlock>(doc.Blocks[0]);
        Assert.Equal(ZhihuCalloutKind.Note, note.Kind);
        Assert.Null(note.Title);
        var notePara = Assert.IsType<ParagraphBlock>(Assert.Single(note.Blocks));
        Assert.Contains(notePara.Inlines, i => i is BoldInline);

        var warning = Assert.IsType<CalloutBlock>(doc.Blocks[1]);
        Assert.Equal(ZhihuCalloutKind.Warning, warning.Kind);
        Assert.Equal("注意事项", warning.Title);
        Assert.Single(warning.Blocks);
    }

    [Fact]
    public void ParserParsesMarkdownFootnotesAndZhihuHtmlReferenceCitations()
    {
        const string markdown = """
            这是一段带注释的正文[^1]，以及第二个来源[^rfc]。

            [^1]: 官方文档见 [Rust Book](https://doc.rust-lang.org/book/)
            [^rfc]: 规范说明文本
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var mdDoc = parser.Parse(markdown);

        Assert.Equal(2, mdDoc.Blocks.Count);
        var mdPara = Assert.IsType<ParagraphBlock>(mdDoc.Blocks[0]);
        var refs = mdPara.Inlines.OfType<FootnoteRefInline>().ToArray();
        Assert.Equal(2, refs.Length);
        Assert.Equal("1", refs[0].Label);
        Assert.Equal("https://doc.rust-lang.org/book/", refs[0].Url);
        Assert.Contains("官方文档", refs[0].CitationText);

        var footnotes = Assert.IsType<FootnotesBlock>(mdDoc.Blocks[1]);
        Assert.Equal(2, footnotes.Entries.Count);
        Assert.Equal("https://doc.rust-lang.org/book/", footnotes.Entries[0].Url);

        const string zhihuHtml = """
            <p>知乎引用测试<sup data-text="论文标题 A" data-url="https://link.zhihu.com/?target=https%3A%2F%2Farxiv.org%2Fabs%2F2401.00001" data-draft-node="inline" data-draft-type="reference" data-numero="1" class="reference"><a href="#ref_1">[1]</a></sup>正文继续。</p>
            """;
        var htmlDoc = parser.Parse(zhihuHtml);
        Assert.Equal(2, htmlDoc.Blocks.Count);
        var htmlPara = Assert.IsType<ParagraphBlock>(htmlDoc.Blocks[0]);
        var htmlRef = Assert.Single(htmlPara.Inlines.OfType<FootnoteRefInline>());
        Assert.Equal("1", htmlRef.Label);
        Assert.Equal("论文标题 A", htmlRef.CitationText);
        Assert.Equal("https://arxiv.org/abs/2401.00001", htmlRef.Url);

        var htmlFootnotes = Assert.IsType<FootnotesBlock>(htmlDoc.Blocks[1]);
        var entry = Assert.Single(htmlFootnotes.Entries);
        Assert.Equal("1", entry.Label);
        Assert.Equal("https://arxiv.org/abs/2401.00001", entry.Url);
    }

    [Fact]
    public void ParserParsesRichHtmlDetailsKbdOrderedStartAndEmbeddedMarkdownInParagraph()
    {
        const string html = """
            <p>按 <kbd>Ctrl</kbd>+<kbd>C</kbd> 复制，结果是 H<sub>2</sub>O<sup>+</sup> 与 <mark>标记</mark>。</p>
            <ol start="5"><li>第五项</li><li>第六项</li></ol>
            <details open><summary>展开详情</summary><p>隐藏内容</p></details>
            <p>**嵌入加粗** 与 `inline_code`</p>
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(html);

        Assert.Equal(4, doc.Blocks.Count);

        var firstPara = Assert.IsType<ParagraphBlock>(doc.Blocks[0]);
        Assert.Equal(2, firstPara.Inlines.OfType<KeyboardInline>().Count());
        Assert.Single(firstPara.Inlines.OfType<SubscriptInline>());
        Assert.Single(firstPara.Inlines.OfType<SuperscriptInline>());
        Assert.Single(firstPara.Inlines.OfType<HighlightInline>());

        var ordered = Assert.IsType<OrderedListBlock>(doc.Blocks[1]);
        Assert.Equal(5, ordered.StartNumber);
        Assert.Equal(2, ordered.Items.Count);

        var details = Assert.IsType<DetailsBlock>(doc.Blocks[2]);
        Assert.True(details.IsOpen);
        Assert.Single(details.Blocks);

        var embedded = Assert.IsType<ParagraphBlock>(doc.Blocks[3]);
        Assert.Contains(embedded.Inlines, i => i is BoldInline);
        Assert.Contains(embedded.Inlines, i => i is CodeInline c && c.Code == "inline_code");
    }

    [Fact]
    public void ParserExtractsParagraphIdFromDataPidAttribute()
    {
        const string html = """
            <p data-pid="abc123">第一段正文内容</p>
            <p data-pid="  pid_rich  ">包含 <strong>重点</strong> 的第二段</p>
            <p data-pid="pid_md">包含 **内嵌加粗** 的第三段</p>
            <p data-pid="   ">空白属性</p>
            <p>没有属性</p>
            """;

        var parser = new ZhihuHtmlDocumentParser();
        var doc = parser.Parse(html);

        Assert.Equal(5, doc.Blocks.Count);
        Assert.Equal("abc123", Assert.IsType<ParagraphBlock>(doc.Blocks[0]).ParagraphId);
        Assert.Equal("pid_rich", Assert.IsType<ParagraphBlock>(doc.Blocks[1]).ParagraphId);
        Assert.Equal("pid_md", Assert.IsType<ParagraphBlock>(doc.Blocks[2]).ParagraphId);
        Assert.Null(Assert.IsType<ParagraphBlock>(doc.Blocks[3]).ParagraphId);
        Assert.Null(Assert.IsType<ParagraphBlock>(doc.Blocks[4]).ParagraphId);
    }

    [Fact]
    public async Task ContentServiceParsesSegmentInfosFromAnswerAndArticleJson()
    {
        const string answerJson = """
            {
              "id": "ans-seg-1",
              "content": "<p data-pid=\"p-1\">这是第一段被划线的重要观点，后面还有补充说明。</p>",
              "voteup_count": 20,
              "comment_count": 5,
              "question": { "id": "q-seg-1", "title": "划线测试问题", "answer_count": 3 },
              "author": { "id": "u-1", "url_token": "u1", "name": "答主" },
              "segment_infos": [
                {
                  "pid": "p-1",
                  "text": "这是第一段被划线的重要观点，后面还有补充说明。",
                  "marks": [
                    {
                      "start_index": 0,
                      "end_index": 13,
                      "seg_info": {
                        "like_count": 14,
                        "comment_count": 6,
                        "is_like": true,
                        "is_span": false,
                        "seg_ids": ["seg-a1", "seg-a2"]
                      },
                      "master_seg_info": {
                        "like_count": 1,
                        "comment_count": 1,
                        "is_like": false,
                        "seg_ids": "ignored-master"
                      }
                    },
                    {
                      "start_index": 14,
                      "end_index": 23,
                      "master_seg_info": {
                        "like_count": 9,
                        "comment_count": 3,
                        "is_like": false,
                        "is_span": true,
                        "seg_ids": "seg-b1, seg-b2"
                      }
                    }
                  ]
                }
              ]
            }
            """;
        const string articleJson = """
            {
              "id": "art-seg-1",
              "title": "划线专栏文章",
              "content": "<p data-pid=\"ap-1\">专栏正文划线句子。</p>",
              "voteup_count": 30,
              "comment_count": 4,
              "author": { "id": "u-2", "url_token": "u2", "name": "专栏作者" },
              "segment_infos": [
                {
                  "pid": "ap-1",
                  "text": "专栏正文划线句子。",
                  "marks": [
                    {
                      "start_index": 0,
                      "end_index": 8,
                      "seg_info": {
                        "like_count": 5,
                        "comment_count": 2,
                        "is_like": false,
                        "seg_ids": "art-seg-id-1"
                      }
                    }
                  ]
                }
              ]
            }
            """;
        using var session = CreateSession(out var handler, answerJson, articleJson);
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        var answer = await service.GetAnswerAsync("ans-seg-1");
        Assert.NotNull(answer.SegmentInfos);
        var seg = Assert.Single(answer.SegmentInfos);
        Assert.Equal("p-1", seg.Pid);
        Assert.Equal("这是第一段被划线的重要观点，后面还有补充说明。", seg.Text);
        Assert.Equal(2, seg.Marks.Count);

        var firstMark = seg.Marks[0];
        Assert.Equal(0, firstMark.StartIndex);
        Assert.Equal(13, firstMark.EndIndex);
        Assert.Equal(14, firstMark.LikeCount);
        Assert.Equal(6, firstMark.CommentCount);
        Assert.True(firstMark.IsLiked);
        Assert.False(firstMark.IsSpan);
        Assert.Equal(new[] { "seg-a1", "seg-a2" }, firstMark.SegmentIds);

        var secondMark = seg.Marks[1];
        Assert.Equal(14, secondMark.StartIndex);
        Assert.Equal(23, secondMark.EndIndex);
        Assert.Equal(9, secondMark.LikeCount);
        Assert.Equal(3, secondMark.CommentCount);
        Assert.False(secondMark.IsLiked);
        Assert.True(secondMark.IsSpan);
        Assert.Equal(new[] { "seg-b1", "seg-b2" }, secondMark.SegmentIds);

        var article = await service.GetArticleAsync("art-seg-1");
        Assert.NotNull(article.SegmentInfos);
        var articleSeg = Assert.Single(article.SegmentInfos);
        Assert.Equal("ap-1", articleSeg.Pid);
        Assert.Equal(new[] { "art-seg-id-1" }, Assert.Single(articleSeg.Marks).SegmentIds);

        Assert.Contains("segment_infos", Uri.UnescapeDataString(handler.Requests[0].Uri.Query));
        Assert.Contains("segment_infos", Uri.UnescapeDataString(handler.Requests[1].Uri.Query));
    }

    [Fact]
    public async Task CommentServiceGetSegmentCommentsCallsSegmentRootCommentEndpointAndPaginates()
    {
        const string firstPageJson = """
            {
              "data": [
                {
                  "id": "sc-1",
                  "author": { "member": { "id": "u-1", "name": "划线评论者", "url_token": "seg-user" } },
                  "content": "<p>这句话说得太透彻了</p>",
                  "like_count": 22,
                  "is_liked": true,
                  "created_time": 1700000500
                }
              ],
              "paging": {
                "is_end": false,
                "next": "https://zhihu.com/api/v4/comment_v5/answers/ans-42/segment/root_comment?segment_id=seg-99&offset=page2",
                "totals": 2
              }
            }
            """;
        const string secondPageJson = """{"data":[],"paging":{"is_end":true,"totals":2}}""";
        using var session = CreateSession(out var handler, firstPageJson, secondPageJson);
        var service = new ZhihuCommentService(session, new ZhihuHtmlDocumentParser());

        var first = await service.GetSegmentCommentsAsync(ZhihuContentKind.Answer, "ans-42", "seg-99", limit: 15, orderBy: "ts");
        var comment = Assert.Single(first.Items);
        Assert.Equal("sc-1", comment.Id);
        Assert.Equal("划线评论者", comment.Author.Name);
        Assert.Equal("这句话说得太透彻了", comment.Content);
        Assert.Equal(22, comment.LikeCount);
        Assert.True(comment.IsLiked);
        Assert.False(first.IsEnd);

        var second = await service.GetSegmentCommentsAsync(ZhihuContentKind.Answer, "ans-42", "seg-99", nextUrl: first.NextUrl);
        Assert.True(second.IsEnd);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/v4/comment_v5/answers/ans-42/segment/root_comment", handler.Requests[0].Uri.AbsolutePath);
        Assert.Contains("segment_id=seg-99", handler.Requests[0].Uri.Query);
        Assert.Contains("order_by=ts", handler.Requests[0].Uri.Query);
        Assert.Contains("limit=15", handler.Requests[0].Uri.Query);
        Assert.Equal("www.zhihu.com", handler.Requests[1].Uri.Host);
        Assert.Contains("offset=page2", handler.Requests[1].Uri.Query);
    }

    [Fact]
    public async Task ContentServiceSetSegmentReactionSendsPostAndDeleteWithJsonBody()
    {
        using var session = CreateSession(out var handler,
            """{"payload":{"segId":"returned-seg-1"}}""",
            """{"segId":"returned-seg-2"}""",
            """{}""");
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        var segId1 = await service.SetSegmentReactionAsync(
            ZhihuContentKind.Answer,
            "ans-55",
            "pid-1",
            2,
            15,
            "被划线的句子",
            ["seg-old-1", "seg-old-2"],
            like: true);
        Assert.Equal("returned-seg-1", segId1);

        var segId2 = await service.SetSegmentReactionAsync(
            ZhihuContentKind.Answer,
            "ans-55",
            "pid-2",
            0,
            6,
            "新划线句",
            Array.Empty<string>(),
            like: true);
        Assert.Equal("returned-seg-2", segId2);

        var unlikeResult = await service.SetSegmentReactionAsync(
            ZhihuContentKind.Article,
            "art-77",
            "pid-3",
            0,
            5,
            "取消划线",
            ["seg-del-1", "seg-del-2"],
            like: false);
        Assert.Null(unlikeResult);

        Assert.Equal(3, handler.Requests.Count);

        var postWithId = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, postWithId.Method);
        Assert.Equal("/api/v4/reaction/answers/ans-55/segment_reaction", postWithId.Uri.AbsolutePath);
        Assert.Equal("application/json", postWithId.ContentType);
        using (var doc1 = JsonDocument.Parse(postWithId.Body!))
        {
            Assert.Equal("seg-old-1,seg-old-2", doc1.RootElement.GetProperty("seg_id").GetString());
            Assert.Equal("被划线的句子", doc1.RootElement.GetProperty("content").GetString());
            var pos = doc1.RootElement.GetProperty("position");
            Assert.Equal("pid-1", pos.GetProperty("start").GetProperty("paragraph_id").GetString());
            Assert.Equal(2, pos.GetProperty("start").GetProperty("offset").GetInt32());
            Assert.Equal("pid-1", pos.GetProperty("end").GetProperty("paragraph_id").GetString());
            Assert.Equal(15, pos.GetProperty("end").GetProperty("offset").GetInt32());
        }

        var postWithoutId = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, postWithoutId.Method);
        using (var doc2 = JsonDocument.Parse(postWithoutId.Body!))
        {
            Assert.False(doc2.RootElement.TryGetProperty("seg_id", out _));
            Assert.Equal("新划线句", doc2.RootElement.GetProperty("content").GetString());
        }

        var deleteReq = handler.Requests[2];
        Assert.Equal(HttpMethod.Delete, deleteReq.Method);
        Assert.Equal("/api/v4/reaction/articles/art-77/segment_reaction", deleteReq.Uri.AbsolutePath);
        Assert.Equal("application/json", deleteReq.ContentType);
        using (var doc3 = JsonDocument.Parse(deleteReq.Body!))
        {
            Assert.Equal("seg-del-1,seg-del-2", doc3.RootElement.GetProperty("seg_ids").GetString());
        }
    }

    [Fact]
    public void LinkParserClassifiesZhihuAnswerQuestionArticleSearchAndUnwrapsRedirects()
    {
        var fullAnswer = ZhihuLinkParser.Parse("https://www.zhihu.com/question/12345/answer/67890?utm_id=1#section");
        Assert.Equal(ZhihuLinkTargetKind.Answer, fullAnswer.Kind);
        Assert.Equal("67890", fullAnswer.IdOrQuery);
        Assert.Equal("12345", fullAnswer.SecondaryId);

        var shortAnswer = ZhihuLinkParser.Parse("https://m.zhihu.com/answer/67890");
        Assert.Equal(ZhihuLinkTargetKind.Answer, shortAnswer.Kind);
        Assert.Equal("67890", shortAnswer.IdOrQuery);
        Assert.Null(shortAnswer.SecondaryId);

        var question = ZhihuLinkParser.Parse("https://www.zhihu.com/question/12345");
        Assert.Equal(ZhihuLinkTargetKind.Question, question.Kind);
        Assert.Equal("12345", question.IdOrQuery);
        Assert.Null(question.SecondaryId);

        var questionAnswersSuffix = ZhihuLinkParser.Parse("https://zhihu.com/question/12345/answers/updated?sort=created");
        Assert.Equal(ZhihuLinkTargetKind.Question, questionAnswersSuffix.Kind);
        Assert.Equal("12345", questionAnswersSuffix.IdOrQuery);

        var zhuanlanArticle = ZhihuLinkParser.Parse("https://zhuanlan.zhihu.com/p/99887766");
        Assert.Equal(ZhihuLinkTargetKind.Article, zhuanlanArticle.Kind);
        Assert.Equal("99887766", zhuanlanArticle.IdOrQuery);

        var mainHostArticle = ZhihuLinkParser.Parse("https://www.zhihu.com/p/99887766?utm_source=test");
        Assert.Equal(ZhihuLinkTargetKind.Article, mainHostArticle.Kind);
        Assert.Equal("99887766", mainHostArticle.IdOrQuery);

        var wrappedArticle = ZhihuLinkParser.Parse(
            "https://link.zhihu.com/?target=https%3A%2F%2Fzhuanlan.zhihu.com%2Fp%2F99887766");
        Assert.Equal(ZhihuLinkTargetKind.Article, wrappedArticle.Kind);
        Assert.Equal("99887766", wrappedArticle.IdOrQuery);
        Assert.Equal("https://zhuanlan.zhihu.com/p/99887766", wrappedArticle.NormalizedUrl);

        var doubleWrappedArticle = ZhihuLinkParser.Parse(
            "https://link.zhihu.com/?target=https%3A%2F%2Flink.zhihu.com%2F%3Ftarget%3Dhttps%253A%252F%252Fzhuanlan.zhihu.com%252Fp%252F99887766");
        Assert.Equal(ZhihuLinkTargetKind.Article, doubleWrappedArticle.Kind);
        Assert.Equal("99887766", doubleWrappedArticle.IdOrQuery);
        Assert.Equal("https://zhuanlan.zhihu.com/p/99887766", doubleWrappedArticle.NormalizedUrl);

        var wrappedExternal = ZhihuLinkParser.Parse(
            "https://link.zhihu.com/?target=https%3A%2F%2Fgithub.com%2Fmicrosoft%2Fterminal");
        Assert.Equal(ZhihuLinkTargetKind.External, wrappedExternal.Kind);
        Assert.Equal("https://github.com/microsoft/terminal", wrappedExternal.IdOrQuery);
        Assert.Equal("https://github.com/microsoft/terminal", wrappedExternal.NormalizedUrl);

        var search = ZhihuLinkParser.Parse("https://www.zhihu.com/search?type=content&q=WinUI3");
        Assert.Equal(ZhihuLinkTargetKind.Search, search.Kind);
        Assert.Equal("WinUI3", search.IdOrQuery);

        var searchWithSpaces = ZhihuLinkParser.Parse("https://m.zhihu.com/search?q=WinUI+3%20Fluent");
        Assert.Equal(ZhihuLinkTargetKind.Search, searchWithSpaces.Kind);
        Assert.Equal("WinUI 3 Fluent", searchWithSpaces.IdOrQuery);
    }

    [Theory]
    [InlineData("  //www.zhihu.com/question/12345/answer/67890  ", ZhihuLinkTargetKind.Answer, "67890", "12345")]
    [InlineData("/question/12345", ZhihuLinkTargetKind.Question, "12345", null)]
    [InlineData("/p/99887766", ZhihuLinkTargetKind.Article, "99887766", null)]
    public void LinkParserHandlesRelativeUrlsAndWhitespace(
        string rawUrl,
        ZhihuLinkTargetKind expectedKind,
        string expectedId,
        string? expectedSecondaryId)
    {
        var parsed = ZhihuLinkParser.Parse(rawUrl);
        Assert.Equal(expectedKind, parsed.Kind);
        Assert.Equal(expectedId, parsed.IdOrQuery);
        Assert.Equal(expectedSecondaryId, parsed.SecondaryId);
    }

    [Theory]
    [InlineData("https://www.zhihu.com/people/demo-user")]
    [InlineData("https://www.zhihu.com/topic/19550517/hot")]
    [InlineData("https://www.zhihu.com/zvideo/123456789")]
    [InlineData("https://www.zhihu.com/pin/123456789")]
    [InlineData("https://www.zhihu.com/search?type=content&q=%20%20")]
    [InlineData("https://www.zhihu.com/question/waiting")]
    [InlineData("https://example.com/question/12345/answer/67890")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    [InlineData(null)]
    public void LinkParserTreatsUnsupportedOrInvalidUrlsAsExternal(string? rawUrl)
    {
        var parsed = ZhihuLinkParser.Parse(rawUrl);
        Assert.Equal(ZhihuLinkTargetKind.External, parsed.Kind);
    }

    private static ZhihuHttpSession CreateSession(out TestHttpHandler handler, params string[] responses)
    {
        var cookies = new CookieContainer();
        handler = new TestHttpHandler(cookies, responses.Select(json => TestHttpHandler.Response(200, json)).ToArray());
        var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        return session;
    }

    private sealed class MemoryCookieStore : IZhihuCookieStore
    {
        private ZhihuSessionCookies? _cookies;
        public Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_cookies);
        public Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default)
        {
            _cookies = cookies;
            return Task.CompletedTask;
        }
        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            _cookies = null;
            return Task.CompletedTask;
        }
    }
}
