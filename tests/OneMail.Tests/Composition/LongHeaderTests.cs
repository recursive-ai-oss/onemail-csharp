using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Writing;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>No header line written is longer than 998 bytes (RFC 5322 section 2.1.1), and what is read back is what was given.</summary>
public class LongHeaderTests
{
    public static IEnumerable<TheoryDataRow<bool, string>> Words()
    {
        foreach (bool utf8 in new[] { false, true })
        {
            foreach (string word in new[] { new string('W', 1000), new string('é', 1200), string.Concat(Enumerable.Repeat("😀", 400)), new string('x', 997) + "\"q\\" })
            {
                yield return new(utf8, word);
            }
        }
    }

    private static int LongestHeaderLine(ReadOnlySpan<byte> message)
    {
        int longest = 0;
        bool header = true;
        foreach (string line in Encoding.Latin1.GetString(message).Split("\r\n"))
        {
            if (header)
            {
                longest = Math.Max(longest, line.Length);
            }

            // Every part's header block starts after a delimiter line.
            header = line.StartsWith("--", StringComparison.Ordinal) || (header && line.Length > 0);
        }

        return longest;
    }

    [Theory]
    [MemberData(nameof(Words))]
    public void AComposedMessageFitsAndReadsBack(bool utf8, string word)
    {
        bool quotable = !word.Contains('"', StringComparison.Ordinal);
        string name = quotable ? word : "Ann";
        byte[] bytes = new OutgoingMessage
        {
            From = name + " <a@x.example>",
            To = ["Bob <b@y.example>", name + " <c@y.example>"],
            Subject = word,
            Text = "body",
            Attachments = [new OutgoingAttachment(word + ".bin", new byte[] { 1 })],
            Headers = [new("X-Note", word)],
            Utf8Headers = utf8,
        }.ToEntity().ToArray();

        Assert.InRange(LongestHeaderLine(bytes), 1, 998);
        IMailItem item = Mail.Parse(bytes);
        Assert.Equal(word, item.Subject);
        Assert.Equal(name, item.From.Single().Name);
        Assert.Equal(["Bob", name], item.ToRecipients.Select(a => a.Name));
        Assert.Equal(["b@y.example", "c@y.example"], item.ToRecipients.Select(a => a.Address));
        Assert.Equal(word + ".bin", item.Attachments.Single().FileName);
        Assert.Equal(word, MimeEntity.Parse(bytes).Headers.GetFirst("X-Note")!.Value);
    }

    [Theory]
    [MemberData(nameof(Words))]
    public void AForwardOfALongSubjectAndFileNameFits(bool utf8, string word)
    {
        byte[] original = new OutgoingMessage
        {
            From = "a@x.example",
            To = ["me@y.example"],
            Subject = word,
            Text = "one",
            Attachments = [new OutgoingAttachment(word, new byte[] { 1 })],
        }.ToEntity().ToArray();

        ComposedMessage forward = Mail.Parse(original).CreateForward(new CompositionOptions { Utf8Headers = utf8 });
        byte[] bytes = forward.Message.ToArray();

        Assert.InRange(LongestHeaderLine(bytes), 1, 998);
        IMailItem item = Mail.Parse(bytes);
        Assert.EndsWith(word, item.Subject, StringComparison.Ordinal);
        Assert.Equal(word, item.Attachments.Single().FileName);
    }

    [Theory]
    [InlineData("Subject")]
    [InlineData("Comments")]
    [InlineData("Content-Description")]
    public void TheWriterEncodesAFreeTextWordThatCannotBeFolded(string field)
    {
        foreach (string value in new[] { new string('W', 1000), "before  " + new string('é', 600) + "\tafter", "a" + new string(' ', 1100) + "b" })
        {
            var stream = new MemoryStream();
            using (var writer = new MimeWriter(stream))
            {
                writer.WriteHeader(field, value);
                writer.WriteHeadersEnd();
            }

            Assert.InRange(LongestHeaderLine(stream.ToArray()), 1, 998);
            Assert.Equal(value, MimeEntity.Parse(stream.ToArray()).Headers.GetFirst(field)!.Value);
        }
    }

    [Fact]
    public void AHeaderThatFitsIsWrittenAsBefore()
    {
        // 998 bytes exactly: "Subject: " and 989 more.
        string longest = new('W', 989);
        Assert.Equal("Subject: " + longest + "\r\n", Encoding.ASCII.GetString(new MimeHeader("Subject", longest).Raw.Span));

        // One more byte: the value moves to a continuation line and stays as it is.
        string next = new('W', 990);
        Assert.Equal("Subject:\r\n " + next + "\r\n", Encoding.ASCII.GetString(new MimeHeader("Subject", next).Raw.Span));
    }

    [Fact]
    public void LongValuesWithTheirOwnSyntaxFitWhereTheSyntaxAllows()
    {
        var entity = new MimePart("text/plain");
        string name = new('n', 1100);
        entity.Headers.Set("Content-Type", "text/plain; charset=utf-8; name=\"" + name + "\"");
        entity.Headers.Add("Content-Disposition", "attachment; filename=\"" + name + "\"");
        string location = "https://example.com/" + new string('p', 2500);
        entity.Headers.Add("Content-Location", location);
        string index = Convert.ToBase64String(new byte[1200]);
        entity.Headers.Add("Thread-Index", index);
        entity.Headers.Add("To", name + ": a@x.example, \"" + name + ", Jr\" <b@x.example>;");

        byte[] bytes = entity.ToArray();
        Assert.InRange(LongestHeaderLine(bytes), 1, 998);
        MimeEntity read = MimeEntity.Parse(bytes);
        Assert.Equal(name, read.FileName);
        Assert.Equal(name, read.GetContentTypeParameter("name"));
        Assert.Equal("utf-8", read.GetContentTypeParameter("charset"));
        Assert.Equal(location, read.Headers.GetFirst("Content-Location")!.Value.Replace(" ", string.Empty, StringComparison.Ordinal));
        Assert.Equal(index, read.Headers.GetFirst("Thread-Index")!.Value.Replace(" ", string.Empty, StringComparison.Ordinal));
        Assert.Equal(["a@x.example", "b@x.example"], AddressParser.Flatten(read.GetAddresses("To")).Select(a => a.Address));
        Assert.Equal(name + ", Jr", AddressParser.Flatten(read.GetAddresses("To"))[1].Name);
    }

    [Theory]
    [InlineData("To", "<", "@x.example>")]
    [InlineData("Message-ID", "<", "@x.example>")]
    [InlineData("List-Unsubscribe", "<https://example.com/", ">")]
    public void AValueWithNoOtherSpellingIsRefused(string field, string before, string after)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() => new MimeHeader(field, before + new string('a', 1000) + after));
        Assert.Contains("998", e.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new OutgoingMessage { From = "a@x.example", To = [new string('a', 1000) + "@y.example"], Text = "t" }.ToEntity());
    }

    [Fact]
    public void AReplyLeavesOutAMessageIdTooLongForALine()
    {
        string id = new string('é', 500) + "@x.example";
        byte[] original = Encoding.UTF8.GetBytes("From: a@x.example\r\nSubject: s\r\nMessage-ID: <" + id + ">\r\n\r\nbody\r\n");

        ComposedMessage reply = Mail.Parse(original).CreateReply(new CompositionOptions());

        Assert.InRange(LongestHeaderLine(reply.Message.ToArray()), 1, 998);
        Assert.Contains(reply.Defects, d => d.Kind == CompositionDefectKind.InvalidMessageIdDropped);
    }

    [Fact]
    public void AConversionLeavesOutAndReportsWhatCannotBeWritten()
    {
        var message = new MapiMessage();
        message.Properties.Add(MapiProps.Str(MapiPid.Subject, new string('W', 1000)));
        message.Properties.Add(MapiProps.Str(MapiPid.InternetMessageId, "<" + new string('m', 1000) + "@x.example>"));
        message.Properties.Add(MapiProps.Str(MapiPid.InternetReferences, "<first@x><" + new string('r', 1000) + "@x><last@x>"));

        var result = new MapiToMimeConverter().Convert(message);
        byte[] bytes = result.Value.ToArray();

        Assert.InRange(LongestHeaderLine(bytes), 1, 998);
        MimeEntity read = MimeEntity.Parse(bytes);
        Assert.Equal(new string('W', 1000), read.Headers.GetFirst("Subject")!.Value);
        Assert.Null(read.Headers.GetFirst("Message-ID"));
        Assert.Equal("<first@x> <last@x>", read.Headers.GetFirst("References")!.Value);
        Assert.Equal(["Message-ID", "References"], result.Report.Where(e => e.Code == "HeaderLineTooLong").Select(e => e.Name).Order(StringComparer.Ordinal));
    }
}
