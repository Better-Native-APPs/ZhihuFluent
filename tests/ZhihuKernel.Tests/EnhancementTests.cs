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

        var image = Assert.IsType<ImageBlock>(doc.Blocks[1]);
        Assert.Equal("https://pic1.zhimg.com/comment-pic.jpg", image.Url);
        Assert.Equal("查看图片", image.Caption);
        Assert.Equal(320, image.Width);
        Assert.Equal(240, image.Height);

        var code = Assert.IsType<CodeBlock>(doc.Blocks[2]);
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
