using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Reading;
using RecursiveAI.OneMail.Mime.Reports;
using RecursiveAI.OneMail.Mime.Writing;
using RecursiveAI.OneMail.Stores.Emlx;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Text;
using static RecursiveAI.OneMail.Tests.Mime.T;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>Header values given by a caller, encoded words that cannot be decoded, boundaries ending in a space and padded EMLX counts.</summary>
public class HeaderValueTests
{
    private static MimeEntity Parse(string text) => MimeEntity.Parse(B(text));

    private static MimeEntity Message() => Parse("From: a@example.com\r\nSubject: Old\r\n\r\nbody\r\n");

    [Fact]
    public void NulInANewHeaderValueIsRefusedEverywhere()
    {
        MimeEntity e = Message();
        using var writer = new MimeWriter(new MemoryStream());
        Action[] calls =
        [
            () => _ = new MimeHeader("X-Note", "a\0b"),
            () => e.Headers.Add("X-Note", "a\0b"),
            () => e.Headers.Set("Subject", "a\0b"),
            () => e.Headers.Set("X-New", "a\0b"),
            () => e.Headers.GetFirst("Subject")!.SetValue("a\0b"),
            () => writer.WriteHeader("Subject", "a\0b"),
            () => writer.WriteHeader("To", "a\0b"),
            () => writer.WriteHeader("Subject", "\u00e9\0"),
            () => MimeHeaderValue.Parameter("filename", "a\0b"),
            () => _ = new MimePart("text/pl\0ain"),
            () => new ReportFieldBlock().Add("X-Note", "a\0b"),
            () => new OutgoingMessage { From = "a@example.com", To = ["b@example.com"], Subject = "a\0b" }.ToEntity(),
            () => new OutgoingMessage { From = "a@example.com", To = ["B\0 <b@example.com>"] }.ToEntity(),
            () => new OutgoingMessage { From = "a@example.com", To = ["b@example.com"], Headers = [new("X-Note", "a\0b")] }.ToEntity(),
        ];
        foreach (Action call in calls)
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(call);
            Assert.Contains("NUL", ex.Message, StringComparison.Ordinal);
        }

        // A boundary is checked as a whole (printable ASCII only), so a NUL is refused by that rule.
        Assert.Throws<ArgumentException>(() => _ = new MimeMultipart("mixed", "a\0b"));

        Assert.Equal("Old", e.Headers.GetFirst("Subject")!.Value);
    }

    [Fact]
    public void ParsedNulStaysAsItWasRead()
    {
        byte[] input = B("Subject: a\0b\r\n\r\nbody\r\n");
        Assert.Equal(input, MimeEntity.Parse(input).ToArray());
    }

    [Theory]
    [InlineData("=?utf-8?q?not_a_word")]
    [InlineData("see =?utf-8?B?aGk=aGk=?= and =?x?z?y?=  twice")]
    [InlineData("=?")]
    [InlineData("a=?b c")]
    [InlineData("=?utf-8?q?a \u00e9 b")]
    public void TextThatLooksEncodedReadsBackAsGiven(string text)
    {
        foreach (string name in new[] { "Subject", "Comments", "X-Note", "Content-Description" })
        {
            MimeEntity e = Message();
            e.Headers.Set(name, text);
            MimeEntity back = MimeEntity.Parse(e.ToArray());
            Assert.Equal(text, back.Headers.GetFirst(name)!.Value);
            Assert.True(Ascii.IsValid(back.Headers.GetFirst(name)!.Raw.Span));

            e.Headers.GetFirst(name)!.SetValue(text);
            Assert.Equal(text, MimeEntity.Parse(e.ToArray()).Headers.GetFirst(name)!.Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComposedSubjectAndNamesThatLookEncodedReadBackAsGiven(bool utf8)
    {
        const string text = "=?utf-8?q?not_a_word";
        MimeEntity e = new OutgoingMessage
        {
            From = "a@example.com",
            To = ["\"" + text + "\" <b@example.com>"],
            Subject = "plain =?",
            Utf8Headers = utf8,
        }.ToEntity();
        MimeEntity back = MimeEntity.Parse(e.ToArray());
        Assert.Equal("plain =?", back.Headers.GetFirst("Subject")!.Value);
    }

    [Fact]
    public void ADisplayNameThatLooksEncodedIsEncoded()
    {
        const string name = "=?utf-8?q?not_a_word";
        string mailbox = RecursiveAI.OneMail.Composition.HeaderText.Mailbox(name, "b@example.com", utf8: false);
        MimeEntity e = Message();
        e.Headers.Set("To", mailbox);
        MimeMailbox m = Assert.Single(AddressParser.Flatten(MimeEntity.Parse(e.ToArray()).GetAddresses("To")));
        Assert.Equal(name, m.Name);
    }

    [Fact]
    public void PlainTextAndSyntaxFieldsAreWrittenAsGiven()
    {
        Assert.Equal("Subject: a = b? (c)\r\n", Encoding.ASCII.GetString(new MimeHeader("Subject", "a = b? (c)").Raw.Span));
        Assert.Equal("List-Help: <https://example.com/u=?x>\r\n", Encoding.ASCII.GetString(new MimeHeader("List-Help", "<https://example.com/u=?x>").Raw.Span));
        Assert.Equal(
            "Disposition-Notification-To: =?utf-8?q?A?= <a@b.example>\r\n",
            Encoding.ASCII.GetString(new MimeHeader("Disposition-Notification-To", "=?utf-8?q?A?= <a@b.example>").Raw.Span));
    }

    [Theory]
    [InlineData("=?utf-8?b?@@@@?= tail", TextIssueKind.InvalidBase64)]
    [InlineData("=?utf-8?B?aGk=aGk=?=", TextIssueKind.InvalidBase64)]
    [InlineData("=?utf-8?B?aGVsb?=", TextIssueKind.InvalidBase64)]
    [InlineData("=?utf-8?B?====?=", TextIssueKind.InvalidBase64)]
    [InlineData("a =?utf-8?B?aGVs", TextIssueKind.MalformedEncodedWord)]
    [InlineData("a =?utf-8?B", TextIssueKind.MalformedEncodedWord)]
    [InlineData("a =?utf-8?", TextIssueKind.MalformedEncodedWord)]
    public void AWordThatCannotBeDecodedStaysAsWritten(string text, TextIssueKind kind)
    {
        var issues = new List<TextIssue>();
        Assert.Equal(text, Rfc2047.DecodeText(Encoding.ASCII.GetBytes(text), issues));
        Assert.Contains(issues, i => i.Kind == kind);
    }

    [Theory]
    [InlineData("=?utf-8?Q?a?= =?utf-8?B?!!?= =?utf-8?Q?b?=", "a =?utf-8?B?!!?= b")]
    [InlineData("=?utf-8?B?aGVsbG8?=", "hello")]
    [InlineData("=?utf-8?Q?a=ZZ?=", "a=ZZ")]
    [InlineData("x =?utf-8?B??= y", "x  y")]
    [InlineData("=?utf-8?B?Y2Fm!w6k=?=", "caf\u00e9")]
    public void TheRestOfTheFamilyKeepsItsReading(string text, string expected) =>
        Assert.Equal(expected, Rfc2047.DecodeText(Encoding.ASCII.GetBytes(text)));

    [Theory]
    [InlineData("--a b \r\n", "--a b --\r\n")]
    [InlineData("--a b \r\n", "--a b -- \t\r\n")]
    [InlineData("--a b\r\n", "--a b--\r\n")]
    [InlineData("--a b  \r\n", "--a b --")]
    public void ABoundaryEndingInASpaceMatchesAsWrittenAndTrimmed(string open, string close)
    {
        byte[] input = B("Content-Type: multipart/mixed; boundary=\"a b \"\r\n\r\n" + open + "\r\none\r\n" + open + "\r\ntwo\r\n" + close);
        var whole = Assert.IsType<MimeMultipart>(MimeEntity.Parse(input));
        Assert.Equal(2, whole.Children.Count);
        Assert.Equal("two", Encoding.ASCII.GetString(((MimePart)whole.Children[1]).GetDecodedContent()));
        Assert.Equal(input, whole.ToArray());

        // The same message read a byte at a time gives the same events.
        using var one = new MimeReader(new ChunkedStream(input, 1));
        using var all = new MimeReader(new MemoryStream(input));
        Assert.Equal(T.Events(all).Where(x => !x.StartsWith("Body", StringComparison.Ordinal)), T.Events(one).Where(x => !x.StartsWith("Body", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("21        \n")]
    [InlineData("21 \r\n")]
    [InlineData("21\n")]
    public void APaddedEmlxCountIsReadAndRewrittenPlain(string line)
    {
        using var source = new MemorySource(B(line + "Subject: apple\n\nbody\ntrailer"));
        EmlxEntry e = EmlxReader.Read(source);
        Assert.Equal((21L, line.Length, 21L), (e.ByteCount, e.CountLineLength, e.MessageLength));
        using var output = new MemoryStream();
        EmlxWriter.WriteFrom(output, source, e);
        Assert.Equal("21\nSubject: apple\n\nbody\ntrailer", Encoding.ASCII.GetString(output.ToArray()));
    }
}
