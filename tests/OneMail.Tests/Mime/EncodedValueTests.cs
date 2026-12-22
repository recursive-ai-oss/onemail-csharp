using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Writing;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>A value that already holds an encoded word is written as the 1.0.1 package wrote it; the expected bytes are its output.</summary>
public class EncodedValueTests
{
    private const string Whole = "=?utf-8?B?aMOpbGxvIHfDtnJsZA==?=";
    private const string Mixed = "see =?utf-8?q?w=C3=B6rld?= and =?x?q?y?= twice";
    private const string Name = "=?utf-8?B?SsO2cmc=?=";
    private static readonly DateTimeOffset Date = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static string Text(MimeHeader h) => Encoding.UTF8.GetString(h.Raw.Span);

    private static string Header(MimeEntity e, string name) => Text(e.Headers.GetFirst(name)!);

    [Theory]
    [InlineData("Subject")]
    [InlineData("Comments")]
    [InlineData("Keywords")]
    [InlineData("Content-Description")]
    [InlineData("Thread-Topic")]
    [InlineData("X-Note")]
    [InlineData("Author")]
    [InlineData("Mail-Followup-To")]
    [InlineData("Original-From")]
    public void EveryWayOfSettingAHeaderWritesItAsGiven(string name)
    {
        foreach (string value in new[] { Whole, Mixed })
        {
            string expected = name + ": " + value + "\r\n";
            if (expected.Length > 80)
            {
                continue;   // folded; the shorter names cover the value
            }

            Assert.Equal(expected, Text(new MimeHeader(name, value)));

            var added = new MimePart("text/plain");
            added.Headers.Add(name, value);
            Assert.Equal(expected, Header(added, name));

            var set = new MimePart("text/plain");
            set.Headers.Add(name, "old");
            set.Headers.Set(name, value);
            Assert.Equal(expected, Header(set, name));

            set.Headers.GetFirst(name)!.SetValue(value);
            Assert.Equal(expected, Header(set, name));

            using var stream = new MemoryStream();
            using (var writer = new MimeWriter(stream, leaveOpen: true))
            {
                writer.WriteHeader(name, value);
            }

            Assert.Equal(expected, Encoding.ASCII.GetString(stream.ToArray()));
        }
    }

    // Encoding the whole value would hide the address.
    [Theory]
    [InlineData("Author")]
    [InlineData("Mail-Followup-To")]
    [InlineData("Original-From")]
    public void AnAddressHoldingTheTwoCharactersIsWrittenAsGiven(string name) =>
        Assert.Equal(name + ": a=?b@example.com\r\n", Text(new MimeHeader(name, "a=?b@example.com")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutgoingHeadersAreWrittenAsGiven(bool utf8)
    {
        MimeEntity e = new OutgoingMessage { From = "a@example.com", To = ["b@example.com"], Headers = [new("Subject", Whole), new("X-Note", Whole)], Utf8Headers = utf8 }.ToEntity();
        Assert.Equal("Subject: " + Whole + "\r\n", Header(e, "Subject"));
        Assert.Equal("X-Note: " + Whole + "\r\n", Header(e, "X-Note"));
    }

    [Theory]
    [InlineData(false, "Subject: =?utf-8?B?PT91dGYtOD9CP2FNT3BiR3h2SUhmRHRuSnNaQT09Pz0=?=\r\n")]
    [InlineData(true, "Subject: =?utf-8?B?aMOpbGxvIHfDtnJsZA==?=\r\n")]
    public void TheOutgoingSubjectIsPlainTextUnlessHeadersAreUtf8(bool utf8, string expected)
    {
        MimeEntity e = new OutgoingMessage { From = "a@example.com", To = ["b@example.com"], Subject = Whole, Utf8Headers = utf8 }.ToEntity();
        Assert.Equal(expected, Header(e, "Subject"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutgoingDisplayNamesAreWrittenAsGiven(bool utf8)
    {
        MimeEntity e = new OutgoingMessage
        {
            From = "\"" + Name + "\" <a@example.com>",
            To = [Name + " <b@example.com>"],
            Cc = [Name + " <c@example.com>"],
            ReplyTo = Name + " <r@example.com>",
            Utf8Headers = utf8,
        }.ToEntity();
        // With UTF-8 headers 1.0.1 read the name given to the message and wrote it back decoded.
        string name = utf8 ? "J\u00f6rg" : Name;
        Assert.Equal("From: " + name + " <a@example.com>\r\n", Header(e, "From"));
        Assert.Equal("To: " + name + " <b@example.com>\r\n", Header(e, "To"));
        Assert.Equal("Cc: " + name + " <c@example.com>\r\n", Header(e, "Cc"));
        Assert.Equal("Reply-To: " + name + " <r@example.com>\r\n", Header(e, "Reply-To"));
    }

    // The name given decodes to text that only looks encoded; 1.0.1 wrote that text as it was.
    [Fact]
    public void AnEncodedNameThatDecodesToTextThatLooksEncodedIsWrittenAsBefore()
    {
        MimeEntity e = new OutgoingMessage { From = "a@example.com", To = ["=?=?utf-8?q?in?= <b@example.com>"] }.ToEntity();
        Assert.Equal("To: =?in <b@example.com>\r\n", Header(e, "To"));
    }

    // A parent whose decoded subject and names are themselves encoded words.
    private static IMailItem Parent()
    {
        string twice = "=?utf-8?B?" + Convert.ToBase64String(Encoding.ASCII.GetBytes(Name)) + "?=";
        return Mail.Parse(Encoding.ASCII.GetBytes("From: " + twice + " <a@example.com>\r\nTo: me@example.com\r\nSubject: " + twice + "\r\nMessage-ID: <p@example.com>\r\n\r\nbody\r\n"));
    }

    [Theory]
    [InlineData(false, "=?utf-8?B?PT91dGYtOD9CP1NzTzJjbWM9Pz0=?=")]
    [InlineData(true, Name)]
    public void RepliesAndForwardsWriteWhatTheyWrote(bool utf8, string subject)
    {
        var options = new CompositionOptions { Utf8Headers = utf8, OwnAddresses = ["me@example.com"] };
        MimeEntity reply = MessageComposer.Reply(Parent(), options).Message;
        Assert.Equal("Subject: Re: " + subject + "\r\n", Header(reply, "Subject"));
        Assert.Equal("To: " + Name + " <a@example.com>\r\n", Header(reply, "To"));
        Assert.Equal("Subject: Fwd: " + subject + "\r\n", Header(MessageComposer.Forward(Parent(), options).Message, "Subject"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOutlookConversionWritesNamesAndSubjectAsGiven(bool transport)
    {
        static MapiProperty S(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));
        var m = new MapiMessage();
        m.Properties.Add(S(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(S(MapiPid.Subject, Name));
        m.Properties.Add(S(MapiPid.SenderName, Name));
        m.Properties.Add(S(MapiPid.SenderAddressType, "SMTP"));
        m.Properties.Add(S(MapiPid.SenderEmailAddress, "a@example.com"));
        if (transport)
        {
            m.Properties.Add(S(MapiPid.TransportMessageHeaders, "Subject: " + Name + "\r\nComments: " + Name + "\r\n\r\n"));
        }

        var r = new MapiRecipient(m);
        r.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RecipientType, MapiType.Integer32), [1, 0, 0, 0]));
        r.Properties.Add(S(MapiPid.DisplayName, Name));
        r.Properties.Add(S(MapiPid.AddressType, "SMTP"));
        r.Properties.Add(S(MapiPid.SmtpAddress, "b@example.com"));
        m.AddRecipient(r);

        MimeEntity e = new MapiToMimeConverter().Convert(m).Value;
        Assert.Equal("Subject: " + Name + "\r\n", Header(e, "Subject"));
        Assert.Equal("From: " + Name + " <a@example.com>\r\n", Header(e, "From"));
        Assert.Equal("To: " + Name + " <b@example.com>\r\n", Header(e, "To"));
        if (transport)
        {
            Assert.Equal("Comments: " + Name + "\r\n", Header(e, "Comments"));
        }
    }
}
