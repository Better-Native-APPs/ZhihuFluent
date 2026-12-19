using System.Net;
using System.Text.Json;
using Xunit;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Parsing;
using ZhihuKernel.Core.Services;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Tests;

public sealed class VideoStreamTests
{
    [Fact]
    public void PrefersMp4AcrossPlaylistsThenChoosesHighestQuality()
    {
        using var json = JsonDocument.Parse("""
            {
              "title": "示例视频",
              "duration": "3.75",
              "cover_info": { "thumbnail": "//pic.zhimg.com/thumb.jpg", "url": "https://pic.zhimg.com/cover.jpg" },
              "playlist_v2": {
                "FHD": { "play_url": "https://media.example/fhd.m3u8" },
                "SD": { "play_url": "https://media.example/sd.mp4" }
              },
              "playlist": {
                "custom": { "play_url": "https://media.example/custom.mp4" },
                "HD": { "format": "mp4", "play_url": "https://media.example/hd?token=sample" }
              }
            }
            """);

        var stream = Assert.IsType<ZhihuVideoStream>(ZhihuContentService.ParseVideoStream("42", json.RootElement));
        Assert.Equal("42", stream.VideoId);
        Assert.Equal("https://media.example/hd?token=sample", stream.PlayUrl);
        Assert.Equal("HD", stream.Quality);
        Assert.Equal("https://pic.zhimg.com/thumb.jpg", stream.PosterUrl);
        Assert.Equal("示例视频", stream.Title);
        Assert.Equal(3.75, stream.DurationSeconds);
    }

    [Theory]
    [InlineData("""{"playlist_v2":{"FHD":{"play_url":"https://media.example/fhd.m3u8"},"HD":{"play_url":"https://media.example/hd.m3u8"}}}""",
        "https://media.example/fhd.m3u8")]
    [InlineData("""{"playlist":{"other":{"play_url":"https://media.example/custom"}}}""", "https://media.example/custom")]
    [InlineData("""{"playlist":{"HD":{"play_url":"http://media.example/hd.mp4"},"SD":{"play_url":"javascript:alert(1)"}}}""", null)]
    public void UsesAnyValidHttpsPlaybackWhenNoMp4IsAvailable(string payload, string? expectedUrl)
    {
        using var json = JsonDocument.Parse(payload);
        Assert.Equal(expectedUrl, ZhihuContentService.ParseVideoStream("42", json.RootElement)?.PlayUrl);
    }

    [Fact]
    public async Task ResolvesZvideoToItsUnderlyingLensId()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(404, "{}"),
            TestHttpHandler.Response(200, """{"title":"投稿","video":{"video_id":99}}"""),
            TestHttpHandler.Response(200, """{"playlist":{"LD":{"play_url":"https://media.example/99.mp4"}}}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        var stream = await service.GetVideoStreamAsync(" 42 ");

        Assert.NotNull(stream);
        Assert.Equal("99", stream.VideoId);
        Assert.Equal("投稿", stream.Title);
        Assert.Collection(handler.Requests,
            request =>
            {
                Assert.Equal("https://lens.zhihu.com/api/v4/videos/42", request.Uri.AbsoluteUri);
                Assert.Equal("https://www.zhihu.com/", request.Headers["Referer"]);
                Assert.Equal("https://www.zhihu.com", request.Headers["Origin"]);
            },
            request => Assert.Equal("/api/v4/zvideos/42", request.Uri.AbsolutePath),
            request => Assert.Equal("https://lens.zhihu.com/api/v4/videos/99", request.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task UsesEmbeddedZvideoPlaylistWithoutASecondLensRequest()
    {
        var cookies = new CookieContainer();
        var handler = new TestHttpHandler(cookies,
            TestHttpHandler.Response(404, "{}"),
            TestHttpHandler.Response(200, """{"video":{"id":"99","playlist":{"play_url":"https://media.example/99.mp4"}}}"""));
        using var session = new ZhihuHttpSession(cookies, new ZhihuZse96Signer(), handler);
        var service = new ZhihuContentService(session, new ZhihuHtmlDocumentParser());

        Assert.Null(await service.GetVideoStreamAsync(" ../ "));
        var stream = await service.GetVideoStreamAsync("42");

        Assert.NotNull(stream);
        Assert.Equal("99", stream.VideoId);
        Assert.Equal("https://media.example/99.mp4", stream.PlayUrl);
        Assert.Equal(2, handler.Requests.Count);
    }
}
