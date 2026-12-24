using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendaring;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using Xunit;

namespace RecursiveAI.OneMail.Tests.Calendaring;

/// <summary>Reminders, categories and contacts of tasks and changed occurrences: each is kept or reported.</summary>
public sealed class OxcIcalReminderTests
{
    private const string Before30 = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT30M\nEND:VALARM\n";
    private const string Before5 = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT5M\nEND:VALARM\n";
    private const string Dates = "DTSTART:20260105T100000Z\nDUE:20260106T100000Z\n";

    private static byte[] Bytes(string components) =>
        Encoding.UTF8.GetBytes(("BEGIN:VCALENDAR\nVERSION:2.0\nPRODID:-//Example//Test//EN\n" + components + "END:VCALENDAR\n").Replace("\n", "\r\n", StringComparison.Ordinal));

    private static ConversionResult<MapiMessage> Import(string components) =>
        Assert.Single(IcsToMapiConverter.ConvertAll(IcsDocument.Calendars(ContentDocument.Parse(Bytes(components))).First()));

    private static IcsComponent Export(MapiMessage item) =>
        IcsDocument.Calendars(ContentDocument.Parse(new MapiToIcsConverter().Convert(item).Value.ToArray())).First();

    private static string Task(string dates, string body) => "BEGIN:VTODO\nUID:t\nDTSTAMP:20260101T000000Z\n" + dates + "SUMMARY:t\n" + body + "END:VTODO\n";

    private static string Series(string series, string changed) =>
        "BEGIN:VEVENT\nUID:s\nDTSTAMP:20260101T000000Z\nDTSTART:20260105T100000Z\nDTEND:20260105T110000Z\nRRULE:FREQ=DAILY;COUNT=5\nSUMMARY:s\n" + series + "END:VEVENT\n" +
        "BEGIN:VEVENT\nUID:s\nDTSTAMP:20260101T000000Z\nRECURRENCE-ID:20260106T100000Z\nDTSTART:20260106T120000Z\nDTEND:20260106T130000Z\nSUMMARY:changed\n" + changed + "END:VEVENT\n";

    private static IEnumerable<(string Name, string Code)> Losses(LossReport report, params string[] names) =>
        report.Where(e => names.Contains(e.Name)).Select(e => (e.Name, e.Code));

    [Theory]
    [InlineData(Dates, "TRIGGER:-PT30M", "20260105T093000Z")]
    [InlineData(Dates, "TRIGGER;RELATED=END:-P1D", "20260105T100000Z")]
    [InlineData(Dates, "TRIGGER;VALUE=DATE-TIME:20260105T090000Z", "20260105T090000Z")]
    [InlineData("", "TRIGGER;VALUE=DATE-TIME:20260105T090000Z", "20260105T090000Z")]
    [InlineData("DUE;TZID=Europe/Berlin:20260329T120000\n", "TRIGGER;RELATED=END:-P1DT1H", "20260328T100000Z")]
    public void ATaskKeepsItsReminder(string dates, string trigger, string fires)
    {
        ConversionResult<MapiMessage> imp = Import(Task(dates, "BEGIN:VALARM\nACTION:DISPLAY\n" + trigger + "\nEND:VALARM\n"));
        OutlookTask task = OutlookTask.TryCreate(imp.Value)!;

        Assert.Empty(Losses(imp.Report, "VALARM"));
        Assert.True(task.ReminderSet);
        Assert.Equal(fires, task.ReminderTime!.Value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));

        ContentProperty back = Export(imp.Value).Todos.First().Alarms.Single().Component.FindProperty("TRIGGER")!;
        Assert.Equal(fires, back.Value);
        Assert.Equal("DATE-TIME", back.GetParameter("VALUE"));
    }

    [Theory]
    [InlineData("", "TRIGGER:-PT30M", "")]
    [InlineData("DTSTART;VALUE=DATE:20260105\n", "TRIGGER:-PT30M", "")]
    [InlineData("DTSTART:20260105T100000\n", "TRIGGER:-PT30M", "")]
    [InlineData(Dates, "TRIGGER;VALUE=DATE-TIME:20260105T090000", "")]
    [InlineData(Dates, "TRIGGER:-PT30M", "STATUS:COMPLETED\n")]
    public void ATaskReminderThatCannotBeKeptIsReported(string dates, string trigger, string status)
    {
        ConversionResult<MapiMessage> imp = Import(Task(dates, status + "BEGIN:VALARM\nACTION:DISPLAY\n" + trigger + "\nEND:VALARM\n"));

        Assert.False(OutlookTask.TryCreate(imp.Value)!.ReminderSet);
        Assert.Single(Losses(imp.Report, "VALARM"));
    }

    [Theory]
    [InlineData(Before30, "", null, false)]
    [InlineData(Before30, Before30, "-PT30M", false)]
    [InlineData(Before30, Before5, "-PT5M", false)]
    [InlineData(Before30, "BEGIN:VALARM\nACTION:DISPLAY\nTRIGGER;VALUE=DATE-TIME:20260106T110000Z\nEND:VALARM\n", "-PT60M", false)]
    [InlineData("", Before30, null, true)]
    [InlineData("", "", null, false)]
    public void AChangedOccurrenceHasItsOwnReminder(string series, string changed, string? trigger, bool reported)
    {
        ConversionResult<MapiMessage> imp = Import(Series(series, changed));
        IcsComponent occurrence = Export(imp.Value).Events.Single(e => e.RecurrenceId is not null);

        Assert.Equal(trigger, occurrence.Alarms.SingleOrDefault()?.Component.FindProperty("TRIGGER")!.Value);
        Assert.Equal(reported ? 1 : 0, Losses(imp.Report, "VALARM").Count());

        // Other readers look at the exception block and the embedded message, not at our export.
        OutlookModifiedInstance x = OutlookAppointment.TryCreate(imp.Value)!.Exceptions.Single();
        bool differs = series.Length > 0 && changed != series;
        Assert.Equal(differs ? trigger is not null : null, x.Info.ReminderSet);
        Assert.Equal(x.Info.ReminderSet, x.Message!.Properties.Get(OutlookNames.ReminderSet, MapiType.Boolean)?.AsBoolean());
    }

    [Fact]
    public void AnOccurrenceAnOutlookFileOnlyMovedKeepsTheSeriesReminderAndCategories()
    {
        ConversionResult<MapiMessage> imp = Import(Series("CATEGORIES:Blue\n" + Before30, "CATEGORIES:Blue\n" + Before30));
        IcsComponent occurrence = Export(imp.Value).Events.Single(e => e.RecurrenceId is not null);

        Assert.Empty(Losses(imp.Report, "VALARM", "CATEGORIES"));
        Assert.Null(OutlookAppointment.TryCreate(imp.Value)!.Exceptions.Single().Info.ReminderSet);
        Assert.Equal("-PT30M", occurrence.Alarms.Single().Component.FindProperty("TRIGGER")!.Value);
        Assert.Equal(["Blue"], occurrence.Categories);
    }

    [Theory]
    [InlineData("", "CATEGORIES:Red\n", "CATEGORIES")]
    [InlineData("CATEGORIES:Blue\n", "CATEGORIES:Red\n", "CATEGORIES")]
    [InlineData("CATEGORIES:Blue\n", "", "CATEGORIES")]
    [InlineData("", "CONTACT:Bob\n", "CONTACT")]
    [InlineData("CONTACT:Al\n", "CONTACT:Bob\n", "CONTACT")]
    public void CategoriesAndContactsOfOneOccurrenceAreReported(string series, string changed, string name)
    {
        LossReport report = Import(Series(series, changed)).Report;

        Assert.Contains(report, e => e.Name == name && e.Kind == LossKind.Dropped && e.Reason.Contains("override", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEventAlarmAtAFixedTimeIsItsDistanceFromTheStart()
    {
        ConversionResult<MapiMessage> imp = Import("BEGIN:VEVENT\nUID:e\nDTSTAMP:20260101T000000Z\nDTSTART:20260105T100000Z\nBEGIN:VALARM\nACTION:DISPLAY\nTRIGGER;VALUE=DATE-TIME:20260105T080000Z\nEND:VALARM\nEND:VEVENT\n");

        Assert.Equal(120, OutlookAppointment.TryCreate(imp.Value)!.ReminderMinutes);
        Assert.Empty(Losses(imp.Report, "VALARM"));
    }

    private const string None = "BEGIN:VALARM\nACTION:NONE\nTRIGGER;VALUE=DATE-TIME:19760401T005545Z\nEND:VALARM\n";

    [Fact]
    public void AnAlarmWithActionNoneIsNoReminder()
    {
        ConversionResult<MapiMessage> task = Import(Task(Dates, None));
        Assert.False(OutlookTask.TryCreate(task.Value)!.ReminderSet);
        Assert.Empty(Losses(task.Report, "VALARM"));

        ConversionResult<MapiMessage> series = Import(Series(Before30, None));
        Assert.Empty(Losses(series.Report, "VALARM"));
        Assert.False(OutlookAppointment.TryCreate(series.Value)!.Exceptions.Single().Info.ReminderSet);

        Assert.False(OutlookAppointment.TryCreate(Import(Series(None, None)).Value)!.ReminderSet);
    }

    [Fact]
    public void AnOccurrenceWithAnUnreadableAlarmKeepsTheSeriesReminder()
    {
        ConversionResult<MapiMessage> imp = Import(Series(Before30, "BEGIN:VALARM\nACTION:DISPLAY\nTRIGGER;VALUE=DATE-TIME;TZID=Nowhere/Zone:20260106T110000\nEND:VALARM\n"));

        Assert.Single(Losses(imp.Report, "VALARM"));
        Assert.Equal("-PT30M", Export(imp.Value).Events.Single(e => e.RecurrenceId is not null).Alarms.Single().Component.FindProperty("TRIGGER")!.Value);
    }

    // MS-OXOCAL 2.2.10.2: values on the embedded message that the ExceptionInfo block does not override, and its keywords, do not count.
    [Fact]
    public void AnExportTakesAnOccurrencesReminderAndCategoriesFromTheSeries()
    {
        MapiMessage item = Import(Series("CATEGORIES:Blue\n" + Before30, "CATEGORIES:Blue\n" + Before30)).Value;
        MapiMessage embedded = OutlookAppointment.TryCreate(item)!.Exceptions.Single().Message!;
        embedded.Properties.Add(MapiProperty.CreateOwned(new MapiTag(0x8F01, MapiType.Boolean), [0], OutlookNames.ReminderSet));
        embedded.Properties.Add(MapiProperty.CreateMulti(new MapiTag(0x8F02, MapiType.MultipleString), [Encoding.Unicode.GetBytes("Stale")], new MapiNamedProperty(MapiPropertySets.PublicStrings, "Keywords")));

        IcsComponent occurrence = Export(item).Events.Single(e => e.RecurrenceId is not null);

        Assert.Equal("-PT30M", occurrence.Alarms.Single().Component.FindProperty("TRIGGER")!.Value);
        Assert.Equal(["Blue"], occurrence.Categories);
    }

    [Fact]
    public void TheRemindersAreInTheWrittenMsgAndPst()
    {
        MapiMessage task = Import(Task(Dates, Before30)).Value;
        MapiMessage series = Import(Series(Before30, Before5)).Value;
        foreach (MapiMessage item in new[] { task, series })
        {
            Assert.True(MsgFile.TryOpen(MsgWriter.ToArray(item), out MsgFile? msg, out _));
            using var owned = msg;
            Check(msg!.Message);

            using var pst = new MemoryStream();
            using (PstBuilder b = PstBuilder.Create(pst, leaveOpen: true))
            {
                b.IpmSubtree.CreateFolder("Calendar").AddMessage(item);
                b.Complete();
            }

            Assert.True(PstStore.TryOpen((ReadOnlyMemory<byte>)pst.ToArray(), out PstStore? store, out _));
            using (store)
            {
                Check(store!.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single());
            }
        }

        static void Check(MapiMessage read)
        {
            if (OutlookTask.TryCreate(read) is { } t)
            {
                Assert.True(t.ReminderSet);
                Assert.Equal(new DateTimeOffset(2026, 1, 5, 9, 30, 0, TimeSpan.Zero), t.ReminderTime);
                return;
            }

            OutlookAppointment a = OutlookAppointment.TryCreate(read)!;
            Assert.Equal(30, a.ReminderMinutes);
            Assert.Equal(5u, a.Exceptions.Single().Info.ReminderDelta);
        }
    }
}
