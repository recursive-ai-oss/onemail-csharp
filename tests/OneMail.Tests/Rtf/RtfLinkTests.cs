using System.Text;
using RecursiveAI.OneHtml;
using RecursiveAI.OneMail.Bodies;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Display;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Render;
using RecursiveAI.OneMail.Rtf;
using RecursiveAI.OneMail.Rtf.Compression;

namespace RecursiveAI.OneMail.Tests.Rtf;

/// <summary>Which hyperlink targets may become links, along every path that writes HTML from message content.</summary>
public class RtfLinkTests
{
    // RTF source of what follows "\fldinst " in a field whose result is the word "click".
    public static TheoryData<string, string> Unsafe => new()
    {
        { "javascript", """HYPERLINK "javascript:alert(1)" """ },
        { "vbscript", """HYPERLINK "vbscript:msgbox(1)" """ },
        { "data", """HYPERLINK "data:text/html,<script>alert(1)</script>" """ },
        { "data image", """HYPERLINK "data:image/svg+xml;base64,PHN2Zy8+" """ },
        { "mixed case", """HYPERLINK "JaVaScRiPt:alert(1)" """ },
        { "upper data", """HYPERLINK "DATA:text/html,x" """ },
        { "unquoted", "HYPERLINK javascript:alert(1)" },
        { "leading spaces", """HYPERLINK "   javascript:alert(1)" """ },
        { "leading control", """HYPERLINK "\'01\'02javascript:alert(1)" """ },
        { "leading NUL", """HYPERLINK "\'00javascript:alert(1)" """ },
        { "leading tab byte", """HYPERLINK "\'09javascript:alert(1)" """ },
        { "leading tab word", """HYPERLINK "\tab javascript:alert(1)" """ },
        { "leading no-break space", """HYPERLINK "\~javascript:alert(1)" """ },
        { "leading BOM", """HYPERLINK "\u-257?javascript:alert(1)" """ },
        { "trailing space", """HYPERLINK "javascript:alert(1)   " """ },
        { "tab inside", """HYPERLINK "java\'09script:alert(1)" """ },
        { "LF inside", """HYPERLINK "java\'0ascript:alert(1)" """ },
        { "CR before colon", """HYPERLINK "javascript\'0d:alert(1)" """ },
        { "source line breaks", "HYPERLINK \"java\r\nscript:alert(1)\"" },
        { "control inside", """HYPERLINK "java\'01script:alert(1)" """ },
        { "DEL inside", """HYPERLINK "java\'7fscript:alert(1)" """ },
        { "U+FFFE inside", """HYPERLINK "java\u-2?script:alert(1)" """ },
        { "space inside", """HYPERLINK "java script:alert(1)" """ },
        { "soft hyphen inside", """HYPERLINK "java\'adscript:alert(1)" """ },
        { "hex escapes", """HYPERLINK "\'6a\'61\'76\'61\'73\'63\'72\'69\'70\'74\'3aalert(1)" """ },
        { "unicode escapes", """HYPERLINK "\u106?\u97?\u118?\u97?\u115?\u99?\u114?\u105?\u112?\u116?\u58?alert(1)" """ },
        { "unicode escapes uc0", """HYPERLINK "\uc0\u106\u97 vascript\u58 alert(1)" """ },
        { "surrogate pair", """HYPERLINK "\u-10187?\u-9177?avascript:alert(1)" """ },
        { "fullwidth letter", """HYPERLINK "\u-182?avascript:alert(1)" """ },
        { "long s", """HYPERLINK "vb\u383?cript:x" """ },
        { "percent in scheme", """HYPERLINK "%6Aavascript:alert(1)" """ },
        { "keyword in the field", """hyperlink "javascript:alert(1)" """ },
        { "no space after keyword", """HYPERLINK"javascript:alert(1)" """ },
        { "control word split", """HYPERLINK "java{\b script}:alert(1)" """ },
        { "nested group", """{HYPERLINK "javascript:alert(1)"}""" },
        { "switch o before", """HYPERLINK \\o "tip" "javascript:alert(1)" """ },
        { "switch t before", """HYPERLINK \\t "_blank" "javascript:alert(1)" """ },
        { "switch n m before", """HYPERLINK \\n \\m "javascript:alert(1)" """ },
        { "switch l after", """HYPERLINK "javascript:alert(1)//" \\l "a" """ },
        { "switch l before", """HYPERLINK \\l "a" "javascript:alert(1)//" """ },
        { "escaped quote", """HYPERLINK "javascript:alert(\\"x\\")" """ },
        { "file", """HYPERLINK "file:///C:/Windows/System32/calc.exe" """ },
        { "drive path", """HYPERLINK "C:\\\\x\\\\y.exe" """ },
        { "blob", """HYPERLINK "blob:https://a.example/1" """ },
        { "about", """HYPERLINK "about:blank" """ },
        { "view-source", """HYPERLINK "view-source:javascript:alert(1)" """ },
        { "other scheme", """HYPERLINK "ms-msdt:/id x" """ },
        { "cid", """HYPERLINK "cid:part@x" """ },
        { "UNC path", """HYPERLINK "\\\\\\\\host.example\\\\share\\\\a.exe" """ },
        { "network path", """HYPERLINK "//host.example/share" """ },
        { "slash backslash", """HYPERLINK "/\\\\host.example/share" """ },
        { "backslash slash", """HYPERLINK "\\\\/host.example/share" """ },
        { "tab between slashes", """HYPERLINK " /\'09/host.example/share" """ },
        { "network path with anchor", """HYPERLINK "//host.example/x" \\l "a" """ },
    };

    // Spellings a browser reads as a relative reference, not as a scheme: they may stay links, and must stay inert.
    public static TheoryData<string, string> Inert => new()
    {
        { "numeric entity", """HYPERLINK "&#106;avascript:alert(1)" """ },
        { "named entity colon", """HYPERLINK "javascript&colon;alert(1)" """ },
        { "percent colon", """HYPERLINK "javascript%3Aalert(1)" """ },
        { "fullwidth colon", """HYPERLINK "javascript\u-230?alert(1)" """ },
        { "leading slash", """HYPERLINK "/javascript:alert(1)" """ },
        { "leading backslash", """HYPERLINK "\\\\javascript:alert(1)" """ },
        { "fragment", """HYPERLINK \\l "javascript:alert(1)" """ },
        { "quote breakout", """HYPERLINK "https://a.example/\\"><script>alert(1)</script>" """ },
    };

    public static TheoryData<string, string> Safe => new()
    {
        { """HYPERLINK "https://example.com/a?b=1&c=2" """, "https://example.com/a?b=1&c=2" },
        { """HYPERLINK "HTTP://Example.com/A" """, "HTTP://Example.com/A" },
        { """HYPERLINK "mailto:ada@example.com" """, "mailto:ada@example.com" },
        { """HYPERLINK "tel:+15550100" """, "tel:+15550100" },
        { """HYPERLINK "ftp://example.com/f" """, "ftp://example.com/f" },
        { """HYPERLINK "  https://example.com/  " """, "https://example.com/" },
        { """HYPERLINK "https://example.com/x" \\l "frag" """, "https://example.com/x#frag" },
        { """HYPERLINK \\l "section1" """, "#section1" },
        { """HYPERLINK "..\\\\docs\\\\a b.doc" """, """..\docs\a b.doc""" },
        { """HYPERLINK "page.html#a:b" """, "page.html#a:b" },
        { """HYPERLINK "https://example.com/caf\u233?" """, "https://example.com/caf\u00e9" },
        { """HYPERLINK "\u104?ttps://example.com/" """, "https://example.com/" },
    };

    private static byte[] Rtf(string instruction) =>
        Encoding.Latin1.GetBytes("{\\rtf1\\ansi\\ansicpg1252 {\\fonttbl{\\f0 Arial;}}\\pard {\\field{\\*\\fldinst " + instruction + "}{\\fldrslt click}}\\par}");

    private static MapiMailItem Item(byte[] rtf)
    {
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.RtfCompressed, MapiType.Binary), RtfCompressor.Compress(rtf)));
        return new MapiMailItem(m, default);
    }

    // Every HTML that OneMail writes from a message with the given RTF body, by path.
    private static IEnumerable<(string Path, string Html)> HtmlPaths(byte[] rtf)
    {
        yield return ("converter", RtfHtmlConverter.Convert(rtf).Html);
        MapiMailItem item = Item(rtf);
        yield return ("item body", item.HtmlBody!.ReadText());
        yield return ("best body", BodySelector.GetHtml(item)!.ReadText());
        yield return ("display", item.ToDisplayHtml().Html);
        yield return ("render input", MessageRenderer.BuildDocument(item, null, out _));
        foreach ((string path, ComposedMessage c) in new[] { ("reply", item.CreateReply()), ("forward", item.CreateForward()) })
        {
            IMailItem parsed = Mail.Parse(c.Message.ToArray());
            yield return (path, parsed.HtmlBody!.ReadText());
        }
    }

    // The links of an HTML text as a browser reads them: the attribute after entity decoding, then the URL parser's scheme rule.
    private static List<string> Links(string html)
    {
        var links = new List<string>();
        foreach (Node el in Document.Parse(html).DocumentElement.DescendantElements)
        {
            foreach (Attr a in el.Attributes)
            {
                if (a.LocalName == "href")
                {
                    links.Add(a.Value.ToString());
                }
            }
        }

        return links;
    }

    private static string? BrowserScheme(string url)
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

    private static void AssertNoActiveLink(string path, string html)
    {
        foreach (string link in Links(html))
        {
            Assert.True(BrowserScheme(link) is null or "http" or "https" or "mailto" or "tel" or "ftp", path + ": " + link);
        }

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Unsafe))]
    public void UnsafeTargetsAreNotLinksOnAnyPath(string name, string instruction)
    {
        byte[] rtf = Rtf(instruction);
        foreach ((string path, string html) in HtmlPaths(rtf))
        {
            Assert.True(html.Contains("click", StringComparison.Ordinal) || path is "reply" or "forward", name + " lost its text: " + path);
            Assert.True(Links(html).Count == 0, name + " is a link: " + path);
        }

        RtfHtmlResult r = RtfHtmlConverter.Convert(rtf);
        Assert.Equal("click\r\n", r.Text);
        Assert.Equal("click\r\n", Item(rtf).TextBody!.ReadText());
    }

    [Theory]
    [MemberData(nameof(Inert))]
    public void SpellingsBrowsersDoNotReadAsASchemeStayInert(string name, string instruction)
    {
        foreach ((string path, string html) in HtmlPaths(Rtf(instruction)))
        {
            AssertNoActiveLink(name + ", " + path, html);
        }
    }

    [Theory]
    [MemberData(nameof(Safe))]
    public void SafeTargetsAreStillLinks(string instruction, string expected)
    {
        RtfHtmlResult r = RtfHtmlConverter.Convert(Rtf(instruction));
        Assert.Equal(expected, Assert.Single(Links(r.Html)));
        Assert.Empty(r.Defects);
    }

    [Fact]
    public void ARefusedTargetIsADefectAndAnInnerFieldKeepsTheOuterLink()
    {
        RtfHtmlResult r = RtfHtmlConverter.Convert(Rtf("""HYPERLINK "javascript:x" """));
        Assert.Equal(RtfDefectKind.UnsafeLinkTarget, Assert.Single(r.Defects).Kind);

        RtfHtmlResult nested = RtfHtmlConverter.Convert(Encoding.Latin1.GetBytes(
            """{\rtf1\ansi\pard {\field{\*\fldinst HYPERLINK "https://a.example/"}{\fldrslt one {\field{\*\fldinst HYPERLINK "javascript:x"}{\fldrslt two}}}}\par}"""));
        Assert.Equal(["https://a.example/"], Links(nested.Html));
    }

    [Fact]
    public void AnRtfBodyThatIsNotAnEncapsulationIsCarriedAsRtfInMime()
    {
        var item = Item(Rtf("""HYPERLINK "javascript:alert(1)" """));
        MimeEntity mime = new MapiToMimeConverter().Convert(item.Message).Value;
        Assert.Equal("text/rtf", mime.MediaType);
    }

    public static TheoryData<string> UnsafeUrls => new()
    {
        "javascript:alert(1)", "JaVaScRiPt:alert(1)", " \u0001javascript:alert(1)", "java\tscript:alert(1)", "java\r\nscript:alert(1)",
        "java\u0000script:alert(1)", "vbscript:x", "data:text/html,<script>alert(1)</script>", "file:///etc/passwd", "&#106;avascript:alert(1)",
        "javascript&colon;alert(1)", "\uFF4Aavascript:alert(1)", "%6Aavascript:alert(1)",
    };

    [Theory]
    [MemberData(nameof(UnsafeUrls))]
    public void OtherWritersOfLinksRefuseTheSame(string url)
    {
        // Plain text turned into HTML, for conversions and for display.
        string text = "see " + url + " here";
        AssertNoActiveLink("text to HTML", TextToHtml.Convert(text).Text);
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.Body, MapiType.UnicodeString), Encoding.Unicode.GetBytes(text)));
        AssertNoActiveLink("plain text display", new MapiMailItem(m, default).ToDisplayHtml().Html);

        // The URL property of an event, on the calendar card.
        string ics = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:u\r\nDTSTART:20260101T000000Z\r\nURL:" + url.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        CalendarCard card = CalendarCard.Create(new IcsComponent(ContentDocument.Parse(ics).Components.First()))!;
        AssertNoActiveLink("calendar card", card.ToHtml());

        // A link in an HTML body, through the sanitiser.
        AssertNoActiveLink("sanitiser", HtmlSanitizer.Sanitize("<a href=\"" + url + "\">click</a>").Html);
    }

    // The RTF namespace has its own copy of the clean-up so that it stands alone; the two must agree.
    [Fact]
    public void TheRuleAgreesWithTheSanitiser()
    {
        string[] pieces = ["javascript", "JAVASCRIPT", "data", "vbscript", "http", "https", "mailto", "tel", "ftp", "file", "cid", "x", "", ":", "//", "/", "\\", "?", "#", " ", "\t", "\n", "\u0001", "\u007F", "\u00A0", "\u2028", "%3A", "&colon;", "\uFF1A", "1", "+", "host"];
        var random = new Random(1);
        for (int n = 0; n < 50_000; n++)
        {
            string url = string.Concat(Enumerable.Range(0, random.Next(1, 7)).Select(_ => pieces[random.Next(pieces.Length)]));
            AssertAgrees(url);
        }
    }

    internal static void AssertAgrees(string url)
    {
        string? mine = RtfLinkRule.Accept(url);
        string? theirs = SanitizerContext.NormalizeUrl(url);
        UrlForm form = theirs is null ? UrlForm.Invalid : SanitizerContext.Classify(theirs, out _);

        // The sanitiser writes a network-path reference as https; this HTML has no such step, so it is not a link.
        if (form == UrlForm.ProtocolRelative)
        {
            Assert.Null(mine);
        }

        // Whatever else the sanitiser keeps as a link is a link here too, written the same.
        if (form is UrlForm.Http or UrlForm.Mailto or UrlForm.Tel or UrlForm.Fragment or UrlForm.Relative)
        {
            Assert.Equal(theirs, mine);
        }

        // Beyond that only ftp, and http without a host, which cannot run anything.
        if (mine is not null)
        {
            Assert.Equal(theirs, mine);
            Assert.True(BrowserScheme(mine) is null or "http" or "https" or "mailto" or "tel" or "ftp", mine);
        }
    }
}
