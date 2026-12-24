using System.Globalization;
using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Calendar.TimeZones;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>Rules and zones behave at years 1 and 9999 as they do anywhere else.</summary>
public sealed class EndsOfRangeTests
{
    private static IcsComponent Calendar(string body) => new(ContentDocument.Parse(
        Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "END:VCALENDAR\r\n")).Components.First());

    private static List<DateTime> Starts(string start, string rule) =>
        [.. CalendarRecurrence.Expand(Calendar($"BEGIN:VEVENT\r\nUID:u\r\nDTSTART:{start}\r\nRRULE:{rule}\r\nEND:VEVENT\r\n"), OccurrenceWindow.All)
            .Take(6).Select(o => o.Start.Value)];

    private static string Text(IEnumerable<DateTime> times) => string.Join(",", times.Select(t => t.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData("99991229T230000Z", "FREQ=DAILY;UNTIL=99991231T230000Z", "99991229,99991230,99991231")]
    [InlineData("99991229T100000Z", "FREQ=SECONDLY;INTERVAL=86400", "99991229,99991230,99991231")]
    [InlineData("99980601T100000Z", "FREQ=YEARLY", "99980601,99990601")]
    [InlineData("99991031T100000Z", "FREQ=MONTHLY", "99991031,99991231")]
    [InlineData("99991126T100000Z", "FREQ=MONTHLY;BYDAY=-1FR", "99991126,99991231")]
    [InlineData("99991224T100000Z", "FREQ=WEEKLY", "99991224,99991231")]
    // The last week ends on 10000-01-02: its last position is that Sunday, which does not exist, not the Friday before it.
    [InlineData("99991224T100000Z", "FREQ=WEEKLY;BYDAY=FR,SU;BYSETPOS=-1", "99991224,99991226")]
    // With WKST=SU the first week begins on the last day of the year before year 1.
    [InlineData("00010101T100000Z", "FREQ=WEEKLY;WKST=SU;BYDAY=SU,MO;BYSETPOS=1;COUNT=2", "00010101,00010107,00010114")]
    public void RulesReachBothEnds(string start, string rule, string expected) => Assert.Equal(expected, Text(Starts(start, rule)));

    [Theory]
    [InlineData("SECONDLY")]
    [InlineData("MINUTELY")]
    [InlineData("HOURLY")]
    [InlineData("DAILY")]
    [InlineData("WEEKLY")]
    [InlineData("MONTHLY")]
    [InlineData("YEARLY")]
    public void AHugeIntervalStepsPastTheEndWithoutOverflowing(string frequency)
    {
        // Nothing follows the last second of the calendar, and from earlier starts what follows is later than the start.
        Assert.Single(Starts("99991231T235959Z", $"FREQ={frequency};INTERVAL=2147483647"));
        foreach (string start in new[] { "00010101T000000Z", "20200101T100000Z" })
        {
            List<DateTime> found = Starts(start, $"FREQ={frequency};INTERVAL=2147483647");

            Assert.Equal(found.Order().Distinct(), found);
        }
    }

    [Theory]
    [InlineData("9999-07-15", 2)]
    [InlineData("9999-12-15", 1)]
    [InlineData("9999-12-31", 1)]
    public void AYearlyZoneReachesTheLastYear(string day, int hours)
    {
        static string Observance(string start, string from, string to, string month) =>
            $"BEGIN:STANDARD\r\nDTSTART:{start}\r\nTZOFFSETFROM:{from}\r\nTZOFFSETTO:{to}\r\nRRULE:FREQ=YEARLY;BYMONTH={month};BYDAY=-1SU\r\nEND:STANDARD\r\n";
        IcsTimeZone zone = new TimeZoneResolver(Calendar("BEGIN:VTIMEZONE\r\nTZID:z\r\n" + Observance("16010325T020000", "+0100", "+0200", "3")
            + Observance("16011028T030000", "+0200", "+0100", "10") + "END:VTIMEZONE\r\n")).Resolve("z")!;
        DateTime local = DateTime.Parse(day, CultureInfo.InvariantCulture).AddHours(12);

        Assert.Equal(local.AddHours(-hours), zone.ToUtc(local, out _));
    }

    // The calendar repeats every 400 years, so a rule near either end expands as the same rule in the middle does, moved.
    [Theory]
    [InlineData("99990601", 8000)]
    [InlineData("99991201", 8000)]
    [InlineData("99991228", 8000)]
    [InlineData("00010101", -2000)]
    public void ARuleNearAnEndMatchesItsTwinInTheMiddle(string start, int years)
    {
        DateTime end = DateTime.ParseExact(start, "yyyyMMdd", CultureInfo.InvariantCulture);
        DateTime middle = end.AddYears(-years);
        TimeSpan shift = end - middle;
        foreach (string rule in new[]
        {
            "FREQ=DAILY", "FREQ=WEEKLY;BYDAY=MO,SU;BYSETPOS=-1", "FREQ=WEEKLY;WKST=SU;BYDAY=SA,SU;BYSETPOS=1", "FREQ=MONTHLY;BYDAY=-1FR", "FREQ=MONTHLY;BYMONTHDAY=-1",
            "FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO,FR", "FREQ=YEARLY;BYWEEKNO=-1;BYDAY=FR", "FREQ=DAILY;BYWEEKNO=1,-1", "FREQ=YEARLY;BYYEARDAY=-1,1", "FREQ=HOURLY;INTERVAL=11",
        })
        {
            List<DateTime> expected = [.. Starts(middle.ToString("yyyyMMdd'T100000Z'", CultureInfo.InvariantCulture), rule)
                .Where(t => t.Ticks <= DateTime.MaxValue.Ticks - shift.Ticks).Select(t => t + shift)];

            Assert.Equal(expected, Starts(end.ToString("yyyyMMdd'T100000Z'", CultureInfo.InvariantCulture), rule));
        }
    }
}
