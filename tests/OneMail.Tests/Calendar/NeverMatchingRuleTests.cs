using System.Diagnostics;
using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>A rule that can never produce anything ends without walking its periods, with the same outcome.</summary>
public sealed class NeverMatchingRuleTests
{
    private static IcsComponent Calendar(string rule) => new(ContentDocument.Parse(Encoding.UTF8.GetBytes(
        $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:u\r\nDTSTART:20200101T100000Z\r\nRRULE:{rule}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")).Components.First());

    [Theory]
    [InlineData("FREQ=SECONDLY;BYSETPOS=2", true)]
    [InlineData("FREQ=SECONDLY;BYMONTH=2;BYMONTHDAY=30", true)]
    [InlineData("FREQ=MINUTELY;BYYEARDAY=1;BYMONTH=6", true)]
    [InlineData("FREQ=DAILY;BYMONTH=4;BYMONTHDAY=31", true)]
    [InlineData("FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30", false)] // the calendar ends before the limit does
    [InlineData("FREQ=YEARLY;BYDAY=MO;BYSETPOS=366", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=MO;BYSETPOS=6", false)]
    [InlineData("FREQ=WEEKLY;BYDAY=MO;BYSETPOS=2", false)]
    [InlineData("FREQ=SECONDLY;INTERVAL=86400;BYHOUR=11", true)]
    [InlineData("FREQ=MINUTELY;INTERVAL=60;BYMINUTE=30", true)]
    [InlineData("FREQ=DAILY;INTERVAL=7;BYDAY=MO", false)]
    [InlineData("FREQ=SECONDLY;INTERVAL=604800;BYDAY=MO", false)]
    public void ManyOfThemExpandQuickly(string rule, bool limited)
    {
        IcsComponent calendar = Calendar(rule);
        var report = new ExpansionReport();
        var clock = Stopwatch.StartNew();

        for (int i = 0; i < 300; i++)
        {
            // DTSTART, a Wednesday at 10:00, is always there.
            Assert.Single(CalendarRecurrence.Expand(calendar, OccurrenceWindow.All, null, report));
        }

        // The browser runtime interprets, and shared test machines vary; walking these rules in full would take many minutes there.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(OperatingSystem.IsBrowser() ? 60 : 10), clock.Elapsed.ToString());
        Assert.Equal(limited, report.Defects.Any(d => d.Kind == RecurrenceDefectKind.IterationLimit && d.Detail == rule));
    }

    // Rules that produce, but so seldom that they are looked at before their next instance: none may be taken for hopeless.
    [Theory]
    [InlineData("FREQ=DAILY;BYMONTH=2;BYMONTHDAY=29;BYDAY=MO", "2044-02-29")]
    [InlineData("FREQ=WEEKLY;BYMONTH=2;BYMONTHDAY=29;BYDAY=MO", "2044-02-29")]
    [InlineData("FREQ=MONTHLY;BYMONTH=2;BYDAY=5MO", "2044-02-29")]
    [InlineData("FREQ=HOURLY;BYMONTH=2;BYMONTHDAY=29;BYDAY=MO;BYHOUR=0", "2044-02-29")]
    public void SeldomMatchingRulesStillMatch(string rule, string second)
    {
        Occurrence next = CalendarRecurrence.Expand(Calendar(rule), OccurrenceWindow.All).Skip(1).First();

        Assert.Equal(second, next.Start.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }
}
