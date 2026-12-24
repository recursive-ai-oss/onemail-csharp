using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcIcal;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>People of an override and components that become no item are reported.</summary>
public class CalendarUnconvertedTests
{
    private const string Organizer = "ORGANIZER;CN=Alice:mailto:alice@example.com\r\n";
    private const string Bob = "ATTENDEE;CN=Bob;PARTSTAT=NEEDS-ACTION:mailto:bob@example.net\r\n";
    private const string Carol = "ATTENDEE;CN=Carol:mailto:carol@example.net\r\n";
    private const string Dan = "X-MS-OLK-SENDER;CN=Dan:mailto:dan@example.com\r\n";

    private static IcsComponent Calendar(string body) => IcsDocument.Calendars(ContentDocument.Parse(Encoding.UTF8.GetBytes(
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\nMETHOD:REQUEST\r\n" + body + "END:VCALENDAR\r\n"))).First();

    private static string Event(string lines) => "BEGIN:VEVENT\r\nUID:u-1@example.com\r\nDTSTAMP:20240301T000000Z\r\nDTSTART:20240305T100000Z\r\n" + lines + "END:VEVENT\r\n";

    private static string Series(string master, string overridden) =>
        Event("RRULE:FREQ=DAILY;COUNT=3\r\n" + master) + Event("RECURRENCE-ID:20240306T100000Z\r\n" + overridden);

    private static string[] Lost(string body) =>
        [.. new IcsToMapiConverter().Convert(Calendar(body)).Report.Where(static l => l.Code == "NoMapiMapping").Select(static l => l.Name)];

    [Theory]
    [InlineData(Organizer + Bob, Organizer + Bob + Carol, "ATTENDEE")]
    [InlineData(Organizer + Bob + Carol, Organizer + Bob, "ATTENDEE")]
    [InlineData(Organizer + Bob, Organizer + Carol, "ATTENDEE")]
    [InlineData(Organizer + Bob, Organizer, "ATTENDEE")]
    [InlineData(Organizer + Bob, Organizer + "ATTENDEE;CN=Bob;PARTSTAT=DECLINED:mailto:bob@example.net\r\n", "ATTENDEE")]
    [InlineData(Organizer + Bob, Organizer + "ATTENDEE;CN=Bob;ROLE=OPT-PARTICIPANT:mailto:bob@example.net\r\n", "ATTENDEE")]
    [InlineData(Organizer + Bob, "ORGANIZER;CN=Eve:mailto:eve@example.com\r\n" + Bob, "ORGANIZER")]
    [InlineData(Organizer + Bob, Bob, "ORGANIZER")]
    [InlineData(Organizer + Bob, Organizer + Bob + Dan, "X-MS-OLK-SENDER")]
    [InlineData(Organizer + Bob + Dan, Organizer + Bob, "X-MS-OLK-SENDER")]
    [InlineData(Organizer + Bob + Dan, Organizer + Bob + "X-MS-OLK-SENDER:mailto:eve@example.com\r\n", "X-MS-OLK-SENDER")]
    public void WhatAnOverrideChangesAboutPeopleIsReported(string series, string overridden, string name) =>
        Assert.Equal([name], Lost(Series(series, overridden)));

    [Theory]
    [InlineData("", "")]
    [InlineData(Organizer + Bob + Carol + Dan, Organizer + Bob + Carol + Dan)]
    [InlineData(Organizer + Bob + Carol, "ORGANIZER:MAILTO:alice@example.com\r\n" + Carol + "ATTENDEE;ROLE=REQ-PARTICIPANT;RSVP=FALSE:mailto:BOB@example.net\r\n")]
    public void AnOverrideThatRepeatsTheSeriesPeopleReportsNothing(string series, string overridden) =>
        Assert.Empty(Lost(Series(series, overridden)));

    [Theory]
    [InlineData("VJOURNAL")]
    [InlineData("VFREEBUSY")]
    [InlineData("X-THING")]
    public void AComponentThatBecomesNoItemIsReported(string name)
    {
        string other = "BEGIN:" + name + "\r\nUID:j-1@example.com\r\nEND:" + name + "\r\n";
        string task = "BEGIN:VTODO\r\nUID:t-1@example.com\r\nDTSTAMP:20240301T000000Z\r\nEND:VTODO\r\n";

        Assert.Equal([name], Lost(other + Event(string.Empty)));
        Assert.Equal([name], Lost(other + task));
        Assert.Equal([name], Lost(other));
        Assert.Equal([name], IcsToMapiConverter.ConvertAll(Calendar(Event(string.Empty) + other + task)).SelectMany(static r => r.Report).Where(static l => l.Code == "NoMapiMapping").Select(static l => l.Name));
    }

    [Fact]
    public void ASubComponentOfATaskOrAnOverrideIsReported()
    {
        const string Sub = "BEGIN:X-THING\r\nEND:X-THING\r\n";

        Assert.Equal(["X-THING"], Lost("BEGIN:VTODO\r\nUID:t-1@example.com\r\nDTSTAMP:20240301T000000Z\r\n" + Sub + "END:VTODO\r\n"));
        Assert.Equal(["X-THING"], Lost(Series(string.Empty, Sub)));
    }
}
