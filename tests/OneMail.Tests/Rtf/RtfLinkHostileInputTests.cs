using System.Text;
using RecursiveAI.OneHtml;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Rtf;
using RecursiveAI.OneMail.Rtf.Compression;
using RecursiveAI.OneMail.Tests.Tnef;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Rtf;

/// <summary>Hostile RTF against the HTML writer: whatever the input, only known elements and attributes, and only links that cannot run script.</summary>
public class RtfLinkHostileInputTests
{
    private static readonly HashSet<string> Elements = new(StringComparer.Ordinal)
    {
        "html", "head", "body", "div", "p", "h1", "h2", "h3", "h4", "h5", "h6", "a", "span", "b", "i", "u", "s", "sup", "sub", "br", "hr",
        "table", "tbody", "tr", "td", "th", "ul", "ol", "li", "img",
    };

    private static readonly HashSet<string> Attributes = new(StringComparer.Ordinal)
    {
        "class", "style", "href", "src", "alt", "width", "height", "dir", "colspan", "rowspan", "start", "type", "data-format", "data-rtf-attachment",
    };

    private static void AssertInert(string html, string context)
    {
        foreach (Node el in Document.Parse(html).DocumentElement.DescendantElements)
        {
            Assert.True(Elements.Contains(el.LocalName), el.LocalName + " from " + context);
            foreach (Attr a in el.Attributes)
            {
                Assert.True(Attributes.Contains(a.LocalName), a.LocalName + " from " + context);
                if (a.LocalName is "href")
                {
                    Assert.True(Scheme(a.Value.ToString()) is null or "http" or "https" or "mailto" or "tel" or "ftp", a.Value.ToString() + " from " + context);
                }

                if (a.LocalName is "src")
                {
                    string src = a.Value.ToString();
                    Assert.True(src.StartsWith("data:image/", StringComparison.Ordinal) || src.StartsWith("cid:", StringComparison.Ordinal), src + " from " + context);
                }
            }
        }
    }

    private static NodeDescendants ElementsOf(string html) => Document.Parse(html).DocumentElement.DescendantElements;

    // The scheme as the WHATWG URL parser finds it.
    private static string? Scheme(string url)
    {
        string s = url.Trim(Enumerable.Range(0, 33).Select(i => (char)i).ToArray()).Replace("\t", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
        int i = 0;
        while (i < s.Length && (char.IsAsciiLetter(s[i]) || (i > 0 && (char.IsAsciiDigit(s[i]) || s[i] is '+' or '-' or '.'))))
        {
            i++;
        }

        return i > 0 && i < s.Length && s[i] == ':' ? s[..i].ToLowerInvariant() : null;
    }

    [Fact]
    public void RandomFieldInstructionsNeverMakeAnActiveLink()
    {
        string[] pieces =
        [
            "HYPERLINK ", "HYPERLINK ", "\"", "\"", " ", "javascript", "java", "script", ":", ":", "alert(1)", "http", "https://a.example/", "data", "//", "/", "\\\\",
            "\\\\l ", "\\\\o ", "\\\\t ", "\\\\\\\\", "{", "}", "\\uc0 ", "\\uc1 ", "\\uc2 ", "\\u106?", "\\u58 ", "\\u-257?", "\\u0?", "\\u-10179?", "\\u-9216?", "\\'3a", "\\'6a",
            "\\'00", "\\'09", "\\par ", "\\line ", "\\tab ", "\\lquote ", "\\bin3 ja:", "\\bin0 ", "{\\*\\x y}", "{\\field{\\*\\fldinst ", "}{\\fldrslt z}}", "{\\fldrslt y}",
            "{\\*\\fldinst ", "\\f1 ", "\\deleted ", "\\v ", "\\plain ", "\\pard ", "\\cell ", "\\row ", "&", "<", ">", "\"", "&#58;", "\r\n", "\\~", "\\_", "\\-", "\\ansicpg932 ", "\\'82",
        ];
        var random = new Random(7);
        int links = 0;
        for (int n = 0; n < 40_000; n++)
        {
            string instruction = string.Concat(Enumerable.Range(0, random.Next(1, 16)).Select(_ => pieces[random.Next(pieces.Length)]));
            if (random.Next(2) == 0)
            {
                instruction = "HYPERLINK \"" + instruction + "\"";
            }

            string rtf = "{\\rtf1\\ansi\\ansicpg1252{\\fonttbl{\\f0 Arial;}{\\f1\\fcharset128 M;}}\\pard {\\field{\\*\\fldinst " + instruction + "}{\\fldrslt click}} after\\par}";
            RtfHtmlResult r = RtfHtmlConverter.Convert(Encoding.Latin1.GetBytes(rtf));
            links += r.Html.Contains("<a ", StringComparison.Ordinal) ? 1 : 0;
            AssertInert(r.Html, instruction);
        }

        Assert.True(links > 1000, "too few inputs reached a link: " + links);
    }

    [Theory]
    [InlineData("""{\fonttbl{\f0 Arial;}{\f1 a'";}<>\\"x onmouseover=alert(1) ;}}\pard \f1 text\par""")]
    [InlineData("""{\fonttbl{\f0 Arial;}{\f1 x\u34?\u62?\u60?script\u62?;}}\pard \f1 text\par""")]
    [InlineData("""\pard {\pict{\*\picprop{\sp{\sn wzDescription}{\sv "><script>alert(1)</script>}}}\pngblip 89504e470d0a1a0a0000000d49484452}\par""")]
    [InlineData("""\pard {\pict{\*\picprop{\sp{\sn pihlShape}{\sv {\*\hl{\hlfr javascript:alert(1)}{\hlsrc javascript:alert(1)}}}}}\pngblip 89504e470d0a1a0a}\par""")]
    [InlineData("""\pard {\shp{\*\shpinst{\sp{\sn pihlShape}{\sv {\*\hl{\hlloc javascript:alert(1)}{\hlsrc javascript:alert(1)}}}}}{\shprslt text}}\par""")]
    [InlineData("""\pard {\field{\*\fldinst INCLUDEPICTURE "javascript:alert(1)"}{\fldrslt x}}{\field{\*\fldinst SYMBOL 60 }{\fldrslt <script>}}\par""")]
    public void OtherDocumentStringsCannotLeaveTheirPlace(string body)
    {
        RtfHtmlResult r = RtfHtmlConverter.Convert(Encoding.Latin1.GetBytes("{\\rtf1\\ansi " + body + "}"));
        AssertInert(r.Html, body);
    }

    // An ordinary internet message can carry an Outlook body in a winmail.dat part.
    [Fact]
    public void ABodyFromATnefPartHasNoActiveLink()
    {
        byte[] rtf = Encoding.Latin1.GetBytes("""{\rtf1\ansi\pard {\field{\*\fldinst HYPERLINK "javascript:alert(1)"}{\fldrslt click}}\par}""");
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RtfCompressed, MapiType.Binary), RtfCompressor.Compress(rtf)));
        byte[] tnef = TnefTestHelpers.Write(m, out _, new TnefWriterOptions());
        string eml = "From: a@example.com\r\nSubject: s\r\nMIME-Version: 1.0\r\nContent-Type: application/ms-tnef; name=\"winmail.dat\"\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Convert.ToBase64String(tnef, Base64FormattingOptions.InsertLineBreaks) + "\r\n";
        IMailItem item = Mail.Parse(Encoding.ASCII.GetBytes(eml));
        string html = item.HtmlBody!.ReadText();
        Assert.Contains("click", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a ", html, StringComparison.Ordinal);
    }

    // A reference that starts with two slashes of either kind names another host, and a file share when the HTML is opened from disk.
    [Theory]
    [InlineData("""HYPERLINK "\\\\\\\\host.example\\\\share\\\\a.exe" """)]
    [InlineData("""HYPERLINK "/\\\\host.example/share" """)]
    [InlineData("""HYPERLINK "//host.example/share" """)]
    public void ReferencesToAnotherHostWithoutASchemeAreNotWritten(string instruction)
    {
        RtfHtmlResult r = RtfHtmlConverter.Convert(Encoding.Latin1.GetBytes("{\\rtf1\\ansi\\pard {\\field{\\*\\fldinst " + instruction + "}{\\fldrslt click}}\\par}"));
        foreach (Node el in ElementsOf(r.Html))
        {
            foreach (Attr a in el.Attributes)
            {
                if (a.LocalName == "href")
                {
                    string href = a.Value.ToString().Replace('\\', '/');
                    Assert.False(href.StartsWith("//", StringComparison.Ordinal), a.Value.ToString());
                }
            }
        }
    }
}
