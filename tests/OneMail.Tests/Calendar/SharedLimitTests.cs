using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>Large but ordinary calendars keep every occurrence and every zone, however many events or objects share a file.</summary>
public sealed class SharedLimitTests
{
    private static string Object(string body) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "END:VCALENDAR\r\n";

    private static string Event(string uid, string start, string rule) =>
        $"BEGIN:VEVENT\r\nUID:{uid}\r\n{start}\r\nRRULE:{rule}\r\nEND:VEVENT\r\n";

    private static List<Occurrence> Expand(string events, DateTime from, DateTime to)
    {
        ContentDocument doc = ContentDocument.Parse(Encoding.UTF8.GetBytes(Object(events)));
        return [.. CalendarRecurrence.Expand(new IcsComponent(doc.Components.First()), new OccurrenceWindow(from, to))];
    }

    [Fact]
    public void EveryCalendarObjectsOwnZoneDefinitionIsUsedOnItsCard()
    {
        const string zone = "BEGIN:VTIMEZONE\r\nTZID:Eastern Standard Time\r\n"
            + "BEGIN:STANDARD\r\nDTSTART:16011104T020000\r\nRRULE:FREQ=YEARLY;BYDAY=1SU;BYMONTH=11\r\nTZOFFSETFROM:+0300\r\nTZOFFSETTO:+0200\r\nEND:STANDARD\r\n"
            + "BEGIN:DAYLIGHT\r\nDTSTART:16010311T020000\r\nRRULE:FREQ=YEARLY;BYDAY=2SU;BYMONTH=3\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0300\r\nEND:DAYLIGHT\r\n"
            + "END:VTIMEZONE\r\n";
        var file = new StringBuilder();
        for (int i = 0; i < 300; i++)
        {
            file.Append(Object(zone + Event("u" + i, "DTSTART;TZID=Eastern Standard Time:20240705T100000", "FREQ=WEEKLY;COUNT=2")));
        }

        IReadOnlyList<CalendarCard> cards = CalendarCard.FromIcs(Encoding.UTF8.GetBytes(file.ToString()));

        Assert.Equal(300, cards.Count);
        Assert.All(cards, c => Assert.Contains("UTC+03:00", c.Occurrences[0], StringComparison.Ordinal));
    }

    [Fact]
    public void LongCountedSeriesInALargeFileAreAllExpanded()
    {
        var events = new StringBuilder();
        for (int i = 0; i < 4000; i++)
        {
            events.Append(Event("u" + i, "DTSTART:20150105T100000Z", "FREQ=WEEKLY;BYDAY=MO;COUNT=600"));
        }

        Assert.Equal(16000, Expand(events.ToString(), new DateTime(2024, 6, 1), new DateTime(2024, 7, 1)).Count);
    }

    [Fact]
    public void OrdinarySeriesKeepTheirOccurrencesBesideRulesThatNeverMatch()
    {
        var events = new StringBuilder();
        for (int i = 0; i < 8; i++)
        {
            events.Append(Event("never" + i, "DTSTART:20200101T100000Z", "FREQ=DAILY;BYMONTH=2;BYMONTHDAY=30"));
        }

        events.Append(Event("weekly", "DTSTART:20150105T100000Z", "FREQ=WEEKLY;BYDAY=MO;COUNT=600"));

        Assert.Equal(52, Expand(events.ToString(), new DateTime(2025, 1, 1), new DateTime(2026, 1, 1)).Count(o => o.Component.Uid == "weekly"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneEventWithManyFruitlessRulesLeavesTheOthersTheirs(bool costlyFirst)
    {
        var rules = new StringBuilder("BEGIN:VEVENT\r\nUID:costly\r\nDTSTART:20200101T100000Z\r\n");
        for (int i = 1; i <= 40; i++)
        {
            rules.Append("RRULE:FREQ=DAILY;BYMONTH=2;BYMONTHDAY=30;INTERVAL=").Append(i).Append("\r\n");
        }

        rules.Append("END:VEVENT\r\n");
        // Longer than an event's own reserve: it needs the shared part, of which the costly event may not take all.
        string ordinary = Event("long", "DTSTART:19900101T100000Z", "FREQ=DAILY;COUNT=20000");

        List<Occurrence> found = Expand(costlyFirst ? rules + ordinary : ordinary + rules, new DateTime(2025, 1, 1), new DateTime(2026, 1, 1));

        Assert.Equal(365, found.Count(o => o.Component.Uid == "long"));
    }

    [Fact]
    public void ASeriesCutForWantOfWorkIsNamed()
    {
        var events = new StringBuilder();
        for (int i = 0; i < 12; i++)
        {
            events.Append(Event("never" + i, "DTSTART:20200101T100000Z", "FREQ=SECONDLY;BYHOUR=23;BYMINUTE=59;BYSECOND=59;COUNT=999999"));
        }

        events.Append(Event("ancient", "DTSTART:19000101T100000Z", "FREQ=DAILY;COUNT=60000"));
        ContentDocument doc = ContentDocument.Parse(Encoding.UTF8.GetBytes(Object(events.ToString())));
        var report = new ExpansionReport();

        _ = CalendarRecurrence.Expand(new IcsComponent(doc.Components.First()), new OccurrenceWindow(new DateTime(2025, 1, 1), new DateTime(2026, 1, 1)), null, report).Count();

        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit && d.Detail == "ancient");
    }

    [Fact]
    public void PositionsOfALongSetPositionListAreCountedAsWork()
    {
        string positions = string.Join(',', Enumerable.Range(5, 362));
        ContentDocument doc = ContentDocument.Parse(Encoding.UTF8.GetBytes(Object(Event("a", "DTSTART:20200101T100000Z", "FREQ=MONTHLY;BYDAY=MO;BYSETPOS=" + positions))));
        var report = new ExpansionReport();
        var options = new ExpansionOptions { MaxIterationsWithoutHit = 1_000_000 };

        Assert.NotEmpty(CalendarRecurrence.Expand(new IcsComponent(doc.Components.First()), OccurrenceWindow.All, options, report).ToList());

        // Only the fifth Monday of a month is picked. Its 31 days alone would fit the budget; with 362 positions a month they do not.
        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit && d.Detail == "a");
    }

    [Fact]
    public void ZonesAreNotRebuiltForEveryTimeInTheLastYears()
    {
        var zone = new StringBuilder("BEGIN:VTIMEZONE\r\nTZID:Z\r\n");
        for (int i = 0; i < 5000; i++)
        {
            zone.Append("BEGIN:STANDARD\r\nDTSTART:").Append(new DateTime(1970, 1, 1).AddDays(i).ToString("yyyyMMdd")).Append("T000000\r\nTZOFFSETFROM:+0000\r\nTZOFFSETTO:+0100\r\nEND:STANDARD\r\n");
        }

        zone.Append("END:VTIMEZONE\r\n");
        ContentDocument doc = ContentDocument.Parse(Encoding.UTF8.GetBytes(Object(zone + Event("a", "DTSTART;TZID=Z:99980101T000000", "FREQ=SECONDLY"))));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(20000, CalendarRecurrence.Expand(new IcsComponent(doc.Components.First()), OccurrenceWindow.All).Take(20000).Count());

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    [Fact]
    public void ACardSaysWhenTheFilesZoneDefinitionWasSetAside()
    {
        // A definition with more changes before 2100 than a zone may hold, under a name the runtime knows.
        var zones = new StringBuilder();
        var events = new StringBuilder();
        for (int i = 0; i < 700; i++)
        {
            string id = i == 699 ? "Eastern Standard Time" : "C" + i;
            zones.Append("BEGIN:VTIMEZONE\r\nTZID:").Append(id).Append("\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nRRULE:FREQ=YEARLY;BYMONTH=1,7\r\nTZOFFSETFROM:+0300\r\nTZOFFSETTO:+0300\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n");
            events.Append(Event("u" + i, "DTSTART;TZID=" + id + ":20240705T100000", "FREQ=WEEKLY;COUNT=2"));
        }

        IReadOnlyList<CalendarCard> cards = CalendarCard.FromIcs(Encoding.UTF8.GetBytes(Object(zones.ToString() + events)), new CalendarCardOptions { MaxCards = 700 });

        CalendarCard last = cards[^1];
        Assert.DoesNotContain("UTC+03:00", last.Occurrences[0], StringComparison.Ordinal);
        Assert.Contains(last.Defects, d => d.Kind == CalendarCardDefectKind.UnresolvedZone && d.Detail == "Eastern Standard Time");
        Assert.DoesNotContain(cards[0].Defects, d => d.Kind == CalendarCardDefectKind.UnresolvedZone);
    }
}
