using System.Globalization;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Render;

/// <summary>
/// The display HTML of one message as separate documents: what OneMail writes above the message (status banner, header, calendar card), the
/// message body, and what OneMail writes below it (the attachment list). Each is laid out on its own and drawn into its own band of the
/// page, so nothing in the body's markup or style sheets (margins, offsets, shadows, floats) reaches the other two.
/// </summary>
internal sealed class MessageParts
{
    /// <summary>The id of the empty element that marks where a part's layout ends. The sanitiser prefixes message ids, so a message has none.</summary>
    public const string EndId = "omx-end";

    private const string Base = "body{margin:0;font-family:sans-serif;font-size:14px;line-height:1.4;color:#000}"
        // The display layer clips the message to its box so it cannot cover a host page. Here the body has a document of its own and its
        // band of the page is clipped when drawn; a clipped block would be cut at the first page break, so the box rule is lifted.
        + ".omx-box{position:static!important;overflow:visible!important;contain:none!important;isolation:auto!important}";

    private readonly string _start;

    /// <summary>The margin, outside the message's band, that carries the rule down its side: its width, the rule's width and colour.</summary>
    public const double RuleSpace = 11, RuleWidth = 3;

    public const byte RuleGray = 0xBB;

    // The display layer's element around the body, which carries the rule in HTML (DisplayHtmlBuilder writes exactly this).
    private const string RuleOpen = "<div class=\"omx-body\">", RuleClose = "</div>";

    private MessageParts(string start, Part? top, Part body, Part? tail, bool marked)
    {
        Marked = marked;
        _start = start;
        Top = top;
        Body = body;
        Tail = tail;
    }

    /// <summary>One part: its own style rules and the content of its body element.</summary>
    public sealed record Part(string Css, string Content);

    /// <summary>True when the message has anything of OneMail's own around it, and so has the rule beside it on every page.</summary>
    public bool Marked { get; }

    public Part? Top { get; }

    public Part Body { get; }

    public Part? Tail { get; }

    /// <summary>The document of one part.</summary>
    public string Document(Part part, string pageCss) => _start + Base + part.Css + pageCss + "</style></head><body>" + part.Content + "</body></html>";

    public static MessageParts Split(DisplayResult display, DisplayOptions options, string start)
    {
        string html = display.Html;
        // The fragment is <div class="omx-display"><style>...</style> parts </div>; OneMail's style sheet comes first.
        int open = html.IndexOf("</style>", StringComparison.Ordinal) + "</style>".Length;
        int close = html.Length - "</div>".Length;
        (int from, int length) = display.BodyRange.GetOffsetAndLength(html.Length);
        string wrapper = html[..open];
        string above = html[open..from];
        string below = html[(from + length)..close];
        // The display HTML's own rule beside the body is not laid out: here it is drawn in the page margin, outside the body's band.
        bool marked = above.EndsWith(RuleOpen, StringComparison.Ordinal);
        if (marked)
        {
            above = above[..^RuleOpen.Length];
            below = below[RuleClose.Length..];
        }

        // In one document the last margin above the body collapses with the body's first one. The same happens here by taking that margin off
        // the upper part and giving it to an empty block at the start of the body's document.
        bool card = above.Contains("<div class=\"omx-card\">", StringComparison.Ordinal);
        int gap = card ? 12 : options.IncludeHeader ? 8 : 0;
        Part? top = above.Length == 0 ? null : new Part(
            card ? ".omx-card>:last-child{margin-bottom:0!important}" : ".omx-header{margin-bottom:0!important}",
            wrapper + above + "</div>" + End(0));
        var body = new Part(
            string.Empty,
            wrapper + (gap == 0 ? string.Empty : "<div style=\"margin-bottom:" + gap.ToString(CultureInfo.InvariantCulture) + "px\"></div>")
            + html.Substring(from, length) + "</div>" + End(below.Length == 0 ? 0 : 8));
        Part? tail = below.Length == 0 ? null : new Part(".omx-attachments{margin-top:0!important}", wrapper + below + "</div>" + End(0));
        return new MessageParts(start, top, body, tail, marked);
    }

    private static string End(int margin) =>
        "<div id=\"" + EndId + "\" style=\"height:0;clear:both;margin-top:" + margin.ToString(CultureInfo.InvariantCulture) + "px\"></div>";
}
