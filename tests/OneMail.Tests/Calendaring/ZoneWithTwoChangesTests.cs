using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Calendaring;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Mapi;

namespace RecursiveAI.OneMail.Tests.Calendaring;

/// <summary>A year in which a zone changes twice without coming back to where it was.</summary>
public class ZoneWithTwoChangesTests
{
    private static TzRule Rule(string calendar)
    {
        ContentDocument document = ContentDocument.Parse(Encoding.ASCII.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + calendar + "END:VCALENDAR\r\n"));
        MapiMessage message = IcsToMapiConverter.ConvertAll(new IcsComponent(document.Root.Components.First())).Single().Value;
        MapiProperty definition = message.Properties.Single(p => p.Name == OutlookNames.TimeZoneDefinitionRecur);
        Assert.True(TimeZoneDefinition.TryParse(definition.GetBytes().Span, out TimeZoneDefinition? zone));
        return zone!.Rules[0];
    }

    private static string Change(string day, string from, string to) =>
        $"BEGIN:STANDARD\r\nDTSTART:{day}T020000\r\nTZOFFSETFROM:{from}\r\nTZOFFSETTO:{to}\r\nEND:STANDARD\r\n";

    private static string Series(string first, string second) =>
        "BEGIN:VTIMEZONE\r\nTZID:Moving\r\n" + first + second + "END:VTIMEZONE\r\n"
        + "BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID=Moving:20070115T090000\r\nRRULE:FREQ=WEEKLY;COUNT=5\r\nEND:VEVENT\r\n";

    // The offset between the two changes and the one of the longer outer part are the rule's two, with the changes on their days.
    [Theory]
    [InlineData("-0600", "-0400", "-0500", 360, -120, 3, 11)]
    [InlineData("-0600", "-0500", "-0400", 360, -60, 3, 11)]
    [InlineData("-0400", "-0500", "-0600", 300, -60, 11, 3)]
    [InlineData("+0100", "+0200", "+0300", -60, -60, 3, 11)]
    public void TheRuleHoldsTheOffsetBetweenTheChanges(string before, string between, string after, int bias, int daylightBias, int daylightMonth, int standardMonth)
    {
        TzRule rule = Rule(Series(Change("20070311", before, between), Change("20071104", between, after)));
        Assert.Equal((bias, daylightBias, daylightMonth, standardMonth), (rule.Bias, rule.DaylightBias, rule.DaylightDate.Month, rule.StandardDate.Month));
    }

    [Theory]
    [InlineData("America/Indiana/Winamac", 2000)]
    [InlineData("America/Bahia_Banderas", 2000)]
    [InlineData("America/Argentina/Mendoza", 1970)]
    [InlineData("Atlantic/Stanley", 1970)]
    public void ASeriesThroughSuchAYearConverts(string zone, int year) =>
        Rule($"BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID={zone}:{year}0305T090000\r\nRRULE:FREQ=WEEKLY\r\nEND:VEVENT\r\n");
}
