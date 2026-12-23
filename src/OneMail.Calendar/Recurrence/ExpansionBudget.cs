namespace RecursiveAI.OneMail.Calendar.Recurrence;

/// <summary>
/// The work the recurrence rules of one expansion share. Give one instance to each <see cref="RecurrenceSet.ExpandWith"/> call made over
/// the same input; it may be shared between threads. Each rule, and each event and time zone, has an allowance of its own, and beyond
/// those they draw on a shared part whose size grows with the number given here. So what an event can do does not depend, up to its
/// allowance, on how much the others spend, and the cost of a file grows with its size however many rules and events it holds.
/// </summary>
/// <param name="maxIterationsWithoutHit">The per-rule limit the shared part is sized from.</param>
public sealed class ExpansionBudget(int maxIterationsWithoutHit = 1_000_000)
{
    // A unit is a day examined, a period shorter than a day, a further instant of a period, or a position of a long BYSETPOS list.

    /// <summary>What each rule may spend before it draws on the reserve of its event or zone.</summary>
    internal const int FreeUnits = 1000;

    // What the rules of one event or zone may spend between them before they draw on the shared part: a weekly or daily series
    // of some 27 years, walked from its start.
    private const int ReservedUnits = 10_000;

    /// <summary>
    /// What each time zone may hold before its transitions count against the shared number: more than a zone with two changes a
    /// year from 1601 to 2100 has.
    /// </summary>
    internal const int FreeTransitions = 2048;

    // Ten times the limit of a single rule (never below ten times its default). One event or zone may take eight of those, so one
    // rule can always reach its own limit, or MaxInstancesScanned at its default, first, and leaves some for the others.
    private static long Units(int maxIterationsWithoutHit) => Math.Max(maxIterationsWithoutHit, 1_000_000);

    private readonly long _size = 10 * Units(maxIterationsWithoutHit);
    private readonly long _most = 8 * Units(maxIterationsWithoutHit); // of the shared part, for one event or zone
    private long _spent;
    private long _credit = 10 * Units(maxIterationsWithoutHit); // the most that yields can pay back
    private long _transitions = 250_000;

    /// <summary>The account of one event or time zone.</summary>
    internal Allowance NewAllowance() => new(this);

    internal bool TryKeepTransition() => Interlocked.Decrement(ref _transitions) >= 0;

    internal sealed class Allowance(ExpansionBudget budget)
    {
        private long _reserved; // used of the reserve
        private long _shared; // taken from the shared part

        internal bool TrySpend(long units)
        {
            long own = Math.Min(units, ReservedUnits - _reserved);
            _reserved += own;
            units -= own;
            if (units == 0)
            {
                return true;
            }

            _shared += units;
            return Interlocked.Add(ref budget._spent, units) <= budget._size && _shared <= budget._most;
        }

        // An occurrence or zone transition that is kept pays back the cost of finding it (up to a full year of days): first what
        // was taken from the shared part, whose total paid back is bounded so that productive rules cannot keep refilling it for
        // fruitless ones, then the reserve.
        internal void Credit()
        {
            if (_shared > 0 && Interlocked.Add(ref budget._credit, -400) >= 0)
            {
                _shared = Math.Max(0, _shared - 400);
                if (Interlocked.Add(ref budget._spent, -400) < 0)
                {
                    Interlocked.Exchange(ref budget._spent, 0);
                }
            }
            else
            {
                _reserved = Math.Max(0, _reserved - 400);
            }
        }
    }
}
