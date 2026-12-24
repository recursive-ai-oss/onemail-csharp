using System.Globalization;
using System.Numerics;
using OneRender;
using OneRender.Image;
using OneRender.Layout;
using OneRender.Paged;
using OneRender.Painting;
using OneRender.Pdf;

namespace RecursiveAI.OneMail.Render;

/// <summary>
/// Paginates the parts of a message one after another (each starts on the page, and at the height, where the one before it ended) and
/// writes the pages. A page that holds more than one part is composed with each part clipped to its own band.
/// </summary>
internal static class PdfPages
{
    // Less room than this at the foot of a page and the next part starts on a new one, so no line is squeezed into a sliver.
    private const double MinRoom = 60;

    private sealed class Placed(PagedDocument document, DisplayList list, int firstPage, double start, bool isBody)
    {
        public PagedDocument Document { get; } = document;

        public DisplayList List { get; } = list;

        public int FirstPage { get; } = firstPage;

        /// <summary>Where the part begins, from the top of the content area of its first page.</summary>
        public double Start { get; } = start;

        public bool IsBody { get; } = isBody;

        public bool Covers(int page) => page >= FirstPage && page < FirstPage + Document.PageCount;

        public double StartOn(int page) => page == FirstPage ? Start : 0;

        /// <summary>How far down the content area of <paramref name="page"/>, its last, the part reaches from where it starts.</summary>
        public float LastUsed(int page) => (float)Used(Document, List);
    }

    public static (int Pages, List<Diagnostic> Diagnostics) Write(
        MessageParts parts, Stream output, RenderPage page, PdfOutputOptions options, ImageStore images, IFontProvider fonts,
        Func<string, byte[]?> resources, CancellationToken ct)
    {
        var geometry = new PageGeometry(page.Width, page.Height, page.MarginTop, page.MarginRight, page.MarginBottom, page.MarginLeft);
        var pagedOptions = new PagedOptions(fonts)
        {
            DefaultPage = geometry,
            Images = images,
            Replaced = images,
            Resources = resources,
            MaxPages = Math.Min(options.MaxPages, 100_000),
        };
        var diagnostics = new List<Diagnostic>();
        var placed = new List<Placed>(3);
        var painter = new Painter();
        double height = page.ContentHeight;
        // The rule beside the message stands in the left margin; a margin too narrow for it moves the message over.
        double outdent = parts.Marked ? Math.Min(MessageParts.RuleSpace, page.MarginLeft) : 0;
        double indent = parts.Marked ? MessageParts.RuleSpace - outdent : 0;
        int at = 0;
        double y = 0;
        foreach (MessageParts.Part? part in new[] { parts.Top, parts.Body, parts.Tail })
        {
            if (part is null)
            {
                continue;
            }

            if (y > 0 && height - y < Math.Min(MinRoom, height / 2))
            {
                at++;
                y = 0;
            }

            string first = y > 0 ? "@page :first{margin-top:" + (page.MarginTop + y).ToString("0.###", CultureInfo.InvariantCulture) + "px}" : string.Empty;
            if (indent > 0 && ReferenceEquals(part, parts.Body))
            {
                first = "@page{margin-left:" + (page.MarginLeft + indent).ToString("0.###", CultureInfo.InvariantCulture) + "px}" + first;
            }

            PagedDocument doc = PagedDocument.Create(parts.Document(part, first), pagedOptions, ct);
            if (doc.Truncated)
            {
                throw TooLong(options);
            }

            var list = new DisplayList();
            doc.PaintContent(list, painter, options.Tagged, ct);
            diagnostics.AddRange(doc.Diagnostics);
            diagnostics.AddRange(painter.Diagnostics.Items);
            var p = new Placed(doc, list, at, y, ReferenceEquals(part, parts.Body));
            placed.Add(p);
            at += doc.PageCount - 1;
            y = p.StartOn(at) + Used(doc, list);
        }

        int pages = at + 1;
        if (pages > options.MaxPages)
        {
            throw TooLong(options);
        }

        var setup = new PdfPageSetup(page.Width, page.Height, page.MarginTop, page.MarginRight, page.MarginBottom, page.MarginLeft);
        using var writer = new DisplayListPdfWriter(output, options, images);
        Placed body = placed.Find(p => p.IsBody)!;
        writer.DeclareDestinations(body.Document.Destinations.Select(d => d.Name));
        var composed = new DisplayList();
        var onPage = new List<Placed>(3);
        for (int n = 0; n < pages; n++)
        {
            ct.ThrowIfCancellationRequested();
            onPage.Clear();
            onPage.AddRange(placed.Where(p => p.Covers(n)));
            if (!parts.Marked && onPage is [{ IsBody: true } only] && !HasTextAbove(only.List, only.Document.GetPage(n - only.FirstPage).ContentRegion))
            {
                PageInfo info = only.Document.GetPage(n - only.FirstPage);
                PageGeometry g = info.Geometry;
                writer.AddPage(only.List, new PdfPageSetup(g.Width, g.Height, g.MarginTop, g.MarginRight, g.MarginBottom, g.MarginLeft), info.ContentRegion, ct);
            }
            else
            {
                Compose(composed, onPage, n, page, (float)outdent, (float)indent);
                var wide = new PdfPageSetup(page.Width, page.Height, page.MarginTop, page.MarginRight, page.MarginBottom, page.MarginLeft - outdent);
                writer.AddPage(composed, wide, new RectF(0, 0, (float)(page.ContentWidth + outdent), (float)height), ct);
            }

            if (body.Covers(n))
            {
                foreach (PageDestination d in body.Document.Destinations)
                {
                    if (d.PageIndex == n - body.FirstPage)
                    {
                        writer.AddDestination(d.Name, n, setup, body.StartOn(n) + d.Y);
                    }
                }
            }
        }

        writer.Finish(ct);
        diagnostics.AddRange(writer.Diagnostics.Items);
        return (pages, diagnostics);
    }

    private static MailRenderException TooLong(PdfOutputOptions options) =>
        new(RenderFailure.PageLimit, "The document would have more than " + options.MaxPages + " pages.");

    // How much of its last page a part fills: down to its end marker, or lower if something is drawn below that.
    private static double Used(PagedDocument doc, DisplayList list)
    {
        int last = doc.PageCount - 1;
        RectF region = doc.GetPage(last).ContentRegion;
        double used = 0;
        RecursiveAI.OneHtml.Node end = doc.Content.Document.GetElementById(MessageParts.EndId);
        if (!end.IsNull && doc.Content.Fragments.TryGetFirstBorderBox(end, out Rect box) && (int)Math.Floor((box.X + 0.5) / doc.Stride) == last)
        {
            used = box.Y;
        }

        for (int i = 0; i < list.Count; i++)
        {
            DisplayItem item = list[i];
            RectF b = item.RootBounds;
            // Words and pictures pulled below the marker still belong to the part; a fill, border or outline spread over the page does not.
            if (item.Kind is ItemKind.GlyphRun or ItemKind.Image or ItemKind.SvgImage && Overlaps(b, region))
            {
                used = Math.Max(used, b.Bottom - region.Y);
            }
        }

        return Math.Clamp(used, 0, region.Height);
    }

    // The composed page starts <paramref name="outdent"/> left of the content area, where the rule beside the body stands.
    private static void Compose(DisplayList target, List<Placed> parts, int page, RenderPage setup, float outdent, float indent)
    {
        target.Clear();
        float width = (float)setup.ContentWidth;
        for (int k = 0; k < parts.Count; k++)
        {
            Placed p = parts[k];
            RectF region = p.Document.GetPage(page - p.FirstPage).ContentRegion;
            float top = (float)p.StartOn(page);
            float bottom = k + 1 < parts.Count ? (float)parts[k + 1].StartOn(page) : (float)setup.ContentHeight;
            if (bottom <= top)
            {
                continue;
            }

            // Ids tell the writer which structure element a tag belongs to; the parts are separate documents whose ids would collide.
            ulong salt = p.IsBody ? 0 : (ulong)(p.Start == 0 && p.FirstPage == 0 ? 1 : 2) << 62;
            float left = p.IsBody ? outdent + indent : outdent;
            target.PushClipRect(ItemId.Of(uint.MaxValue, 0, (ushort)k), new RectF(left, top, p.IsBody ? width - indent : width, bottom - top));
            target.PushTransform(ItemId.Of(uint.MaxValue, 1, (ushort)k), Matrix3x2.CreateTranslation(left - region.X, top - region.Y));
            Copy(p.List, target, region, salt);
            target.PopTransform();
            target.PopClip();

            // Down every page the body is on, as far as the body goes; nothing of the body can reach it.
            float end = page == p.FirstPage + p.Document.PageCount - 1 && k + 1 == parts.Count ? Math.Min(bottom, top + p.LastUsed(page)) : bottom;
            if (p.IsBody && indent + outdent > 0 && end > top)
            {
                byte gray = MessageParts.RuleGray;
                target.FillRect(
                    ItemId.Of(uint.MaxValue, 2, (ushort)k),
                    new RectF(0, top, (float)MessageParts.RuleWidth, end - top),
                    PaintColor.FromBytes(gray, gray, gray, 255));
            }
        }
    }

    // Copies what of one page of a part is visible, with the scopes around it. The band clip around the copy also bounds the clickable area
    // of a link, which the writer takes from what is visible of its content.
    private static void Copy(DisplayList source, DisplayList target, RectF region, ulong salt)
    {
        var mark = new bool[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            DisplayItem item = source[i];
            if (!IsLeaf(item.Kind) || !Overlaps(item.RootBounds, region) || IsAbove(item, region))
            {
                continue;
            }

            mark[i] = true;
            for (int up = item.ParentIndex; up >= 0 && !mark[up]; up = source[up].ParentIndex)
            {
                mark[up] = true;
                mark[source[up].MatchIndex] = true;
            }
        }

        for (int i = 0; i < source.Count; i++)
        {
            if (!mark[i])
            {
                continue;
            }

            DisplayItem it = source[i];
            ItemId id = it.Id.IsValid ? new ItemId(it.Id.Value | salt) : it.Id;
            switch (it.Kind)
            {
                case ItemKind.FillRect:
                    target.FillRect(id, it.Rect, PaintOf(target, it));
                    break;
                case ItemKind.FillRoundedRect:
                    target.FillRoundedRect(id, it.Rect, it.Radii, PaintOf(target, it));
                    break;
                case ItemKind.FillPath:
                    target.FillPath(id, it.PathVerbs, it.PathCoords, PaintOf(target, it), it.FillRule);
                    break;
                case ItemKind.Border:
                    target.DrawBorder(id, it.Rect, it.Radii, it.BorderTop, it.BorderRight, it.BorderBottom, it.BorderLeft);
                    break;
                case ItemKind.BoxShadow:
                    target.DrawBoxShadow(id, it.Rect, it.Radii, it.ShadowColor, it.ShadowOffsetX, it.ShadowOffsetY, it.ShadowBlur, it.ShadowSpread, it.ShadowInset);
                    break;
                case ItemKind.Image when it.IsTiledImage:
                    target.DrawImageTiled(id, it.Image, it.ImageSource, it.ImageDestination, it.ImageTileArea, it.ImageTileGapX, it.ImageTileGapY, it.Sampling);
                    break;
                case ItemKind.Image:
                    target.DrawImage(id, it.Image, it.ImageSource, it.ImageDestination, it.Sampling);
                    break;
                case ItemKind.GlyphRun:
                    GlyphRunView r = it.GlyphRun;
                    target.DrawGlyphRun(id, r.Face, r.FontSize, r.OriginX, r.OriginY, r.Color, r.GlyphIds, r.X, r.Y, r.Clusters, r.Text, r.RightToLeft, r.Blur);
                    break;
                case ItemKind.SvgImage:
                    target.SvgImage(id, it.Rect, it.SvgMarkup ?? string.Empty, it.SvgColor);
                    break;
                case ItemKind.PushClipRect:
                    target.PushClipRect(id, it.Rect);
                    break;
                case ItemKind.PushClipRoundedRect:
                    target.PushClipRoundedRect(id, it.Rect, it.Radii);
                    break;
                case ItemKind.PushClipPath:
                    target.PushClipPath(id, it.PathVerbs, it.PathCoords, it.FillRule);
                    break;
                case ItemKind.PopClip:
                    target.PopClip();
                    break;
                case ItemKind.PushTransform:
                    target.PushTransform(id, it.Matrix);
                    break;
                case ItemKind.PopTransform:
                    target.PopTransform();
                    break;
                case ItemKind.PushGroup:
                    target.PushGroup(id, it.Opacity, it.Blend);
                    break;
                case ItemKind.PopGroup:
                    target.PopGroup();
                    break;
                case ItemKind.BeginTag:
                    target.BeginTag(id, it.Role, it.AltText, it.LinkTarget, it.Language, it.ColumnSpan, it.RowSpan);
                    break;
                case ItemKind.EndTag:
                    target.EndTag();
                    break;
                default:
                    // Filters, masks and 3D transforms: the sanitiser keeps no style that makes them.
                    break;
            }
        }
    }

    private static bool IsLeaf(ItemKind kind) => kind is ItemKind.FillRect or ItemKind.FillRoundedRect or ItemKind.FillPath or ItemKind.Border
        or ItemKind.BoxShadow or ItemKind.Image or ItemKind.GlyphRun or ItemKind.SvgImage or ItemKind.BackdropFilter;

    // A run whose baseline is above the area shows at most the tails of its letters there, but its text would still be in the file, where
    // text extraction reads it among whatever is drawn above the area.
    private static bool IsAbove(in DisplayItem item, RectF region) => item.Kind == ItemKind.GlyphRun && item.GlyphRun.OriginY < region.Y;

    private static bool HasTextAbove(DisplayList list, RectF region)
    {
        for (int i = 0; i < list.Count; i++)
        {
            DisplayItem item = list[i];
            if (Overlaps(item.RootBounds, region) && IsAbove(item, region))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Overlaps(RectF b, RectF r) => !b.IsEmpty && b.X < r.Right && b.Right > r.X && b.Y < r.Bottom && b.Bottom > r.Y;

    private static Paint PaintOf(DisplayList target, in DisplayItem it)
    {
        Paint paint = it.Paint;
        if (paint.Kind == PaintKind.Solid)
        {
            return paint;
        }

        GradientView g = it.Gradient;
        var stops = new GradientStop[g.StopCount];
        for (int i = 0; i < stops.Length; i++)
        {
            stops[i] = g.GetStop(i);
        }

        return paint.Kind switch
        {
            PaintKind.Linear => target.LinearGradient(g.X0, g.Y0, g.X1, g.Y1, stops, g.Repeating),
            PaintKind.Radial => target.RadialGradient(g.X0, g.Y0, g.X1, g.Y1, stops, g.Repeating),
            _ => target.ConicGradient(g.X0, g.Y0, g.FromAngle, stops, g.Repeating),
        };
    }
}
