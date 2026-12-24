using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>
/// Limits for reading the messaging layer of a PST or OST. Every limit is checked before anything is allocated for what it
/// bounds; reaching one is reported as a <see cref="Mapi.MapiDefectKind.LimitReached"/> defect and the rest is skipped, never an exception.
/// </summary>
public sealed class PstReaderOptions
{
    /// <summary>Limits of the node database layer; null for its defaults.</summary>
    public NdbOptions? Ndb { get; init; }

    /// <summary>Limits of the lists, tables and properties layer; null for its defaults.</summary>
    public LtpOptions? Ltp { get; init; }

    /// <summary>The deepest folder nesting that is followed. Default 256.</summary>
    public int MaxFolderDepth { get; init; } = 256;

    /// <summary>The most properties read from one object (message, recipient, attachment, folder). Default 1,048,576.</summary>
    public int MaxProperties { get; init; } = 1 << 20;

    /// <summary>The most recipients read from one message. Default 65,536 (the specification says 2,048; real files exceed it).</summary>
    public int MaxRecipients { get; init; } = 1 << 16;

    /// <summary>The most attachments read from one message. Default 65,536.</summary>
    public int MaxAttachments { get; init; } = 1 << 16;

    /// <summary>The deepest embedded-message nesting that is read as messages. Default 32.</summary>
    public int MaxEmbeddingDepth { get; init; } = 32;

    /// <summary>The most named properties read from the name-to-ID map. Default 32,768 (the property ID space above 0x8000).</summary>
    public int MaxNamedProperties { get; init; } = 0x8000;

    /// <summary>The most defects kept for the store; later ones are only counted. Default 10,000.</summary>
    public int MaxDefects { get; init; } = 10_000;

    /// <summary>
    /// The most bytes of values one message may load, counting its recipients, attachments and embedded messages at every level, plus 512
    /// bytes for each of those objects. Blocks may be listed any number of times, so without a limit a small file can amount to far more than
    /// it holds. Default null: 64 MiB, or four times the file's length, or, where blocks are compressed, a quarter more than they expand
    /// to (the expansion counted at most 32 times the length), whichever is most. A value held outside the message's heap is counted when it is first read or its length asked
    /// for; one that does not fit reads as empty. Recipients, attachments and smaller values that do not fit are left out. Each case adds a
    /// <see cref="Mapi.MapiDefectKind.LimitReached"/> defect at that time.
    /// <para>The messages of one enumeration or walk also have limits together, since any number of them may name the same blocks. Bytes of
    /// values: 1 GiB, 8 times the file's length (compressed blocks expanded, as above) or four times this option. What objects, block lists and
    /// heaps cost: 128 MiB, the same two figures, or 1,024 bytes for each of <see cref="MaxWalkObjects"/>. Whichever is most applies. Once a
    /// limit is spent, each further message still loads 16 KiB. Messages opened by NID or listed by a folder's own enumeration count together
    /// too, for as long as the caller goes on to messages it has not opened; opening one again, or listing a folder again, starts that count
    /// afresh.</para>
    /// </summary>
    public long? MaxExpandedBytes { get; init; }

    /// <summary>
    /// The most embedded messages opened under one message, at every level together. Default null: 4,096, or one for each 256 bytes the file holds
    /// (compressed blocks expanded, at most 16 times its length) when that is more. Past it the attachment keeps its object as a raw value, with a <see cref="Mapi.MapiDefectKind.LimitReached"/> defect.
    /// </summary>
    public int? MaxEmbeddedMessages { get; init; }

    /// <summary>
    /// The most recipients, attachments and embedded messages that the messages of one enumeration or walk load together; those opened by NID
    /// or listed by folder enumerations count together as described at <see cref="MaxExpandedBytes"/>. Messages may name
    /// the same blocks, so without a limit each of many messages in a small file could load as many objects as one message may. Default null:
    /// 2,097,152, or one for each 64 bytes the file holds (compressed blocks expanded, at most 32 times its length) when that is more. Past it
    /// the lists of later messages are cut, with a <see cref="Mapi.MapiDefectKind.LimitReached"/> defect.
    /// </summary>
    public long? MaxWalkObjects { get; init; }
}
