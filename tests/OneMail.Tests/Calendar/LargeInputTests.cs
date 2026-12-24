using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.ContentLines;
using RecursiveAI.OneMail.Calendar.Forms;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Calendar.TimeZones;
using RecursiveAI.OneMail.Calendar.VCard;
using Xunit;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>
/// Cost stays in proportion to the input. Where the work shows up as memory the bound is on bytes allocated; where it only shows
/// up as time the input is large enough that a per-item scan would take minutes, and the bound, on processor time, is very wide.
/// </summary>
[Collection(ProcessorTimeTests.Name)]
public class LargeInputTests
{
    // The browser runtime interprets, so the same bounded work takes many times as long there.
    private static readonly TimeSpan Wide = TimeSpan.FromSeconds(OperatingSystem.IsBrowser() ? 300 : 30);

    private static string Numbers(int from, int to) => string.Join(',', Enumerable.Range(from, to - from + 1));

    private static string Lines(int count, Func<int, string> line)
    {
        StringBuilder b = new();
        for (int i = 0; i < count; i++)
        {
            b.Append(line(i));
        }

        return b.ToString();
    }

    private static string Iso(Occurrence o) => o.Start.Value.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    private static (string[] Starts, long Allocated) First(string rule, int take, OccurrenceWindow? window = null)
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20010514T090000Z", rule));
        long before = GC.GetAllocatedBytesForCurrentThread();
        string[] starts = [.. CalendarRecurrence.Expand(cal, window ?? OccurrenceWindow.All).Take(take).Select(Iso)];
        return (starts, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static readonly string EverySecondOfTheYear =
        $"RRULE:FREQ=YEARLY;BYSECOND={Numbers(0, 59)};BYMINUTE={Numbers(0, 59)};BYHOUR={Numbers(0, 23)};BYYEARDAY={Numbers(1, 366)}";

    [Fact]
    public void AYearOfSecondsIsWalkedInOrderWithoutBeingListed()
    {
        (string[] starts, long allocated) = First(EverySecondOfTheYear, 3);
        Assert.Equal(["2001-05-14T09:00:00", "2001-05-14T09:00:01", "2001-05-14T09:00:02"], starts);
        Assert.True(allocated < 4_000_000, $"{allocated:N0} bytes");
    }

    [Theory]
    [InlineData("-1", "2001-12-31T23:59:59", "2002-12-31T23:59:59")]
    [InlineData("1,-366", "2001-12-31T23:53:54", "2002-01-01T00:00:00")]
    public void SetPositionsPickFromAYearOfSeconds(string positions, string second, string third)
    {
        (string[] starts, long allocated) = First(EverySecondOfTheYear + ";BYSETPOS=" + positions, 3);
        Assert.Equal(["2001-05-14T09:00:00", second, third], starts);
        Assert.True(allocated < 4_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public void AWindowLateInAPeriodStartsThere()
    {
        OccurrenceWindow window = new(new DateTime(2030, 12, 31, 23, 59, 58), new DateTime(2031, 1, 1, 0, 0, 1));
        (string[] starts, long allocated) = First(EverySecondOfTheYear, 10, window);
        Assert.Equal(["2030-12-31T23:59:58", "2030-12-31T23:59:59", "2031-01-01T00:00:00"], starts);
        Assert.True(allocated < 4_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public void ManyRulesWithEveryTimeOfDayStaySmall()
    {
        string rule = $"RRULE:FREQ=DAILY;COUNT=1;BYHOUR={Numbers(0, 23)};BYMINUTE={Numbers(0, 59)};BYSECOND={Numbers(0, 59)}\r\n";
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20010514T000000Z", Lines(200, _ => rule).TrimEnd()));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Single(CalendarRecurrence.Expand(cal, OccurrenceWindow.All));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 20_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public void RulesNamingTheSameInstantsAreHeldToTheScanLimit()
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20260105T090000Z", Lines(100, i => $"RRULE:FREQ=DAILY;COUNT={1000 + i}\r\n").TrimEnd()));
        ExpansionReport report = new();
        List<Occurrence> o = RecurrenceTestKit.Expand(cal, new ExpansionOptions { MaxInstancesScanned = 1000 }, report);
        Assert.Equal(10, o.Count);
        Assert.Equal(1, report.CountOf(RecurrenceDefectKind.ScanLimit));
    }

    [Fact]
    public void ARuleWrittenManyTimesExpandsAsOne()
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20260105T090000Z", Lines(20_000, _ => "RRULE:FREQ=DAILY\r\n").TrimEnd()));
        ExpansionReport report = new();
        Assert.Equal(2000, CalendarRecurrence.Expand(cal, OccurrenceWindow.All, new ExpansionOptions { MaxInstancesScanned = 1000 }, report).Take(2000).Count());
        Assert.Equal(0, report.CountOf(RecurrenceDefectKind.ScanLimit));
    }

    [Fact]
    public void AnExruleFarDenserThanTheSeriesIsHeldToTheScanLimit()
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20260105T090000Z", "RRULE:FREQ=YEARLY;COUNT=5", "EXRULE:FREQ=SECONDLY"));
        ExpansionReport report = new();
        Assert.Empty(RecurrenceTestKit.Expand(cal, new ExpansionOptions { MaxInstancesScanned = 1000 }, report));
        Assert.Equal(1, report.CountOf(RecurrenceDefectKind.ScanLimit));
    }

    [Fact]
    public void AnExruleThatNeverMatchesLeavesTheSeriesAlone()
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20260105T090000Z", "RRULE:FREQ=DAILY;COUNT=4", "EXRULE:FREQ=WEEKLY;BYSETPOS=300"));
        ExpansionReport report = new();
        Assert.Equal(4, RecurrenceTestKit.Expand(cal, new ExpansionOptions { MaxIterationsWithoutHit = 100 }, report).Count);
        Assert.Equal(1, report.CountOf(RecurrenceDefectKind.IterationLimit));
    }

    [Fact]
    public void EachLaterInstanceFollowsTheNearestEarlierThisAndFutureOverride()
    {
        static string Change(string at, string summary) =>
            $"BEGIN:VEVENT\r\nUID:test@example\r\nRECURRENCE-ID;RANGE=THISANDFUTURE:{at}\r\nDTSTART:{at}\r\nSUMMARY:{summary}\r\nEND:VEVENT\r\n";
        IcsComponent cal = RecurrenceTestKit.Calendar(RecurrenceTestKit.Event("DTSTART:20260105T090000Z", "RRULE:FREQ=DAILY;COUNT=6", "SUMMARY:series")
            + Change("20260109T090000Z", "late") + Change("20260107T090000Z", "early"));
        Assert.Equal(["series", "series", "early", "early", "late", "late"], RecurrenceTestKit.Expand(cal).Select(o => o.Component.GetText("SUMMARY")));
    }

    [Fact]
    public void AZoneCrowdedWithTransitionsIsExpandedToABound()
    {
        string zone = "BEGIN:VTIMEZONE\r\nTZID:z\r\n" + Lines(100, i =>
            $"BEGIN:STANDARD\r\nDTSTART:{2000 + (i % 50)}0101T000000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=DAILY\r\nEND:STANDARD\r\n") + "END:VTIMEZONE\r\n";
        IcsComponent cal = RecurrenceTestKit.Calendar(string.Empty, zone);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.NotNull(new TimeZoneResolver(cal).Resolve("z"));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 60_000_000, $"{allocated:N0} bytes");
    }

    [Theory]
    [InlineData("2001-05-14T03:30:00", "2001-05-14T01:30:00", LocalTimeState.Unique)]
    [InlineData("2001-05-14T01:30:00", "2001-05-14T00:30:00", LocalTimeState.Skipped)]
    public void ACrowdedZoneStillConvertsLocalTimes(string local, string utc, LocalTimeState expected)
    {
        // One onset a second from 00:00 local, +0100 to +0200: the hour from 00:00 UTC minus one is skipped once, then +0200 holds.
        const string Zone = "BEGIN:VTIMEZONE\r\nTZID:z\r\nBEGIN:STANDARD\r\nDTSTART:20010514T013000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=SECONDLY\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n";
        IcsTimeZone zone = new TimeZoneResolver(RecurrenceTestKit.Calendar(string.Empty, Zone)).Resolve("z")!;
        DateTime got = zone.ToUtc(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), out LocalTimeState state);
        Assert.Equal(expected, state);
        Assert.Equal(DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), got);
    }

    [Fact]
    public void ManyPropertyGroupsAreReadInOnePass()
    {
        ProcessorClock watch = ProcessorClock.StartNew();
        VCardView card = new(ContentDocument.Parse("BEGIN:VCARD\r\n" + Lines(100_000, i => $"g{i}.TEL:1\r\n") + "END:VCARD\r\n").Components.First());
        Assert.Equal(100_000, card.Phones.Count(p => p.Value == "1"));
        Assert.Equal(100_000, card.Groups.Sum(g => card.GetGroup(g).Count()));
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }

    [Fact]
    public void CardLookupsSeeLaterEdits()
    {
        Component component = ContentDocument.Parse("BEGIN:VCARD\r\na.TEL:1\r\nX-V:2.1\r\nEND:VCARD\r\n").Components.First();
        VCardView card = new(component);
        Assert.Equal(VCardVersion.Unknown, card.Version);
        Assert.Single(card.GetGroup("A"));

        ContentProperty other = component.FindProperty("X-V")!;
        other.Name = "VERSION";
        other.Group = "a";
        Assert.Equal(VCardVersion.V21, card.Version);
        Assert.Equal(2, card.GetGroup("a").Count());

        other.Value = "4.0";
        Assert.Equal(VCardVersion.V40, card.Version);

        component.Remove(other);
        component.Add(new ContentProperty("TEL", "2", "a"));
        Assert.Equal(VCardVersion.Unknown, card.Version);
        Assert.Equal(["1", "2"], card.GetGroup("a").Select(p => p.Value));
    }

    [Theory]
    [InlineData("vcalendar")]
    [InlineData("vcard")]
    public void ManyParametersReadAndWriteInOnePass(string root)
    {
        string json = $"[\"{root}\",[[\"x\",{{" + Lines(200_000, i => $"\"p{i}\":\"v\",") + "\"q\":1,\"p7\":\"w\"},\"text\",\"a\"]],[]]";
        ProcessorClock watch = ProcessorClock.StartNew();
        FormReadResult read = JsonForms.FromJson(json);
        Assert.Contains(read.Defects, d => d.Kind == FormDefectKind.DuplicateKey);
        Assert.NotEmpty(read.Document.ToArray(new ContentLineWriterOptions()));
        Assert.NotEmpty(JsonForms.ToJson(read.Document).Bytes);
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }

    [Fact]
    public void TextSplitByCommentsIsJoinedOnce()
    {
        string xml = "<vcards xmlns=\"urn:ietf:params:xml:ns:vcard-4.0\"><vcard><note><text>" + Lines(40_000, _ => "abcdefghij<!--x-->") + "</text></note></vcard></vcards>";
        long before = GC.GetAllocatedBytesForCurrentThread();
        FormReadResult read = XmlForms.FromXml(xml);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(400_000, read.Document.Components.First().FindProperty("NOTE")!.Value.Length);
        Assert.True(allocated < 40_000_000, $"{allocated:N0} bytes");
    }

    [Fact]
    public void ManyRecurrencePartsAreGroupedInOnePass()
    {
        string xml = "<icalendar xmlns=\"urn:ietf:params:xml:ns:icalendar-2.0\"><vcalendar><components><vevent><properties><rrule><recur><freq>DAILY</freq>"
            + Lines(100_000, i => $"<x{i}>1</x{i}>") + "<byday>MO</byday><byday>TU</byday></recur></rrule></properties></vevent></components></vcalendar></icalendar>";
        ProcessorClock watch = ProcessorClock.StartNew();
        ContentDocument doc = XmlForms.FromXml(xml).Document;
        Assert.EndsWith(";BYDAY=MO,TU", doc.Components.First().Components.First().FindProperty("RRULE")!.Value, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }

    private static string Events(int count, string lines) =>
        Lines(count, i => $"BEGIN:VEVENT\r\nUID:{i}\r\n{lines}\r\nEND:VEVENT\r\n");

    [Theory]
    [InlineData("RRULE:FREQ=SECONDLY;BYHOUR=23;BYMINUTE=59;BYSECOND=59;COUNT=2000000000")]
    [InlineData("RRULE:FREQ=DAILY\r\nEXRULE:FREQ=DAILY")]
    [InlineData("RRULE:FREQ=SECONDLY;COUNT=2000000000")]
    [InlineData("RRULE:FREQ=YEARLY;COUNT=5\r\nEXRULE:FREQ=SECONDLY")]
    public void FruitlessRulesInManyEventsShareOneBudget(string rule)
    {
        IcsComponent cal = RecurrenceTestKit.Calendar(Events(2000, "DTSTART:20010514T090000Z\r\n" + rule));
        ExpansionReport report = new();
        ProcessorClock watch = ProcessorClock.StartNew();
        // A rule with COUNT has to be walked up to a late window, so instants are looked at without being handed out.
        OccurrenceWindow? window = rule.Contains("EXRULE", StringComparison.Ordinal) ? null : new OccurrenceWindow(new DateTime(9000, 1, 1), new DateTime(9001, 1, 1));
        List<Occurrence> o = RecurrenceTestKit.Expand(cal, report: report, window: window);
        Assert.True(o.Count <= 2000, $"{o.Count}");
        Assert.True(report.CountOf(RecurrenceDefectKind.IterationLimit) + report.CountOf(RecurrenceDefectKind.ScanLimit) > 1000);
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }

    [Fact]
    public void ASpentBudgetLeavesStartDatesAndQuickRulesAlone()
    {
        // Each rule walks a day of seconds for an instance that UNTIL then refuses.
        string body = Events(200, "DTSTART:20260105T090000Z\r\nRRULE:FREQ=SECONDLY;BYMONTH=12;BYMONTHDAY=31;BYHOUR=23;BYMINUTE=59;BYSECOND=59;UNTIL=20261231T000000Z")
            + "BEGIN:VEVENT\r\nUID:good\r\nDTSTART:20260106T090000Z\r\nRRULE:FREQ=WEEKLY;COUNT=3\r\nEND:VEVENT\r\n";
        ExpansionReport report = new();
        List<Occurrence> o = RecurrenceTestKit.Expand(RecurrenceTestKit.Calendar(body), report: report);
        Assert.Equal(203, o.Count);
        Assert.Equal(3, o.Count(x => x.Component.Uid == "good"));
        Assert.True(report.CountOf(RecurrenceDefectKind.IterationLimit) >= 50);
    }

    [Theory]
    [InlineData("DTSTART:20200106T090000Z\r\nRRULE:FREQ=DAILY;BYDAY=MO;COUNT=300", 300)]
    [InlineData("DTSTART:20200229T090000Z\r\nRRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29;COUNT=4", 4)]
    [InlineData("DTSTART:20200101T090000Z\r\nRRULE:FREQ=YEARLY;BYYEARDAY=1;COUNT=30", 30)]
    public void ManyOrdinaryEventsExpandInFull(string lines, int each)
    {
        ExpansionReport report = new();
        int n = CalendarRecurrence.Expand(RecurrenceTestKit.Calendar(Events(300, lines)), OccurrenceWindow.All, report: report).Count();
        Assert.Equal(300 * each, n);
        Assert.Empty(report.Defects);
    }

    [Fact]
    public void ZonesThatNeverChangeShareOneBudget()
    {
        const string Observance = "BEGIN:STANDARD\r\nDTSTART:20010101T000000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=SECONDLY;BYHOUR=23;BYMINUTE=59;BYSECOND=59\r\nEND:STANDARD\r\n";
        IcsComponent cal = RecurrenceTestKit.Calendar(string.Empty, Lines(2000, i => $"BEGIN:VTIMEZONE\r\nTZID:z{i}\r\n{Observance}END:VTIMEZONE\r\n"));
        TimeZoneResolver zones = new(cal);
        ProcessorClock watch = ProcessorClock.StartNew();
        // Once the budget is gone a zone is not used rather than used half expanded.
        int unusable = Enumerable.Range(0, 2000).Count(i => zones.Resolve("z" + i) is null);
        Assert.True(unusable > 1000, $"{unusable}");
        Assert.True(zones.Report.CountOf(RecurrenceDefectKind.InvalidTimeZone) > 1000);

        Assert.True(zones.Report.CountOf(RecurrenceDefectKind.IterationLimit) > 1000);
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }

    [Fact]
    public void ManyZonesWithTheirWholeHistoryAreAllExpanded()
    {
        static string Observance(string name, string from, string to, string month) =>
            $"BEGIN:{name}\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:{from}\r\nTZOFFSETTO:{to}\r\nRRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH={month}\r\nEND:{name}\r\n";
        string pair = Observance("STANDARD", "+0200", "+0100", "10") + Observance("DAYLIGHT", "+0100", "+0200", "3");
        IcsComponent cal = RecurrenceTestKit.Calendar(string.Empty, Lines(100, i => $"BEGIN:VTIMEZONE\r\nTZID:z{i}\r\n{pair}END:VTIMEZONE\r\n"));
        TimeZoneResolver zones = new(cal);
        for (int i = 0; i < 100; i++)
        {
            IcsTimeZone zone = zones.Resolve("z" + i)!;

            // Summer and winter today, and again past the first horizon.
            foreach (int year in new[] { 2026, 2099, 2200 })
            {
                Assert.Equal(TimeSpan.FromHours(2), zone.GetUtcOffset(new DateTime(year, 7, 1, 0, 0, 0, DateTimeKind.Utc)));
                Assert.Equal(TimeSpan.FromHours(1), zone.GetUtcOffset(new DateTime(year, 1, 15, 0, 0, 0, DateTimeKind.Utc)));
            }
        }

        Assert.Empty(zones.Report.Defects);
    }
}
