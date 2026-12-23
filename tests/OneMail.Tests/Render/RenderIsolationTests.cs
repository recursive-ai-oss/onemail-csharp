using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using OneRender.Image;
using OneRender.Pdf;
using RecursiveAI.OneMail.Display;
using RecursiveAI.OneMail.Render;

namespace RecursiveAI.OneMail.Tests.Render;

/// <summary>The message body is drawn in its own band: what OneMail writes above and below it looks the same whatever the body holds.</summary>
public partial class RenderIsolationTests
{
    private static CancellationToken T => TestContext.Current.CancellationToken;

    private static IMailItem Msg(string body) => Mail.Parse(Encoding.UTF8.GetBytes(
        ("From: a@example.com\nTo: b@example.com\nSubject: Header line\nDate: Mon, 14 May 2001 23:39:00 +0200\nMIME-Version: 1.0\n"
        + "Content-Type: multipart/mixed; boundary=m\n\n--m\nContent-Type: text/html; charset=utf-8\n\n" + body
        + "\n--m\nContent-Type: application/pdf\nContent-Disposition: attachment; filename=report.pdf\n\nAAAA\n--m--\n").Replace("\n", "\r\n", StringComparison.Ordinal)));

    private static async Task<List<RgbaImage>> Png(string body)
    {
        var pages = new List<MemoryStream>();
        await Msg(body).ToPngAsync(_ => { var s = new MemoryStream(); pages.Add(s); return s; }, null, T);
        return [.. pages.Select(p => ColorGlyphBitmaps.Decode(p.ToArray())!)];
    }

    private static ReadOnlySpan<byte> Row(RgbaImage image, int y) => image.Pixels.AsSpan(y * image.Width * 4, image.Width * 4);

    // The rows that are a rule across the page: the header's lower border, then the attachment list's upper one.
    private static List<int> Rules(RgbaImage image)
    {
        var rows = new List<int>();
        for (int y = 0; y < image.Height; y++)
        {
            int i = ((y * image.Width) + (image.Width / 2)) * 4;
            if (image.Pixels[i] == 204 && image.Pixels[i + 1] == 204 && Row(image, y).Slice(100 * 4, 4).SequenceEqual(image.Pixels.AsSpan(i, 4)))
            {
                rows.Add(y);
            }
        }

        return rows;
    }

    [Theory]
    [InlineData("<div style=\"margin-top:-135px;height:135px;background:red\">other</div>")]
    [InlineData("<div style=\"margin-top:calc(0px - 100000px);height:100000px;background:red\">other</div>")]
    [InlineData("<div style=\"box-shadow:0 0 0 5000px red;text-shadow:0 -130px 0 red\">other</div>")]
    [InlineData("<div style=\"outline:5000px solid red\">other</div>")]
    [InlineData("<div style=\"font-size:900px;line-height:0.05;color:red\">WW</div>")]
    [InlineData("<style>div{margin-top:-90px!important}</style><div style=\"background:red;height:60px\">other</div>")]
    [InlineData("<body style=\"margin-top:-135px\" bgcolor=red><div style=\"height:200px\">other</div></body>")]
    [InlineData("<div style=\"height:0\">one<br>two<br>three<br>four<br>five</div>")]
    [InlineData("<div style=\"float:left;margin-bottom:-400px\">one<br>two<br>three<br>four<br>five</div>")]
    public async Task HeaderAndAttachmentListDoNotDependOnTheBody(string body)
    {
        RgbaImage plain = (await Png("<p>x</p>"))[0];
        List<RgbaImage> pages = await Png(body);
        int header = Rules(plain)[0] + 1;
        for (int y = 0; y < header; y++)
        {
            Assert.True(Row(plain, y).SequenceEqual(Row(pages[0], y)), "header row " + y);
        }

        // The list is the last thing drawn: the same rows, wherever the body ends.
        static List<int> Inked(RgbaImage image, int from) =>
            [.. Enumerable.Range(from, image.Height - from).Where(y => Row(image, y).IndexOfAnyExcept((byte)255) >= 0)];
        List<int> list = Inked(plain, Rules(plain)[^1] + 2);
        RgbaImage last = pages[^1];
        List<int> drawn = Inked(last, 0);
        Assert.True(drawn.Count >= list.Count);
        int Count(RgbaImage image, List<int> rows) => rows.Sum(y => { int n = 0; foreach (byte b in Row(image, y)) { n += b < 160 ? 1 : 0; } return n; });
        int expected = Count(plain, list), actual = Count(last, [.. drawn.TakeLast(list.Count)]);
        // The list may land on a fraction of a pixel, which moves a little anti-aliasing from one row to the next.
        Assert.InRange(actual, expected * 0.8, expected * 1.2);
    }

    [Fact]
    public async Task ALinkPulledTowardsTheHeaderIsClickableOnlyInsideTheBodysBand()
    {
        const string Body = "<div style=\"margin-top:-60px\"><a href=\"https://pulled.example/\" style=\"font-size:80px\">CLICKME</a></div>";
        double top = (await Link(Body))[3];
        int header = Rules((await Png("<p>x</p>"))[0])[0];
        // A4 is 841.89 points high and a CSS px is 0.75 points.
        Assert.InRange(top, 0, 841.89 - (header * 0.75) + 0.5);
    }

    // The line box overlaps the body's area while the baseline lies above it, where only text extraction would find the words.
    [Theory]
    [InlineData(-62)]
    [InlineData(-70)]
    public async Task TextWithItsBaselineAboveTheBodysBandIsNotInTheFile(int margin)
    {
        string body = "<div style=\"font-size:100px;line-height:20px;margin-top:" + margin + "px\">mmmmm</div><p style=\"margin-top:80px\">kept</p>";
        string file = await Pdf(body, new RenderOptions { Tagged = false });
        // Untagged, each word drawn is one show operator; only the header's, the list's and the body's own remain.
        Assert.Equal(Shown().Count(await Pdf("<p>kept</p>", new RenderOptions { Tagged = false })), Shown().Count(file));
    }

    [Fact]
    public async Task RenderedBodyDoesNotPaintOverTheHeader()
    {
        const string Head = "From: a@example.com\nTo: b@example.com\nSubject: Header line\nContent-Type: text/html; charset=utf-8\n\n";
        const string Box = "<div style=\"margin-top:-135px;height:135px;width:600px;opacity:0.999;background:white\">";
        async Task<byte[]> Png(string body)
        {
            var page = new MemoryStream();
            await Mail.Parse(Encoding.UTF8.GetBytes((Head + body).Replace("\n", "\r\n", StringComparison.Ordinal))).ToPngAsync(_ => page, null, T);
            return page.ToArray();
        }

        Assert.Equal(await Png(Box + "</div>"), await Png(Box + "other words</div>"));
    }

    private static async Task<double[]> Link(string body)
    {
        Match rect = Rect().Match(await Pdf(body, null));
        Assert.True(rect.Success);
        return [.. rect.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture))];
    }

    // The file followed by its streams inflated.
    private static async Task<string> Pdf(string body, RenderOptions? options)
    {
        using var pdf = new MemoryStream();
        await Msg(body).ToPdfAsync(pdf, options, T);
        byte[] file = pdf.ToArray();
        // Latin-1 keeps one character per byte, so match offsets are byte offsets.
        var text = new StringBuilder(Encoding.Latin1.GetString(file));
        foreach (Match m in Stream().Matches(text.ToString()))
        {
            try
            {
                using var z = new ZLibStream(new MemoryStream(file, m.Groups[1].Index, m.Groups[1].Length), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                z.CopyTo(plain);
                text.Append(Encoding.Latin1.GetString(plain.ToArray()));
            }
            catch (InvalidDataException)
            {
            }
        }

        return text.ToString();
    }

    [GeneratedRegex(@"T[jJ](?![A-Za-z])")]
    private static partial Regex Shown();

    [GeneratedRegex("stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline)]
    private static partial Regex Stream();

    [GeneratedRegex(@"/Rect ?\[([^\]]*)\]")]
    private static partial Regex Rect();

    [Theory]
    [InlineData(PdfProfile.None)]
    [InlineData(PdfProfile.PdfA2aAndUA1)]
    public async Task ALongMessageWithAHeaderAndAListPaginatesAndMeetsTheProfile(PdfProfile profile)
    {
        string body = "<h1>Title</h1>" + string.Concat(Enumerable.Range(0, 100).Select(i => "<p>line " + i + "</p>")) + "<p><a href=\"https://ok.example/\">ok</a></p>";
        using var pdf = new MemoryStream();
        RenderResult r = await Msg(body).ToPdfAsync(pdf, new RenderOptions { Profile = profile }, T);
        Assert.InRange(r.PageCount, 3, 6);
    }

    [Fact]
    public void TheDisplayResultSaysWhereTheBodyIs()
    {
        DisplayResult d = Msg("<p>the body</p>").ToDisplayHtml();
        string body = d.Html[d.BodyRange];
        Assert.Equal(d.Body!.Html, body);
        Assert.Contains("omx-header", d.Html[..d.BodyRange.Start], StringComparison.Ordinal);
        Assert.Contains("report.pdf", d.Html[d.BodyRange.End..], StringComparison.Ordinal);
    }
}
