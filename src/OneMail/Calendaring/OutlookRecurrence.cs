using System.Globalization;
using System.Text;

namespace RecursiveAI.OneMail.Calendaring;

/// <summary>
/// The days an Outlook recurrence covers, and its mapping to an iCalendar RRULE (MS-OXOCAL 2.2.1.44.1.2 for the valid days,
/// MS-OXCICAL 2.1.3.2.2 for the RRULE templates). Expansion into occurrences is left to the <c>.Calendar</c> recurrence engine;
/// here the first instance is anchored, a series that ends is counted from its period, and the day walk gives an independent check.
/// </summary>
public static class OutlookRecurrence
{
    private static readonly DateTime Epoch = new(1601, 1, 1);

    private static readonly string[] Codes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>The number of days since 1601-01-01.</summary>
    internal static long DayIndex(DateTime date) => (date.Date - Epoch).Days;

    internal static int Weekday(long dayIndex) => (int)((dayIndex + 1) % 7);   // 1601-01-01 was a Monday

    private static long MonthIndex(DateTime d) => ((d.Year - 1601L) * 12) + d.Month - 1;

    private static long Mod(long a, long m) => ((a % m) + m) % m;

    /// <summary>True when the pattern places an instance on this day, ignoring the pattern's start and end and its deleted and modified instances.</summary>
    /// <param name="p">The pattern. Non-Gregorian patterns never match.</param>
    /// <param name="date">The day (time of day ignored).</param>
    /// <returns>Whether <paramref name="date"/> is a valid day of the series by the rules of MS-OXOCAL 2.2.1.44.1.2.</returns>
    public static bool IsValidDay(RecurrencePattern p, DateTime date)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (p.IsNonGregorian || p.Period == 0)
        {
            return false;
        }

        long di = DayIndex(date);
        int wd = Weekday(di);
        switch (p.PatternType)
        {
            case 0:
                return Mod((di * 1440) - p.FirstDateTime, p.Period) == 0;
            case 1:
            {
                long ws = di - Mod(wd - (long)p.FirstDayOfWeek, 7);
                return Mod((ws * 1440) - p.FirstDateTime, p.Period * 10080L) == 0 && (p.WeekdayMask & (1u << wd)) != 0;
            }

            case 2 or 3 or 4:
            {
                long first = MonthIndex(OutlookMinutes.ToDateTime(p.FirstDateTime));
                if (Mod(MonthIndex(date) - first, p.Period) != 0)
                {
                    return false;
                }

                int dim = DateTime.DaysInMonth(date.Year, date.Month);
                return p.PatternType switch
                {
                    2 => date.Day == Math.Min((int)p.DayOfMonth, dim),   // MS-OXOCAL 2.2.1.44.1.5 with the short-month rule of MS-OXCICAL 2.1.3.2.3
                    4 => date.Day == dim,
                    _ => NthDay(p, date.Year, date.Month) == date.Day,
                };
            }

            default:
                return false;
        }
    }

    // MS-OXOCAL 2.2.1.44.1.6: the nth (5 = last) day of the month whose weekday is in the mask.
    private static int NthDay(RecurrencePattern p, int year, int month)
    {
        if (p.Nth == 0)
        {
            return -1;
        }

        int length = DateTime.DaysInMonth(year, month);
        int firstWeekday = (int)new DateTime(year, month, 1).DayOfWeek;
        uint seen = 0;
        int last = -1;
        for (int d = 1; d <= length; d++)
        {
            if ((p.WeekdayMask & (1u << ((firstWeekday + d - 1) % 7))) == 0)
            {
                continue;
            }

            last = d;
            if (p.Nth < 5 && ++seen == p.Nth)
            {
                return d;
            }
        }

        return p.Nth >= 5 ? last : -1;
    }

    /// <summary>The days of the series in order, honouring its start and end but not the deleted and modified instances.</summary>
    /// <param name="p">The pattern.</param>
    /// <param name="maxDays">How many calendar days to walk before giving up; default 366,000 (about 1,000 years).</param>
    /// <returns>The days, lazily. A series that never ends is infinite up to <paramref name="maxDays"/>.</returns>
    public static IEnumerable<DateTime> Days(RecurrencePattern p, int maxDays = 366_000)
    {
        ArgumentNullException.ThrowIfNull(p);
        DateTime start = OutlookMinutes.ToDateTime(p.StartDate).Date;
        DateTime? last = p.EndType == RecurrencePattern.EndAfterDate ? OutlookMinutes.ToDateTime(p.EndDate).Date : null;
        long count = 0;
        for (int i = 0; i < maxDays; i++)
        {
            DateTime day = OutlookMinutes.AddDays(start, i);
            if (last is { } l && day > l)
            {
                yield break;
            }

            if (day.Year >= 9999)
            {
                yield break;
            }

            if (!IsValidDay(p, day))
            {
                continue;
            }

            yield return day;
            if (p.EndType == RecurrencePattern.EndAfterCount && ++count >= p.OccurrenceCount)
            {
                yield break;
            }
        }
    }

    /// <summary>The first day the series really covers (the start date may sit on a day the pattern skips).</summary>
    /// <param name="p">The pattern.</param>
    /// <returns>The day, or null when the pattern covers none within the walk limit.</returns>
    public static DateTime? FirstDay(RecurrencePattern p)
    {
        ArgumentNullException.ThrowIfNull(p);
        DateTime notAfter = p.EndType == RecurrencePattern.EndAfterDate ? OutlookMinutes.ToDateTime(p.EndDate).Date : DateTime.MaxValue;
        return CountDays(p, notAfter, 1, out DateTime day, 4000) > 0 ? day : null;
    }

    private static readonly DateTime LastCountedDay = new(9998, 12, 31);

    /// <summary>
    /// How many days the series has from its StartDate through <paramref name="notAfter"/>, stopping at <paramref name="max"/>, and the last
    /// one counted. It is what walking <see cref="Days"/> gives, worked out from the period instead, so that the cost does not depend on how
    /// far the series runs. The pattern's own end is not looked at: the caller gives it as <paramref name="notAfter"/> or <paramref name="max"/>.
    /// </summary>
    internal static long CountDays(RecurrencePattern p, DateTime notAfter, long max, out DateTime last, int maxDays = 366_000)
    {
        last = default;
        if (p.IsNonGregorian || p.Period == 0 || max <= 0)
        {
            return 0;
        }

        DateTime start = OutlookMinutes.ToDateTime(p.StartDate).Date;
        long lo = DayIndex(start);
        long hi = Math.Min(Math.Min(DayIndex(notAfter), lo + maxDays - 1), DayIndex(LastCountedDay));
        if (hi < lo)
        {
            return 0;
        }

        long count;
        long day;
        switch (p.PatternType)
        {
            case 0:
            {
                // Day d is in the series when d * 1440 = FirstDateTime (mod Period), which has a solution every Period / gcd days or never.
                long g = Gcd(1440, p.Period);
                if (p.FirstDateTime % g != 0)
                {
                    return 0;
                }

                long step = p.Period / g;
                long residue = (long)((UInt128)(ulong)(p.FirstDateTime / g) * (ulong)Inverse(1440 / g, step) % (ulong)step);
                long first = lo + Mod(residue - lo, step);
                if (first > hi)
                {
                    return 0;
                }

                count = Math.Min(((hi - first) / step) + 1, max);
                day = first + ((count - 1) * step);
                break;
            }

            case 1:
            {
                long week = p.FirstDateTime / 1440;
                int[] offsets = new int[7];
                int perWeek = 0;
                for (int j = 0; j < 7; j++)
                {
                    if ((p.WeekdayMask & (1u << (int)((p.FirstDayOfWeek + (long)j) % 7))) != 0)
                    {
                        offsets[perWeek++] = j;
                    }
                }

                // Weeks of the series begin on FirstDayOfWeek; a FirstDateTime that is not midnight of such a day matches none.
                if (perWeek == 0 || p.FirstDateTime % 1440 != 0 || Weekday(week) != p.FirstDayOfWeek % 7)
                {
                    return 0;
                }

                long span = p.Period * 7L;
                long before = Rank(lo, week, span, offsets.AsSpan(0, perWeek));
                count = Math.Min(Rank(hi + 1, week, span, offsets.AsSpan(0, perWeek)) - before, max);
                if (count <= 0)
                {
                    return 0;
                }

                long nth = before + count - 1;
                day = week + (FloorDiv(nth, perWeek) * span) + offsets[(int)Mod(nth, perWeek)];
                break;
            }

            case 2 or 3 or 4:
            {
                // Every month of the period has exactly one day of the series, or no month has one.
                if ((p.PatternType == 2 && (int)p.DayOfMonth < 1) || (p.PatternType == 3 && (p.Nth == 0 || (p.WeekdayMask & 0x7F) == 0)))
                {
                    return 0;
                }

                long month0 = MonthIndex(OutlookMinutes.ToDateTime(p.FirstDateTime));
                long period = p.Period;
                long from = -FloorDiv(month0 - MonthIndex(start), period);
                long to = FloorDiv(MonthIndex(Epoch.AddDays(hi)) - month0, period);
                if (from <= to && DayOfPeriod(p, month0 + (from * period)) < lo)
                {
                    from++;
                }

                if (from <= to && DayOfPeriod(p, month0 + (to * period)) > hi)
                {
                    to--;
                }

                count = Math.Min(to - from + 1, max);
                if (count <= 0)
                {
                    return 0;
                }

                day = DayOfPeriod(p, month0 + ((from + count - 1) * period));
                break;
            }

            default:
                return 0;
        }

        last = Epoch.AddDays(day);
        return count;
    }

    // The day index of the series' day in a month counted from January 1601.
    private static long DayOfPeriod(RecurrencePattern p, long month)
    {
        int year = 1601 + (int)(month / 12);
        int number = (int)(month % 12) + 1;
        int length = DateTime.DaysInMonth(year, number);
        int day = p.PatternType switch { 2 => Math.Min((int)p.DayOfMonth, length), 4 => length, _ => NthDay(p, year, number) };
        return DayIndex(new DateTime(year, number, day));
    }

    // How many days of a weekly series come before day x, counting from the week that starts on day week.
    private static long Rank(long x, long week, long span, ReadOnlySpan<int> offsets)
    {
        long weeks = FloorDiv(x - week, span);
        long rest = x - week - (weeks * span);
        int within = 0;
        while (within < offsets.Length && offsets[within] < rest)
        {
            within++;
        }

        return (weeks * offsets.Length) + within;
    }

    private static long FloorDiv(long a, long b) => (a - Mod(a, b)) / b;

    private static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    // The inverse of a modulo m, for coprime a and m (extended Euclid).
    private static long Inverse(long a, long m)
    {
        (long r0, long r1) = (m, a % m);
        (long t0, long t1) = (0L, 1L);
        while (r1 != 0)
        {
            long q = r0 / r1;
            (r0, r1) = (r1, r0 - (q * r1));
            (t0, t1) = (t1, t0 - (q * t1));
        }

        return Mod(t0, m);
    }

    /// <summary>
    /// The FirstDateTime a pattern needs so that <paramref name="start"/> is a valid day (MS-OXOCAL 2.2.1.44.1.1): the first day, week or month the
    /// series could have begun on, counted back to 1601 in whole periods. Uses <c>PatternType</c>, <c>Period</c> and <c>FirstDayOfWeek</c>.
    /// </summary>
    /// <param name="p">The pattern with its type, period and first day of week set.</param>
    /// <param name="start">A day the series occupies.</param>
    /// <returns>Minutes since 1601-01-01 00:00.</returns>
    public static uint FirstDateTimeFor(RecurrencePattern p, DateTime start)
    {
        ArgumentNullException.ThrowIfNull(p);
        long di = DayIndex(start);
        long period = Math.Max(1, p.Period);
        switch (p.PatternType)
        {
            case 0:
                return (uint)(Mod(di * 1440, period));
            case 1:
            {
                long ws = di - Mod(Weekday(di) - (long)p.FirstDayOfWeek, 7);
                return (uint)Mod(ws * 1440, period * 10080);
            }

            default:
            {
                long first = Mod(MonthIndex(start), period);
                return OutlookMinutes.FromDateTime(new DateTime(1601 + (int)(first / 12), (int)(first % 12) + 1, 1));
            }
        }
    }

    /// <summary>Whether the pattern can be written as an RRULE.</summary>
    internal static bool CanMap(RecurrencePattern p) => !p.IsNonGregorian && p.RecurFrequency is >= 0x200A and <= 0x200D && p.Period > 0 && p.PatternType is 0 or 1 or 2 or 3 or 4;

    /// <summary>
    /// Writes the series as an RRULE value following the templates of MS-OXCICAL 2.1.3.2.2.
    /// </summary>
    /// <param name="p">The pattern.</param>
    /// <param name="startOffsetMinutes">StartTimeOffset, used to place a series that ends by date.</param>
    /// <param name="untilFormat">Writes the last instance's start (local) as an UNTIL value; the caller knows whether the series is all-day or zoned.</param>
    /// <param name="defects">Receives <see cref="CalendaringDefectKind.AmbiguousShortMonth"/> when the day is 29 or 30.</param>
    /// <returns>The RRULE text, or null when the pattern has no iCalendar form (another calendar, an unknown type).</returns>
    public static string? ToRRule(RecurrencePattern p, uint startOffsetMinutes, Func<DateTime, string> untilFormat, List<CalendaringDefect>? defects = null)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(untilFormat);
        if (!CanMap(p))
        {
            return null;
        }

        StringBuilder sb = new();
        int interval = (int)p.Period;
        switch (p.PatternType)
        {
            case 0:
                sb.Append("FREQ=DAILY");
                AppendInterval(sb, interval / 1440);
                break;
            case 1:
                sb.Append("FREQ=WEEKLY");
                AppendInterval(sb, interval);
                sb.Append(";BYDAY=").Append(string.Join(',', Enumerable.Range(0, 7).Where(i => (p.WeekdayMask & (1u << i)) != 0).Select(i => Codes[i])));
                sb.Append(";WKST=").Append(Codes[(int)Math.Min(p.FirstDayOfWeek, 6)]);   // MS-OXCICAL defaults to SU, RFC 5545 to MO, so it is always written
                break;
            default:
            {
                bool yearly = interval % 12 == 0;
                sb.Append(yearly ? "FREQ=YEARLY" : "FREQ=MONTHLY");
                AppendInterval(sb, yearly ? interval / 12 : interval);
                if (yearly)
                {
                    sb.Append(";BYMONTH=").Append(OutlookMinutes.ToDateTime(p.FirstDateTime).Month.ToString(CultureInfo.InvariantCulture));
                }

                if (p.PatternType == 3)
                {
                    sb.Append(";BYDAY=").Append(string.Join(',', Enumerable.Range(0, 7).Where(i => (p.WeekdayMask & (1u << i)) != 0).Select(i => Codes[i])));
                    sb.Append(";BYSETPOS=").Append(p.Nth >= 5 ? "-1" : p.Nth.ToString(CultureInfo.InvariantCulture));
                }
                else if (p.PatternType == 4 || p.DayOfMonth >= 31)
                {
                    sb.Append(";BYMONTHDAY=-1");
                }
                else
                {
                    sb.Append(";BYMONTHDAY=").Append(p.DayOfMonth.ToString(CultureInfo.InvariantCulture));
                    if (p.DayOfMonth is 29 or 30)
                    {
                        defects?.Add(new CalendaringDefect(CalendaringDefectKind.AmbiguousShortMonth, -1,
                            "monthly day 29 or 30: Outlook uses the last day of a shorter month, RFC 5545 skips the month"));
                    }
                }

                break;
            }
        }

        if (p.EndType == RecurrencePattern.EndAfterCount)
        {
            sb.Append(";COUNT=").Append(p.OccurrenceCount.ToString(CultureInfo.InvariantCulture));
        }
        else if (p.EndType == RecurrencePattern.EndAfterDate)
        {
            // MS-OXCICAL 2.1.3.2.2.1: UNTIL is EndDate plus StartTimeOffset, converted to UTC.
            sb.Append(";UNTIL=").Append(untilFormat(OutlookMinutes.AddMinutes(OutlookMinutes.ToDateTime(p.EndDate).Date, startOffsetMinutes)));
        }

        return sb.ToString();
    }

    private static void AppendInterval(StringBuilder sb, int interval)
    {
        if (interval > 1)
        {
            sb.Append(";INTERVAL=").Append(interval.ToString(CultureInfo.InvariantCulture));
        }
    }
}
