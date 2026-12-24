using System.Globalization;
using System.Net;
using System.Text;

namespace RecursiveAI.OneMail.Display;

public sealed partial class CalendarCard
{
    // Fixed markup: only div, p, ul, li, span, strong and (optionally) a, with class and style attributes whose values are constants.
    // Event text goes in through HtmlEncode only; the one attribute that carries event data is href, and only for a normalised http(s)/mailto URL.
    private const string BoxStyle = "border:1px solid #c8c8c8;border-radius:4px;padding:8px 12px;margin:0 0 12px;font-family:sans-serif;font-size:14px;max-width:640px;overflow-wrap:anywhere";
    private const string TitleStyle = "margin:0 0 4px;font-size:16px";
    private const string ActionStyle = "margin:0 0 2px;color:#555";
    private const string BadgeStyle = "margin-left:6px;padding:0 4px;border:1px solid #888;border-radius:3px;font-size:12px";
    private const string ListStyle = "list-style:none;margin:6px 0 0;padding:0";
    private const string ItemStyle = "margin:2px 0";
    private const string DescriptionStyle = "margin:2px 0 0;white-space:pre-wrap";

    /// <summary>The card as an HTML fragment (a single <c>div</c>), built from escaped text with fixed markup and fixed inline CSS.</summary>
    /// <param name="linkUrls">True to make the conference and event URLs <c>a</c> elements (<c>rel="noopener noreferrer"</c>); false (the default) shows them as text.</param>
    /// <returns>The fragment.</returns>
    public string ToHtml(bool linkUrls = false)
    {
        StringBuilder sb = new();
        sb.Append("<div class=\"onemail-calendar-card\" style=\"").Append(BoxStyle).Append("\">");
        sb.Append("<p class=\"onemail-card-action\" style=\"").Append(ActionStyle).Append("\">").Append(E(Action));
        if (Status is not null)
        {
            sb.Append("<span class=\"onemail-card-status\" style=\"").Append(BadgeStyle).Append("\">").Append(E(Status)).Append("</span>");
        }

        sb.Append("</p>");
        sb.Append("<p class=\"onemail-card-title\" style=\"").Append(TitleStyle).Append("\"><strong>").Append(E(DisplayText.Isolate(Summary))).Append("</strong></p>");
        sb.Append("<ul style=\"").Append(ListStyle).Append("\">");
        Row(sb, CalendarCardStrings.When, When.Length > 0 ? When : null);
        if (OriginalTime is not null)
        {
            Row(sb, CalendarCardStrings.OriginalTime, OriginalTime);
        }

        Row(sb, CalendarCardStrings.Repeats, Recurrence);
        if (Occurrences.Count > 0)
        {
            sb.Append("<li style=\"").Append(ItemStyle).Append("\"><strong>").Append(E(CalendarCardStrings.Next)).Append(":</strong><ul style=\"").Append(ListStyle).Append("\">");
            foreach (string occ in Occurrences)
            {
                sb.Append("<li style=\"").Append(ItemStyle).Append("\">").Append(E(occ)).Append("</li>");
            }

            sb.Append("</ul></li>");
        }

        Row(sb, CalendarCardStrings.Where, Location is null ? null : DisplayText.Isolate(Location));
        foreach (CalendarCardLink l in Links)
        {
            sb.Append("<li style=\"").Append(ItemStyle).Append("\"><strong>").Append(E(l.Label)).Append(":</strong> ");
            // Never through E(): a URL can keep an isolate from the message in its host or mail address, and it must not become markup.
            string shown = WebUtility.HtmlEncode(DisplayText.Clean(l.Url, marks: false));
            if (linkUrls)
            {
                sb.Append("<a href=\"").Append(WebUtility.HtmlEncode(l.Url)).Append("\" rel=\"noopener noreferrer\">").Append(shown).Append("</a>");
            }
            else
            {
                sb.Append(shown);
            }

            sb.Append("</li>");
        }

        Row(sb, CalendarCardStrings.Organizer, Organizer);
        if (Attendees.Count > 0)
        {
            sb.Append("<li style=\"").Append(ItemStyle).Append("\"><strong>").Append(E(CalendarCardStrings.Attendees)).Append(":</strong><ul style=\"").Append(ListStyle).Append("\">");
            foreach (CalendarCardAttendee a in Attendees)
            {
                sb.Append("<li style=\"").Append(ItemStyle).Append("\">").Append(E(AttendeeText(a))).Append("</li>");
            }

            if (AttendeeCount > Attendees.Count)
            {
                sb.Append("<li style=\"").Append(ItemStyle).Append("\">").Append(E(CalendarCardStrings.More(AttendeeCount - Attendees.Count))).Append("</li>");
            }

            sb.Append("</ul></li>");
        }

        if (Attachments.Count > 0)
        {
            Row(sb, CalendarCardStrings.Attachments, AttachmentText());
        }

        if (Description is not null)
        {
            sb.Append("<li style=\"").Append(ItemStyle).Append("\"><strong>").Append(E(CalendarCardStrings.Description)).Append(":</strong><p style=\"").Append(DescriptionStyle).Append("\">")
                .Append(E(string.Join('\n', Description.Split('\n').Select(DisplayText.Isolate)))).Append("</p></li>");
        }

        sb.Append("</ul></div>");
        return sb.ToString();
    }

    /// <summary>The card as plain text: a title line, then one <c>Label: value</c> line per field. Lines end with <c>\n</c>.</summary>
    /// <returns>The text.</returns>
    public string ToText()
    {
        StringBuilder sb = new();
        sb.Append(Action);
        if (Status is not null)
        {
            sb.Append(" [").Append(Status).Append(']');
        }

        sb.Append('\n').Append(DisplayText.Isolate(Summary)).Append('\n');
        Line(sb, CalendarCardStrings.When, When.Length > 0 ? When : null);
        Line(sb, CalendarCardStrings.OriginalTime, OriginalTime);
        Line(sb, CalendarCardStrings.Repeats, Recurrence);
        foreach (string occ in Occurrences)
        {
            sb.Append("  ").Append(occ).Append('\n');
        }

        Line(sb, CalendarCardStrings.Where, Location is null ? null : DisplayText.Isolate(Location));
        foreach (CalendarCardLink l in Links)
        {
            // The same cleaning as in ToHtml: a host or a mail address can hold characters that reorder the rest of the line.
            Line(sb, l.Label, DisplayText.Clean(l.Url, marks: false));
        }

        Line(sb, CalendarCardStrings.Organizer, Organizer);
        if (Attendees.Count > 0)
        {
            sb.Append(CalendarCardStrings.Attendees).Append(":\n");
            foreach (CalendarCardAttendee a in Attendees)
            {
                sb.Append("  ").Append(AttendeeText(a)).Append('\n');
            }

            if (AttendeeCount > Attendees.Count)
            {
                sb.Append("  ").Append(CalendarCardStrings.More(AttendeeCount - Attendees.Count)).Append('\n');
            }
        }

        if (Attachments.Count > 0)
        {
            Line(sb, CalendarCardStrings.Attachments, AttachmentText());
        }

        if (Description is not null)
        {
            sb.Append(CalendarCardStrings.Description).Append(":\n");
            foreach (string line in Description.Split('\n'))
            {
                sb.Append("  ").Append(DisplayText.Isolate(line)).Append('\n');
            }
        }

        return sb.ToString();
    }

    private string AttachmentText() => string.Join(", ", Attachments.Select(DisplayText.Segmented));

    // For card text only: its only isolates are the ones DisplayText put there, around right-to-left text. Link URLs are not card text.
    private static string E(string s)
    {
        string html = WebUtility.HtmlEncode(s);
        return html.AsSpan().IndexOfAny(DisplayText.Fsi, DisplayText.Lri, DisplayText.Pdi) < 0 ? html : html
            .Replace("\u2068", "<bdi>", StringComparison.Ordinal)
            .Replace("\u2066", "<bdi dir=\"ltr\">", StringComparison.Ordinal)
            .Replace("\u2069", "</bdi>", StringComparison.Ordinal);
    }

    private static void Row(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            sb.Append("<li style=\"").Append(ItemStyle).Append("\"><strong>").Append(E(label)).Append(":</strong> ").Append(E(value)).Append("</li>");
        }
    }

    private static void Line(StringBuilder sb, string label, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            sb.Append(label).Append(": ").Append(value).Append('\n');
        }
    }

    private static string AttendeeText(CalendarCardAttendee a)
    {
        string name = DisplayText.Isolate(a.Name ?? string.Empty), address = DisplayText.Segmented(a.Address);
        string who = name.Length > 0 ? (address.Length > 0 ? name + " (" + address + ")" : name) : address;
        string[] extra = [.. new[] { a.Kind, a.Role, a.Response }.Where(x => x is not null).Select(x => x!)];
        return extra.Length == 0 ? who : who + " – " + string.Join(", ", extra);
    }
}
