using Xunit;
using ZhihuKernel.Core.Storage;

namespace ZhihuKernel.Tests;

public sealed class CookieParserTests
{
    [Fact]
    public void ParsesAuthDeviceAndXsrfCookies()
    {
        var result = ZhihuCookieParser.Parse("z_c0=session; d_c0=device; _xsrf=csrf; other=extra");
        Assert.Equal("session", result.Zc0);
        Assert.Equal("device", result.Dc0);
        Assert.Equal("csrf", result.Xsrf);
        Assert.True(result.HasAuthToken);
        Assert.Equal("extra", result.Extra!["other"]);
        Assert.DoesNotContain("z_c0", result.Extra.Keys);
    }

    [Fact]
    public void PreservesEqualsSignsAndQuotes()
    {
        var result = ZhihuCookieParser.Parse(" z_c0=abc== ; d_c0=\"ABC|123=\"; _xsrf=x=y=z; quoted=\"a;b=c\" ");
        Assert.Equal("abc==", result.Zc0);
        Assert.Equal("\"ABC|123=\"", result.Dc0);
        Assert.Equal("x=y=z", result.Xsrf);
        Assert.Equal("\"a;b=c\"", result.Extra!["quoted"]);
    }

    [Fact]
    public void EmptyHeaderHasNoSession()
    {
        var result = ZhihuCookieParser.Parse("");
        Assert.False(result.HasAuthToken);
        Assert.Empty(result.Extra!);
    }

    [Fact]
    public void SkipsMalformedPairsAndUsesLastDuplicate()
    {
        var result = ZhihuCookieParser.Parse("invalid; =bad; z_c0=old; z_c0=new; _xsrf=");
        Assert.Equal("new", result.Zc0);
        Assert.Equal("", result.Xsrf);
        Assert.Empty(result.Extra!);
    }
}
