using System.Collections.Generic;

namespace RecursiveAI.OneMail.Pst.Ndb;

/// <summary>
/// The data trees, XBLOCKs and subnode trees listed last. Any number of nodes may name one block, so without this the work of opening them
/// is the number of names times the size of what they name. A block never changes under its BID while a file is open. What was found wrong
/// while listing is kept with the list and reported again each time the list is used.
/// </summary>
internal sealed class NdbListings<T>
    where T : class
{
    // Entries held before the cache is emptied: some tens of megabytes at the most.
    private const int Capacity = 1 << 19;

    private readonly Dictionary<ulong, (T Item, NdbDefect[] Defects)> _items = [];
    private long _held;

    public bool TryGet(Bid bid, out T item, out NdbDefect[] defects)
    {
        if (_items.TryGetValue(bid.Normalized.Value, out (T Item, NdbDefect[] Defects) found))
        {
            (item, defects) = found;
            return true;
        }

        item = null!;
        defects = [];
        return false;
    }

    public void Add(Bid bid, T item, NdbDefect[] defects, int entries)
    {
        // Each list costs something besides its entries and what is said about it.
        long cost = entries + defects.Length + 16L;
        if (_held + cost > Capacity)
        {
            Clear();
        }

        _items[bid.Normalized.Value] = (item, defects);
        _held += cost;
    }

    public void Clear()
    {
        _items.Clear();
        _held = 0;
    }
}
