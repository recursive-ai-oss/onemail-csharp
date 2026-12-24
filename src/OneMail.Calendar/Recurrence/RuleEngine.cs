using RecursiveAI.OneMail.Calendar.Ics;

namespace RecursiveAI.OneMail.Calendar.Recurrence;

/// <summary>
/// Generates the wall-clock instants of one recurrence rule (RFC 5545 §3.3.10) in ascending order, period by period.
/// It knows nothing about zones: a period is a year, month, week, day, hour, minute or second counted from DTSTART in
/// steps of INTERVAL, the BYxxx parts expand or limit the period as the table in §3.3.10 says, and BYSETPOS picks from what
/// is left. Invalid dates (February 30, a fifth Monday in a four-Monday month) are never generated, so they are never counted.
/// </summary>
internal sealed class RuleEngine
{
    private const long TicksPerDay = TimeSpan.TicksPerDay;
    private const long TicksPerHour = TimeSpan.TicksPerHour;
    private const long TicksPerMinute = TimeSpan.TicksPerMinute;
    private const long TicksPerSecond = TimeSpan.TicksPerSecond;

    // The end of 9999-12-31. A week, the only period that can run past it (or begin before year 1), is filled whole, so that
    // BYSETPOS counts the same positions there as anywhere else; instants past the end are then cut off.
    private static readonly long MaxTicks = DateTime.MaxValue.Ticks;
    private static readonly long LastDay = MaxTicks / TicksPerDay;

    private readonly RecurrenceFrequency _freq;
    private readonly int _interval;
    private readonly int _wkst;
    private readonly DateTime _dt;
    private readonly long _dtTicks;
    private readonly long _maxEmptyPeriods;

    private readonly bool[] _months = new bool[13];
    private readonly bool _hasMonths;
    private readonly int[] _monthDays;
    private readonly int[] _yearDays;
    private readonly int[] _weekNos;
    private readonly bool[] _plainDays = new bool[7];
    private readonly bool[]? _ordinalDays; // indexed by OrdinalIndex
    private readonly bool _hasWeekdays;
    private readonly bool _ordinalInMonth;
    private readonly int[] _setPos;
    private readonly int[] _hours;
    private readonly int[] _minutes;
    private readonly int[] _seconds;
    private readonly bool _limitHour;
    private readonly bool _limitMinute;
    private readonly bool _limitSecond;
    private readonly bool _isDate;

    // A period's instants are every base (the matching days, or the one hour, minute or second) plus every combination of the time
    // offsets, so they are worked out by position and never listed: a year of seconds is 31 million of them.
    private readonly List<long> _days = new(64);
    private readonly long[] _hourOffsets;
    private readonly long[] _minuteOffsets;
    private readonly long[] _secondOffsets;
    private readonly int _perBase;
    private readonly List<long> _picked = []; // what BYSETPOS chose from the period
    private readonly List<long> _chosen = []; // the same before ordering
    private long _floor; // instants before this are not produced
    private long _n;
    private int _pos;
    private int _count;
    private long _emptyRun;
    private ExpansionBudget.Allowance? _allowance;
    private int _free = ExpansionBudget.FreeUnits;
    private int _examined; // days looked at to fill the period
    private long _worked; // days and periods tried so far
    private bool _checkedForNever;
    private bool? _produces; // whether the rule can produce at all, once looked at
    private int _looked; // days the look has examined and not yet paid for

    // Week-numbering cache (BYWEEKNO): the day number on which week 1 starts, for the year before, of and after _wkYear.
    private int _wkYear = -1;
    private long _w1Prev;
    private long _w1Cur;
    private long _w1Next;

    private RuleEngine(RecurrenceRule rule, DateTime dtstart, bool isDate, long maxEmptyPeriods, ExpansionReport report, string ruleText)
    {
        _freq = rule.Frequency;
        _interval = rule.Interval;
        _wkst = (int)(rule.WeekStart ?? DayOfWeek.Monday);
        _dt = dtstart;
        _dtTicks = dtstart.Ticks;
        _floor = _dtTicks;
        _isDate = isDate;
        _maxEmptyPeriods = maxEmptyPeriods;

        foreach (int m in rule.ByMonth)
        {
            _months[m] = true;
            _hasMonths = true;
        }

        _monthDays = Sorted(rule.ByMonthDay);
        _yearDays = Sorted(rule.ByYearDay);
        _weekNos = Sorted(rule.ByWeekNo);
        _setPos = Sorted(rule.BySetPos);

        bool ordinalsAllowed = _freq == RecurrenceFrequency.Monthly || (_freq == RecurrenceFrequency.Yearly && rule.ByWeekNo.Count == 0);
        _ordinalInMonth = _freq == RecurrenceFrequency.Monthly || (_freq == RecurrenceFrequency.Yearly && _hasMonths);
        bool[]? ordinals = null;
        bool ignored = false;
        foreach (WeekdayNumber wd in rule.ByDay)
        {
            if (wd.Ordinal is { } o)
            {
                if (ordinalsAllowed)
                {
                    ordinals ??= new bool[7 * OrdinalSpan];
                    ordinals[OrdinalIndex(o, (int)wd.Day)] = true;
                    continue;
                }

                ignored = true;
            }

            _plainDays[(int)wd.Day] = true;
        }

        if (ignored)
        {
            report.Add(RecurrenceDefectKind.OrdinalIgnored, ruleText);
        }

        _ordinalDays = ordinals;
        _hasWeekdays = rule.ByDay.Count > 0;

        // RFC 5545 §3.3.10: what the rule leaves out is taken from DTSTART.
        bool daySpec = rule.ByWeekNo.Count > 0 || rule.ByYearDay.Count > 0 || rule.ByMonthDay.Count > 0 || rule.ByDay.Count > 0;
        if (!daySpec)
        {
            switch (_freq)
            {
                case RecurrenceFrequency.Yearly:
                    if (!_hasMonths)
                    {
                        _months[dtstart.Month] = true;
                        _hasMonths = true;
                    }

                    _monthDays = [dtstart.Day];
                    break;
                case RecurrenceFrequency.Monthly:
                    _monthDays = [dtstart.Day];
                    break;
                case RecurrenceFrequency.Weekly:
                    _plainDays[(int)dtstart.DayOfWeek] = true;
                    _hasWeekdays = true;
                    break;
                default:
                    break;
            }
        }
        else if (rule.ByWeekNo.Count > 0 && rule.ByYearDay.Count == 0 && rule.ByMonthDay.Count == 0 && rule.ByDay.Count == 0)
        {
            _plainDays[(int)dtstart.DayOfWeek] = true;
            _hasWeekdays = true;
        }

        bool timeRuleOnDate = isDate && (rule.ByHour.Count > 0 || rule.ByMinute.Count > 0 || rule.BySecond.Count > 0 || _freq <= RecurrenceFrequency.Hourly);
        if (timeRuleOnDate)
        {
            report.Add(RecurrenceDefectKind.TimeRuleOnDate, ruleText);
        }

        _hours = isDate || rule.ByHour.Count == 0 ? [dtstart.Hour] : Sorted(rule.ByHour);
        _minutes = isDate || rule.ByMinute.Count == 0 ? [dtstart.Minute] : Sorted(rule.ByMinute);
        _seconds = isDate || rule.BySecond.Count == 0 ? [dtstart.Second] : Sorted(rule.BySecond);
        _limitHour = !isDate && rule.ByHour.Count > 0 && _freq <= RecurrenceFrequency.Hourly;
        _limitMinute = !isDate && rule.ByMinute.Count > 0 && _freq <= RecurrenceFrequency.Minutely;
        _limitSecond = !isDate && rule.BySecond.Count > 0 && _freq <= RecurrenceFrequency.Secondly;

        // The parts coarser than the period are already in its base; the finer ones are offsets from it. The lists are sorted and a
        // step of one part is at least as long as all of the next (second 60 ties with the next minute), so positions run in time order.
        _hourOffsets = _freq >= RecurrenceFrequency.Daily ? Offsets(_hours, TicksPerHour) : [0];
        _minuteOffsets = _freq >= RecurrenceFrequency.Hourly ? Offsets(_minutes, TicksPerMinute) : [0];
        _secondOffsets = _freq >= RecurrenceFrequency.Minutely ? Offsets(_seconds, TicksPerSecond) : [0];
        _perBase = _hourOffsets.Length * _minuteOffsets.Length * _secondOffsets.Length;
    }

    // RFC 5545 §3.3.10: an ordinal weekday runs from -53 to 53.
    private const int OrdinalSpan = 107;

    private static int OrdinalIndex(int ordinal, int day) => (day * OrdinalSpan) + ordinal + 53;

    private static long[] Offsets(int[] values, long ticks) => Array.ConvertAll(values, v => v * ticks);

    /// <summary>Set when the rule stopped because it went too many periods without producing an instance, or the work the expansion allows ran out.</summary>
    internal bool HitIterationLimit { get; private set; }

    /// <summary>Set when it was the shared budget that ran out, so the rule may well have had more to give.</summary>
    internal bool OutOfBudget { get; private set; }

    /// <summary>Checks a rule's parts and builds the generator, or reports why it cannot.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="dtstart">The series start as a wall-clock value.</param>
    /// <param name="isDate">True when the start is a DATE.</param>
    /// <param name="maxEmptyPeriods">The iteration limit.</param>
    /// <param name="report">Receives defects.</param>
    /// <param name="ruleText">The rule as written, for defect details.</param>
    /// <returns>The generator, or null when the rule is invalid.</returns>
    internal static RuleEngine? Create(RecurrenceRule rule, DateTime dtstart, bool isDate, long maxEmptyPeriods, ExpansionReport report, string ruleText)
    {
        if (rule.RScale is not null && !string.Equals(rule.RScale, "GREGORIAN", StringComparison.OrdinalIgnoreCase))
        {
            report.Add(RecurrenceDefectKind.UnsupportedRScale, ruleText);
            return null;
        }

        if (!Valid(rule.BySecond, 0, 59, false) || !Valid(rule.ByMinute, 0, 59, false) || !Valid(rule.ByHour, 0, 23, false)
            || !Valid(rule.ByMonth, 1, 12, false) || !Valid(rule.ByMonthDay, 1, 31, true) || !Valid(rule.ByYearDay, 1, 366, true)
            || !Valid(rule.ByWeekNo, 1, 53, true) || !Valid(rule.BySetPos, 1, 366, true) || rule.Count is 0
            || rule.ByDay.Any(d => d.Ordinal is { } o && (o == 0 || Math.Abs(o) > 53)))
        {
            report.Add(RecurrenceDefectKind.InvalidRule, ruleText);
            return null;
        }

        return new RuleEngine(rule, dtstart, isDate, maxEmptyPeriods, report, ruleText);
    }

    private static bool Valid(IReadOnlyList<int> values, int min, int max, bool signed)
    {
        foreach (int v in values)
        {
            int a = signed ? Math.Abs(v) : v;
            if (a < min || a > max)
            {
                return false;
            }
        }

        return true;
    }

    private static int[] Sorted(IReadOnlyList<int> values)
    {
        int[] a = [.. values.Distinct()];
        Array.Sort(a);
        return a;
    }

    /// <summary>Jumps close to the period holding <paramref name="wall"/>. Only valid before the first <see cref="TryNext"/>, and only when COUNT does not need the skipped instances.</summary>
    /// <param name="wall">The wall-clock time to approach.</param>
    internal void SeekNear(DateTime wall)
    {
        if (wall.Ticks <= _dtTicks)
        {
            return;
        }

        long idx;
        switch (_freq)
        {
            case RecurrenceFrequency.Yearly:
                idx = (wall.Year - _dt.Year) / _interval;
                break;
            case RecurrenceFrequency.Monthly:
                idx = (((wall.Year * 12L) + wall.Month) - ((_dt.Year * 12L) + _dt.Month)) / _interval;
                break;
            case RecurrenceFrequency.Weekly:
                idx = ((wall.Ticks / TicksPerDay) - WeekStartDay(_dt)) / (7L * _interval);
                break;
            case RecurrenceFrequency.Daily:
                idx = ((wall.Ticks / TicksPerDay) - (_dtTicks / TicksPerDay)) / _interval;
                break;
            default:
                idx = (wall.Ticks - Base()) / Step();
                break;
        }

        _n = Math.Max(_n, idx - 1);
        _floor = wall.Ticks;
    }

    /// <summary>Produces the next instant, or false when the rule is exhausted (range or iteration limit).</summary>
    /// <param name="wall">The instant as a wall-clock value.</param>
    /// <returns>False at the end.</returns>
    internal bool TryNext(out DateTime wall)
    {
        while (true)
        {
            while (_pos < _count)
            {
                if (_pos > 0 && !Spend(1))
                {
                    wall = default;
                    return false;
                }

                long t = At(_pos++);
                if (t >= _floor)
                {
                    _emptyRun = 0;
                    wall = new DateTime(t, DateTimeKind.Unspecified);
                    return true;
                }
            }

            if (HitIterationLimit || !FillNext())
            {
                wall = default;
                return false;
            }
        }
    }

    private bool FillNext()
    {
        _days.Clear();
        _picked.Clear();
        _count = 0;
        _pos = 0;
        _examined = 0;

        // A rule still walking after its own units may be one that can never produce anything. Looked at once, and only then,
        // so that rules that produce pay nothing for it.
        // More than its own units, so that the account behind it has just answered.
        if (!_checkedForNever && _worked > ExpansionBudget.FreeUnits)
        {
            _checkedForNever = true;
            if (EndIfNever() || HitIterationLimit)
            {
                return false;
            }
        }

        if (_emptyRun++ >= _maxEmptyPeriods)
        {
            HitIterationLimit = true;
            return false;
        }

        long n = _n;
        bool ok = _freq switch
        {
            RecurrenceFrequency.Yearly => FillYear(n),
            RecurrenceFrequency.Monthly => FillMonth(n),
            RecurrenceFrequency.Weekly => FillWeek(n),
            RecurrenceFrequency.Daily => FillDay(n),
            _ => FillTimePeriod(n),
        };
        if (!ok)
        {
            return false;
        }

        if (_n == n)
        {
            _n = n + 1;
        }

        _worked += Math.Max(1, _examined);
        if (!Spend(Math.Max(1, _examined)))
        {
            return false;
        }

        // BYMONTHDAY=31,-1 names the same day twice; an instance counts once.
        int kept = 0;
        for (int i = 0; i < _days.Count; i++)
        {
            if (kept == 0 || _days[i] != _days[kept - 1])
            {
                _days[kept++] = _days[i];
            }
        }

        _days.RemoveRange(kept, _days.Count - kept);
        _count = _days.Count * _perBase;
        if (_setPos.Length > 0 && _count > 0)
        {
            // A long list of positions is work of its own, however few of them the period has.
            if (_setPos.Length > 8 && !Spend(_setPos.Length))
            {
                return false;
            }

            ApplySetPos();
        }

        while (_count > 0 && At(_count - 1) > MaxTicks)
        {
            _count--;
        }

        SkipToFloor();
        return true;
    }

    // Ends a rule that can never produce an instance, with the outcome walking it to the end would have had: the iteration limit
    // when it has at least that many periods left, otherwise silence at the end of the calendar. False when it may produce.
    private bool EndIfNever()
    {
        if (_produces is null)
        {
            // The look is work like the walk, paid from the same account, and given up when that runs out.
            bool produces = _freq < RecurrenceFrequency.Daily ? SomeShortPeriodProduces() : SomeLongPeriodProduces();
            if (HitIterationLimit || !Spend(_looked))
            {
                return false;
            }

            _produces = produces;
        }

        if (_produces.Value)
        {
            return false;
        }

        long limit = _maxEmptyPeriods - _emptyRun;
        if (PeriodsLeft(limit) >= limit)
        {
            HitIterationLimit = true;
        }

        return true;
    }

    // The calendar, weekdays and week numbers included, repeats every 400 years: 146,097 days, a whole number of weeks. The periods
    // INTERVAL visits are, within one such cycle, those a multiple of gcd(INTERVAL, cycle) from the first one, so a rule that
    // produces nothing in any of these never does.
    private const int CycleDays = 146_097;

    private static readonly long CycleStart = new DateTime(2000, 1, 1).Ticks / TicksPerDay;

    private bool SomeLongPeriodProduces()
    {
        // A period produces when it holds an instance, and with BYSETPOS when it holds enough of them for one position.
        long fewest = 1;
        if (_setPos.Length > 0)
        {
            fewest = long.MaxValue;
            foreach (int p in _setPos)
            {
                fewest = Math.Min(fewest, Math.Abs((long)p));
            }
        }

        long days = (fewest + _perBase - 1) / _perBase;
        switch (_freq)
        {
            case RecurrenceFrequency.Yearly:
                long everyYear = Gcd(_interval, 400);
                for (int y = 2000; y < 2400; y++)
                {
                    if ((y - _dt.Year) % everyYear == 0 && HasDays(new DateTime(y, 1, 1).Ticks / TicksPerDay, DateTime.IsLeapYear(y) ? 366 : 365, days))
                    {
                        return true;
                    }
                }

                return false;
            case RecurrenceFrequency.Monthly:
                long everyMonth = Gcd(_interval, 400 * 12);
                long first = (_dt.Year * 12L) + _dt.Month - 1;
                for (int month = 2000 * 12; month < 2400 * 12; month++)
                {
                    int y = month / 12;
                    int m = (month % 12) + 1;
                    if ((month - first) % everyMonth == 0 && (!_hasMonths || _months[m])
                        && HasDays(new DateTime(y, m, 1).Ticks / TicksPerDay, DateTime.DaysInMonth(y, m), days))
                    {
                        return true;
                    }
                }

                return false;
            case RecurrenceFrequency.Weekly:
                return SomeRunHasDays(WeekStartDay(_dt), 7 * Gcd(_interval, CycleDays / 7), 7, days);
            default:
                return SomeRunHasDays(_dtTicks / TicksPerDay, Gcd(_interval, CycleDays), 1, days);
        }
    }

    private bool PayForADay()
    {
        if (++_looked < ExpansionBudget.FreeUnits)
        {
            return true;
        }

        _looked = 0;
        return Spend(ExpansionBudget.FreeUnits);
    }

    // Weeks or days: those a multiple of "every" days from the first, through one cycle.
    private bool SomeRunHasDays(long firstDay, long every, int length, long days)
    {
        for (long day = CycleStart + Mod(firstDay - CycleStart, every); day < CycleStart + CycleDays; day += every)
        {
            if (HasDays(day, length, days))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasDays(long startDay, int length, long wanted)
    {
        if (wanted > length)
        {
            return false;
        }

        for (int i = 0; i < length; i++)
        {
            if (!PayForADay() || (DayMatches(startDay + i) && --wanted == 0))
            {
                return true; // found, or no work left to find out with
            }
        }

        return false;
    }

    // Below a day a period starts at Base + n * step. Within a cycle those are the seconds congruent to Base modulo
    // G = gcd(step, cycle). Split into day d and time of day t: t must be congruent to Base modulo g = gcd(G, 86400), and each such
    // time that BYHOUR, BYMINUTE and BYSECOND allow fixes d modulo G / g, which divides the days of the cycle.
    private bool SomeShortPeriodProduces()
    {
        long unit = _freq switch
        {
            RecurrenceFrequency.Hourly => TicksPerHour,
            RecurrenceFrequency.Minutely => TicksPerMinute,
            _ => TicksPerSecond,
        };
        if (_interval > MaxTicks / unit)
        {
            return true; // a step past what a tick count holds: left to the walk
        }

        // Each period is one base, so it holds the same number of instants wherever it falls.
        if (_setPos.Length > 0 && Array.TrueForAll(_setPos, p => Math.Abs((long)p) > _perBase))
        {
            return false;
        }

        const int DaySeconds = 86_400;
        long origin = Base() / TicksPerSecond;
        long repeat = Gcd(Step() / TicksPerSecond, (long)CycleDays * DaySeconds);
        long sameTime = Gcd(repeat, DaySeconds);
        long dayModulus = repeat / sameTime;
        long inverse = Inverse(DaySeconds / sameTime, dayModulus);
        bool[] reached = new bool[dayModulus];
        long residues = 0;
        int tried = 0;
        for (long time = origin % sameTime; time < DaySeconds && residues < dayModulus; time += sameTime, tried++)
        {
            if (TimeAllowed(time * TicksPerSecond))
            {
                long residue = Mod((origin - time) / sameTime, dayModulus) * inverse % dayModulus;
                if (!reached[residue])
                {
                    reached[residue] = true;
                    residues++;
                }
            }
        }

        _looked += tried / 16; // trying a time of day is far cheaper than a day
        for (long day = CycleStart; residues > 0 && day < CycleStart + CycleDays; day++)
        {
            if (reached[day % dayModulus] && (!PayForADay() || DayMatches(day)))
            {
                return true;
            }
        }

        return false;
    }

    // The periods the walk would still try, exact unless it is at least "enough", when only that much is promised.
    private long PeriodsLeft(long enough)
    {
        switch (_freq)
        {
            case RecurrenceFrequency.Yearly:
                long year = _dt.Year + (_n * _interval);
                return year > 9999 ? 0 : ((9999 - year) / _interval) + 1;
            case RecurrenceFrequency.Monthly:
                long month = (_dt.Year * 12L) + (_dt.Month - 1) + (_n * _interval);
                long lastMonth = (9999 * 12L) + 11;
                return month > lastMonth ? 0 : ((lastMonth - month) / _interval) + 1;
            case RecurrenceFrequency.Weekly:
                long week = WeekStartDay(_dt) + (7L * _interval * _n);
                return week > LastDay ? 0 : ((LastDay - week) / (7L * _interval)) + 1;
            case RecurrenceFrequency.Daily:
                long day = (_dtTicks / TicksPerDay) + (_interval * _n);
                return day > LastDay ? 0 : ((LastDay - day) / _interval) + 1;
            default:
                break;
        }

        long step = Step();
        long origin = Base();
        if (_n > MaxTicks / step || origin + (_n * step) > MaxTicks)
        {
            return 0;
        }

        long start = origin + (_n * step);
        long periods = ((MaxTicks - start) / step) + 1;
        long firstDay = start / TicksPerDay;
        if (step >= TicksPerDay)
        {
            return periods;
        }

        // Every day left is tried at least once.
        if (LastDay - firstDay + 1 >= enough)
        {
            return LastDay - firstDay + 1;
        }

        // A day that cannot match is passed over in one try; the others are tried period by period.
        long tries = 0;
        for (long d = firstDay; d <= LastDay && tries < enough; d++)
        {
            long from = Math.Max(start, d * TicksPerDay);
            tries += DayMatches(d) ? ((((d + 1) * TicksPerDay) - 1 - origin) / step) - ((from - origin + step - 1) / step) + 1 : 1;
        }

        return tries;
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    private static long Mod(long a, long m) => ((a % m) + m) % m;

    // The inverse of a modulo m, for a and m without a common factor (extended Euclid); 0 when m is 1.
    private static long Inverse(long a, long m)
    {
        long r = m;
        long next = a % m;
        long t = 0;
        long nextT = 1;
        while (next != 0)
        {
            long q = r / next;
            (r, next) = (next, r - (q * next));
            (t, nextT) = (nextT, t - (q * nextT));
        }

        return Mod(t, m);
    }

    /// <summary>Takes over what another generator of the same rule and start has found out about it.</summary>
    /// <param name="other">The other generator.</param>
    internal void Learn(RuleEngine other) => _produces ??= other._produces;

    /// <summary>Makes the rule draw on the account of its event or zone once its own units are spent.</summary>
    /// <param name="allowance">The account.</param>
    /// <param name="free">The units of its own the rule has first.</param>
    internal void Share(ExpansionBudget.Allowance allowance, int free = ExpansionBudget.FreeUnits)
    {
        _allowance = allowance;
        _free = free;
    }

    private bool Spend(int units)
    {
        if (_free >= units)
        {
            _free -= units;
            return true;
        }

        units -= _free;
        _free = 0;
        if (_allowance is null || _allowance.TrySpend(units))
        {
            return true;
        }

        HitIterationLimit = true;
        OutOfBudget = true;
        _count = 0;
        return false;
    }

    // The instant at a position of the period, in time order.
    private long At(int i)
    {
        if (_picked.Count > 0)
        {
            return _picked[i];
        }

        int k = i % _perBase;
        int s = _secondOffsets.Length;
        int ms = _minuteOffsets.Length * s;
        return _days[i / _perBase] + _hourOffsets[k / ms] + _minuteOffsets[k % ms / s] + _secondOffsets[k % s];
    }

    // Goes straight to the first instant at or after the floor: the part of a period before it can be millions of instants.
    private void SkipToFloor()
    {
        if (_count == 0 || At(0) >= _floor)
        {
            return;
        }

        if (At(_count - 1) >= _dtTicks)
        {
            _emptyRun = 0; // the period does hold instances of the series, even if all come before the floor
        }

        int lo = 0;
        int hi = _count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (At(mid) < _floor)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        _pos = lo;
    }

    // ---- Periods that hold whole days ----

    private bool FillYear(long n)
    {
        long year = _dt.Year + (n * _interval);
        if (year > 9999)
        {
            return false;
        }

        int y = (int)year;
        bool simple = _weekNos.Length == 0 && _yearDays.Length == 0 && !_hasWeekdays;
        if (simple)
        {
            for (int m = 1; m <= 12; m++)
            {
                if (!_hasMonths || _months[m])
                {
                    AddMonthDays(y, m);
                }
            }
        }
        else if (_hasMonths && _weekNos.Length == 0 && _yearDays.Length == 0)
        {
            // BYMONTH with BYDAY: DayMatches decides each day alone, so only the selected months need scanning (about a twelfth of the year).
            for (int m = 1; m <= 12; m++)
            {
                if (_months[m])
                {
                    ScanDays(new DateTime(y, m, 1).Ticks / TicksPerDay, DateTime.DaysInMonth(y, m));
                }
            }
        }
        else
        {
            ScanDays(new DateTime(y, 1, 1).Ticks / TicksPerDay, DateTime.IsLeapYear(y) ? 366 : 365);
        }

        return true;
    }

    private bool FillMonth(long n)
    {
        long mi = (_dt.Year * 12L) + (_dt.Month - 1) + (n * _interval);
        long year = mi / 12;
        if (year > 9999)
        {
            return false;
        }

        int y = (int)year;
        int m = (int)(mi % 12) + 1;
        if (_hasMonths && !_months[m])
        {
            return true;
        }

        if (_weekNos.Length == 0 && _yearDays.Length == 0 && !_hasWeekdays)
        {
            AddMonthDays(y, m);
        }
        else
        {
            ScanDays(new DateTime(y, m, 1).Ticks / TicksPerDay, DateTime.DaysInMonth(y, m));
        }

        return true;
    }

    private bool FillWeek(long n)
    {
        long start = WeekStartDay(_dt) + (7L * _interval * n);
        if (start > LastDay)
        {
            return false;
        }

        ScanDays(start, 7);
        return true;
    }

    private bool FillDay(long n)
    {
        long day = (_dtTicks / TicksPerDay) + (_interval * n);
        if (day > LastDay)
        {
            return false;
        }

        ScanDays(day, 1);
        return true;
    }

    // Months of a simple rule (no weekday, week number or year day): the BYMONTHDAY days, or DTSTART's day through the defaults.
    private void AddMonthDays(int y, int m)
    {
        int dim = DateTime.DaysInMonth(y, m);
        long first = new DateTime(y, m, 1).Ticks;
        int before = _days.Count;
        if (_monthDays.Length == 0)
        {
            _examined += dim;
            for (int d = 1; d <= dim; d++)
            {
                _days.Add(first + ((d - 1) * TicksPerDay));
            }

            return;
        }

        _examined += _monthDays.Length;
        foreach (int md in _monthDays)
        {
            int d = md > 0 ? md : dim + md + 1;
            if (d >= 1 && d <= dim)
            {
                _days.Add(first + ((d - 1) * TicksPerDay));
            }
        }

        if (_days.Count - before > 1)
        {
            _days.Sort(before, _days.Count - before, null);
        }
    }

    private void ScanDays(long startDay, int count)
    {
        _examined += count;
        for (int i = 0; i < count; i++)
        {
            long dayNumber = startDay + i;
            if (DayMatches(dayNumber))
            {
                _days.Add(dayNumber * TicksPerDay);
            }
        }
    }

    private bool DayMatches(long dayNumber)
    {
        // The calendar repeats every 400 years, weekdays included: a day just outside the range is judged by its twin inside.
        dayNumber += dayNumber < 0 ? CycleDays : dayNumber > LastDay ? -CycleDays : 0;
        DateTime date = new(dayNumber * TicksPerDay);
        int month = date.Month;
        if (_hasMonths && !_months[month])
        {
            return false;
        }

        int day = date.Day;
        int dow = (int)((dayNumber + 1) % 7);
        int doy = date.DayOfYear;
        int dim = 0;
        int diy = 0;

        if (_monthDays.Length > 0)
        {
            dim = DateTime.DaysInMonth(date.Year, month);
            if (!Contains(_monthDays, day, day - dim - 1))
            {
                return false;
            }
        }

        if (_yearDays.Length > 0)
        {
            diy = DateTime.IsLeapYear(date.Year) ? 366 : 365;
            if (!Contains(_yearDays, doy, doy - diy - 1))
            {
                return false;
            }
        }

        if (_weekNos.Length > 0)
        {
            (int week, int weeks) = WeekOf(date.Year, dayNumber);
            if (!Contains(_weekNos, week, week - weeks - 1))
            {
                return false;
            }
        }

        if (_hasWeekdays)
        {
            if (_plainDays[dow])
            {
                return true;
            }

            if (_ordinalDays is not null)
            {
                // RFC 5545 §3.3.10: within MONTHLY, or YEARLY with BYMONTH, the ordinal counts in the month; otherwise in the year.
                int from;
                int to;
                if (_ordinalInMonth)
                {
                    dim = dim == 0 ? DateTime.DaysInMonth(date.Year, month) : dim;
                    from = ((day - 1) / 7) + 1;
                    to = -(((dim - day) / 7) + 1);
                }
                else
                {
                    diy = diy == 0 ? (DateTime.IsLeapYear(date.Year) ? 366 : 365) : diy;
                    from = ((doy - 1) / 7) + 1;
                    to = -(((diy - doy) / 7) + 1);
                }

                if ((from <= 53 && _ordinalDays[OrdinalIndex(from, dow)]) || (to >= -53 && _ordinalDays[OrdinalIndex(to, dow)]))
                {
                    return true;
                }
            }

            return false;
        }

        return true;
    }

    // True when the sorted list holds the value or its negative-form twin.
    private static bool Contains(int[] sorted, int positive, int negative) =>
        Array.BinarySearch(sorted, positive) >= 0 || Array.BinarySearch(sorted, negative) >= 0;

    // ISO 8601 style week numbering with the rule's WKST (RFC 5545 §3.3.10, BYWEEKNO): week 1 is the first week with at least four days in the year.
    private (int Week, int Weeks) WeekOf(int year, long dayNumber)
    {
        if (_wkYear != year)
        {
            _wkYear = year;
            _w1Prev = Week1Start(year - 1);
            _w1Cur = Week1Start(year);
            _w1Next = Week1Start(year + 1);
        }

        if (dayNumber < _w1Cur)
        {
            return ((int)((dayNumber - _w1Prev) / 7) + 1, (int)((_w1Cur - _w1Prev) / 7));
        }

        if (dayNumber >= _w1Next)
        {
            return ((int)((dayNumber - _w1Next) / 7) + 1, (int)((Week1Start(year + 2) - _w1Next) / 7));
        }

        return ((int)((dayNumber - _w1Cur) / 7) + 1, (int)((_w1Next - _w1Cur) / 7));
    }

    private long Week1Start(int year)
    {
        // The years just outside the range, by the 400-year cycle.
        int shift = year < 1 ? 1 : year > 9999 ? -1 : 0;
        long jan4 = (new DateTime(year + (400 * shift), 1, 4).Ticks / TicksPerDay) - ((long)CycleDays * shift);
        int dow = (int)((jan4 + 1) % 7);
        return jan4 - ((dow - _wkst + 7) % 7);
    }

    private long WeekStartDay(DateTime d)
    {
        long day = d.Ticks / TicksPerDay;
        return day - ((((int)((day + 1) % 7)) - _wkst + 7) % 7);
    }

    // ---- Periods shorter than a day ----

    // A step longer than the whole calendar is held just past it: a huge INTERVAL would otherwise overflow.
    private long Step()
    {
        long unit = _freq switch
        {
            RecurrenceFrequency.Hourly => TicksPerHour,
            RecurrenceFrequency.Minutely => TicksPerMinute,
            _ => TicksPerSecond,
        };
        return _interval > MaxTicks / unit ? MaxTicks + 1 : unit * _interval;
    }

    private long Base() => _dtTicks - (_dtTicks % (_freq switch
    {
        RecurrenceFrequency.Hourly => TicksPerHour,
        RecurrenceFrequency.Minutely => TicksPerMinute,
        _ => TicksPerSecond,
    }));

    private bool FillTimePeriod(long n)
    {
        long step = Step();
        long start = Base() + (n * step);
        if (start > MaxTicks || n > (MaxTicks / step))
        {
            return false;
        }

        long dayNumber = start / TicksPerDay;
        if (!DayMatches(dayNumber))
        {
            // Nothing on this day can match: jump to the first period of the next day instead of stepping through all of it.
            long nextDay = (dayNumber + 1) * TicksPerDay;
            _n = Math.Max(n + 1, ((nextDay - Base()) + step - 1) / step);
            return true;
        }

        if (TimeAllowed(start % TicksPerDay))
        {
            _days.Add(start);
        }

        return true;
    }

    // RFC 5545 §3.3.10: the time parts that limit a period shorter than a day.
    private bool TimeAllowed(long inDay) =>
        (!_limitHour || Array.IndexOf(_hours, (int)(inDay / TicksPerHour)) >= 0)
        && (!_limitMinute || Array.IndexOf(_minutes, (int)(inDay % TicksPerHour / TicksPerMinute)) >= 0)
        && (!_limitSecond || Array.IndexOf(_seconds, (int)(inDay % TicksPerMinute / TicksPerSecond)) >= 0);

    // RFC 5545 §3.3.10, BYSETPOS: 1 is the first instant of the period's sorted set, -1 the last.
    private void ApplySetPos()
    {
        int count = _count;
        List<long> chosen = _chosen;
        chosen.Clear();
        foreach (int p in _setPos)
        {
            int i = p > 0 ? p - 1 : count + p;
            if (i >= 0 && i < count)
            {
                chosen.Add(At(i));
            }
        }

        chosen.Sort();
        foreach (long t in chosen)
        {
            if (_picked.Count == 0 || t != _picked[^1])
            {
                _picked.Add(t);
            }
        }

        _count = _picked.Count;
    }
}
