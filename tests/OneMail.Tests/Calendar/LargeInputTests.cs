using System.Diagnostics;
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
/// up as time the input is large enough that a per-item scan would take minutes, and the bound is very wide.
/// </summary>
public class LargeInputTests
{
    private static readonly TimeSpan Wide = TimeSpan.FromSeconds(30);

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
        Stopwatch watch = Stopwatch.StartNew();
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
        Stopwatch watch = Stopwatch.StartNew();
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
        Stopwatch watch = Stopwatch.StartNew();
        ContentDocument doc = XmlForms.FromXml(xml).Document;
        Assert.EndsWith(";BYDAY=MO,TU", doc.Components.First().Components.First().FindProperty("RRULE")!.Value, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < Wide, watch.Elapsed.ToString());
    }
}
