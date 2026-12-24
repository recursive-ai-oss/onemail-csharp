using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Smtp.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>Line and response limits hold exactly, sequence sets follow RFC 9051 §9, and embedded parts are numbered by §6.4.5.</summary>
public class ProtocolLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Limits(int line = 1024, long response = 1024 * 1024, long literal = 1024 * 1024) =>
        new() { Limits = new ProtocolLimits { MaxLineLength = line, MaxResponseSize = response, MaxBufferedLiteral = literal } };

    // The stream hands out 7 bytes at a time, so a line that ends inside the first fill is one that arrived whole.
    [Theory]
    [InlineData(3, "\r\n")]
    [InlineData(3, "\n")]
    [InlineData(100, "\r\n")]
    [InlineData(100, "\n")]
    public async Task TheLineLimitCountsTheLineWithoutItsEnd(int limit, string end)
    {
        (ProtocolConnection ok, _) = ClientTestSupport.Scripted("250 " + new string('a', Math.Max(limit, 4) - 4) + end, Limits(line: Math.Max(limit, 4)));
        Assert.Equal(250, (await new SmtpRawConnection(ok).ReadReplyAsync(Ct)).Code);

        (ProtocolConnection over, _) = ClientTestSupport.Scripted("250 " + new string('a', Math.Max(limit, 4) - 3) + end, Limits(line: Math.Max(limit, 4)));
        await Assert.ThrowsAsync<MailProtocolLimitException>(async () => await new SmtpRawConnection(over).ReadReplyAsync(Ct));
    }

    [Theory]
    [InlineData(600, true)]
    [InlineData(400, false)]
    public void HeldLiteralsCountTowardsTheResponseLimit(int size, bool over)
    {
        string literal = "{" + size + "}\r\n" + new string('a', size);
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("* X " + literal + " " + literal + "\r\n", Limits(response: 1000));
        var reader = new ImapResponseReader(c.Reader);
        if (over)
        {
            Assert.Throws<MailProtocolLimitException>(() => reader.ReadResponse());
        }
        else
        {
            Assert.Empty(reader.ReadResponse().Defects);
        }
    }

    [Fact]
    public void ALiteralThatIsNotHeldDoesNotCount()
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("* X {2000}\r\n" + new string('a', 2000) + "\r\n", Limits(response: 1000, literal: 100));
        Assert.Contains(new ImapResponseReader(c.Reader).ReadResponse().Defects, d => d.Kind == ProtocolDefectKind.LiteralSkipped);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("*")]
    [InlineData("$")]
    [InlineData("1:*")]
    [InlineData("*:4,7,9:8")]
    [InlineData("4294967295")]
    public void ValidSetsAreTaken(string text) => Assert.Equal(text, new ImapSet(text).Text);

    [Theory]
    [InlineData("")]
    [InlineData("1,,2")]
    [InlineData("1,")]
    [InlineData("1:")]
    [InlineData(":1")]
    [InlineData("1:2:3")]
    [InlineData("0")]
    [InlineData("01")]
    [InlineData("4294967296")]
    [InlineData("**")]
    [InlineData("1,$")]
    public void InvalidSetsAreRefused(string text) => Assert.Throws<ArgumentException>(() => new ImapSet(text));

    [Fact]
    public void ZeroIsNotASet() => Assert.Throws<ArgumentException>(() => ImapSet.Of(0));

    private const string Envelope = "(NIL \"s\" NIL NIL NIL NIL NIL NIL NIL NIL)";

    private const string Text = "(\"text\" \"plain\" NIL NIL NIL \"7bit\" 10 1)";

    private static ImapBodyStructure Structure(string value)
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("* 1 FETCH (BODYSTRUCTURE " + value + ")\r\n");
        Assert.True(new ImapResponseReader(c.Reader).ReadResponse().TryGetFetch(out ImapFetchData f));
        return f.BodyStructure!;
    }

    private static string Message(string body) => "(\"message\" \"rfc822\" NIL NIL NIL \"7bit\" 99 " + Envelope + " " + body + " 9)";

    [Fact]
    public void TheSinglePartOfAnEmbeddedMessageIsNumberedBelowIt()
    {
        Assert.Equal("1.1", Structure(Message(Text)).EmbeddedBody!.Section);

        ImapBodyStructure second = Structure("(" + Text + Message(Text) + " \"mixed\")").Parts![1];
        Assert.Equal("2", second.Section);
        Assert.Equal("2.1", second.EmbeddedBody!.Section);

        ImapBodyStructure multipart = Structure("(" + Text + Message("(" + Text + Text + " \"mixed\")") + " \"mixed\")").Parts![1];
        Assert.Equal(["2.1", "2.2"], multipart.EmbeddedBody!.Parts!.Select(p => p.Section));

        Assert.Equal("1.1.1", Structure(Message(Message(Text))).EmbeddedBody!.EmbeddedBody!.Section);
    }
}
