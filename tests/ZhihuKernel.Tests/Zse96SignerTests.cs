using Xunit;
using ZhihuKernel.Core.Signing;

namespace ZhihuKernel.Tests;

public sealed class Zse96SignerTests
{
    private readonly ZhihuZse96Signer _signer = new();

    [Fact]
    public void SignsGetGoldenVector() =>
        Assert.Equal("2.0_qGyR=tbhA5GUY85JyLVOAh1UdP+FimwIxO9o0Sy7ztq0kbWvNIXUFA8W1FLzZ3zJ",
            _signer.SignUrl("https://www.zhihu.com/api/v4/questions/123456?include=detail", "test_dc0_value"));

    [Fact]
    public void SignsPostGoldenVector() =>
        Assert.Equal("2.0_ZkHtlxpMIijee57aYKk1u9+k9o1d+W8lN9dyeSQTpoV3fmgSOMQhjAQNZG/8rQ7N",
            _signer.SignUrl("https://www.zhihu.com/api/v4/answers/987654/voters", "ABC|123", "{\"type\":\"up\"}"));

    [Theory]
    [InlineData("/api/v4/questions/123456?include=detail")]
    [InlineData("api/v4/questions/123456?include=detail")]
    public void AcceptsRelativePaths(string path) =>
        Assert.Equal(_signer.SignUrl("https://www.zhihu.com/api/v4/questions/123456?include=detail", "test_dc0_value"),
            _signer.SignUrl(path, "test_dc0_value"));

    [Fact]
    public void ExcludesFragmentAndPreservesQuery() =>
        Assert.Equal(_signer.SignUrl("/api/v4/search_v3?q=a%2Bb&offset=0", "device"),
            _signer.SignUrl("https://www.zhihu.com/api/v4/search_v3?q=a%2Bb&offset=0#fragment", "device"));

    [Fact]
    public void EmptyBodyDiffersFromAbsentBody() =>
        Assert.NotEqual(_signer.SignUrl("/api/v4/me", "device"), _signer.SignUrl("/api/v4/me", "device", ""));
}
