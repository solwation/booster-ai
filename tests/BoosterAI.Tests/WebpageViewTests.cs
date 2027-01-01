using Xunit;

namespace BoosterAI.Tests;

public class WebpageViewTests
{
    [Theory]
    [InlineData(" HTTPS://Example.COM ", "https://example.com/")]
    [InlineData("http://localhost:3000/a b?q=2#here", "http://localhost:3000/a%20b?q=2#here")]
    [InlineData("https://[::1]:8080/", "https://[::1]:8080/")]
    public void NormalizesExplicitWebAddresses(string input, string expected) =>
        Assert.Equal(expected, WebpageView.NormalizeUrl(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("example.com")]
    [InlineData("https://")]
    [InlineData("//example.com")]
    [InlineData("file:///C:/Windows")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,test")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://example.com/\nnext")]
    [InlineData("https://example.com\\site")]
    public void RejectsNonWebAddressesAndCredentials(string? input) => Assert.Null(WebpageView.NormalizeUrl(input));
}
