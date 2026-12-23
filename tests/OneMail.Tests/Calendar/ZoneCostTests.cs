using System.Diagnostics;
using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendar.Recurrence;
using RecursiveAI.OneMail.Calendar.TimeZones;

namespace RecursiveAI.OneMail.Tests.Calendar;

/// <summary>What the time zones of a calendar cost against the size of the text that defines them.</summary>
public sealed class ZoneCostTests
{
    private static string Zone(string id, string rules) =>
        $"BEGIN:VTIMEZONE\r\nTZID:{id}\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0000\r\n{rules}END:STANDARD\r\nEND:VTIMEZONE\r\n";

    private static int Expand(string body)
    {
        ContentDocument doc = ContentDocument.Parse(Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + body + "END:VCALENDAR\r\n"));
        var calendar = new IcsComponent(doc.Components.First());
        var set = new RecurrenceSet(calendar.Events.First(), null, new TimeZoneResolver(calendar));
        return set.Expand(OccurrenceWindow.All).Take(5).Count();
    }

    [Fact]
    public void MemoryForManyZonesStaysInProportionToTheText()
    {
        var zones = new StringBuilder();
        var event_ = new StringBuilder("BEGIN:VEVENT\r\nUID:u\r\nDTSTART:20200101T100000Z\r\nRRULE:FREQ=DAILY\r\n");
        for (int i = 0; i < 500; i++)
        {
            zones.Append(Zone("z" + i, "RRULE:FREQ=DAILY\r\n"));
            event_.Append("EXDATE;TZID=z").Append(i).Append(":20200105T100000\r\n");
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        Expand(zones.ToString() + event_ + "END:VEVENT\r\n");
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200L << 20);
    }

    [Fact]
    public void ObservanceRulesThatNeverMatchShareOneLimit()
    {
        var rules = new StringBuilder();
        for (int i = 0; i < 300; i++)
        {
            rules.Append("RRULE:FREQ=YEARLY;BYDAY=MO;BYSETPOS=366;X-N=").Append(i).Append("\r\n");
        }

        var clock = Stopwatch.StartNew();
        Expand(Zone("z", rules.ToString()) + "BEGIN:VEVENT\r\nUID:u\r\nDTSTART;TZID=z:20200101T100000\r\nRRULE:FREQ=YEARLY\r\nEND:VEVENT\r\n");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }
}
