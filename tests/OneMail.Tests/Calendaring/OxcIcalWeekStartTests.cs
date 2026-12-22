using System.Globalization;
using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Calendaring;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Mapi;
using Xunit;

namespace RecursiveAI.OneMail.Tests.Calendaring;

/// <summary>The week start of a converted rule: Monday when the rule has no WKST (RFC 5545 3.3.10), otherwise the one it names.</summary>
public sealed class OxcIcalWeekStartTests
{
    private static IcsComponent Cal(string component, string start, string rule, string extra = "") =>
        IcsDocument.Calendars(ContentDocument.Parse(Encoding.ASCII.GetBytes(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\nBEGIN:" + component + "\r\nUID:w@example.com\r\nDTSTAMP:20240101T000000Z\r\nDTSTART:" + start +
            "T090000Z\r\nRRULE:" + rule + "\r\n" + extra + "END:" + component + "\r\nEND:VCALENDAR\r\n"))).First();

    private static List<string> Expanded(IcsComponent cal) =>
        CalendarRecurrence.Expand(cal, new OccurrenceWindow(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
            .Select(o => Day(o.StartUtc ?? o.Start.Value)).Order(StringComparer.Ordinal).ToList();

    private static string Day(DateTime d) => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static List<string> Days(RecurrencePattern p) =>
        OutlookRecurrence.Days(p).Where(d => !p.DeletedInstanceDates.Contains(OutlookMinutes.FromDateTime(d))).Take(1000).Select(Day).ToList();

    // The item's dates and those of the iCalendar written back from it must be the dates of the original text.
    private static List<string> Check(string component, string start, string rule, uint weekStart, string extra = "")
    {
        IcsComponent cal = Cal(component, start, rule, extra);
        MapiMessage item = IcsToMapiConverter.ConvertAll(cal)[0].Value;
        RecurrencePattern pattern = component == "VTODO" ? OutlookTask.TryCreate(item)!.Recurrence! : OutlookAppointment.TryCreate(item)!.Recurrence!.Pattern;
        List<string> expected = Expanded(cal);
        Assert.Equal(weekStart, pattern.FirstDayOfWeek);
        Assert.Equal(expected, Days(pattern));
        ContentDocument back = new MapiToIcsConverter().Convert(item).Value;
        Assert.Equal(expected, Expanded(IcsDocument.Calendars(ContentDocument.Parse(back.ToArray())).First()));
        return expected;
    }

    [Fact]
    public void EveryOtherWeekOnSundayAndTuesday() =>
        Assert.Equal(["20240402", "20240407", "20240416", "20240421"], Check("VEVENT", "20240402", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU,TU", 1));

    [Theory]
    [InlineData("20240402", "FREQ=WEEKLY;INTERVAL=3;COUNT=8;BYDAY=SU,TU")]
    [InlineData("20240403", "FREQ=WEEKLY;INTERVAL=2;COUNT=9;BYDAY=MO,WE,SU")]
    [InlineData("20240407", "FREQ=WEEKLY;INTERVAL=2;COUNT=6;BYDAY=SU,TU")]
    [InlineData("20240407", "FREQ=WEEKLY;INTERVAL=3;COUNT=6;BYDAY=SU,SA")]
    [InlineData("20240407", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU")]
    [InlineData("20240402", "FREQ=WEEKLY;INTERVAL=2;UNTIL=20240430T235959Z;BYDAY=SU,TU")]
    [InlineData("20240407", "FREQ=WEEKLY;INTERVAL=3;UNTIL=20240630T235959Z;BYDAY=SU,TH")]
    public void ARuleWithoutWkstCountsWeeksFromMonday(string start, string rule) => Check("VEVENT", start, rule, 1);

    // DTSTART is a Tuesday the rule does not name, so the Outlook series begins at the first Sunday: the one that ends that week.
    [Fact]
    public void ASundayRuleStartingMidweekBeginsAtTheEndOfThatWeek()
    {
        IcsComponent cal = Cal("VEVENT", "20240402", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU");
        RecurrencePattern pattern = OutlookAppointment.TryCreate(IcsToMapiConverter.ConvertAll(cal)[0].Value)!.Recurrence!.Pattern;
        Assert.Equal(["20240407", "20240421", "20240505", "20240519"], Days(pattern));
        Assert.Equal(Days(pattern).Prepend("20240402"), Expanded(cal));   // the expansion adds DTSTART itself
    }

    [Theory]
    [InlineData("MO", 1u)]
    [InlineData("SU", 0u)]
    [InlineData("WE", 3u)]
    public void AStatedWkstIsKept(string wkst, uint day) => Check("VEVENT", "20240402", "FREQ=WEEKLY;INTERVAL=2;COUNT=8;BYDAY=SU,TU;WKST=" + wkst, day);

    [Theory]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU,TU")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;UNTIL=20240430T235959Z;BYDAY=SU,TU")]
    public void ATaskSeriesCountsWeeksFromMonday(string rule) => Check("VTODO", "20240402", rule, 1);

    [Fact]
    public void AnExdateOnAnInstanceIsKept() =>
        Assert.DoesNotContain("20240407", Check("VEVENT", "20240402", "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU,TU", 1, "EXDATE:20240407T090000Z\r\n"));
}
