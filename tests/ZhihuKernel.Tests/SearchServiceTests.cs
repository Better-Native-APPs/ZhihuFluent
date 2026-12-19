using System.Net;
using System.Text.Json;
using Xunit;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Parsing;
using ZhihuKernel.Core.Services;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Tests;

public sealed class SearchServiceTests
{
    [Fact]
    public async Task SearchV3SanitizesHighlightsAndFiltersNonContentCards()
    {
        const string json = """
            {
              "data": [
                {
                  "type": "search_result",
                  "highlight": {"title": "<em>WinUI</em> 3", "description": "Use <em>WinUI</em> &amp; XAML"},
                  "object": {
                    "type": "answer", "id": "answer-id",
                    "question": {"id": "question-id", "name": "Fallback question"},
                    "content": "<p>Answer content</p>", "author": {"id": "author-id", "name": "匿名用户"}
                  }
                },
                {"type": "search_result", "object": {"type": "answer", "id": "second-answer", "question": {"id": "second-question", "name": "<em>Question</em> name"}}},
                {"type": "search_result", "object": {"type": "article", "id": "article-id", "title": "<em>Article</em> title"}},
                {"type": "search_result", "object": {"type": "question", "id": "third-question", "name": "<em>Question</em> title"}},
                {"type": "search_result", "object": {}},
                {"type": "search_hot_query", "id": "hot-id", "title": "Hot query"},
                {"type": "wiki_box", "object": {"id": "wiki-id", "title": "Wiki"}},
                {"type": "kfc", "id": "kfc-id", "title": "Promotion"},
                {"type": "ad", "object": {"id": "ad-id", "title": "Advertisement"}},
                {"type": "search_result", "object": {"type": "ad", "id": "nested-ad", "title": "Advertisement"}}
              ],
              "paging": {"is_end": false, "next": "https://www.zhihu.com/api/v4/search_v3?offset=10", "totals": 100}
            }
            """;
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, json));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var search = new ZhihuSearchService(session, new ZhihuHtmlDocumentParser());

        var result = await search.SearchAsync("WinUI 3");

        Assert.Equal(4, result.Items.Count);
        var first = result.Items[0];
        Assert.Equal("WinUI 3", first.Title);
        Assert.Equal("Use WinUI & XAML", first.Excerpt);
        Assert.Equal("answer-id", first.TargetId);
        Assert.Equal("question-id", first.QuestionId);
        Assert.Equal(ZhihuContentKind.Answer, first.Kind);
        Assert.Equal("<p>Answer content</p>", first.RawHtml);
        Assert.Equal("Question name", result.Items[1].Title);
        Assert.Equal("Article title", result.Items[2].Title);
        Assert.Equal(ZhihuContentKind.Article, result.Items[2].Kind);
        Assert.Equal("Question title", result.Items[3].Title);
        Assert.Equal(ZhihuContentKind.Question, result.Items[3].Kind);
        Assert.All(result.Items, item => Assert.DoesNotContain("<em>", item.Title));
        Assert.False(result.IsEnd);
        Assert.Equal("https://www.zhihu.com/api/v4/search_v3?offset=10", result.NextUrl);
        Assert.Equal(100, result.TotalCount);
        Assert.Contains("q=WinUI%203", Assert.Single(handler.Requests).Uri.Query);
    }

    [Fact]
    public async Task SearchV3SanitizesQuestionTitleFallbackAndLimitsTitleLength()
    {
        var rawTitle = "<em>" + new string('x', 300) + "</em>";
        var json = JsonSerializer.Serialize(new
        {
            data = new[]
            {
                new { @object = new { type = "answer", id = "answer-id", question = new { id = "question-id", title = rawTitle } } }
            },
            paging = new { is_end = true }
        });
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies, TestHttpHandler.Response(200, json));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        session.AddCookie("d_c0", "device");
        var result = await new ZhihuSearchService(session, new ZhihuHtmlDocumentParser()).SearchAsync("x");
        Assert.Equal(new string('x', 240), Assert.Single(result.Items).Title);
    }
}
