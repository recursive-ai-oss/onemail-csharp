using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RecursiveAI.OneCrypto.OpenPgp;
using RecursiveAI.OneMail.Calendar.ContentLines;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp.Protocol;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Cryptography.Arc;
using RecursiveAI.OneMail.Cryptography.Dkim;
using RecursiveAI.OneMail.Cryptography.Dns;
using RecursiveAI.OneMail.Cryptography.OpenPgp;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Mhtml;
using RecursiveAI.OneMail.Mime.Reports;
using RecursiveAI.OneMail.Tests.Client;
using RecursiveAI.OneMail.Tests.Cryptography;

namespace RecursiveAI.OneMail.Tests;

// Caller and message text placed inside structured fields and command lines, one row per writing path.
// The columns are CR, LF, CRLF, NUL, ";", a double quote and a non-ASCII letter. R: refused with ArgumentException.
// S: accepted, and the written field or command keeps the structure it has for ordinary text.
public class StructuredFieldTextTests
{
    private static readonly string[] Inputs = ["\r", "\n", "\r\n", "\0", ";", "\"", "é"];

    [Theory]
    [InlineData("authres-id", "RRRRRRS")]
    [InlineData("authres-id-quoted", "RRRRRRS")]
    [InlineData("dkim-domain", "RRRRRRR")]
    [InlineData("dkim-selector", "RRRRRRR")]
    [InlineData("dkim-identity", "RRRRRSR")]
    [InlineData("dkim-headers", "RRRRRSR")]
    [InlineData("arc-domain", "RRRRRRR")]
    [InlineData("arc-headers", "RRRRRSR")]
    [InlineData("multipart-subtype", "RRRRSRR")]
    [InlineData("multipart-boundary", "RRRRSRR")]
    [InlineData("parameter-name", "RRRRRRR")]
    [InlineData("parameter-value", "RRRRSSS")]
    [InlineData("mhtml-content-id", "RRRRSSS")]
    [InlineData("message-id", "RRRRSSS")]
    [InlineData("attachment-media-type", "RRRRSSS")]
    [InlineData("attachment-name", "RRRRSSS")]
    [InlineData("disposition-mode", "RRRRRSS")]
    [InlineData("content-line-parameter-name", "RRRSRSS")]
    [InlineData("content-line-parameter-value", "SSSSSSS")]
    [InlineData("mapi-recipient-address", "SSSSSSS")]
    [InlineData("mapi-recipient-name", "SSSSSSS")]
    [InlineData("smtp-mail-from", "RRRRSSS")]
    [InlineData("smtp-envid", "SSSSSSS")]
    [InlineData("smtp-orcpt", "SSSSSSS")]
    [InlineData("smtp-ehlo", "RRRRSSS")]
    [InlineData("smtp-command-argument", "RRRRSSS")]
    [InlineData("smtp-pipeline", "RRRRSSS")]
    [InlineData("pop3-user", "RRRRSSS")]
    [InlineData("imap-astring", "SSSRSSS")]
    [InlineData("imap-quoted", "SSSRSSS")]
    [InlineData("imap-mailbox", "SSSRSSS")]
    [InlineData("imap-atom", "RRRRSRR")]
    [InlineData("imap-raw", "RRRRSSR")]
    [InlineData("oauthbearer-host", "RRRRSSS")]
    public void EachPathRefusesOrKeepsTheStructure(string path, string expected)
    {
        Assert.Equal(Inputs.Length, expected.Length);
        var got = new StringBuilder();
        foreach (string input in Inputs)
        {
            try
            {
                got.Append(Write(path, "a" + input + "b") ? 'S' : 'X');
            }
            catch (ArgumentException)
            {
                got.Append('R');
            }
        }

        Assert.Equal(expected, got.ToString());
    }

    // Writes text through the path and says whether the result still has the intended structure.
    private static bool Write(string path, string text)
    {
        switch (path)
        {
            case "authres-id":
                return AuthenticationResultsFormatter.Format(text, null) == text + "; dkim=none";
            case "authres-id-quoted":
                return AuthenticationResultsFormatter.Format("\"" + text + "\" 1", null) == "\"" + text + "\" 1; dkim=none";
            case "dkim-domain":
                return Signer(new DkimSignerOptions { Domain = text, Selector = "s" }) is not null;
            case "dkim-selector":
                return Signer(new DkimSignerOptions { Domain = "example.com", Selector = text }) is not null;
            case "dkim-identity":
                return Signer(new DkimSignerOptions { Domain = "example.com", Selector = "s", Identity = text + "@example.com" }) is not null;
            case "dkim-headers":
                return Signer(new DkimSignerOptions { Domain = "example.com", Selector = "s", HeadersToSign = [text] }) is not null;
            case "arc-domain":
                return Sealer(new ArcSealerOptions { Domain = text, Selector = "s" }) is not null;
            case "arc-headers":
                return Sealer(new ArcSealerOptions { Domain = "example.com", Selector = "s", HeadersToSign = [text], OverSign = true }) is not null;
            case "multipart-subtype":
                return new MimeMultipart(text).GetContentTypeParameters().Count == 1;
            case "multipart-boundary":
                var m = new MimeMultipart("mixed", text);
                return m.GetContentTypeParameters().Count == 1 && m.GetContentTypeParameter("boundary") == text;
            case "parameter-name":
                return OneParameter(MimeHeaderValue.Parameter(text, "v"));
            case "parameter-value":
                return OneParameter(MimeHeaderValue.Parameter("name", text));
            case "mhtml-content-id":
                MimeMultipart built = new MhtmlBuilder().SetRoot("<p>x</p>", "http://example.com/", text).Build();
                return built.GetContentTypeParameters().Count == 3 && built.GetContentTypeParameter("start") == "<" + text + ">";
            case "message-id":
                return OneLineEach(Outgoing(id: text).ToEntity(), "Message-ID", "<" + text + ">");
            case "attachment-media-type":
                return Attached("text/plain; x=" + text).GetContentTypeParameter("name") == "a.txt";
            case "attachment-name":
                var mixed = (MimeMultipart)Outgoing(new OutgoingAttachment(text, new byte[1])).ToEntity();
                return mixed.Children[1].GetContentTypeParameters().Count == 1 && mixed.Children[1].GetDispositionParameters().Count == 1;
            case "disposition-mode":
                var mode = new MdnDisposition(text, "MDN-sent-manually", MdnDispositionType.Displayed, "displayed", []);
                return DispositionNotification.Create(null, "a@example.com", null, mode) is not null;
            case "content-line-parameter-name":
                return Lines(new ContentParameter(text, "v")) == 1;
            case "content-line-parameter-value":
                return Lines(new ContentParameter("CN", text)) == 1;
            case "mapi-recipient-address":
                return MapiTo("Bob", text + ">, <other@example.net") == 0;
            case "mapi-recipient-name":
                return MapiTo(text + " <other@example.net>, x", "bob@example.com") == 1;
            case "smtp-mail-from":
                return Commands(SmtpRawConnection.MailFromArguments(text + "@example.com"));
            case "smtp-envid":
                return Commands(SmtpRawConnection.MailFromArguments("a@example.com", new SmtpMailOptions { DsnEnvelopeId = text }));
            case "smtp-orcpt":
                return Commands(SmtpRawConnection.RcptToArguments("a@example.com", new SmtpRcptOptions { OriginalRecipient = text }));
            case "smtp-ehlo":
                return Smtp(c => c.Ehlo(text), 1);
            case "smtp-command-argument":
                return Smtp(c => c.Command("VRFY", text), 1);
            case "smtp-pipeline":
                return Smtp(c => c.Pipeline(["NOOP", "VRFY " + text]), 2);
            case "pop3-user":
                return Pop3(text);
            case "imap-astring":
                return Imap(ImapCommand.Create("SEARCH").Astring(text));
            case "imap-quoted":
                return Imap(ImapCommand.Create("SEARCH").Quoted(text));
            case "imap-mailbox":
                return Imap(ImapCommand.Create("SELECT").Mailbox(text));
            case "imap-atom":
                return Imap(ImapCommand.Create("ENABLE").Atom(text));
            case "imap-raw":
                return Imap(ImapCommand.Create("FETCH").Raw(text));
            case "oauthbearer-host":
                byte[] sent = new SaslOAuthBearer("u", "t", text).GetInitialResponse()!;
                return sent.Count(b => b == 1) == 4;
            default:
                throw new InvalidOperationException(path);
        }
    }

    private static DkimSigner Signer(DkimSignerOptions o)
    {
        using var rsa = RSA.Create(2048);
        return new DkimSigner(DkimSigningKey.FromRsa(rsa), o);
    }

    private static ArcSealer Sealer(ArcSealerOptions o)
    {
        using var rsa = RSA.Create(2048);
        return new ArcSealer(DkimSigningKey.FromRsa(rsa), o);
    }

    private static bool OneParameter(string written)
    {
        var part = new MimePart("text/plain" + written);
        return part.GetContentTypeParameters().Count == 1 && !written.AsSpan().ContainsAny('\r', '\n', '\0');
    }

    private static OutgoingMessage Outgoing(OutgoingAttachment? attachment = null, string? id = null) => new()
    {
        From = "a@example.com",
        To = ["b@example.com"],
        Text = "x",
        MessageId = id,
        Attachments = attachment is null ? [] : [attachment],
    };

    private static bool OneLineEach(MimeEntity entity, string name, string value) =>
        entity.Headers.GetAll(name).Count() == 1 && entity.Headers.GetFirst(name)!.Value == value;

    private static int Lines(ContentParameter parameter)
    {
        var o = new MemoryStream();
        new ContentLineWriter(o).WriteLine(null, "ATTENDEE", [parameter], "mailto:a@example.com");
        return Encoding.UTF8.GetString(o.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static MapiProperty Unicode(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    // The number of mailboxes the To field of the converted message holds.
    private static int MapiTo(string name, string address)
    {
        var m = new MapiMessage();
        m.Properties.Add(Unicode(MapiPid.MessageClass, "IPM.Note"));
        var r = new MapiRecipient(m);
        byte[] to = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(to, (int)MapiRecipientType.To);
        r.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RecipientType, MapiType.Integer32), to));
        r.Properties.Add(Unicode(MapiPid.DisplayName, name));
        r.Properties.Add(Unicode(MapiPid.AddressType, "SMTP"));
        r.Properties.Add(Unicode(MapiPid.EmailAddress, address));
        m.AddRecipient(r);
        MimeEntity e = new MapiToMimeConverter().Convert(m).Value;
        Assert.Null(e.Headers.GetFirst("Bcc"));
        return AddressParser.Flatten(e.GetAddresses("To")).Count;
    }

    private static bool Commands(string arguments) => !arguments.AsSpan().ContainsAny('\r', '\n', '\0');

    private static bool Smtp(Action<SmtpRawConnection> send, int lines)
    {
        var (connection, stream) = ClientTestSupport.Scripted("250 ok\r\n250 ok\r\n");
        var smtp = new SmtpRawConnection(connection);
        try
        {
            send(smtp);
        }
        catch (ArgumentException)
        {
            // Nothing of a refused command or batch may stay buffered for the next one.
            Assert.Equal(0, connection.Writer.Pending);
            Assert.Equal(0, stream.Sent.Length);
            throw;
        }

        string wire = Encoding.UTF8.GetString(stream.Sent.ToArray());
        return wire.Count(c => c == '\n') == lines && wire.Count(c => c == '\r') == lines;
    }

    private static bool Pop3(string user)
    {
        var (connection, stream) = ClientTestSupport.Scripted("+OK\r\n");
        new Pop3RawConnection(connection).Command("USER", user);
        string wire = Encoding.UTF8.GetString(stream.Sent.ToArray());
        return wire.Count(c => c == '\n') == 1 && wire.Count(c => c == '\r') == 1;
    }

    // One command line, or a line that ends in a literal marker whose announced length covers the rest.
    private static bool Imap(ImapCommand command)
    {
        var (connection, stream) = ClientTestSupport.Scripted("+ go\r\n");
        Assert.True(new ImapRawConnection(connection).Send(command));
        string wire = Encoding.Latin1.GetString(stream.Sent.ToArray());
        if (wire.IndexOf("}\r\n", StringComparison.Ordinal) is var end and > 0)
        {
            int open = wire.LastIndexOf('{', end);
            int length = int.Parse(wire.AsSpan(open + 1, end - open - 1).TrimEnd('+'), System.Globalization.CultureInfo.InvariantCulture);
            return wire.Length == end + 3 + length + 2;
        }

        return wire.IndexOf('\r', StringComparison.Ordinal) == wire.Length - 2 && wire.IndexOf('\n', StringComparison.Ordinal) == wire.Length - 1;
    }

    [Theory]
    [InlineData("mx.example.net; method=value")]
    [InlineData("mx.example.net method=value")]
    [InlineData("mx.example.net\tx")]
    [InlineData("\"a\" ; method=value")]
    [InlineData("\"open")]
    [InlineData("\"\"")]
    [InlineData("mx.example.net 1 x")]
    [InlineData("mx (comment")]
    [InlineData("a\u2028b")]
    [InlineData("")]
    public void AnAuthenticationServiceIdentifierIsOneWord(string id) =>
        Assert.Throws<ArgumentException>(() => AuthenticationResultsFormatter.Format(id, null));

    [Theory]
    [InlineData("mx.example.net")]
    [InlineData("mx.example.net 1")]
    [InlineData("\"mail gateway\"")]
    [InlineData("bücher.example")]
    public void OrdinaryAuthenticationServiceIdentifiersAreWrittenAsGiven(string id) =>
        Assert.Equal(id + "; dkim=none", AuthenticationResultsFormatter.Format(id, []));

    // Tag values of a received signature that end up in the comment or a property of the formatted result.
    [Theory]
    [InlineData("a=x\rX-Added: 1; d=example.com; s=s")]
    [InlineData("a=x\\; d=example.com; s=s")]
    [InlineData("a=x) more=text (; d=example.com; s=s")]
    [InlineData("a=rsa-sha256; d=example.com\r\n more=text; s=s")]
    [InlineData("a=é\0; d=example.com; s=s")]
    public async Task ResultsOfAReceivedSignatureStayOneField(string tags)
    {
        byte[] message = Encoding.UTF8.GetBytes("DKIM-Signature: v=1; " + tags + "; h=from; bh=AAAA; b=AAAA\r\nFrom: a@example.com\r\n\r\nx\r\n");
        var options = new DkimVerifierOptions { Resolver = new InMemoryTxtResolver() };
        IReadOnlyList<DkimSignatureResult> results = await new DkimVerifier(options).VerifyAsync(message, TestContext.Current.CancellationToken);
        AssertOneMethod(AuthenticationResultsFormatter.Format("mx.example.net", results), "dkim");
    }

    [Theory]
    [InlineData("d=example.com\r\n header.oldest-pass=0 x", "s=s")]
    [InlineData("d=x\rX-Added: 1", "s=s")]
    [InlineData("d=example.com", "s=a more=text")]
    public async Task ResultsOfAReceivedChainStayOneField(string domain, string selector)
    {
        byte[] message = Encoding.UTF8.GetBytes(
            "ARC-Seal: i=1; a=rsa-sha256; t=1; cv=none; " + domain + "; " + selector + "; b=AAAA\r\n"
            + "ARC-Message-Signature: i=1; a=rsa-sha256; " + domain + "; " + selector + "; h=from; bh=AAAA; b=AAAA\r\n"
            + "ARC-Authentication-Results: i=1; mx.example.com; none\r\nFrom: a@example.com\r\n\r\nx\r\n");
        ArcVerificationResult arc = await new ArcVerifier(new DkimVerifierOptions { Resolver = new InMemoryTxtResolver() }).VerifyAsync(message, TestContext.Current.CancellationToken);
        string field = AuthenticationResultsFormatter.Format("mx.example.net", null, arc);
        string written = field["mx.example.net; dkim=none; ".Length..];
        Assert.StartsWith("arc=fail", written, StringComparison.Ordinal);
        Assert.DoesNotContain("header.s=", written, StringComparison.Ordinal);
        Assert.DoesNotContain(';', written);
        Assert.False(field.AsSpan().ContainsAny('\r', '\n', '\0'));
    }

    private static void AssertOneMethod(string field, string method)
    {
        string[] parts = field.Split(';');
        Assert.Equal(2, parts.Length);
        Assert.StartsWith(" " + method + "=", parts[1], StringComparison.Ordinal);
        Assert.True(field.All(c => c is >= ' ' and <= '~'), field);
        int open = field.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            // One comment, closed, with nothing inside that could close or escape it early.
            Assert.Equal(open, field.LastIndexOf('('));
            int close = field.IndexOf(')', StringComparison.Ordinal);
            Assert.True(close > open && close == field.LastIndexOf(')') && !field.Contains('\\', StringComparison.Ordinal), field);
        }
    }

    [Theory]
    [InlineData("us-ascii''x%0D%0AX-Added%3A%201")]
    [InlineData("us-ascii''x%3B%20name%3Dother.bin")]
    public void TheCharsetOfAnInlinePgpPartIsNotCopiedUnlessItIsAName(string charset)
    {
        PgpCertificate alice = PgpFixtures.Key("alice@example.org");
        var signed = new MemoryStream();
        PgpMessageWriter.SignCleartext(new MemoryStream([.. "caf"u8, 0xE9, .. "\r\n"u8]), signed, new PgpWriteOptions { Now = PgpFixtures.Now, Signers = [PgpFixtures.Signer(alice)] });
        byte[] message = [.. Encoding.ASCII.GetBytes("Content-Type: text/plain; charset*=" + charset + "\r\nContent-Transfer-Encoding: 8bit\r\n\r\n"), .. signed.ToArray()];
        PgpResult result = PgpMimeProcessor.Open(PgpFixtures.Message(MimeEntity.Parse(message)), PgpFixtures.Open(verify: alice));
        Assert.True(result.Succeeded, result.Layers[0].Detail);
        var part = Assert.IsType<MimePart>(result.Content);
        Assert.Equal("us-ascii", Assert.Single(part.GetContentTypeParameters()).Value);
        Assert.Null(part.Headers.GetFirst("X-Added"));
    }

    [Fact]
    public void AFieldOfAParsedReportIsNotRewrittenWithABareCarriageReturn()
    {
        List<ReportFieldBlock> blocks = ReportFieldParser.Parse("Diagnostic-Code: smtp; 550\rX-Added: 1\r\n\r\n"u8.ToArray());
        Assert.DoesNotContain("550\r", Encoding.ASCII.GetString(Assert.Single(blocks).ToBytes()), StringComparison.Ordinal);
    }

    private static MimeEntity Attached(string? mediaType) =>
        ((MimeMultipart)MimeEntity.Parse(Outgoing(new OutgoingAttachment("a.txt", new byte[1], mediaType)).ToEntity().ToArray())).Children[1];

    // What 1.0.1 accepted from callers, or a received message commonly declares, is written cleanly.
    [Theory]
    [InlineData(null, "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    [InlineData("  ", "application/octet-stream")]
    [InlineData("pdf", "application/octet-stream")]
    [InlineData("text/plain;", "text/plain")]
    [InlineData("text/plain; charset=utf-8;", "text/plain; charset=utf-8")]
    [InlineData("text/plain;; charset=utf-8; format=\"flowed\"", "text/plain; charset=utf-8; format=\"flowed\"")]
    [InlineData("application/pdf; name=\"x.pdf\"", "application/pdf")]
    [InlineData("application/pdf; name=My File.pdf; filename*0*=utf-8''x", "application/pdf")]
    [InlineData("text/plain; charset=us-ascii (Plain text)", "text/plain; charset=us-ascii")]
    [InlineData("application/x-a; boundary=----=_Part; flag", "application/x-a; boundary=\"----=_Part\"")]
    [InlineData("text/plain; charset=\"utf-8", "text/plain; charset=\"utf-8\"")]
    [InlineData("text/plain; x\"; name=\"=other.bin", "text/plain")]
    public void AnAttachmentsMediaTypeIsCleanedAndKeepsItsName(string? given, string written)
    {
        MimeEntity part = Attached(given);
        Assert.Equal(written + "; name=a.txt", part.Headers.GetFirst("Content-Type")!.Value);
        Assert.Equal("a.txt", part.FileName);
    }

    [Theory]
    [InlineData("  a@b ", "<a@b>")]
    [InlineData(" <a@b>\r\n", "<a@b>")]
    [InlineData("a b@c", "<a b@c>")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("<>", null)]
    public void AMessageIdIsTrimmedAndBracketedOnce(string given, string? written) =>
        Assert.Equal(written, Outgoing(id: given).ToEntity().Headers.GetFirst("Message-ID")?.Value);

    [Theory]
    [InlineData("<logo@x>", "logo@x")]
    [InlineData(" logo@x ", "logo@x")]
    [InlineData("part 1@x", "part 1@x")]
    [InlineData("a\\\"b@x", "a\\\"b@x")]
    public void AnMhtmlContentIdIsBracketedOnce(string given, string id)
    {
        MimeMultipart built = new MhtmlBuilder().SetRoot("<p>x</p>", "http://example.com/", given).AddResource(new byte[1], "image/png", null, given).Build();
        Assert.Equal("<" + id + ">", built.GetContentTypeParameter("start"));
        Assert.All(built.Children, c => Assert.Equal("<" + id + ">", c.Headers.GetFirst("Content-ID")!.Value));
    }

    [Theory]
    [InlineData("a@example.com", true)]
    [InlineData("\"john smith\"@example.com", true)]
    [InlineData("a.\"b, c\".d@example.com", true)]
    [InlineData("a@[192.0.2.1]", true)]
    [InlineData("a@[IPv6:2001:db8::1]", true)]
    [InlineData("bücher@bücher.example", true)]
    [InlineData("a@example.com b@example.com", false)]
    [InlineData("a\"b\"@example.com", false)]
    [InlineData("a@\"b\"", false)]
    [InlineData("a@[x, b@example.com]", false)]
    [InlineData("a@[x]b@example.com", false)]
    public void AStoredAddressIsWrittenOnlyAsOneMailbox(string address, bool written) =>
        Assert.Equal(written ? 1 : 0, MapiTo("Bob", address));

    [Fact]
    public void ADispositionKeepsOrdinaryWords()
    {
        var mode = new MdnDisposition("manual-action", "MDN-sent-manually ", MdnDispositionType.Displayed, " displayed", []);
        Assert.NotNull(DispositionNotification.Create(null, "a@example.com", null, mode));
    }

    [Fact]
    public void AGeneratedMessageIdNeedsAUsableDomain()
    {
        var original = Mail.Parse("From: b@example.com\r\nSubject: s\r\nMessage-ID: <p@example.com>\r\n\r\nx\r\n"u8.ToArray());
        ComposedMessage reply = MessageComposer.Reply(original, new CompositionOptions { MessageIdDomain = "example.com> <other@example.net" });
        Assert.Null(reply.Message.Headers.GetFirst("Message-ID"));
    }

    [Fact]
    public void AParsedParameterNameWithQuotedDelimitersIsStillWritten()
    {
        Assert.Equal(1, Lines(new ContentParameter("\"a:b;c\"", "v")));
        Assert.Throws<ArgumentException>(() => Lines(new ContentParameter("\"a\"\r\nX:1", "v")));
    }

    [Fact]
    public void ASubtypeCannotBringItsOwnBoundary()
    {
        Assert.Throws<ArgumentException>(() => new MimeMultipart("mixed; boundary=\"x\""));
        Assert.Equal("delivery-status", new MimeMultipart("report; report-type=delivery-status").GetContentTypeParameter("report-type"));
    }
}
