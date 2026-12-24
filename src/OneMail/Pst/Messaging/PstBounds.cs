using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>
/// Notes that something read for an object of a message failed its checks, on the message's budget and, once, on the object, so that a caller
/// who reads the item sees it: the store's file counts such findings as it reads.
/// </summary>
internal readonly struct PstDamageWatch(PstContext ctx, PstMessageBudget? budget, MapiObject owner, string location) : IDisposable
{
    private const string Detail = "BlockChecksFailed: a block read for this object failed its checks; what was read from it may be wrong";

    private readonly NdbFile _file = ctx.File;
    private readonly long _before = ctx.File.Losses;

    public void Dispose()
    {
        if (budget is null || _file.Losses == _before)
        {
            return;
        }

        budget.Damaged = true;
        if (!owner.Defects.Any(static d => d.Detail == Detail))
        {
            ctx.Report(owner, MapiDefectKind.LowerLayerDefect, location, 0, Detail);
        }
    }
}

/// <summary>
/// What one message may load: its values, recipients, attachments and embedded messages, all levels counted together. Blocks and subnodes
/// may be listed any number of times, so a message can otherwise amount to far more than the file holds. A file whose blocks are each used
/// once stays under the limit unless its blocks are compressed far harder than ordinary data.
/// </summary>
internal sealed class PstMessageBudget(PstContext ctx, PstWalkState? walk = null)
{
    private const long ByteFloor = 64L << 20;
    private const int EmbeddedFloor = 4096;

    /// <summary>What a recipient, attachment or embedded message costs before its own values.</summary>
    public const int ObjectCost = 512;

    /// <summary>What each block a value's data tree lists costs besides its bytes.</summary>
    public const int BlockCost = 64;

    // What one object holds without being charged for it: ordinary objects stay under both.
    private const int FreeProperties = 32;
    private const int PropertyCost = 64;
    private const int FreeHeapBytes = 16 * 1024;

    // Table cells that may go uncharged because their row has bytes for them, whatever the file's length.
    private const long WideCellFloor = 1 << 21;

    private long _used;
    private long _embedded;
    private long _wideCells;
    private long _pastWalk;
    private bool _cutByWalk;

    // What a message may still load once the walk's allowance is spent, so that its subject, sender and a short text still come through.
    private const int PastWalk = 16 * 1024;

    /// <summary>The limit that left out what was cut last, for the text of its defect.</summary>
    public string Limit => _cutByWalk
        ? $"the messages of one walk of the store together may load at most {PstWalkState.ValueLimit(ctx)} bytes of values and {PstWalkState.StructureLimit(ctx)} bytes of objects, block lists and heaps"
        : $"one message, with the messages embedded in it, may load at most {ByteLimit} bytes";

    /// <summary>How many values and objects were left out.</summary>
    public int Cuts { get; private set; }

    /// <summary>True once a block read for this message, or one embedded in it, failed its checks: what was read may be wrong or short.</summary>
    public bool Damaged { get; set; }

    /// <summary>True when there is no room for another object.</summary>
    public bool Full { get; private set; }

    public long ByteLimit
    {
        get
        {
            if (ctx.Options.MaxExpandedBytes is { } set)
            {
                return set;
            }

            // A quarter more than the content, for what blocks and objects cost besides their bytes.
            long content = Math.Min(ctx.ContentBytes(32), long.MaxValue / 2);
            return Math.Max(ByteFloor, Math.Max(4 * Math.Min(ctx.File.Length, long.MaxValue / 4), content + (content / 4)));
        }
    }

    private long EmbeddedLimit => ctx.Options.MaxEmbeddedMessages ?? Math.Max(EmbeddedFloor, ctx.ContentBytes(16) / 256);

    /// <summary>
    /// Counts what is about to be loaded: <paramref name="values"/>, bytes of values that are read and copied, and <paramref name="structure"/>,
    /// what objects, block lists and heaps cost to work through. One message's limit is on the two together; a walk limits each by itself.
    /// </summary>
    public bool TryTake(long values, long structure)
    {
        long bytes = values + structure;
        // The floor is tried first, so that the size of the file's content is only measured for a message that needs it.
        long floor = ctx.Options.MaxExpandedBytes ?? ByteFloor;
        _cutByWalk = false;
        if (bytes <= floor - _used || bytes <= ByteLimit - _used)
        {
            // Each message has its own limit, and any number of messages may name the same blocks: a walk has one limit for all of them.
            if (walk is null || walk.TryTakeBytes(ctx, values, structure))
            {
                _used += bytes;
                return true;
            }

            if (bytes <= PastWalk - _pastWalk)
            {
                _pastWalk += bytes;
                _used += bytes;
                return true;
            }

            _cutByWalk = true;
        }

        Cuts++;
        return false;
    }

    /// <summary>Counts the <paramref name="number"/>th property of an object and the bytes of it held in memory.</summary>
    public bool TryTakeProperty(int number, long held) => TryTake(held, number > FreeProperties ? PropertyCost : 0);

    /// <summary>
    /// As <see cref="TryTakeProperty"/>, for the <paramref name="number"/>th cell of a table row of <paramref name="rowSize"/> bytes. Columns that
    /// each have their own bytes are never more than the row's size, so those cells cost only what they hold. Columns sharing bytes can be many
    /// more, and past the row's size they are charged as properties are. A compressed table can expand to far more rows than the file is long,
    /// so the cells let through this way are bounded too: 2,097,152, or four for each byte of the file when that is more.
    /// </summary>
    public bool TryTakeCell(int number, int rowSize, long held)
    {
        if (number > FreeProperties && number <= rowSize && _wideCells < Math.Max(WideCellFloor, 4 * Math.Min(ctx.File.Length, long.MaxValue / 4)))
        {
            _wideCells++;
            return TryTake(held, 0);
        }

        return TryTakeProperty(number, held);
    }

    /// <summary>
    /// Counts a heap an object of the message is about to read. Many objects may share one heap, and reading it costs its size
    /// however little of it they take.
    /// </summary>
    public bool TryTakeHeap(long length) => TryTake(0, Math.Max(0, length - FreeHeapBytes));

    public bool TryTakeObject()
    {
        if (!Full && walk?.TryTakeObject(ctx) == false)
        {
            _cutByWalk = false;
            Cuts++;
        }
        else if (!Full && TryTake(0, ObjectCost))
        {
            return true;
        }

        Full = true;
        return false;
    }

    public bool TryTakeEmbedded()
    {
        if ((ctx.Options.MaxEmbeddedMessages is null && _embedded < EmbeddedFloor) || _embedded < EmbeddedLimit)
        {
            _embedded++;
            return TryTakeObject();
        }

        Cuts++;
        return false;
    }
}

/// <summary>
/// What a walk over every folder has already returned. A message listed by several folders is returned by the first, and a contents table
/// whose blocks another folder shares is not read again. The message set is a bitmap over node indexes, so it stays small.
/// </summary>
internal sealed class PstWalkState
{
    private const long TableFloor = 64L << 20;

    private readonly Dictionary<ulong, ulong> _messages = [];
    private const long ObjectFloor = 1 << 21;

    private long _tableBytes;
    private long _objects;
    private long _values;
    private long _structure;

    // Far above what a small file holds. Values are only read and copied, so a walk may load many of them: large attachments filed in many
    // folders share their blocks, and the file is then far smaller than what its messages hold. Objects, block lists and heaps are what takes
    // time to work through, and are bounded more tightly.
    private const long ValueFloor = 1L << 30;
    private const long StructureFloor = 128L << 20;

    /// <summary>Whether what the walk's messages load is limited together; not for the walk that only tells folders apart.</summary>
    public bool LimitsBytes { get; init; }

    /// <summary>
    /// The bytes of values the messages of one walk may load together: 1 GiB, 8 times the file's content, or four times
    /// <see cref="PstReaderOptions.MaxExpandedBytes"/>, whichever is most.
    /// </summary>
    public static long ValueLimit(PstContext ctx) => Math.Max(ValueFloor, Common(ctx));

    /// <summary>
    /// What the objects, block lists and heaps of those messages may come to: 128 MiB, 8 times the file's content, four times
    /// <see cref="PstReaderOptions.MaxExpandedBytes"/>, or 1,024 bytes for each of <see cref="PstReaderOptions.MaxWalkObjects"/>.
    /// </summary>
    public static long StructureLimit(PstContext ctx)
    {
        long objects = 2L * PstMessageBudget.ObjectCost * Math.Clamp(ctx.Options.MaxWalkObjects ?? 0, 0, long.MaxValue / (2 * PstMessageBudget.ObjectCost));
        return Math.Max(StructureFloor, Math.Max(Common(ctx), objects));
    }

    private static long Common(PstContext ctx) =>
        Math.Max(8 * Math.Min(ctx.ContentBytes(32), long.MaxValue / 8), 4 * Math.Min(ctx.Options.MaxExpandedBytes ?? 0, long.MaxValue / 4));

    /// <summary>Counts what a message of the walk is about to load; see <see cref="PstMessageBudget.TryTake"/>.</summary>
    public bool TryTakeBytes(PstContext ctx, long values, long structure)
    {
        // The floors are tried first, so that the size of the file's content is only measured for a walk that needs it.
        if (LimitsBytes
            && ((values > ValueFloor - _values && values > ValueLimit(ctx) - _values)
                || (structure > StructureFloor - _structure && structure > StructureLimit(ctx) - _structure)))
        {
            return false;
        }

        _values += values;
        _structure += structure;
        return true;
    }

    /// <summary>Counts one recipient, attachment or embedded message of a message the walk returned; see <see cref="PstReaderOptions.MaxWalkObjects"/>.</summary>
    public bool TryTakeObject(PstContext ctx)
    {
        if (ctx.Options.MaxWalkObjects is { } set ? _objects >= set : _objects >= ObjectFloor && _objects >= ctx.ContentBytes(32) / 64)
        {
            return false;
        }

        _objects++;
        return true;
    }

    /// <summary>The folders the walk has been to.</summary>
    public HashSet<uint> Folders { get; } = [];

    /// <summary>
    /// Counts a folder or contents table about to be read. Folders may hold tables built from the same blocks, so all the tables of one walk
    /// together are bounded: at twice the file's content (which the tables of a genuine store, each its own, stay under), 64 MiB, or
    /// <see cref="PstReaderOptions.MaxExpandedBytes"/>, whichever is most.
    /// </summary>
    public bool TryTakeTable(PstContext ctx, long bytes)
    {
        long floor = Math.Max(TableFloor, ctx.Options.MaxExpandedBytes ?? 0);
        if (bytes <= floor - _tableBytes || bytes <= (2 * Math.Min(ctx.ContentBytes(32), long.MaxValue / 2)) - _tableBytes)
        {
            _tableBytes += bytes;
            return true;
        }

        return false;
    }

    /// <summary>For each contents table read: its rows, how many of them named no node, and, when any did not, every node the rows name.</summary>
    public Dictionary<(Bid Data, Bid Sub), (int Rows, int Missing, HashSet<uint>? Listed)> Tables { get; } = [];

    public bool Add(Nid id, uint folder = 0)
    {
        // Bits 0 to 4 of a NID are its type and the rest its index.
        ulong key = ((ulong)folder << 32) | ((ulong)(id.Value >> 11) << 5) | (id.Value & 0x1F);
        ulong bit = 1UL << (int)((id.Value >> 5) & 63);
        _messages.TryGetValue(key, out ulong word);
        if ((word & bit) != 0)
        {
            return false;
        }

        _messages[key] = word | bit;
        return true;
    }
}
