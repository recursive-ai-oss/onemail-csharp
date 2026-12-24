using System.Diagnostics;
using System.Globalization;
using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Calendar.TimeZones;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>Zones too long to list give the right offset or say that they cannot.</summary>
public sealed class ZoneAccuracyTests
{
    private static IcsComponent Calendar(string body) => new(ContentDocument.Parse(
        Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "END:VCALENDAR\r\n")).Components.First());

    private static string Observance(string start, string from, string to, string lines) =>
        $"BEGIN:STANDARD\r\nDTSTART:{start}\r\nTZOFFSETFROM:{from}\r\nTZOFFSETTO:{to}\r\n{lines}\r\nEND:STANDARD\r\n";

    private static string Zone(string observances) => "BEGIN:VTIMEZONE\r\nTZID:z\r\n" + observances + "END:VTIMEZONE\r\n";

    private static (IcsTimeZone Zone, ExpansionReport Report) Resolve(string observances)
    {
        var resolver = new TimeZoneResolver(Calendar(Zone(observances)));
        return (resolver.Resolve("z")!, resolver.Report);
    }

    private static DateTime At(string value) => DateTime.ParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    // +01:00 from midnight, +05:00 from noon, every day.
    private static string TwoADay(string extra = "") =>
        Observance("16010101T000000", "+0500", "+0100", "RRULE:FREQ=DAILY" + extra) + Observance("16010101T120000", "+0100", "+0500", "RRULE:FREQ=DAILY" + extra);

    [Theory]
    [InlineData("1601-03-01 09:00", 1)]
    [InlineData("1655-10-01 09:00", 1)]
    [InlineData("2026-01-15 09:00", 1)]
    [InlineData("2026-01-15 18:00", 5)]
    [InlineData("2500-07-01 09:00", 1)]
    [InlineData("9000-07-01 18:00", 5)]
    public void TwoChangesADayHaveTheRightOffsetAtAnyDate(string local, int hours)
    {
        (IcsTimeZone zone, ExpansionReport report) = Resolve(TwoADay());

        DateTime utc = zone.ToUtc(At(local), out _);

        Assert.Equal(At(local).AddHours(-hours), utc);
        Assert.Equal(TimeSpan.FromHours(hours), zone.GetUtcOffset(utc));
        Assert.Empty(report.Defects);
    }

    [Fact]
    public void ADailyZoneThatEndedKeepsItsLastOffset()
    {
        (IcsTimeZone zone, ExpansionReport report) = Resolve(TwoADay(";UNTIL=19000101T000000Z"));

        Assert.Equal(At("2026-01-15 09:00").AddHours(-1), zone.ToUtc(At("2026-01-15 09:00"), out _));
        Assert.Empty(report.Defects);
    }

    [Fact]
    public void ACountedRuleThatCannotBeListedIsReported()
    {
        (IcsTimeZone zone, ExpansionReport report) = Resolve(TwoADay(";COUNT=200000"));

        zone.ToUtc(At("2026-01-15 09:00"), out _);

        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit && d.Detail == "z");
    }

    [Fact]
    public void ManyLookupsPastTheListStayWithinTheWorkAllowed()
    {
        (IcsTimeZone zone, ExpansionReport report) = Resolve(TwoADay());

        for (int i = 0; i < 100_000; i++)
        {
            DateTime local = At("2026-01-01 09:00").AddDays(i);
            Assert.Equal(local.AddHours(-1), zone.ToUtc(local, out _));
        }

        Assert.Empty(report.Defects);
    }

    [Fact]
    public void ChangesEverySecondAreReportedQuickly()
    {
        (IcsTimeZone zone, ExpansionReport report) = Resolve(Observance("16010101T000000", "+0500", "+0100", "RRULE:FREQ=SECONDLY"));
        var clock = Stopwatch.StartNew();

        for (int i = 0; i < 1000; i++)
        {
            zone.ToUtc(At("2026-01-01 09:00").AddDays(i), out _);
        }

        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData("RRULE:FREQ=YEARLY;RSCALE=CHINESE", RecurrenceDefectKind.UnsupportedRScale)]
    [InlineData("RRULE:FREQ=NEVER", RecurrenceDefectKind.InvalidRule)]
    [InlineData("RDATE:someday", RecurrenceDefectKind.InvalidRule)]
    public void AnOnsetThatCannotBeReadIsReported(string line, RecurrenceDefectKind kind)
    {
        (_, ExpansionReport report) = Resolve(Observance("19700101T000000", "+0100", "+0200", line));

        Assert.Contains(report.Defects, d => d.Kind == kind);
    }

    [Fact]
    public void AnObservanceWithoutAnOffsetIsReported()
    {
        (_, ExpansionReport report) = Resolve(
            Observance("19700101T000000", "+0100", "+0200", "COMMENT:a") + "BEGIN:DAYLIGHT\r\nDTSTART:19700601T000000\r\nTZOFFSETFROM:+0200\r\nEND:DAYLIGHT\r\n");

        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.InvalidTimeZone);
    }

    [Fact]
    public void ALongTzidOnAListIsLookedUpOnce()
    {
        var resolver = new TimeZoneResolver();
        string tzid = new('x', 2 * 1024 * 1024);
        var clock = Stopwatch.StartNew();

        for (int i = 0; i < 100_000; i++)
        {
            Assert.Null(resolver.Resolve(tzid));
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(";ENCODING=QUOTED-PRINTABLE")]
    public void AnIso2022VCardValueIsDecoded(string encoding)
    {
        string value = encoding.Length == 0 ? "\u001b$BF|K\\\u001b(B" : "=1B$BF|K\\=1B(B";
        ContentDocument doc = ContentDocument.Parse(Encoding.ASCII.GetBytes($"BEGIN:VCARD\r\nVERSION:2.1\r\nFN;CHARSET=ISO-2022-JP{encoding}:{value}\r\nEND:VCARD\r\n"));

        Assert.Equal("\u65e5\u672c", new RecursiveAI.OneMail.Calendar.VCard.VCardView(doc.Components.First()).FormattedName);
    }

    [Fact]
    public void SeriesSharingOneBudgetStayBounded()
    {
        var budget = new ExpansionBudget();
        var report = new ExpansionReport();
        var clock = Stopwatch.StartNew();
        int occurrences = 0;
        for (int i = 0; i < 300; i++)
        {
            IcsComponent calendar = Calendar($"BEGIN:VEVENT\r\nUID:u{i}\r\nDTSTART:20200101T100000Z\r\nRRULE:FREQ=SECONDLY;BYSETPOS=2\r\nEND:VEVENT\r\n");
            var zones = new TimeZoneResolver(calendar, null, report) { Budget = budget };
            occurrences += new RecurrenceSet(calendar.Events.First(), null, zones).ExpandWith(OccurrenceWindow.All, budget).Count();
        }

        Assert.Equal(300, occurrences);
        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }
}
