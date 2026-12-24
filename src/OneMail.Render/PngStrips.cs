using System.Globalization;
using OneRender;
using OneRender.Image;
using OneRender.Layout;
using OneRender.Painting;

namespace RecursiveAI.OneMail.Render;

/// <summary>
/// Lays out the parts of a message one below another and cuts the result into page-high strips. Each part is drawn on its own and only
/// the rows of its own band are copied into a strip.
/// </summary>
internal sealed class PngStrips
{
    private sealed record Band(HtmlPage Page, int FirstRow, int EndRow, double MaxScroll, int RuleEnd);

    private readonly List<Band> _bands = new(3);
    private readonly DisplayList _list = new();
    private readonly Painter _painter = new();
    private readonly RasterOptions _raster;
    private readonly int _width;
    private readonly int _height;
    private readonly float _scale;
    // The rule beside the message and where the message's own band begins, in device pixels.
    private readonly int _ruleFrom;
    private readonly int _ruleTo;
    private readonly int _bodyFrom;

    public PngStrips(MessageParts parts, RenderPage page, double scale, ImageStore images, IFontProvider fonts, Func<string, byte[]?> resources, CancellationToken ct)
    {
        _width = (int)Math.Ceiling(page.Width);
        _height = (int)Math.Ceiling(page.Height);
        _scale = (float)scale;
        // The rule stands in the left margin; a margin too narrow for it moves the message over.
        double ruleLeft = Math.Max(0, page.MarginLeft - MessageParts.RuleSpace);
        double bodyLeft = parts.Marked ? Math.Max(page.MarginLeft, MessageParts.RuleSpace) : page.MarginLeft;
        _ruleFrom = (int)Math.Round(ruleLeft * scale);
        _ruleTo = (int)Math.Round((ruleLeft + MessageParts.RuleWidth) * scale);
        _bodyFrom = (int)Math.Floor((bodyLeft * scale) + 0.01);
        _raster = new RasterOptions { DevicePixelRatio = _scale, Background = PaintColor.White, Images = images };
        var options = new HtmlPageOptions(fonts)
        {
            Images = images,
            Replaced = images,
            DevicePixelRatio = _scale,
            ViewportWidth = _width,
            ViewportHeight = _height,
            StylesheetBytes = resources,
            // A picture of a message has nothing to scroll: a bar would cover the text under it and take its width.
            Scrollbars = ScrollbarMode.Hidden,
        };

        double total = 0;
        foreach (MessageParts.Part? part in new[] { parts.Top, parts.Body, parts.Tail })
        {
            if (part is null)
            {
                continue;
            }

            // The page margins become padding on the body so one non-paged layout serves every strip. A later part is padded down to where the
            // one before it ended, so each is laid out exactly where it is drawn.
            bool last = ReferenceEquals(part, parts.Tail ?? parts.Body);
            string css = string.Create(CultureInfo.InvariantCulture,
                $"body{{padding:{(_bands.Count == 0 ? page.MarginTop : total)}px {page.MarginRight}px {(last ? page.MarginBottom : 0)}px {(ReferenceEquals(part, parts.Body) ? bodyLeft : page.MarginLeft)}px}}");
            HtmlPage html = HtmlPage.Create(parts.Document(part, css), options, ct);
            ScrollRange range = ScrollState.GetViewportRange(html.Fragments, _width, _height);

            double end = total;
            double below = last ? page.MarginBottom : 0;
            RecursiveAI.OneHtml.Node marker = html.Document.GetElementById(MessageParts.EndId);
            if (!marker.IsNull && html.Fragments.TryGetFirstBorderBox(marker, out Rect box))
            {
                end = Math.Max(total, box.Y + below);
            }

            // Where the message itself ends, which is how far the rule runs.
            double message = end - below;
            if (ReferenceEquals(part, parts.Body))
            {
                if (range.MaxY > 0)
                {
                    end = Math.Max(end, range.MaxY + _height);
                    message = end - below;
                }
                else
                {
                    double painted = Painted(html, ct);
                    end = Math.Max(end, painted);
                    message = Math.Max(message, painted);
                }
            }

            // A device row has one owner. A border that ends a part above the body, or starts the list below it, may cover only part of a row:
            // the row goes to the part that is not the message's.
            int firstRow = _bands.Count == 0 ? 0 : _bands[^1].EndRow;
            double rows = end * _scale;
            int endRow = (int)(ReferenceEquals(part, parts.Body) && !last ? Math.Floor(rows + 0.01) : Math.Ceiling(rows - 0.01));
            int ruleEnd = parts.Marked && ReferenceEquals(part, parts.Body) ? (int)Math.Ceiling((message * _scale) - 0.01) : 0;
            _bands.Add(new Band(html, firstRow, Math.Max(firstRow, endRow), range.MaxY, ruleEnd));
            total = end;
        }

        Pages = Math.Max(1, (int)Math.Ceiling((total - 0.01) / _height));
    }

    public int Pages { get; }

    public RgbaImage Strip(int page, CancellationToken ct)
    {
        int pxWidth = (int)Math.Ceiling(_width * _scale), pxHeight = (int)Math.Ceiling(_height * _scale);
        byte[] pixels = new byte[pxWidth * pxHeight * 4];
        Array.Fill(pixels, (byte)255);
        double from = (page - 1) * (double)_height;
        int pageRow = (int)Math.Round(from * _scale);
        foreach (Band band in _bands)
        {
            int top = Math.Max(0, band.FirstRow - pageRow);
            int bottom = Math.Min(pxHeight, band.EndRow - pageRow);
            if (bottom <= top)
            {
                continue;
            }

            // The last screenful cannot scroll past the end of the content, so it is painted from higher up and read lower down.
            // It is painted from a whole device pixel, so that the rows move down by exactly what was not scrolled.
            double scroll = from <= band.MaxScroll ? from : Math.Floor(band.MaxScroll * _scale) / _scale;
            band.Page.Scroll.SetViewportOffset(0, scroll);
            band.Page.Paint(_list, _painter, ct);
            RgbaImage image = DisplayListRasterizer.Render(_list, pxWidth, pxHeight, _raster, ct);
            int shift = (int)Math.Round((from - scroll) * _scale);
            int rows = Math.Min(bottom - top, image.Height - (top + shift));
            if (rows > 0)
            {
                Buffer.BlockCopy(image.Pixels, (top + shift) * pxWidth * 4, pixels, top * pxWidth * 4, rows * pxWidth * 4);
            }

            // Whatever the body put left of its own band goes, as in a PDF: the rule and the gap beside it are never the sender's.
            for (int y = top; band.RuleEnd > 0 && y < bottom; y++)
            {
                Span<byte> row = pixels.AsSpan(y * pxWidth * 4, Math.Min(_bodyFrom, pxWidth) * 4);
                row.Fill(255);
                if (pageRow + y >= band.RuleEnd)
                {
                    continue;
                }

                for (int x = _ruleFrom; x < Math.Min(_ruleTo, row.Length / 4); x++)
                {
                    row.Slice(x * 4, 3).Fill(MessageParts.RuleGray);
                }
            }
        }

        return new RgbaImage(pxWidth, pxHeight, pixels);
    }

    // The lowest point painted, for a part shorter than the page: content pulled below the end of the layout still belongs to it.
    private double Painted(HtmlPage html, CancellationToken ct)
    {
        html.Paint(_list, _painter, ct);
        double bottom = 0;
        for (int i = 0; i < _list.Count; i++)
        {
            DisplayItem item = _list[i];
            if (item.Kind is ItemKind.GlyphRun or ItemKind.Image or ItemKind.SvgImage && !item.RootBounds.IsEmpty)
            {
                bottom = Math.Max(bottom, Math.Min(item.RootBounds.Bottom, _height));
            }
        }

        return bottom;
    }
}
