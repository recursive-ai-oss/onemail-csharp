using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;

namespace RecursiveAI.OneMail.Calendar.TimeZones;

/// <summary>
/// A time zone defined by a VTIMEZONE component (RFC 5545 §3.6.5): STANDARD and DAYLIGHT observances, each with its onset
/// (DTSTART, RRULE, RDATE) and the offsets before and after. The onsets become a sorted list of UTC transitions, built
/// up to a year horizon and extended on demand. Before the first transition the first one's TZOFFSETFROM applies.
/// A rule with more onsets than the list holds (several changes a week over centuries) is listed only so far; for later
/// times its onsets are worked out around the time asked about.
/// </summary>
internal sealed class VTimeZoneZone : IcsTimeZone
{
    private const int InitialHorizonYear = 2100;
    private const int MaxOnsetsPerObservance = 20000;

    // Far beyond any real zone (two changes a year for ten thousand years is 20,000), and it bounds the zone as a whole.
    private const int MaxTransitionsPerZone = 100_000;

    // Above this many transitions around one local time, the zone's offsets are tried instead of the neighbourhood's.
    private const int DenseNeighbourhood = 32;

    // The most onsets of one rule walked to answer about one time, past what the list holds.
    private const int MaxOnsetsPerLookup = 50_000;

    private readonly string _id;
    private readonly Observance[] _observances;
    private readonly Onsets[] _onsets; // what each observance has produced so far
    private readonly ExpansionBudget _budget;
    private readonly ExpansionBudget.Allowance _allowance;
    private readonly Func<bool> _retain; // the resolver's bound on what its zones hold together
    private readonly ExpansionReport _report;
    private int _kept;
    private bool _cut; // the shared budget ran out while this zone was being expanded
    private long _completeUntil = long.MaxValue; // the list lacks onsets of some rule after this UTC instant
    private bool _limitReported;
    private bool _starved; // no work is left for onsets past the list
    private readonly bool _offsetsCapped;
    private readonly long[] _offsets; // every distinct offset the observances name, capped
    private readonly long _maxOffset;
    private readonly long _reach; // how far from a time the onsets that can matter to it lie
    private readonly object _gate = new();
    private Transition[] _transitions = [];
    private int _horizon;

    private VTimeZoneZone(string id, Observance[] observances, ExpansionBudget budget, Func<bool> retain, ExpansionReport report)
    {
        _allowance = budget.NewAllowance();
        _retain = retain;
        _id = id;
        _observances = observances;
        _budget = budget;
        _report = report;
        long[] offsets = observances.SelectMany(o => new[] { o.From.Ticks, o.To.Ticks }).Distinct().Take(65).ToArray();
        _offsetsCapped = offsets.Length > 64;
        _offsets = _offsetsCapped ? offsets[..64] : offsets;
        _maxOffset = observances.Max(o => Math.Max(o.From.Ticks, o.To.Ticks));
        _reach = observances.Max(o => Math.Max(Math.Abs(o.From.Ticks), Math.Abs(o.To.Ticks))) + TimeSpan.TicksPerSecond;
        _onsets = new Onsets[observances.Length];
        for (int i = 0; i < observances.Length && !_cut; i++)
        {
            _onsets[i] = Start(observances[i]);
        }

        Build(InitialHorizonYear);
    }

    public override string Id => _id;

    public override ZoneSource Source => ZoneSource.VTimeZone;

    /// <summary>Reads the observances of a VTIMEZONE; null when it has none that carry a start and both offsets.</summary>
    internal static VTimeZoneZone? TryCreate(IcsComponent vtimezone, string id, ExpansionBudget budget, Func<bool> retain, ExpansionReport report)
    {
        List<Observance> list = [];
        bool leftOut = false;
        foreach (IcsComponent o in vtimezone.Observances)
        {
            if (o.Start is not { } start || o.OffsetFrom is not { } from || o.OffsetTo is not { } to)
            {
                leftOut = true;
                continue;
            }

            ReportUnreadable(o, report);

            list.Add(new Observance(start.Value, from.ToTimeSpan(), to.ToTimeSpan(), [.. o.RecurrenceRules], [.. o.RecurrenceDates], [.. o.RecurrencePeriods]));
        }

        if (list.Count == 0)
        {
            return null;
        }

        // A zone that could not be expanded as far as the first horizon is not used at all: half its history would give wrong times.
        VTimeZoneZone zone = new(id, [.. list], budget, retain, report);
        if (leftOut)
        {
            // The times that observance governs are read with another one's offset.
            report.Add(RecurrenceDefectKind.InvalidTimeZone, id);
        }

        return zone._cut ? null : zone;
    }

    // An onset that cannot be read is a change of offset the zone will not have.
    private static void ReportUnreadable(IcsComponent observance, ExpansionReport report)
    {
        foreach (ContentProperty p in observance.Component.FindProperties("RRULE"))
        {
            if (!RecurrenceRule.TryParse(p.Value, null, out _))
            {
                report.Add(RecurrenceDefectKind.InvalidRule, p.Value);
            }
        }

        foreach (ContentProperty p in observance.Component.FindProperties("RDATE"))
        {
            foreach (string v in p.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!IcsTime.TryParse(v, null, out _) && !IcsPeriod.TryParse(v, null, out _))
                {
                    report.Add(RecurrenceDefectKind.InvalidRule, v);
                }
            }
        }
    }

    // The explicit onsets of an observance, and a generator per rule that each later horizon carries on from.
    private Onsets Start(Observance o)
    {
        Onsets onsets = new(o);
        Keep(onsets, o.Start);
        foreach (IcsTime r in o.RDates)
        {
            Keep(onsets, r.Value);
        }

        foreach (IcsPeriod p in o.RPeriods)
        {
            Keep(onsets, p.Start.Value);
        }

        foreach (RecurrenceRule rule in o.Rules)
        {
            if (_cut)
            {
                break;
            }

            ExpansionReport problems = new();
            RuleEngine? engine = RuleEngine.Create(rule, o.Start, false, 100_000, problems, rule.ToString());
            if (engine is not null)
            {
                engine.Share(_allowance);
                onsets.Rules.Add(new OnsetRule(rule, engine));
            }
            else
            {
                foreach (RecurrenceDefect d in problems.Defects)
                {
                    _report.Add(d.Kind, d.Detail);
                }
            }
        }

        return onsets;
    }

    // RFC 5545 §3.6.5: the onset time is local time before the change, so UTC = onset - TZOFFSETFROM.
    private void Keep(Onsets onsets, DateTime wall)
    {
        long utc = wall.Ticks - onsets.Observance.From.Ticks;
        if (_cut || !onsets.Seen.Add(utc))
        {
            return;
        }

        if (_kept >= MaxTransitionsPerZone)
        {
            ReportLimit(); // only dates written out one by one get here
            return;
        }

        // The first test bounds what a resolver holds, the second what the zones with unusually many cost a whole call.
        if ((_kept >= 64 && !_retain()) || (_kept >= ExpansionBudget.FreeTransitions && !_budget.TryKeepTransition()))
        {
            Cut();
            return;
        }

        _kept++;
        onsets.List.Add(new Transition(utc, onsets.Observance.From, onsets.Observance.To));
    }

    private void Build(int horizonYear)
    {
        int before = _kept;
        bool finished = true;
        foreach (Onsets? onsets in _onsets)
        {
            foreach (OnsetRule rule in onsets?.Rules ?? [])
            {
                Extend(onsets!, rule, horizonYear);
                bool full = rule.Engine is not null && (rule.Emitted >= MaxOnsetsPerObservance || _kept >= MaxTransitionsPerZone)
                    && !(rule.Rule.Count <= rule.Emitted);
                if (full && !_cut)
                {
                    rule.Capped = true;
                    _completeUntil = Math.Min(_completeUntil, rule.Last);
                }

                finished &= rule.Engine is null || full;
            }
        }

        // The transitions are gathered and sorted again only when there are new ones.
        if (_kept != before || _horizon == 0)
        {
            List<Transition> all = new(_kept);
            foreach (Onsets? onsets in _onsets)
            {
                all.AddRange(onsets?.List ?? []);
            }

            all.Sort(static (a, b) => a.Utc.CompareTo(b.Utc));
            _transitions = [.. all];
        }

        _horizon = finished || _cut || _kept >= MaxTransitionsPerZone ? int.MaxValue : horizonYear;
    }

    private void Cut()
    {
        _cut = true;
        ReportLimit();
    }

    private void ReportLimit()
    {
        if (!_limitReported)
        {
            _limitReported = true;
            _report.Add(RecurrenceDefectKind.IterationLimit, _id);
        }
    }

    private void Extend(Onsets onsets, OnsetRule r, int horizonYear)
    {
        RecurrenceRule rule = r.Rule;
        while (r.Engine is { } engine && !_cut && r.Emitted < MaxOnsetsPerObservance && _kept < MaxTransitionsPerZone)
        {
            if (r.Pending is not { } wall)
            {
                if (!engine.TryNext(out wall))
                {
                    r.Engine = null;
                    if (engine.OutOfBudget)
                    {
                        Cut();
                    }
                    else if (engine.HitIterationLimit)
                    {
                        _report.Add(RecurrenceDefectKind.IterationLimit, _id);
                    }

                    return;
                }

                r.Pending = wall;
            }

            if (wall.Year > horizonYear)
            {
                return;
            }

            r.Pending = null;
            r.Emitted++;
            if ((rule.Until is { } until && (until.Kind == IcsTimeKind.Utc ? wall.Ticks - onsets.Observance.From.Ticks > until.Value.Ticks : wall > until.Value))
                || (rule.Count is { } c && r.Emitted > c))
            {
                r.Engine = null;
                return;
            }

            _allowance.Credit();
            Keep(onsets, wall);
            r.Last = wall.Ticks - onsets.Observance.From.Ticks;
        }
    }

    private void EnsureHorizon(int year)
    {
        year = Math.Min(year, 9999); // the last year there is
        if (year <= _horizon)
        {
            return;
        }

        lock (_gate)
        {
            if (year > _horizon)
            {
                // Each step at least doubles the distance from 2000, so reaching year 9999 takes a handful of them.
                Build(Math.Min(Math.Max(year + 20, _horizon + (_horizon - 2000)), 9999));
            }
        }
    }

    // The transitions that decide a time: the list, or past what it holds, its neighbourhood of the time plus that of each
    // rule it could not list to the end.
    private Transition[] Around(long ticks)
    {
        Transition[] all = _transitions;
        if (_completeUntil == long.MaxValue || ticks + (4 * TimeSpan.TicksPerDay) + _reach < _completeUntil)
        {
            return all;
        }

        lock (_gate)
        {
            long low = ticks - _reach;
            long high = ticks + _reach;
            all = _transitions;
            int first = Math.Max(0, FirstAfter(all, low) - 1);
            List<Transition> near = [.. all.AsSpan(first, Math.Max(0, FirstAfter(all, high) - first))];
            foreach (Onsets? onsets in _onsets)
            {
                foreach (OnsetRule rule in onsets?.Rules ?? [])
                {
                    if (rule.Capped && !(_starved || Lookup(onsets!.Observance, rule.Rule, rule, low, high, near)))
                    {
                        ReportLimit();
                    }
                }
            }

            if (_starved)
            {
                ReportLimit();
            }

            if (near.Count == 0)
            {
                return all;
            }

            near.Sort(static (a, b) => a.Utc.CompareTo(b.Utc));
            return [.. near];
        }
    }

    // Adds a rule's last onset before low and those up to high. False when they could not be worked out.
    private bool Lookup(Observance o, RecurrenceRule rule, OnsetRule state, long low, long high, List<Transition> near)
    {
        if (rule.Count is not null)
        {
            return false; // counted rules can only be walked from the start
        }

        long from = o.From.Ticks;
        long wallLow = low + from;
        long wallHigh = high + from;
        if (rule.Until is { } until)
        {
            long end = until.Value.Ticks + (until.Kind == IcsTimeKind.Utc ? from : 0);
            wallLow = Math.Min(wallLow, end);
            wallHigh = Math.Min(wallHigh, end);
        }

        // Twice the usual distance between onsets, then further back until one is found.
        long back = Math.Max(TimeSpan.TicksPerSecond, 2 * ((state.Last + from - o.Start.Ticks) / Math.Max(1, state.Emitted)));
        while (true)
        {
            long seek = Math.Clamp(wallLow - back, 0, DateTime.MaxValue.Ticks);
            RuleEngine engine = RuleEngine.Create(rule, o.Start, false, 100_000, new ExpansionReport(), "")!;
            engine.Share(_allowance, 0);
            engine.SeekNear(new DateTime(seek));
            long? previous = null;
            int walked = 0;
            int start = near.Count;
            while (engine.TryNext(out DateTime wall) && wall.Ticks <= wallHigh)
            {
                if (++walked > MaxOnsetsPerLookup)
                {
                    return false;
                }

                if (wall.Ticks <= wallLow)
                {
                    previous = wall.Ticks;
                }
                else
                {
                    near.Add(new Transition(wall.Ticks - from, o.From, o.To));
                }
            }

            if (engine.HitIterationLimit)
            {
                _starved = engine.OutOfBudget;
                return false;
            }

            if (previous is { } p)
            {
                near.Add(new Transition(p - from, o.From, o.To));
                return true;
            }

            if (seek <= o.Start.Ticks)
            {
                return true; // the rule has no onset before the time
            }

            near.RemoveRange(start, near.Count - start);
            back = back > long.MaxValue / 4 ? long.MaxValue : back * 4;
        }
    }

    private static int FirstAfter(Transition[] t, long utcTicks)
    {
        int lo = 0;
        int hi = t.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (t[mid].Utc <= utcTicks)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static TimeSpan OffsetAt(Transition[] t, long utcTicks)
    {
        int i = FirstAfter(t, utcTicks);
        return i == 0 ? t[0].From : t[i - 1].To;
    }

    public override TimeSpan GetUtcOffset(DateTime utc)
    {
        EnsureHorizon(utc.Year + 1);
        return OffsetAt(Around(utc.Ticks), utc.Ticks);
    }

    public override DateTime ToUtc(DateTime local, out LocalTimeState state)
    {
        EnsureHorizon(local.Year + 1);
        long l = local.Ticks;
        Transition[] tr = Around(l);
        long window = 2 * TimeSpan.TicksPerDay;
        int start = Math.Max(0, FirstAfter(tr, l - window) - 1);

        // Candidate offsets are the ones in force around l. An offset is right when it is still in force at the UTC instant it implies.
        Span<long> near = stackalloc long[(2 * DenseNeighbourhood) + 2];
        int n = 0;
        bool dense = tr.Length - start > DenseNeighbourhood && tr[start + DenseNeighbourhood].Utc <= l + window;
        if (!dense)
        {
            if (start == 0)
            {
                n = Offer(near, n, tr[0].From);
            }

            for (int j = start; j < tr.Length && tr[j].Utc <= l + window; j++)
            {
                n = Offer(near, n, tr[j].From);
                n = Offer(near, n, tr[j].To);
            }

            if (n == 0)
            {
                n = Offer(near, n, OffsetAt(tr, l));
            }
        }

        if (dense && _offsetsCapped)
        {
            ReportLimit();
        }

        ReadOnlySpan<long> offsets = dense ? _offsets : near[..n];
        int valid = 0;
        long best = long.MaxValue;
        for (int k = 0; k < offsets.Length; k++)
        {
            long u = l - offsets[k];
            if (OffsetAt(tr, u).Ticks == offsets[k])
            {
                valid++;
                best = Math.Min(best, u);
            }
        }

        if (valid > 0)
        {
            state = valid > 1 ? LocalTimeState.Ambiguous : LocalTimeState.Unique;
            return TimeMath.FromTicks(best, DateTimeKind.Utc);
        }

        // RFC 5545 §3.3.5: a local time inside the gap is read with the offset before the gap.
        state = LocalTimeState.Skipped;
        // A gap holding l starts less than the largest offset before it.
        for (int j = Math.Max(start, FirstAfter(tr, l - _maxOffset - 1)); j < tr.Length && tr[j].Utc <= l + window; j++)
        {
            if (tr[j].Utc + tr[j].From.Ticks <= l && l < tr[j].Utc + tr[j].To.Ticks)
            {
                return TimeMath.FromTicks(l - tr[j].From.Ticks, DateTimeKind.Utc);
            }
        }

        return TimeMath.FromTicks(l - OffsetAt(tr, l).Ticks, DateTimeKind.Utc);
    }

    private static int Offer(Span<long> offsets, int n, TimeSpan o)
    {
        for (int k = 0; k < n; k++)
        {
            if (offsets[k] == o.Ticks)
            {
                return n;
            }
        }

        if (n < offsets.Length)
        {
            offsets[n++] = o.Ticks;
        }

        return n;
    }

    private readonly record struct Transition(long Utc, TimeSpan From, TimeSpan To);

    private sealed class Onsets(Observance observance)
    {
        internal Observance Observance { get; } = observance;

        internal HashSet<long> Seen { get; } = [];

        internal List<Transition> List { get; } = [];

        internal List<OnsetRule> Rules { get; } = [];
    }

    private sealed class OnsetRule(RecurrenceRule rule, RuleEngine engine)
    {
        internal RecurrenceRule Rule { get; } = rule;

        internal RuleEngine? Engine { get; set; } = engine; // null once the rule has nothing more to give

        internal DateTime? Pending { get; set; } // generated past the horizon

        internal int Emitted { get; set; }

        internal bool Capped { get; set; } // the list is full and the rule has more

        internal long Last { get; set; } = long.MinValue; // the UTC instant of the last onset listed
    }

    private sealed record Observance(DateTime Start, TimeSpan From, TimeSpan To, RecurrenceRule[] Rules, IcsTime[] RDates, IcsPeriod[] RPeriods);
}
