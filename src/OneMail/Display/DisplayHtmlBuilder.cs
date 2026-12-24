using RecursiveAI.OneMail.Pst.Messaging;
using System.Globalization;
using System.Text;

namespace RecursiveAI.OneMail.Display;

internal static class DisplayHtmlBuilder
{
    private const string Chrome =
        ".omx-display{font-family:system-ui,sans-serif;font-size:14px}"
        + ".omx-header{border-bottom:1px solid #ccc;margin-bottom:8px;padding-bottom:6px}"
        + ".omx-subject{font-size:1.2em;font-weight:bold;margin-bottom:4px;overflow-wrap:anywhere}"
        + ".omx-field{overflow-wrap:anywhere}.omx-label{color:#555;margin-right:4px}"
        // The rule down the side of the message: what stands beside it is the sender's, whatever it looks like. It is on an element of its
        // own around the box that clips the message, so the gap beside it is outside everything the message can paint.
        + ".omx-body{border-left:3px solid #bbb;padding-left:8px}"
        + ".omx-q{margin:0 0 0 .5em;padding-left:.7em;border-left:2px solid #ccc}"
        + ".omx-attachments{border-top:1px solid #ccc;margin-top:8px;padding-top:6px}"
        + ".omx-attachments ul{margin:4px 0;padding-left:1.4em}.omx-attachments li{overflow-wrap:anywhere}";

    public static DisplayResult Build(IMailItem item, DisplayOptions o)
    {
        Resolver resolver = new(item, o);
        SanitizerOptions so = o.Sanitizer;
        if (so.ResolveReference is null)
        {
            so = Clone(so, resolver.Resolve);
        }

        StringBuilder sb = new();
        sb.Append("<div class=\"omx-display\"><style>").Append(Chrome).Append("</style>");
        int ownStart = sb.Length;
        if (o.StatusBanner is { } banner)
        {
            string? status = null;
            try
            {
                status = banner(item);
            }
#pragma warning disable CA1031 // A failing hook must not hide the message.
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            if (!string.IsNullOrEmpty(status))
            {
                sb.Append("<div class=\"omx-status\" role=\"status\">").Append(status).Append("</div>");
            }
        }

        if (o.IncludeHeader)
        {
            Header(item, sb);
        }

        if (o.CalendarCard is { } card)
        {
            string? html = null;
            try
            {
                html = card(item);
            }
#pragma warning disable CA1031 // A failing hook must not hide the message.
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            if (!string.IsNullOrEmpty(html))
            {
                sb.Append("<div class=\"omx-card\">").Append(html).Append("</div>");
            }
        }

        SanitizedHtml? body = null;
        bool usedText = false;
        // PreferText is a preference: with no text body to read, the HTML body is shown rather than nothing.
        MailBody? textBody = o.PreferText ? item.TextBody : null;
        string? text = textBody is null ? null : ReadText(textBody);
        MailBody? htmlBody = text is null ? item.HtmlBody : null;
        string? htmlText = htmlBody is null ? null : ReadText(htmlBody);
        if (text is null && htmlText is null && !o.PreferText)
        {
            textBody = item.TextBody;
            text = textBody is null ? null : ReadText(textBody);
        }

        int bodyStart = sb.Length;
        if (htmlText is not null)
        {
            body = HtmlSanitizer.Sanitize(htmlText, so);
            sb.Append(body.Html);
        }
        else if (text is not null)
        {
            usedText = true;
            SanitizerContext cx = new(so, verify: false);
            if (text.Length > so.MaxInputLength)
            {
                text = text[..so.MaxInputLength];
                cx.Truncated = true;
                cx.Change(SanitizerChangeKind.LimitReached, "input length");
            }

            bool flowed = string.Equals(textBody!.ContentTypeParameter("format"), "flowed", StringComparison.OrdinalIgnoreCase);
            bool delsp = string.Equals(textBody!.ContentTypeParameter("delsp"), "yes", StringComparison.OrdinalIgnoreCase);
            sb.Append("<style>").Append(HtmlSanitizer.BoxRuleText).Append("</style>");
            sb.Append(PlainTextHtml.Render(text, flowed, delsp, cx));
            body = new SanitizedHtml(string.Empty, cx.Changes, cx.ChangeCount, cx.Remote, cx.Tracking, cx.Truncated);
        }

        Range bodyRange = bodyStart..sb.Length;
        int bodyEnd = sb.Length;
        if (o.IncludeAttachmentList)
        {
            AttachmentList(item, resolver, sb);
        }

        // The body is marked off whenever anything of OneMail's own stands above or below it.
        if (bodyEnd > bodyStart && (bodyStart > ownStart || sb.Length > bodyEnd))
        {
            const string Open = "<div class=\"omx-body\">";
            sb.Insert(bodyEnd, "</div>").Insert(bodyStart, Open);
            bodyRange = (bodyStart + Open.Length)..(bodyEnd + Open.Length);
        }

        sb.Append("</div>");
        return new DisplayResult(sb.ToString(), body, usedText, resolver.Resolved, resolver.Unresolved, bodyRange);
    }

    private static SanitizerOptions Clone(SanitizerOptions s, Func<ContentReference, string?> resolve) => new()
    {
        RemoteContent = s.RemoteContent,
        Policy = s.Policy,
        ResolveReference = resolve,
        AllowRewriteToAnyUrl = s.AllowRewriteToAnyUrl,
        OpenLinksInNewWindow = s.OpenLinksInNewWindow,
        MaxInputLength = s.MaxInputLength,
        MaxDepth = s.MaxDepth,
        MaxNodes = s.MaxNodes,
        MaxCssLength = s.MaxCssLength,
        MaxReported = s.MaxReported,
    };

#pragma warning disable CA1031 // A body that fails to decode is shown as missing, never thrown at the caller.
    private static string? ReadText(MailBody b)
    {
        try
        {
            return b.ReadText();
        }
        catch (Exception e) when (!PstContentGoneException.Matches(e))
        {
            return null;
        }
    }
#pragma warning restore CA1031

    private static void Header(IMailItem item, StringBuilder sb)
    {
        sb.Append("<div class=\"omx-header\">");
        sb.Append("<div class=\"omx-subject\">");
        Sender(DisplayText.Field(item.Subject), sb);
        sb.Append("</div>");
        Field(sb, "From", item.From);
        Field(sb, "To", item.ToRecipients);
        Field(sb, "Cc", item.Cc);
        Field(sb, "Bcc", item.Bcc);
        if (item.Sent is { } d)
        {
            string text = d.Value.ToString("ddd, d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)
                + (d.ZoneKnown ? " " + FormatOffset(d.Value.Offset) : " UTC");
            sb.Append("<div class=\"omx-field\"><span class=\"omx-label\">Date:</span>");
            HtmlSanitizer.EscapeText(text, sb);
            sb.Append("</div>");
        }

        sb.Append("</div>");
    }

    // Escaped text from DisplayText, its isolates written as bdi elements.
    private static void Sender(string text, StringBuilder sb)
    {
        ReadOnlySpan<char> rest = text;
        int at;
        while ((at = rest.IndexOfAny(DisplayText.Fsi, DisplayText.Lri, DisplayText.Pdi)) >= 0)
        {
            HtmlSanitizer.EscapeText(rest[..at], sb);
            sb.Append(rest[at] == DisplayText.Pdi ? "</bdi>" : rest[at] == DisplayText.Lri ? "<bdi dir=\"ltr\">" : "<bdi>");
            rest = rest[(at + 1)..];
        }

        HtmlSanitizer.EscapeText(rest, sb);
    }

    private static string FormatOffset(TimeSpan t) => (t < TimeSpan.Zero ? "-" : "+") + Math.Abs(t.Hours).ToString("00", CultureInfo.InvariantCulture)
        + Math.Abs(t.Minutes).ToString("00", CultureInfo.InvariantCulture);

    private static void Field(StringBuilder sb, string label, IReadOnlyList<MailAddress> list)
    {
        if (list.Count == 0)
        {
            return;
        }

        sb.Append("<div class=\"omx-field\"><span class=\"omx-label\">").Append(label).Append(":</span>");
        for (int i = 0; i < list.Count && i < 200; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            string address = DisplayText.Segmented(DisplayText.Clean(list[i].Address, marks: false));
            string name = DisplayText.Field(list[i].Name);
            Sender(name.Length == 0 ? address : name + " <" + address + ">", sb);
        }

        if (list.Count > 200)
        {
            sb.Append(" ...");
        }

        sb.Append("</div>");
    }

    // The list names this many attachments and counts the rest.
    private const int MaxListedAttachments = 1000;

    private static void AttachmentList(IMailItem item, Resolver resolver, StringBuilder sb)
    {
        IReadOnlyList<IMailAttachment> atts;
        try
        {
            atts = item.Attachments;
        }
#pragma warning disable CA1031 // The list is decoration; the message is shown without it.
        catch (Exception e) when (!PstContentGoneException.Matches(e))
#pragma warning restore CA1031
        {
            return;
        }

        bool any = false;
        int listed = 0;
        int left = 0;
        for (int i = 0; i < atts.Count; i++)
        {
            if (resolver.WasUsed(atts[i]))
            {
                continue;
            }

            if (listed >= MaxListedAttachments)
            {
                left++;
                continue;
            }

            listed++;

            if (!any)
            {
                sb.Append("<div class=\"omx-attachments\"><div class=\"omx-label\">Attachments</div><ul>");
                any = true;
            }

            IMailAttachment a = atts[i];
            sb.Append("<li>");
            Sender(a.FileName is { } file ? DisplayText.Segmented(DisplayText.Clean(file, marks: false)) : "(unnamed)", sb);
            sb.Append(" <span class=\"omx-label\">");
            Sender(DisplayText.Field(a.ContentType) + ", " + FormatSize(Size(a)), sb);
            sb.Append("</span></li>");
        }

        if (left > 0)
        {
            sb.Append("<li><span class=\"omx-label\">and ").Append(left.ToString(CultureInfo.InvariantCulture))
                .Append(left == 1 ? " more attachment, not listed" : " more attachments, not listed").Append("</span></li>");
        }

        if (any)
        {
            sb.Append("</ul></div>");
        }
    }

#pragma warning disable CA1031
    private static long Size(IMailAttachment a)
    {
        try
        {
            return a.Size;
        }
        catch (Exception e) when (!PstContentGoneException.Matches(e))
        {
            return 0;
        }
    }
#pragma warning restore CA1031

    private static string FormatSize(long n) => n < 1024 ? n.ToString(CultureInfo.InvariantCulture) + " B"
        : n < 1024 * 1024 ? (n / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB"
        : (n / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    /// <summary>Turns <c>cid:</c> and location references into URLs for the message's own attachments.</summary>
    private sealed class Resolver(IMailItem item, DisplayOptions o)
    {
        private IReadOnlyList<IMailAttachment>? _atts;
        private readonly HashSet<int> _used = [];
        private long _total;
        // What each part referenced so far came to, so a part is read and encoded once however often it is referenced.
        private readonly Dictionary<int, (string? Url, long Length)> _read = [];
        public readonly List<string> Resolved = [];
        public readonly List<string> Unresolved = [];

#pragma warning disable CA1031 // An attachment list that cannot be read means nothing resolves.
        private IReadOnlyList<IMailAttachment> Attachments
        {
            get
            {
                if (_atts is null)
                {
                    try
                    {
                        _atts = item.Attachments;
                    }
                    catch (Exception e) when (!PstContentGoneException.Matches(e))
                    {
                        _atts = [];
                    }
                }

                return _atts;
            }
        }
#pragma warning restore CA1031

        private Dictionary<string, int>? _byId;
        private Dictionary<string, int>? _byIdFold;
        private List<(int Index, string Location)>? _locations;
        private long _locationBudget = 20_000_000;

        // Reads each part's ContentId and ContentLocation once (for a stored message each read can mean decoding a property).
        private void BuildIndex(IReadOnlyList<IMailAttachment> atts)
        {
            if (_byId is not null)
            {
                return;
            }

            _byId = new Dictionary<string, int>(StringComparer.Ordinal);
            _byIdFold = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _locations = [];
            for (int i = 0; i < atts.Count; i++)
            {
                string? id = ReadOrNull(() => atts[i].ContentId);
                if (id is not null)
                {
                    _byId.TryAdd(id, i);
                    _byIdFold.TryAdd(id, i);
                }

                if (ReadOrNull(() => atts[i].ContentLocation) is { Length: > 0 } loc)
                {
                    _locations.Add((i, loc));
                }
            }
        }

#pragma warning disable CA1031 // A part whose properties cannot be read has no id or location.
        private static string? ReadOrNull(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch (Exception e) when (!PstContentGoneException.Matches(e))
            {
                return null;
            }
        }
#pragma warning restore CA1031

        public bool WasUsed(IMailAttachment a)
        {
            for (int i = 0; i < Attachments.Count; i++)
            {
                if (ReferenceEquals(Attachments[i], a))
                {
                    return _used.Contains(i);
                }
            }

            return false;
        }

        public string? Resolve(ContentReference r)
        {
            IReadOnlyList<IMailAttachment> atts = Attachments;
            BuildIndex(atts);
            int found = -1;
            if (r.IsContentId)
            {
                // First part with that id, exact match before case-insensitive, as before; one dictionary lookup instead of a scan per reference.
                if (!_byId!.TryGetValue(r.Value, out found) && !_byIdFold!.TryGetValue(r.Value, out found))
                {
                    found = -1;
                }
            }
            else
            {
                // Locations match by suffix, so they are scanned; the scan is over the parts that have one and has a total budget, so a message
                // with thousands of parts and thousands of references cannot spend unbounded time here.
                for (int pass = 0; pass < 2 && found < 0; pass++)
                {
                    foreach ((int index, string loc) in _locations!)
                    {
                        if (--_locationBudget < 0)
                        {
                            break;
                        }

                        if (MatchesLocation(loc, r.Value, pass == 1))
                        {
                            found = index;
                            break;
                        }
                    }
                }
            }

            if (found < 0)
            {
                NoteUnresolved(r);
                return null;
            }

            string? url = Url(found, atts[found]);
            if (url is null)
            {
                NoteUnresolved(r);
                return null;
            }

            _used.Add(found);
            Resolved.Add(Short(r.Value));
            return url;
        }

        // An absolute http(s) URL that matches no part is an ordinary remote reference, not a missing attachment.
        private void NoteUnresolved(ContentReference r)
        {
            if (r.IsContentId || !r.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                Unresolved.Add(Short(r.Value));
            }
        }

        private static string Short(string s) => s.Length > 128 ? s[..128] : s;

        // RFC 2557 5: a reference matches a part's Content-Location when they are equal, or when one is the other's tail after a '/'
        // (a relative reference against an absolute location). The second pass ignores case.
        private static bool MatchesLocation(string loc, string reference, bool ignoreCase)
        {
            StringComparison c = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            loc = loc.Trim();
            return loc.Equals(reference, c) || loc.EndsWith("/" + reference, c) || reference.EndsWith("/" + loc, c);
        }

        // Every reference counts against the total, since each one puts the bytes into the output again.
        private string? Url(int index, IMailAttachment a)
        {
            bool first = !_read.TryGetValue(index, out (string? Url, long Length) part);
            if (first)
            {
                part = Read(a);
                // A part that does not fit now never will: the total only grows.
                if (part.Length > o.MaxInlineTotalBytes - _total)
                {
                    part = (null, 0);
                }

                _read[index] = part;
            }

            if (part.Url is null || part.Length > o.MaxInlineTotalBytes - _total)
            {
                return null;
            }

            _total += part.Length;
            return part.Url;
        }

#pragma warning disable CA1031 // A part that cannot be read is not resolved.
        private (string? Url, long Length) Read(IMailAttachment a)
        {
            try
            {
                if (o.ReferenceForm == ContentReferenceForm.Callback)
                {
                    return (o.AttachmentUrl?.Invoke(a), 0);
                }

                long cap = Math.Min(o.MaxInlineImageBytes, o.MaxInlineTotalBytes - _total);
                if (cap <= 0)
                {
                    return (null, 0);
                }

                using Stream s = a.Open();
                byte[] buf = new byte[cap < 1 << 16 ? cap + 1 : 1 << 16];
                using MemoryStream ms = new();
                bool checkedType = false;
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > cap)
                    {
                        return (null, 0);
                    }

                    // A part that is no image is given up after its first bytes, not decoded to the end.
                    if (!checkedType && ms.Length >= 12)
                    {
                        checkedType = true;
                        if (SniffImage(ms.GetBuffer().AsSpan(0, 12)) is null)
                        {
                            return (null, 0);
                        }
                    }
                }

                byte[] data = ms.ToArray();
                string? type = SniffImage(data);
                return type is null ? (null, 0) : ("data:" + type + ";base64," + Convert.ToBase64String(data), data.Length);
            }
            catch (Exception e) when (!PstContentGoneException.Matches(e))
            {
                return (null, 0);
            }
        }
#pragma warning restore CA1031

        // The type comes from the bytes, not the declared content type: a part that says image/png and holds anything else gets no data URI.
        // SVG is not among them (it can carry script).
        private static string? SniffImage(ReadOnlySpan<byte> d)
        {
            if (d.Length >= 8 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G')
            {
                return "image/png";
            }

            if (d.Length >= 6 && d[0] == 'G' && d[1] == 'I' && d[2] == 'F' && d[3] == '8')
            {
                return "image/gif";
            }

            if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (d.Length >= 12 && d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F' && d[8] == 'W' && d[9] == 'E' && d[10] == 'B' && d[11] == 'P')
            {
                return "image/webp";
            }

            if (d.Length >= 2 && d[0] == 'B' && d[1] == 'M')
            {
                return "image/bmp";
            }

            return null;
        }
    }
}
