using System.Text;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendaring;
using RecursiveAI.OneMail.Conversion.OxcIcal;

namespace RecursiveAI.OneMail.Tests.Calendaring;

public class OutlookRecurrenceCountTests
{
    // The walk over every day is the independent check of the count worked out from the period.
    [Fact]
    public void TheCountFromThePeriodIsTheCountOfTheDayWalk()
    {
        Random random = new(96);
        uint[] starts = [0, OutlookMinutes.FromDateTime(new DateTime(2024, 3, 5)), OutlookMinutes.FromDateTime(new DateTime(9990, 1, 30)), uint.MaxValue];
        for (int i = 0; i < 20_000; i++)
        {
            ushort type = (ushort)random.Next(5);
            uint period = type switch { 0 => (uint)(random.Next(3) == 0 ? random.Next(1, 5000) : random.Next(1, 40) * 1440), 1 => (uint)random.Next(1, 100), _ => (uint)random.Next(1, 100) };
            if (random.Next(200) == 0)
            {
                period = uint.MaxValue - (uint)random.Next(3);
            }

            RecurrencePattern p = new()
            {
                PatternType = type,
                Period = period,
                FirstDayOfWeek = (uint)random.Next(7),
                WeekdayMask = (uint)random.Next(128),
                Nth = (uint)random.Next(7),
                DayOfMonth = (uint)random.Next(34),
                StartDate = random.Next(2) == 0 ? starts[random.Next(starts.Length)] : (uint)(random.Next(1, 3_000_000) * 1440L),
            };
            p.FirstDateTime = random.Next(4) == 0 ? (uint)random.NextInt64(uint.MaxValue) : OutlookRecurrence.FirstDateTimeFor(p, OutlookMinutes.ToDateTime(p.StartDate));
            int maxDays = random.Next(1, 6000);
            long max = random.Next(2) == 0 ? long.MaxValue : random.Next(1, 300);
            DateTime notAfter = random.Next(3) == 0 ? DateTime.MaxValue : OutlookMinutes.ToDateTime(p.StartDate).Date.AddDays(random.Next(-40, 5000) % 2900);

            List<DateTime> walked = OutlookRecurrence.Days(p, maxDays).TakeWhile(d => d <= notAfter).Take((int)Math.Min(max, int.MaxValue)).ToList();
            long count = OutlookRecurrence.CountDays(p, notAfter, max, out DateTime last, maxDays);
            string what = $"case {i}: type {p.PatternType} period {p.Period} first {p.FirstDateTime} start {p.StartDate} mask {p.WeekdayMask} nth {p.Nth} day {p.DayOfMonth} dow {p.FirstDayOfWeek}";
            Assert.True(walked.Count == count, $"{what}: {walked.Count} walked, {count} counted");
            Assert.True(count == 0 || walked[^1] == last, what);
        }
    }

    private static IcsComponent Calendar(IEnumerable<string> events) => Parse("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Concat(events) + "END:VCALENDAR\r\n");

    private static IcsComponent Parse(string text) => new(RecursiveAI.OneMail.Calendar.ContentDocument.Parse(Encoding.UTF8.GetBytes(text)).Root.Components.First());

    private static string Event(int i, string start, string rule) => $"BEGIN:VEVENT\r\nUID:{i}\r\nDTSTART{start}\r\nRRULE:{rule}\r\nEND:VEVENT\r\n";

    [Theory]
    [InlineData("FREQ=DAILY;COUNT=999999")]
    [InlineData("FREQ=WEEKLY;BYDAY=MO,WE;COUNT=999999")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=31;COUNT=999999")]
    [InlineData("FREQ=MONTHLY;BYDAY=1MO;COUNT=999999")]
    [InlineData("FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29;COUNT=999999")]
    [InlineData("FREQ=MONTHLY;BYDAY=1MO;UNTIL=99991231T000000Z")]
    [InlineData("FREQ=DAILY;UNTIL=99991231")]
    public void ALongSeriesCostsNoMoreThanAShortOne(string rule)
    {
        IcsComponent calendar = Calendar(Enumerable.Range(0, 100).Select(i => Event(i, ":20240101T090000Z", rule)));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var all = IcsToMapiConverter.ConvertAll(calendar);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(100, all.Count);

        // Walking the days of these series allocated hundreds of megabytes.
        Assert.True(allocated < 40_000_000, $"{allocated} bytes");
    }

    [Fact]
    public void YearsOfZoneRulesAreFollowedUpToALimitForOneCalendar()
    {
        string Zoned(int i) => Event(i, $";TZID=Europe/Paris:{2000 + (i * 101)}0105T090000", "FREQ=DAILY");
        var some = IcsToMapiConverter.ConvertAll(Calendar(Enumerable.Range(0, 20).Select(Zoned)));
        Assert.DoesNotContain(some.SelectMany(r => r.Report), e => e.Code == "TimeZoneRulesNotFollowed");
        var tooMany = IcsToMapiConverter.ConvertAll(Calendar(Enumerable.Range(0, 70).Select(i => Event(i, $";TZID=Europe/Paris:{1900 + (i % 70 * 100)}0105T090000", "FREQ=DAILY"))
            .Concat(Enumerable.Range(70, 70).Select(i => Event(i, $";TZID=America/New_York:{1900 + ((i - 70) * 100)}0105T090000", "FREQ=DAILY")))
            .Concat(Enumerable.Range(140, 70).Select(i => Event(i, $";TZID=Australia/Sydney:{1900 + ((i - 140) * 100)}0105T090000", "FREQ=DAILY")))
            .Concat(Enumerable.Range(210, 70).Select(i => Event(i, $";TZID=Asia/Tokyo:{1900 + ((i - 210) * 100)}0105T090000", "FREQ=DAILY")))
            .Concat(Enumerable.Range(280, 70).Select(i => Event(i, $";TZID=Europe/London:{1900 + ((i - 280) * 100)}0105T090000", "FREQ=DAILY")))
            .Concat(Enumerable.Range(350, 70).Select(i => Event(i, $";TZID=Africa/Cairo:{1900 + ((i - 350) * 100)}0105T090000", "FREQ=DAILY")))));
        Assert.DoesNotContain(tooMany[0].Report, e => e.Code == "TimeZoneRulesNotFollowed");
        Assert.Contains(tooMany[^1].Report, e => e.Code == "TimeZoneRulesNotFollowed");
    }

    [Theory]
    [InlineData(":99991231T233000Z", "FREQ=DAILY;UNTIL=99991231")]
    [InlineData(";TZID=America/Sao_Paulo:99930803T023000", "FREQ=DAILY;UNTIL=99991231")]
    [InlineData(";TZID=Asia/Tokyo:99941015T233000", "FREQ=DAILY;INTERVAL=760;UNTIL=99991231")]
    public void AnUntilDateAtTheEndOfTheCalendarConverts(string start, string rule) =>
        Assert.Single(IcsToMapiConverter.ConvertAll(Calendar([Event(0, start, rule)])));
}
