using System.Diagnostics;
using System.Text;
using RecursiveAI.OneHtml;
using RecursiveAI.OneHtml.Dom;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Tests.Display;

/// <summary>
/// Everything a message contains is inside <c>omx</c>, inside <c>omx-box</c>, when the output is parsed: on its own, and written into the
/// block containers of a page.
/// </summary>
public class WrapperShapeTests
{
    // Where a page might put the markup. The element marked data-h holds it.
    private static readonly (string Before, string After)[] Hosts =
    [
        ("<div data-h>", "</div>"),
        ("<ul><li data-h>", "</li></ul>"),
        ("<dl><dt data-h>", "</dt></dl>"),
        ("<dl><dd data-h>", "</dd></dl>"),
        ("<ol><li><div><p></p><address data-h>", "</address></div></li></ol>"),
        ("<table><tbody><tr><td data-h>", "</td></tr></tbody></table>"),
        ("<table><caption data-h>", "</caption></table>"),
        ("<h1 data-h>", "</h1>"),
        ("<form data-h>", "</form>"),
    ];

    private static IEnumerable<Node> Elements(Node n)
    {
        for (Node c = n.FirstChild; !c.IsNull; c = c.NextSibling)
        {
            if (c.IsElement)
            {
                yield return c;
            }
        }
    }

    private static Node Host(Document doc)
    {
        Node found = default;
        foreach (Node n in doc.Root.Descendants)
        {
            if (n.IsElement && n.GetAttribute("data-h") is not null)
            {
                found = n;
                break;
            }
        }

        return found;
    }

    private static void AssertNothingButStyleBefore(Node parent, string wrapperClass, Action<Node> wrapper)
    {
        bool seen = false;
        for (Node c = parent.FirstChild; !c.IsNull; c = c.NextSibling)
        {
            Assert.True(c.IsElement, "text beside the wrapper");
            if (c.LocalName == "wbr" && c.GetAttribute("id") == "end")
            {
                Assert.True(seen, "no wrapper");
                Assert.True(c.NextSibling.IsNull, "unexpected sibling after the marker");
                return;
            }

            if (c.LocalName == "style" && !seen)
            {
                continue;
            }

            Assert.False(seen, "unexpected sibling: " + c.LocalName);
            Assert.Equal(wrapperClass, c.GetAttribute("class"));
            seen = true;
            wrapper(c);
        }

        Assert.Fail("the marker after the wrapper is not beside it");
    }

    private static void AssertBox(Node box)
    {
        Node inner = Assert.Single(Elements(box));
        Assert.True(inner.GetAttribute("class") is "omx" or "omx omx-text", "not the inner wrapper: " + inner.LocalName);
        Assert.True(inner.PreviousSibling.IsNull && inner.NextSibling.IsNull, "text in the box");
    }

    private static void AssertContained(string output, string wrapperClass = "omx-box", Action<Node>? wrapper = null)
    {
        foreach ((string before, string after) in Hosts)
        {
            Document doc = Document.Parse("<!DOCTYPE html><body>" + before + output + "<wbr id=end>" + after);
            Node host = Host(doc);
            Assert.False(host.IsNull);
            try
            {
                AssertNothingButStyleBefore(host, wrapperClass, wrapper ?? AssertBox);
            }
            catch (Exception e)
            {
                Assert.Fail($"in {before}: {e.Message}\n{output}");
            }
        }
    }

    private static void AssertDisplayContained(string output) => AssertContained(output, "omx-display", display =>
    {
        foreach (Node c in Elements(display))
        {
            Assert.True(c.LocalName == "style" || c.GetAttribute("class") is "omx-status" or "omx-header" or "omx-card" or "omx-body" or "omx-attachments",
                "unexpected child: " + c.LocalName);
            if (c.GetAttribute("class") == "omx-body")
            {
                Node box = Assert.Single(Elements(c), e => e.LocalName != "style");
                Assert.Equal("omx-box", box.GetAttribute("class"));
                AssertBox(box);
            }
        }

        for (Node c = display.FirstChild; !c.IsNull; c = c.NextSibling)
        {
            Assert.True(c.IsElement, "text beside the wrapper");
        }
    });

    private static string Sanitize(string html)
    {
        SanitizedHtml r = HtmlSanitizer.Sanitize(html);
        Assert.DoesNotContain(r.Changes, c => c.Detail.StartsWith("internal", StringComparison.Ordinal));
        return r.Html;
    }

    private const string Tail = "<div style=\"margin-top:-9999px;height:99999px;background:red\">after</div>";

    private static string Nested(int levels)
    {
        string s = "<li></li>";
        for (int i = 0; i < levels; i++)
        {
            s = "<fieldset><div>" + s + "</div></fieldset>";
        }

        return "<li>" + s + "</li>" + Tail;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(40)]
    public void ListItemsAroundUnwrappedElementsKeepTheirText(int levels)
    {
        string output = Sanitize(Nested(levels));
        AssertContained(output);
        Assert.Contains(">after</div>", output, StringComparison.Ordinal);
        Assert.DoesNotContain("unstable", output, StringComparison.Ordinal);
        Assert.Contains("<div", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<li>one</li><li>two</li>")]
    [InlineData("<dt>term</dt><dd>meaning</dd>")]
    [InlineData("<div><p><span><li>item</li></span></p></div>")]
    [InlineData("<address><b><dd>item</dd></b></address>")]
    [InlineData("<font><li>one<li>two</font>three")]
    public void ItemsWithNoListTakeASectionWrapper(string html)
    {
        string output = Sanitize(html);
        AssertContained(output);
        Assert.Contains("<section class=\"omx\"", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<ul><li>one</li></ul>")]
    [InlineData("<blockquote><li>one</li></blockquote>")]
    [InlineData("<table><tr><td><dd>one</dd></td></tr></table>")]
    [InlineData("<p>text</p>")]
    public void TheInnerWrapperStaysADivOtherwise(string html) =>
        Assert.Contains("<div class=\"omx\">", Sanitize(html), StringComparison.Ordinal);

    // Each removed or repaired element here changes how what follows it is parsed.
    [Theory]
    [InlineData("<p><button><div>a</div></button></p>b")]
    [InlineData("<p><button><p>a</p></button></p>b")]
    [InlineData("<li><button><li>a</li></button></li>b")]
    [InlineData("<dd><fieldset><dt>a</dt></fieldset></dd>b")]
    [InlineData("<h1><button><h2>a</h2></button></h1>b")]
    [InlineData("<h1><fieldset><div><h2></h2></div></fieldset></h1>b")]
    [InlineData("<a href=https://a.example><button><a href=https://b.example>a</a></button></a>b")]
    [InlineData("<nobr><fieldset><nobr>a</nobr></fieldset></nobr>b")]
    [InlineData("<form><table></form><form><tr><td>a</td></tr></table></form>b")]
    [InlineData("<table><form><tr><td><fieldset></td></tr></form></table>b")]
    [InlineData("<select><option><table><tr><td></select>a</div></div>b")]
    [InlineData("<b><i><fieldset><div></b>a</i></div></fieldset>b")]
    [InlineData("<a><table><a></table><p><a><div><a>a")]
    [InlineData("<svg><foreignObject><li></svg></div></div>a")]
    [InlineData("<math><mtext><table><mglyph><style></div></div>a")]
    [InlineData("<template></div></div></template><li><template><li></template>a")]
    [InlineData("<ruby><div><button><rt></button></div></ruby></div></div>a")]
    [InlineData("<marquee></li></div></div></marquee>a")]
    [InlineData("<object><li></object></li></div></div>a")]
    [InlineData("</div></div></section></li></body></html>a")]
    [InlineData("<p><table><tr><td>a</td></tr></table></p>b")]
    [InlineData("<li><table></li></table></li>b")]
    public void RemovedAndRepairedElementsKeepTheWrapperShape(string html)
    {
        AssertContained(Sanitize(html));
        AssertContained(Sanitize("<li>" + html + "</li>" + Tail));
    }

    [Fact]
    public void LimitsKeepTheWrapperShape()
    {
        string html = string.Concat(Enumerable.Repeat("<li><fieldset><div>", 200)) + Tail;
        foreach (int limit in (int[])[1, 2, 3, 5, 8, 13, 40])
        {
            AssertContained(HtmlSanitizer.Sanitize(html, new SanitizerOptions { MaxDepth = limit }).Html);
            AssertContained(HtmlSanitizer.Sanitize(html, new SanitizerOptions { MaxNodes = limit }).Html);
            AssertContained(HtmlSanitizer.Sanitize(html, new SanitizerOptions { MaxInputLength = limit * 7 }).Html);
        }
    }

    [Theory]
    [InlineData("bgcolor=\"rgb(;position:fixed)\"")]
    [InlineData("text=\"rgb(;position:fixed)\"")]
    public void TheStyleOfTheInnerWrapperIsReadBackToo(string attribute) =>
        Assert.DoesNotContain("position:fixed", Sanitize("<body " + attribute + ">a"), StringComparison.Ordinal);

    private static readonly string[] Tags =
    [
        "a", "address", "applet", "article", "b", "blockquote", "body", "br", "button", "caption", "center", "col", "colgroup", "dd", "details",
        "dir", "div", "dl", "dt", "em", "fieldset", "figure", "font", "footer", "form", "frameset", "h1", "h2", "h3", "head", "header", "hr", "html",
        "i", "iframe", "image", "img", "input", "label", "legend", "li", "listing", "main", "marquee", "math", "menu", "mi", "mtext", "nav",
        "nobr", "noscript", "object", "ol", "optgroup", "option", "p", "plaintext", "pre", "rb", "rp", "rt", "rtc", "ruby", "section", "select",
        "span", "strong", "style", "summary", "svg", "table", "tbody", "td", "template", "textarea", "tfoot", "th", "thead", "tr", "u", "ul",
        "x-unknown", "foreignobject", "annotation-xml", "keygen", "textpath",
    ];

    // A few structural tags take most of the draws, so that they meet each other often.
    private static readonly string[] Common = ["li", "dd", "dt", "div", "p", "fieldset", "button", "form", "table", "tr", "td", "a", "h1", "h2", "ul"];

    private static string Generate(Random random)
    {
        StringBuilder sb = new();
        List<string> open = [];
        int tokens = random.Next(2, 60);
        for (int i = 0; i < tokens; i++)
        {
            string tag = random.Next(2) == 0 ? Common[random.Next(Common.Length)] : Tags[random.Next(Tags.Length)];
            switch (random.Next(10))
            {
                case < 6:
                    sb.Append('<').Append(tag).Append('>');
                    open.Add(tag);
                    break;
                case < 8 when open.Count > 0:
                    sb.Append("</").Append(open[^1]).Append('>');
                    open.RemoveAt(open.Count - 1);
                    break;
                case 8:
                    sb.Append("</").Append(tag).Append('>');
                    break;
                default:
                    sb.Append('t').Append(i);
                    break;
            }
        }

        return sb.ToString();
    }

    [Fact]
    public void RandomNestingKeepsTheWrapperShape()
    {
        Stopwatch clock = Stopwatch.StartNew();
        Random random = new(89);
        int done = 0;
        int text = 0;
        for (; done < 6000 && clock.Elapsed < TimeSpan.FromSeconds(30); done++)
        {
            string html = Generate(random);
            SanitizedHtml r = HtmlSanitizer.Sanitize(html);
            AssertContained(r.Html);
            text += r.Changes.Any(c => c.Detail.StartsWith("unstable", StringComparison.Ordinal)) ? 1 : 0;
        }

        Assert.True(done > 100);
        // The text-only result is contained too, but should be rare.
        Assert.True(text * 100 <= done, $"{text} of {done} fell back to text");
    }

    private static string Display(string contentType, string body)
    {
        string raw = "Subject: </div></div><li>\r\nFrom: \"<li>\" <a@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n"
            + "--b\r\nContent-Type: " + contentType + "; charset=utf-8\r\n\r\n" + body
            + "\r\n--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"</li></ul></div>.bin\"\r\n\r\nx\r\n--b--\r\n";
        return Mail.Parse(Encoding.UTF8.GetBytes(raw)).ToDisplayHtml().Html;
    }

    [Fact]
    public void TheDisplayViewKeepsItsShape()
    {
        AssertDisplayContained(Display("text/html", Nested(3)));
        AssertDisplayContained(Display("text/plain", "> > </div></div><li>\r\nhttps://a.example/</a></div>\r\n"));
        Stopwatch clock = Stopwatch.StartNew();
        Random random = new(1890);
        for (int i = 0; i < 1000 && clock.Elapsed < TimeSpan.FromSeconds(10); i++)
        {
            AssertDisplayContained(Display("text/html", Generate(random)));
        }
    }
}
