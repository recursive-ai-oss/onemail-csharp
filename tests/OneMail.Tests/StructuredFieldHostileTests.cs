using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.ContentLines;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Transfer;

namespace RecursiveAI.OneMail.Tests;

/// <summary>Hostile strings in received items and messages must neither add structure to what is written nor make writing fail.</summary>
public class StructuredFieldHostileTests
{
    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);

    public static TheoryData<string> Hostile => new()
    {
        "x\r\nX-Injected: 1", "x\nX-Injected: 1", "x\rX-Injected: 1", "x\r\n\r\nbody", "a@example.com, evil@example.com", "a@example.com>, <evil@example.com",
        "\"; boundary=\"z", "x; filename=\"evil.exe\"", "text/plain\r\nX-Injected: 1", "text/plain; charset=\"", "a\u0000b", "a\u2028X-Injected: 1",
    };

    private static void Set(MapiPropertyBag p, ushort id, string value) =>
        p.Add(MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(value)));

    [Theory]
    [MemberData(nameof(Hostile))]
    public void AnItemFullOfHostileStringsAddsNothingWhenWrittenAsMime(string value)
    {
        var m = new MapiMessage();
        foreach (ushort id in new[]
        {
            MapiPid.Subject, MapiPid.InternetMessageId, MapiPid.InReplyToId, MapiPid.InternetReferences, MapiPid.ConversationTopic, MapiPid.SenderName,
            MapiPid.SenderSmtpAddress, MapiPid.SentRepresentingName, MapiPid.SentRepresentingSmtpAddress, MapiPid.ReplyRecipientNames, MapiPid.Body,
        })
        {
            Set(m.Properties, id, value);
        }

        var recipient = new MapiRecipient(m);
        Set(recipient.Properties, MapiPid.DisplayName, value);
        Set(recipient.Properties, MapiPid.AddressType, "SMTP");
        Set(recipient.Properties, MapiPid.SmtpAddress, value);
        recipient.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RecipientType, MapiType.Integer32), [1, 0, 0, 0]));
        m.AddRecipient(recipient);
        var attachment = new MapiAttachment(m);
        foreach (ushort id in new[] { MapiPid.AttachMimeTag, MapiPid.AttachLongFilename, MapiPid.AttachContentId, MapiPid.AttachContentLocation, MapiPid.DisplayName })
        {
            Set(attachment.Properties, id, value);
        }

        attachment.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachMethod, MapiType.Integer32), [1, 0, 0, 0]));
        attachment.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), B("data")));
        m.AddAttachment(attachment);

        var item = new MapiMailItem(m, default);
        foreach (byte[] written in new[]
        {
            new MapiToMimeConverter().Convert(m).Value.ToArray(),
            item.CreateReply().Message.ToArray(),
            item.CreateForward().Message.ToArray(),
        })
        {
            MimeEntity root = MimeEntity.Parse(written);
            var all = new Stack<MimeEntity>([root]);
            while (all.TryPop(out MimeEntity? e))
            {
                Assert.DoesNotContain(e.Headers, h => h.Name.StartsWith("X-Injected", StringComparison.OrdinalIgnoreCase));
                Assert.Null(e.GetContentTypeParameter("filename"));
                if (e is MimeMultipart multi)
                {
                    foreach (MimeEntity c in multi.Children)
                    {
                        all.Push(c);
                    }
                }
            }

            IMailItem back = Mail.Parse(written);
            Assert.DoesNotContain(back.ToRecipients.Concat(back.Cc).Concat(back.From), a => a.Address == "evil@example.com");
        }
    }

    // An address check for one mailbox has to hold for readers that are lenient about what separates two.
    [Theory]
    [InlineData("a@example.com evil@example.com")]
    [InlineData("a@[x, evil@example.com]")]
    [InlineData("a\"b, evil@example.com, c\"d@example.com")]
    [InlineData("a@example.com\u00a0evil@example.com")]
    public void AStoredAddressNeverReadsAsAnExtraRecipient(string address)
    {
        var m = new MapiMessage();
        var recipient = new MapiRecipient(m);
        Set(recipient.Properties, MapiPid.AddressType, "SMTP");
        Set(recipient.Properties, MapiPid.SmtpAddress, address);
        recipient.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RecipientType, MapiType.Integer32), [1, 0, 0, 0]));
        m.AddRecipient(recipient);

        IMailItem back = Mail.Parse(new MapiToMimeConverter().Convert(m).Value.ToArray());

        Assert.DoesNotContain(back.ToRecipients, a => a.Address == "evil@example.com");
    }

    // Writing a received multipart again must not fail because of how its sender spelled an unrelated parameter.
    [Theory]
    [InlineData("x@y=1")]
    [InlineData("x y=1")]
    [InlineData("(x)=1")]
    public void AReceivedMultipartWithAnOddParameterCanBeWrittenAfterAnEdit(string parameter)
    {
        var root = (MimeMultipart)MimeEntity.Parse(B("Content-Type: multipart/mixed; " + parameter + "; boundary=\"\\b\"\r\n\r\n--b\r\n\r\nfirst\r\n--b--\r\n"));
        var added = new MimePart("text/plain");
        added.SetDecodedContent(B("x\r\n--b\r\ny"), ContentTransferEncoding.SevenBit);
        root.Add(added);

        Assert.Equal(2, ((MimeMultipart)MimeEntity.Parse(root.ToArray())).Children.Count);
    }

    // Whatever the reader accepted as a parameter name can be written back after the component is changed.
    [Fact]
    public void ParsedContentLinesCanBeWrittenAgain()
    {
        string[] pieces = ["A", "B", "=", ";", ":", "\"", ",", " ", "^", "\\", "x", "\t", ".", "ENCODING"];
        var random = new Random(3);
        for (int n = 0; n < 20_000; n++)
        {
            string line = "X-P;" + string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => pieces[random.Next(pieces.Length)])) + ":v";
            ContentDocument doc = ContentDocument.Parse("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\n" + line + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
            foreach (ContentProperty property in doc.Components.First().Components.First().Properties)
            {
                var output = new MemoryStream();
                Exception? error = Record.Exception(() => new ContentLineWriter(output).WriteLine(property.Group, property.Name, property.Parameters, "v"));
                Assert.True(error is null or ArgumentException { ParamName: "name" }, line + " -> " + error?.Message);
            }
        }
    }

    private static List<ContentProperty> Read(string line) =>
        ContentDocument.Parse("BEGIN:VCALENDAR\r\n" + line + "\r\nEND:VCALENDAR\r\n").Components.First().Properties.ToList();

    private static string Write(string name, IReadOnlyList<ContentParameter> parameters, string value)
    {
        var output = new MemoryStream();
        new ContentLineWriter(output, new ContentLineWriterOptions { FoldWidth = 0 }).WriteLine(null, name, parameters, value);
        return Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\r', '\n');
    }

    // Names as read, with values that bring their own quotes: the written line holds the same parameters and value.
    [Fact]
    public void WrittenParsedNamesKeepTheStructureOfTheLine()
    {
        string[] pieces = ["A", "=", ";", ":", "\"", ",", " ", "x"];
        string[] values = ["v", "x:y;z", "say \"a:b\""];
        var random = new Random(5);
        for (int n = 0; n < 20_000; n++)
        {
            string line = "X-P;" + string.Concat(Enumerable.Range(0, random.Next(1, 10)).Select(_ => pieces[random.Next(pieces.Length)])) + ":v";
            if (Read(line) is not [{ } parsed])
            {
                continue;
            }

            string value = values[random.Next(values.Length)];
            List<ContentParameter> parameters = [.. parsed.Parameters, new ContentParameter("CN", value)];
            string written = Write(parsed.Name, parameters, value);

            ContentProperty again = Assert.Single(Read(written));
            Assert.True(again.Value == value && again.Parameters.Count == parameters.Count && again.Parameters[^1].Name == "CN"
                && again.Parameters[^1].Values.SequenceEqual(new ContentParameter("CN", value).Values.Select(v => v)), line + " -> " + written);
        }
    }

    [Theory]
    [InlineData("X-P;\"a:b\"=1:v")]
    [InlineData("X-P;\"a;b\":v")]
    [InlineData("X-P;a\"=1:v")]
    public void AnOddNameThatReadsBackIsWrittenAsRead(string line)
    {
        ContentProperty parsed = Assert.Single(Read(line));
        Assert.Equal(line, Write(parsed.Name, parsed.Parameters, parsed.Value));
    }

    [Fact]
    public void AnOddNameThatWouldSwallowALaterQuoteLosesItsDelimiters() =>
        Assert.Equal("X-P;a-=1;CN=\"x;y\":v", Write("X-P", [new ContentParameter("a\"", "1"), new ContentParameter("CN", "x;y")], "v"));

    [Theory]
    [InlineData("a;b")]
    [InlineData("a:b")]
    [InlineData("a=b")]
    [InlineData("a\r\nX:1")]
    [InlineData("\"a\"=b")]
    public void ANameNoFileCouldHoldIsRefused(string name) =>
        Assert.Throws<ArgumentException>(() => Write("X-P", [new ContentParameter(name, "1")], "v"));

    // One line may hold a great many odd names, so the writer must not do work for each that grows with the line.
    [Theory]
    [InlineData("\"a\"", "\"a\"")]
    [InlineData("a\"", "a-")]
    public void ManyOddNamesAreWrittenInTimeLinearInTheLine(string name, string written)
    {
        const int Count = 40_000;
        ContentParameter[] parameters = [.. Enumerable.Range(0, Count).Select(_ => new ContentParameter(name, "1"))];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string line = Write("X-P", parameters, "v");

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
        Assert.Equal("X-P" + string.Concat(Enumerable.Repeat(";" + written + "=1", Count)) + ":v", line);
    }

    [Fact]
    public void AnOddParameterNameIsReportedWhenRead() =>
        Assert.Contains(ContentDocument.Parse("BEGIN:VCALENDAR\r\nX-P;a\"=1:v\r\nEND:VCALENDAR\r\n").Defects, d => d.Kind == CalendarDefectKind.InvalidNameCharacter);
}
