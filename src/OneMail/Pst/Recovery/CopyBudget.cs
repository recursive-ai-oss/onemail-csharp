using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;

namespace RecursiveAI.OneMail.Pst.Recovery;

/// <summary>
/// Keeps what a repair copies in proportion to the source. Blocks and subnodes may be listed any number of times, so the values and embedded
/// messages of a file can add up to far more than the file holds. Values, recipients, attachments and embedded messages are counted as
/// they are copied; once the total is spent, each item still gets a small allowance, so ordinary text and properties are never left out.
/// </summary>
internal sealed class CopyBudget(long total)
{
    private const long ItemAllowance = 64 * 1024;

    // What a recipient, attachment or embedded message costs before its own values.
    private const long ObjectCost = 512;

    private long _left = total;
    private long _free;

    // The report names at most this many things left out of one item.
    private const int MaxNamed = 1000;

    public static void Note(List<string> dropped, string what)
    {
        if (dropped.Count < MaxNamed)
        {
            dropped.Add(what);
        }
        else if (dropped.Count == MaxNamed)
        {
            dropped.Add("(more is left out than is listed here)");
        }
    }

    public void NextItem() => _free = ItemAllowance;

    private bool TryTake(long bytes)
    {
        if (bytes <= _left)
        {
            _left -= bytes;
            return true;
        }

        if (bytes <= _free)
        {
            _free -= bytes;
            return true;
        }

        return false;
    }

    /// <summary>Removes from the message what no longer fits, naming each thing removed in <paramref name="dropped"/>.</summary>
    public void Apply(MapiObject o, string where, List<string> dropped)
    {
        HashSet<MapiTag>? over = null;
        foreach (MapiProperty p in o.Properties)
        {
            // Every value counts: many objects can share one heap as easily as one subnode.
            var lazy = p.Source as PstLazyValue;
            if (!TryTake(lazy is not null ? lazy.EncodedLength() : PstProperties.HeldBytes(p)) || lazy?.Admit() == false)
            {
                (over ??= []).Add(p.Tag);
            }
        }

        if (over is not null)
        {
            foreach (MapiTag tag in over)
            {
                Note(dropped, where + " " + tag + " (over the limit on copied bytes)");
            }

            o.Properties.RemoveAll(over);
        }

        if (o is not MapiMessage m)
        {
            return;
        }

        int recipients = 0;
        while (recipients < m.Recipients.Count && TryTake(ObjectCost))
        {
            Apply(m.Recipients[recipients], where + " recipient " + recipients, dropped);
            recipients++;
        }

        Cut(m.Recipients, recipients, where + " recipients", dropped);

        int attachments = 0;
        while (attachments < m.Attachments.Count && TryTake(ObjectCost))
        {
            MapiAttachment a = m.Attachments[attachments];
            string at = where + " attachment " + attachments;
            Apply(a, at, dropped);
            if (a.Properties.Get(MapiPid.AttachDataBinary, MapiType.EmbeddedObject) is { } reference)
            {
                // Asked before the embedded message is opened: messages that embed one another many ways would otherwise be opened without end.
                if (!TryTake(ObjectCost))
                {
                    a.SetEmbeddedMessage(null);
                    a.Properties.Remove(reference.Tag);
                    Note(dropped, at + " message (over the limit on copied bytes)");
                }
                else if (a.EmbeddedMessage is { } embedded)
                {
                    Apply(embedded, at + " message", dropped);
                }
            }

            attachments++;
        }

        Cut(m.Attachments, attachments, where + " attachments", dropped);
    }

    private static void Cut<T>(IReadOnlyList<T> list, int keep, string what, List<string> dropped)
    {
        if (keep < list.Count && list is List<T> items)
        {
            Note(dropped, what + " " + keep + " to " + (items.Count - 1) + " (over the limit on copied bytes)");
            items.RemoveRange(keep, items.Count - keep);
        }
    }
}
