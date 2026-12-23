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
    private sealed record Band(HtmlPage Page, int FirstRow, int EndRow, double MaxScroll);

    private readonly List<Band> _bands = new(3);
    private readonly DisplayList _list = new();
    private readonly Painter _painter = new();
    private readonly RasterOptions _raster;
    private readonly int _width;
    private readonly int _height;
    private readonly float _scale;

    public PngStrips(MessageParts parts, RenderPage page, double scale, ImageStore images, IFontProvider fonts, Func<string, byte[]?> resources, CancellationToken ct)
    {
        _width = (int)Math.Ceiling(page.Width);
        _height = (int)Math.Ceiling(page.Height);
        _scale = (float)scale;
        _raster = new RasterOptions { DevicePixelRatio = _scale, Background = PaintColor.White, Images = images };
        var options = new HtmlPageOptions(fonts)
        {
            Images = images,
            Replaced = images,
            DevicePixelRatio = _scale,
            ViewportWidth = _width,
            ViewportHeight = _height,
            StylesheetBytes = resources,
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
                $"body{{padding:{(_bands.Count == 0 ? page.MarginTop : total)}px {page.MarginRight}px {(last ? page.MarginBottom : 0)}px {page.MarginLeft}px}}");
            HtmlPage html = HtmlPage.Create(parts.Document(part, css), options, ct);
            ScrollRange range = ScrollState.GetViewportRange(html.Fragments, _width, _height);

            double end = total;
            RecursiveAI.OneHtml.Node marker = html.Document.GetElementById(MessageParts.EndId);
            if (!marker.IsNull && html.Fragments.TryGetFirstBorderBox(marker, out Rect box))
            {
                end = Math.Max(total, box.Y + (last ? page.MarginBottom : 0));
            }

            if (ReferenceEquals(part, parts.Body))
            {
                end = Math.Max(end, range.MaxY > 0 ? range.MaxY + _height : Painted(html, ct));
            }

            // A device row has one owner. A border that ends a part above the body, or starts the list below it, may cover only part of a row:
            // the row goes to the part that is not the message's.
            int firstRow = _bands.Count == 0 ? 0 : _bands[^1].EndRow;
            double rows = end * _scale;
            int endRow = (int)(ReferenceEquals(part, parts.Body) && !last ? Math.Floor(rows + 0.01) : Math.Ceiling(rows - 0.01));
            _bands.Add(new Band(html, firstRow, Math.Max(firstRow, endRow), range.MaxY));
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
