namespace RecursiveAI.OneMail.Mapi;

/// <summary>Why an embedded message is not to be walked again.</summary>
internal enum EmbeddedRefusal
{
    None,

    /// <summary>The message is one of those that hold it, so it has no end.</summary>
    ContainsItself,

    /// <summary>The same message objects have been written out as often, or as much, as one conversion allows.</summary>
    RepeatedTooOften,
}

/// <summary>
/// Keeps the walk over one message's embedded messages finite. Depth limits alone do not: a model built in memory can attach one
/// message object many times, level under level, and the copies then multiply with every level. Messages read from a file are each
/// their own object and are never refused here.
/// </summary>
internal sealed class EmbeddedExpansion
{
    /// <summary>How many times, in all, a message that has already been written may be written again.</summary>
    internal const int MaxRepeats = 1024;

    /// <summary>The most value bytes written from a third or later copy of messages. A second copy is always allowed.</summary>
    internal const long MaxRepeatedBytes = 256L << 20;

    // What an object costs besides its values, so that many empty recipients and attachments are counted too.
    private const int ObjectCost = 256;

    private readonly Dictionary<MapiMessage, Seen> _seen = new(ReferenceEqualityComparer.Instance);
    private int _repeats;
    private long _repeatedBytes;

    public EmbeddedExpansion(MapiMessage root) => _seen.Add(root, new Seen { Open = true, Times = 1 });

    /// <summary>Asks to walk an embedded message. When the answer is <see cref="EmbeddedRefusal.None"/> the caller calls <see cref="Leave"/> afterwards.</summary>
    public EmbeddedRefusal Enter(MapiMessage message)
    {
        if (!_seen.TryGetValue(message, out Seen? seen))
        {
            _seen.Add(message, new Seen { Open = true, Times = 1 });
            return EmbeddedRefusal.None;
        }

        if (seen.Open)
        {
            return EmbeddedRefusal.ContainsItself;
        }

        if (_repeats >= MaxRepeats)
        {
            return EmbeddedRefusal.RepeatedTooOften;
        }

        if (seen.Times > 1)
        {
            long size = seen.Size ??= Measure(message);
            if (size > MaxRepeatedBytes - _repeatedBytes)
            {
                return EmbeddedRefusal.RepeatedTooOften;
            }

            _repeatedBytes += size;
        }

        _repeats++;
        seen.Times++;
        seen.Open = true;
        return EmbeddedRefusal.None;
    }

    public void Leave(MapiMessage message) => _seen[message].Open = false;

    /// <summary>The words for a report about an embedded message that was refused.</summary>
    public static string Describe(EmbeddedRefusal refusal) => refusal == EmbeddedRefusal.ContainsItself
        ? "The embedded message contains itself."
        : "The same embedded messages are attached more often than one conversion writes out.";

    // The message's own values and those of its recipients and attachments; embedded messages are counted when they are entered.
    private static long Measure(MapiMessage message)
    {
        long bytes = Values(message);
        foreach (MapiRecipient r in message.Recipients)
        {
            bytes += Values(r);
        }

        foreach (MapiAttachment a in message.Attachments)
        {
            bytes += Values(a);
            if (a.EmbeddedMessage is null && a.ObjectStorage is { } storage)
            {
                foreach (MapiRawStorageEntry e in storage.Entries)
                {
                    bytes += ObjectCost + e.Length;
                }
            }
        }

        return bytes;
    }

    private static long Values(MapiObject o)
    {
        long bytes = ObjectCost;
        foreach (MapiProperty p in o.Properties)
        {
            for (int i = 0; i < p.ValueCount; i++)
            {
                bytes += p.GetByteLength(i);
            }
        }

        return bytes;
    }

    private sealed class Seen
    {
        public bool Open;
        public int Times;
        public long? Size;
    }
}
