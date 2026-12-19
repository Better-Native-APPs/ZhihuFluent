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
