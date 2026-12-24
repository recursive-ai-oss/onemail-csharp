using RecursiveAI.OneMail.Bodies;

namespace RecursiveAI.OneMail.Tests.Bodies;

/// <summary>Where an address found in plain text ends.</summary>
public class TextLinkTests
{
    private static string Html(string text) => TextToHtml.Convert(text, new TextToHtmlOptions { FullDocument = false }).Text;

    [Theory]
    [InlineData("(see http://a.example/x_(y)).", "http://a.example/x_(y)")]
    [InlineData("http://a.example/x]}).", "http://a.example/x")]
    [InlineData("http://a.example/((b).)).", "http://a.example/((b).)")]
    [InlineData("http://a.example/[({x})].,", "http://a.example/[({x})]")]
    public void ClosingBracketsBelongToTheAddressOnlyWhenOpenedInIt(string text, string url) =>
        Assert.Contains("href=\"" + url + "\"", Html(text), StringComparison.Ordinal);

    [Theory]
    [InlineData("http://a.b/(")]
    [InlineData("www.")]
    public void AMegabyteOfPlacesThatLookLikeAnAddressIsReadOnce(string unit)
    {
        // Over a hundred thousand starts in one run of characters, none an address short enough to link but near its end.
        string html = Html(string.Concat(Enumerable.Repeat(unit, (1 << 20) / unit.Length)));
        Assert.True(html.Split("<a ").Length - 1 <= 1);
    }

    [Fact]
    public void ARunOfClosingBracketsAfterAnAddressIsGivenUp() =>
        Assert.Contains("href=\"http://a.b/c\"", Html("http://a.b/c" + new string(')', 1 << 20)), StringComparison.Ordinal);
}
