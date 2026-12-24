using System.Text;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Tests.Display;

/// <summary>What OneMail writes itself (header block, attachment list, calendar card) shows a sender's text without letting it reorder or hide anything.</summary>
public class SenderTextTests
{
    private static IMailItem Msg(string subject, string from = "ann@example.org", string file = "a.pdf", string body = "<p>body</p>") => Mail.Parse(Encoding.UTF8.GetBytes(
        ("From: " + from + "\nTo: b@example.org\nSubject: " + subject + "\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=m\n\n--m\n"
        + "Content-Type: text/html; charset=utf-8\n\n" + body + "\n--m\nContent-Type: application/pdf\nContent-Disposition: attachment; filename=\"" + file
        + "\"\n\nAAAA\n--m--\n").Replace("\n", "\r\n", StringComparison.Ordinal)));

    private static string Subject(string subject)
    {
        string html = Msg(subject).ToDisplayHtml().Html;
        const string Open = "<div class=\"omx-subject\">";
        int from = html.IndexOf(Open, StringComparison.Ordinal) + Open.Length;
        return html[from..html.IndexOf("</div>", from, StringComparison.Ordinal)];
    }

    [Theory]
    [InlineData("Invoice \u202Egpj.exe\u202C \u2066x\u2069", "Invoice gpj.exe x")]
    [InlineData("pay\u200Bpa\u200Dl\u200C.com\u00AD \u2060\uFEFF\u3164\u17B4\U000E0041\U000E01F0\u0001ok\u200E", "paypal.com ok")]
    [InlineData("a\uFE0Fb\u034F c\uFDD0", "ab c")]
    [InlineData("a\u3000\u2003b\r\n\tc", "a\u3000b c")]
    public void CharactersThatReorderOrDrawNothingAreLeftOut(string sent, string shown) => Assert.Equal(shown, Subject(sent));

    [Theory]
    [InlineData("\u0D05\u0D35\u0D28\u0D4D\u200D")] // a Malayalam chillu
    [InlineData("\u09B9\u09A0\u09A4\u09CD\u200D")] // Bengali khanda ta
    [InlineData("\u182E\u1823\u1829\u180E\u1820")] // the Mongolian vowel separator
    [InlineData("\U0001F468\u200D\U0001F469\U0001F3FD\u200D\U0001F4BB \u2764\uFE0F\u200D\U0001F525")]
    [InlineData("1\uFE0F\u20E3 \U0001F3F4\U000E0067\U000E0062\U000E0073\U000E0063\U000E0074\U000E007F")]
    [InlineData("\u845B\U000E0100")] // an ideographic variation sequence
    [InlineData("\u5C71\u7530\u3000\u592A\u90CE")]
    public void SpellingsThatNeedThemKeepThem(string sent) => Assert.Equal(sent, Subject(sent));

    [Fact]
    public void RightToLeftTextIsKeptApartFromItsNeighbours()
    {
        Assert.Equal("<bdi>\u05E9\u05DC\u05D5\u05DD 2024!\u200F</bdi>", Subject("\u05E9\u05DC\u05D5\u05DD 2024!\u200F"));
        Assert.Equal("<bdi>PDF\u200C\u0647\u0627</bdi>", Subject("PDF\u200C\u0647\u0627"));
        string html = Msg("x", "\"\u05D3\u05E0\u05D4\" <dana@example.org>", "\u05D3\u05D5\u05D7.\u200Fpdf").ToDisplayHtml().Html;
        Assert.Contains("<bdi>\u05D3\u05E0\u05D4</bdi> &lt;dana@example.org&gt;", html, StringComparison.Ordinal);
        Assert.Contains("<li><bdi dir=\"ltr\"><bdi>\u05D3\u05D5\u05D7</bdi>.<bdi>pdf</bdi></bdi> <span", html, StringComparison.Ordinal);
    }

    // The only bdi elements in the header block and attachment list are OneMail's own, never one a sender's character asked for.
    [Fact]
    public void IsolatesFromTheMessageNeverBecomeElements()
    {
        const string X = "a\u2066b\u2068c\u2069d";
        IMailItem item = Msg(X, "\"" + X + "\" <" + X + "@" + X + ".test>", X + "." + X);
        Assert.Equal(X, item.Subject);
        string html = item.ToDisplayHtml().Html;
        Assert.Contains("abcd &lt;abcd@abcd.test&gt;", html, StringComparison.Ordinal);
        Assert.Contains("<li>abcd.abcd <span", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<bdi", html, StringComparison.Ordinal);
        Assert.Equal(-1, html.AsSpan().IndexOfAny('\u2066', '\u2068', '\u2069'));
    }

    [Fact]
    public void AddressesAndFileNamesAreCleanedAndTheItemKeepsEveryCharacter()
    {
        IMailItem item = Msg("s\u200B", "\"Bank \u202E\" <ali\u200Bce@exa\u00ADmple.org>", "photo\u202Egpj.exe", "<p>a\u200B\u202Eb</p>");
        DisplayResult d = item.ToDisplayHtml();
        Assert.Contains("Bank  &lt;alice@example.org&gt;", d.Html, StringComparison.Ordinal);
        Assert.Contains("<li>photogpj.exe <span", d.Html, StringComparison.Ordinal);
        Assert.Contains("<p>a\u200B\u202Eb</p>", d.Html[d.BodyRange], StringComparison.Ordinal);
        Assert.Equal("s\u200B", item.Subject);
        Assert.Equal("photo\u202Egpj.exe", item.Attachments[0].FileName);
    }

    [Fact]
    public void StackedMarksAreLimited() => Assert.Equal("e" + new string('\u0301', 8) + "x", Subject("e" + new string('\u0301', 300) + "x"));

    [Fact]
    public void TheMessageBodyIsMarkedOffOnlyWhenSomethingStandsBesideIt()
    {
        DisplayResult d = Msg("s").ToDisplayHtml();
        Assert.EndsWith("<div class=\"omx-body\">", d.Html[..d.BodyRange.Start], StringComparison.Ordinal);
        Assert.StartsWith("</div><div class=\"omx-attachments\">", d.Html[d.BodyRange.End..], StringComparison.Ordinal);
        Assert.Equal(d.Body!.Html, d.Html[d.BodyRange]);
        DisplayResult bare = Msg("s").ToDisplayHtml(new DisplayOptions { IncludeHeader = false, IncludeAttachmentList = false });
        Assert.DoesNotContain("class=\"omx-body\"", bare.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void ACardKeepsTheDomainOfALongAddressAndTheExtensionOfALongName()
    {
        string local = new('a', 400);
        CalendarCard card = Card(
            "ORGANIZER;CN=Ann:mailto:" + local + "@kit-end.example", "ATTENDEE:mailto:" + local + "@kit-guest.example",
            "ATTACH;FILENAME=" + local + ".exe:https://files.example/x");
        foreach (string shown in new[] { card.ToHtml(), card.ToText() })
        {
            Assert.Contains("\u2026@kit-end.example", System.Net.WebUtility.HtmlDecode(shown), StringComparison.Ordinal);
        }

        Assert.EndsWith("\u2026@kit-guest.example", card.Attendees[0].Address, StringComparison.Ordinal);
        Assert.Equal(200 + 1, card.Attendees[0].Address.Length);
        Assert.EndsWith("aaa.exe", card.Attachments[0], StringComparison.Ordinal);
        Assert.Contains(card.Defects, x => x.Kind == CalendarCardDefectKind.FieldTruncated);
    }

    [Fact]
    public void ACardKeepsRightToLeftNamesApartAndRemovesWhatReorders()
    {
        CalendarCard card = Card(
            "SUMMARY:Plan\u202Eexe \u200B\u05D0", "ORGANIZER;CN=\u05D3\u05E0\u05D4:mailto:da\u200Bna@example.org");
        Assert.Equal("Planexe \u05D0", card.Summary);
        Assert.Equal("\u2068\u05D3\u05E0\u05D4\u2069 (dana@example.org)", card.Organizer);
        string html = card.ToHtml();
        Assert.Contains("<strong><bdi>Planexe \u05D0</bdi></strong>", html, StringComparison.Ordinal);
        Assert.Contains("<bdi>\u05D3\u05E0\u05D4</bdi> (dana@example.org)", html, StringComparison.Ordinal);
        Assert.Equal(0, HtmlSanitizer.Sanitize(html).ChangeCount);
    }

    private static CalendarCard Card(params string[] lines) => CalendarCard.FromIcs(Encoding.UTF8.GetBytes(
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:1\r\nDTSTART:20261130T140000Z\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n"))[0];
}
