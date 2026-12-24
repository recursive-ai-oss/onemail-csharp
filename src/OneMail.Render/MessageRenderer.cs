using System.Text;
using OneRender;
using OneRender.Image;
using OneRender.Layout;
using OneRender.Painting;
using OneRender.Pdf;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Render;

/// <summary>
/// Renders a message to PDF or PNG pages: the display HTML of the item (<see cref="MailItemDisplayExtensions.ToDisplayHtml"/>) is laid out by
/// OneRender, with the message body in a document and a band of the page of its own, apart from the header and the attachment list. Nothing is fetched from the network: the engine is given a resource loader that decodes
/// <c>data:</c> URIs and otherwise asks only <see cref="RenderOptions.Resources"/>.
/// </summary>
public static class MessageRenderer
{
    private const long MaxDataUriBytes = 64_000_000;

    /// <summary>
    /// The display HTML of an item as one document, with the item's subject as title. <see cref="ToPdfAsync"/> and <see cref="ToPngAsync"/> do
    /// not lay out this document: they lay out the message body apart from the header and the attachment list, so that the body cannot paint
    /// over them. In one document it can: a host that prints this string, or renders it as paged output, lifts the box that holds the message in.
    /// </summary>
    /// <param name="item">Any item from the shared view.</param>
    /// <param name="options">Null for the defaults.</param>
    /// <param name="display">The display layer's result, which carries the sanitiser's report.</param>
    /// <returns>A complete HTML document.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> is null.</exception>
    public static string BuildDocument(IMailItem item, RenderOptions? options, out DisplayResult display)
    {
        ArgumentNullException.ThrowIfNull(item);
        options ??= RenderOptions.Default;
        DisplayOptions effective = Effective(options);
        display = item.ToDisplayHtml(effective);
        var sb = new StringBuilder(display.Html.Length + 512);
        sb.Append(Start(item, options)).Append("body{margin:0;font-family:sans-serif;font-size:14px;line-height:1.4;color:#000}"
            // The display layer clips the message to its box so it cannot cover what is around it. A box with paint containment or hidden
            // overflow is not broken across pages (its later pages come out blank), so printing clips it with overflow:clip, which is; flow-root keeps the message's margins
            // inside the box, as paint containment did. An engine without overflow:clip keeps the
            // declaration before it, so it loses the clip in print rather than the later pages.
            + "@media print{.omx-box{display:flow-root!important;position:static!important;overflow:visible!important;overflow:clip!important;contain:none!important;isolation:auto!important}}</style></head><body>")
            .Append(display.Html).Append("</body></html>");
        return sb.ToString();
    }

    private static DisplayOptions Effective(RenderOptions options)
    {
        DisplayOptions d = options.Display;
        return new DisplayOptions
        {
            Sanitizer = d.Sanitizer,
            IncludeHeader = options.IncludeHeader,
            IncludeAttachmentList = options.IncludeAttachmentList,
            PreferText = d.PreferText,
            ReferenceForm = d.ReferenceForm,
            AttachmentUrl = d.AttachmentUrl,
            MaxInlineImageBytes = d.MaxInlineImageBytes,
            MaxInlineTotalBytes = d.MaxInlineTotalBytes,
            CalendarCard = d.CalendarCard,
            StatusBanner = d.StatusBanner,
        };
    }

    /// <summary>Renders the item to a tagged PDF written to <paramref name="output"/>. The stream is left open.</summary>
    /// <param name="item">Any item from the shared view.</param>
    /// <param name="output">Where the file goes; written sequentially.</param>
    /// <param name="options">Null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the render; the output is then incomplete.</param>
    /// <returns>The page count, the display result and what was left out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page or an option is out of range.</exception>
    /// <exception cref="MailRenderException">A page or time limit was reached, or OneRender refused the document.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static Task<RenderResult> ToPdfAsync(IMailItem item, Stream output, RenderOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(output);
        RenderOptions o = options ?? RenderOptions.Default;
        Validate(o);
        // The engine is synchronous and CPU-bound; running it on the pool keeps the caller's context free.
        return Task.Run(() => ToPdf(item, output, o, cancellationToken), cancellationToken);
    }

    /// <summary>Renders the item to PNG pages, asking <paramref name="openPage"/> for the stream of each page just before it is written.</summary>
    /// <param name="item">Any item from the shared view.</param>
    /// <param name="openPage">Given the 1-based page number, returns the stream that page goes to. It is left open.</param>
    /// <param name="options">Null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the render between pages and inside the engine.</param>
    /// <returns>The page count, the display result and what was left out.</returns>
    /// <remarks>
    /// A page is one viewport-high strip of the laid-out message at the page width, with the page margins around the text on the sides and
    /// at the top of the first page and the bottom of the last; unlike a PDF, a strip can cut through a line of text.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> or <paramref name="openPage"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page or an option is out of range.</exception>
    /// <exception cref="MailRenderException">The time limit was reached or OneRender refused the document.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static Task<RenderResult> ToPngAsync(IMailItem item, Func<int, Stream> openPage, RenderOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(openPage);
        RenderOptions o = options ?? RenderOptions.Default;
        Validate(o);
        return Task.Run(() => ToPng(item, openPage, o, cancellationToken), cancellationToken);
    }

    private static void Validate(RenderOptions o)
    {
        o.Page.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(o.Scale, 0.25);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(o.Scale, 8);
        // One PNG page is held as RGBA pixels, then encoded; 40 million pixels (160 MB) is five times an A4 page at 4x.
        if (o.Page.Width * o.Page.Height * o.Scale * o.Scale > 40_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(o), "A PNG page may have at most 40 million pixels (page size times scale squared).");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(o.FirstPage, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(o.LastPage);
        ArgumentOutOfRangeException.ThrowIfLessThan(o.MaxPdfPages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(o.MaxPngPages, 1);
    }

    private static RenderResult ToPdf(IMailItem item, Stream output, RenderOptions o, CancellationToken ct)
    {
        MessageParts parts = Parts(item, o, out DisplayResult display, out _);
        var loader = new Loader(o.Resources);
        var images = new ImageStore(loader.Load);
        using CancellationTokenSource? timer = Timer(o, ct, out CancellationToken token);
        string title = DisplayText.Clean(item.Subject).Trim();
        var pdf = new PdfOutputOptions
        {
            Title = string.IsNullOrEmpty(title) ? null : title,
            Language = o.Language,
            Tagged = o.Tagged,
            Profile = o.Profile,
            LeaveOpen = true,
            MaxPages = o.MaxPdfPages,
        };
        try
        {
            (int pages, List<Diagnostic> diagnostics) = PdfPages.Write(parts, output, o.Page, pdf, images, o.Fonts ?? FontProviders.ForCurrentThread(), loader.Load, token);
            return Finish(pages, pages, display, diagnostics, loader, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TimeLimit(o);
        }
        catch (PdfRenderException ex)
        {
            throw new MailRenderException(
                ex.Message.Contains("pages", StringComparison.Ordinal) ? RenderFailure.PageLimit : RenderFailure.Engine, ex.Message, ex);
        }
    }

    private static RenderResult ToPng(IMailItem item, Func<int, Stream> openPage, RenderOptions o, CancellationToken ct)
    {
        MessageParts parts = Parts(item, o, out DisplayResult display, out int lines);
        var loader = new Loader(o.Resources);
        var store = new ImageStore(loader.Load);
        var fonts = o.Fonts ?? FontProviders.ForCurrentThread();
        using CancellationTokenSource? timer = Timer(o, ct, out CancellationToken token);
        var defects = new List<RenderDefect>();
        try
        {
            var strips = new PngStrips(parts, o.Page, o.Scale, store, fonts, loader.Load, token);
            int pages = strips.Pages;
            int last = o.LastPage == 0 ? pages : Math.Min(o.LastPage, pages);
            if (o.LastPage > pages || o.FirstPage > pages)
            {
                defects.Add(new RenderDefect(RenderDefectKind.PageRangeClamped, o.FirstPage + "-" + o.LastPage + " of " + pages));
            }

            int first = Math.Min(o.FirstPage, pages);
            int limit = (int)Math.Clamp((long)o.MaxPngPages * LinesOfFullPngRun / Math.Max(1, lines), 1, o.MaxPngPages);
            if (last - first + 1 > limit)
            {
                defects.Add(new RenderDefect(RenderDefectKind.PagesLimited, (last - first + 1) + " pages, limit " + limit));
                last = first + limit - 1;
            }

            int written = 0;
            for (int p = first; p <= last; p++)
            {
                token.ThrowIfCancellationRequested();
                RgbaImage img = strips.Strip(p, token);
                Stream s = openPage(p);
                ArgumentNullException.ThrowIfNull(s);
                byte[] png = img.ToPng();
                s.Write(png, 0, png.Length);
                s.Flush();
                written++;
            }

            return Finish(pages, written, display, [], loader, defects);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TimeLimit(o);
        }
    }

    // Layout costs time and memory for every line, and it all happens before pages can be counted: a megabyte of short lines takes
    // seconds and gigabytes only to be refused. A line here is an element that starts one (br, div, p, li, tr, h1-h6) or a line end in
    // preformatted text. The cells of a table row stand side by side, so a row counts as many lines as its tallest cell, at least one: adding
    // them up would refuse an ordinary wide table. The densest page in our rendering sample holds 73 of them (nested tables; long documents stay near 50), so a
    // message is refused only with 100 for every page allowed, and never below 20,000, however few pages the caller allows.
    private const int LinesPerPage = 100;
    private const int LinesNeverRefused = 20_000;

    // Each PNG page is painted from the whole layout, so lines times pages is bounded too: 100 pages up to 80,000 lines.
    private const int LinesOfFullPngRun = 80_000;

    private static MessageParts Parts(IMailItem item, RenderOptions o, out DisplayResult display, out int lines)
    {
        DisplayOptions effective = Effective(o);
        display = item.ToDisplayHtml(effective);
        lines = CountLines(display.Html);
        if (lines >= Math.Max(LinesNeverRefused, (long)LinesPerPage * o.MaxPdfPages))
        {
            throw new MailRenderException(RenderFailure.PageLimit, "The message has " + lines + " lines, far more than the " + o.MaxPdfPages + " pages allowed can hold.");
        }

        return MessageParts.Split(display, effective, Start(item, o));
    }

    // In the sanitised HTML a '<' in text is written as an entity and element names are in lower case.
    private static int CountLines(string html)
    {
        int n = 0;
        bool pre = false;
        // One entry for each open table row: the count where it began, and the lines of its tallest cell so far.
        var rows = new Stack<(int Start, int Tallest)>();
        for (int i = 0; i < html.Length; i++)
        {
            if (pre && html[i] == '\n')
            {
                n++;
            }

            if (html[i] != '<')
            {
                continue;
            }

            ReadOnlySpan<char> rest = html.AsSpan(i + 1, Math.Min(5, html.Length - i - 1));
            if (StartsElement(rest, "tr"))
            {
                rows.Push((n, 1));
            }
            else if (StartsElement(rest, "td") || StartsElement(rest, "th") || StartsElement(rest, "/td") || StartsElement(rest, "/th"))
            {
                // Every cell is counted from where its row began.
                if (rows.TryPop(out (int Start, int Tallest) row))
                {
                    rows.Push((row.Start, Math.Max(row.Tallest, n - row.Start)));
                    n = row.Start;
                }
            }
            else if (StartsElement(rest, "/tr"))
            {
                if (rows.TryPop(out (int Start, int Tallest) row))
                {
                    n = row.Start + Math.Max(row.Tallest, n - row.Start);
                }
            }
            else if (StartsElement(rest, "br") || StartsElement(rest, "div") || StartsElement(rest, "p") || StartsElement(rest, "li")
                || (rest.Length > 2 && rest[0] == 'h' && char.IsAsciiDigit(rest[1]) && rest[2] is ' ' or '>'))
            {
                n++;
            }
            else if (StartsElement(rest, "pre"))
            {
                pre = true;
            }
            else if (rest.StartsWith("/pre", StringComparison.Ordinal))
            {
                pre = false;
            }
        }

        while (rows.TryPop(out (int Start, int Tallest) row))
        {
            n = row.Start + Math.Max(row.Tallest, n - row.Start);
        }

        return n;
    }

    private static bool StartsElement(ReadOnlySpan<char> rest, string name) =>
        rest.Length > name.Length && rest.StartsWith(name, StringComparison.Ordinal) && rest[name.Length] is ' ' or '>' or '/';

    private static string Start(IMailItem item, RenderOptions o) =>
        "<!DOCTYPE html><html lang=\"" + Escape(o.Language) + "\"><head><meta charset=\"utf-8\"><title>" + Escape(DisplayText.Clean(item.Subject)) + "</title><style>";

    private static CancellationTokenSource? Timer(RenderOptions o, CancellationToken ct, out CancellationToken token)
    {
        if (o.MaxDuration <= TimeSpan.Zero)
        {
            token = ct;
            return null;
        }

        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(o.MaxDuration);
        token = cts.Token;
        return cts;
    }

    private static MailRenderException TimeLimit(RenderOptions o) =>
        new(RenderFailure.TimeLimit, "The render took longer than " + o.MaxDuration + ".");

    private static RenderResult Finish(int pages, int written, DisplayResult display, IReadOnlyList<Diagnostic> diagnostics, Loader loader, List<RenderDefect>? defects)
    {
        defects ??= [];
        if (display.Body?.Truncated == true)
        {
            defects.Add(new RenderDefect(RenderDefectKind.DisplayTruncated, "sanitiser limit"));
        }

        foreach (string r in display.UnresolvedReferences)
        {
            defects.Add(new RenderDefect(RenderDefectKind.UnresolvedReference, r));
        }

        foreach (string u in loader.Unserved)
        {
            defects.Add(new RenderDefect(RenderDefectKind.ResourceNotServed, u));
        }

        return new RenderResult(pages, written, display, diagnostics, loader.Unserved, defects);
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => c.ToString() });
        }

        return sb.ToString();
    }

    // The engine's only way to get a resource. data: URIs are decoded here; anything else goes to the caller's callback, and without one
    // is recorded and answered with nothing, so no render can reach the network.
    private sealed class Loader(Func<string, byte[]?>? caller)
    {
        private readonly List<string> _unserved = [];

        public IReadOnlyList<string> Unserved => _unserved;

        public byte[]? Load(string address)
        {
            if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return DecodeDataUri(address);
            }

            byte[]? found = caller?.Invoke(address);
            if (found is null && !_unserved.Contains(address, StringComparer.Ordinal) && _unserved.Count < 1_000)
            {
                _unserved.Add(address);
            }

            return found;
        }
    }

    // RFC 2397: data:[<mediatype>][;base64],<data>
    internal static byte[]? DecodeDataUri(string uri)
    {
        int comma = uri.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0)
        {
            return null;
        }

        ReadOnlySpan<char> header = uri.AsSpan(5, comma - 5);
        ReadOnlySpan<char> data = uri.AsSpan(comma + 1);
        if (header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
        {
            if ((long)data.Length / 4 * 3 > MaxDataUriBytes)
            {
                return null;
            }

            byte[] buffer = new byte[(data.Length / 4 * 3) + 3];
            return Convert.TryFromBase64Chars(data, buffer, out int n) ? buffer.AsSpan(0, n).ToArray() : null;
        }

        string text = Uri.UnescapeDataString(data.ToString());
        return Encoding.Latin1.GetBytes(text);
    }
}
