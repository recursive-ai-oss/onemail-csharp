using RecursiveAI.OneMail.Composition;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A recipient that is not an address is refused rather than made into one.</summary>
public class OutgoingAddressTests
{
    private static OutgoingMessage To(string address) => new() { From = "a@example.org", To = [address], Text = "x" };

    [Theory]
    [InlineData("not an address")]
    [InlineData("<not an address>")]
    [InlineData("Ann <not an address>")]
    [InlineData("user@")]
    [InlineData("@example.org")]
    [InlineData("b@example.org, not an address")]
    public void Refused(string address) => Assert.Throws<ArgumentException>(() => To(address).ToEntity());

    [Theory]
    [InlineData("postmaster")]
    [InlineData("Root <root>")]
    [InlineData("Ann Example <ann@example.org>")]
    [InlineData("\"a b\"@example.org")]
    [InlineData("Ann ann@example.org")]
    public void Accepted(string address) => Assert.NotNull(To(address).ToEntity());
}
