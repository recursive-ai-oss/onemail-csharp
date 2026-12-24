using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>What a limit is reported as, what reporting it costs, and that a zone definition set aside is said.</summary>
public sealed class LimitReportTests
{
    private static string Zone(string id, string standard, string daylight, string rule = "FREQ=YEARLY;BYDAY=1SU;BYMONTH=11") =>
        $"BEGIN:VTIMEZONE\r\nTZID:{id}\r\n"
        + $"BEGIN:STANDARD\r\nDTSTART:16011104T020000\r\nRRULE:{rule}\r\nTZOFFSETFROM:{daylight}\r\nTZOFFSETTO:{standard}\r\nEND:STANDARD\r\n"
        + $"BEGIN:DAYLIGHT\r\nDTSTART:16010311T020000\r\nRRULE:FREQ=YEARLY;BYDAY=2SU;BYMONTH=3\r\nTZOFFSETFROM:{standard}\r\nTZOFFSETTO:{daylight}\r\nEND:DAYLIGHT\r\nEND:VTIMEZONE\r\n";

    private static byte[] Calendar(string body) => Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "END:VCALENDAR\r\n");

    private static IcsComponent Parse(byte[] data) => new(ContentDocument.Parse(data).Components.First());

    [Fact]
    public void ARuleThatRunsOutOfSharedWorkNamesItsEventByTheStartOfItsUid()
    {
        var text = new StringBuilder("BEGIN:VEVENT\r\nUID:").Append('x', 5000).Append("\r\nDTSTART:20200101T100000Z\r\n");
        for (int i = 0; i < 20; i++)
        {
            text.Append("RRULE:FREQ=SECONDLY;BYHOUR=23;BYMINUTE=59;BYSECOND=59;X-N=").Append(i).Append("\r\n");
        }

        var report = new ExpansionReport();
        _ = CalendarRecurrence.Expand(Parse(Calendar(text.Append("END:VEVENT\r\n").ToString())), OccurrenceWindow.All, report: report).Count();

        Assert.Contains(report.Defects, d => d.Kind == RecurrenceDefectKind.IterationLimit && d.Detail == new string('x', 1000));
    }

    [Fact]
    public void CardsForManyEventsAllocateInProportionToTheirNumber()
    {
        var zones = new StringBuilder();
        var events = new StringBuilder();
        for (int i = 0; i < 8000; i++)
        {
            zones.Append("BEGIN:VTIMEZONE\r\nTZID:z").Append(i).Append("\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nRRULE:FREQ=DAILY\r\nTZOFFSETFROM:+0000\r\nTZOFFSETTO:+0100\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n");
            events.Append("BEGIN:VEVENT\r\nUID:u").Append(i).Append("\r\nDTSTART;TZID=z").Append(i).Append(":20200101T100000\r\nEND:VEVENT\r\n");
        }

        byte[] data = Calendar(zones.ToString() + events);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(8000, CalendarCard.FromIcs(data, new CalendarCardOptions { MaxCards = 10_000 }).Count);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1500L << 20);
    }

    [Fact]
    public void ConversionSaysWhenAZoneOfTheSameNameStoodInForTheFilesOwn()
    {
        var zones = new StringBuilder();
        var events = new StringBuilder();
        for (int i = 0; i < 560; i++)
        {
            zones.Append(Zone("z" + i, "-0500", "-0400"));
            events.Append($"BEGIN:VEVENT\r\nUID:u{i}\r\nDTSTART;TZID=z{i}:20240705T100000\r\nEND:VEVENT\r\n");
        }

        zones.Append(Zone("Eastern Standard Time", "+0200", "+0300"));
        events.Append("BEGIN:VEVENT\r\nUID:own\r\nDTSTART;TZID=Eastern Standard Time:20240705T100000\r\nEND:VEVENT\r\n");

        var own = IcsToMapiConverter.ConvertAll(Parse(Calendar(zones.ToString() + events)))[^1];

        Assert.Contains(own.Report, e => e.Code == "TimeZoneRulesNotFollowed");
    }
}
