using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Conversion.OxVCard;
using RecursiveAI.OneMail.Tests.Olm;
using RecursiveAI.OneMail.Mapi;

namespace RecursiveAI.OneMail.Tests.Calendaring;

public sealed class CalendarMappingFaultTests
{
    [Fact]
    public void ThePreferredHomeAddressIsTheMailingAddress()
    {
        var card = ContentDocument.Parse(Encoding.ASCII.GetBytes(
            "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:A\r\nADR;TYPE=work:;;1 Way;Workton;ST;12345;USA\r\nADR;TYPE=home,pref:;;1 Way;Homeville;ST;12345;USA\r\nEND:VCARD\r\n"));

        MapiMessage contact = new VCardToContactConverter().Convert(card.Components.First()).Value;

        Assert.Equal(1, contact.Properties.Get(new MapiNamedProperty(MapiPropertySets.Address, 0x8022u))?.AsInt32());
    }

    [Fact]
    public void AUidEndingInNulIsWrittenWithoutIt()
    {
        // Outlook ends the vCal-Uid data with NUL; a UID given with one makes the same bytes.
        var calendar = ContentDocument.Parse(Encoding.ASCII.GetBytes(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:abc@example.com\0\r\nDTSTART:20260101T100000Z\r\nDTEND:20260101T110000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n"));
        MapiMessage item = IcsToMapiConverter.ConvertAll(new IcsComponent(calendar.Components.First()))[0].Value;
        Assert.Equal(0, item.Properties.Get(RecursiveAI.OneMail.Calendaring.OutlookNames.CleanGlobalObjectId)!.GetBytes().Span[^1]);

        string ics = Encoding.UTF8.GetString(new MapiToIcsConverter().Convert(item).Value.ToArray());

        Assert.Contains("\r\nUID:abc@example.com\r\n", ics, StringComparison.Ordinal);
    }
}
