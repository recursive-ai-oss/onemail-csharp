using System.Text;
using RecursiveAI.OneMail.Calendar;
using RecursiveAI.OneMail.Calendar.Ics;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxVCard;
using RecursiveAI.OneMail.Conversion.OxcIcal;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Stores;
using RecursiveAI.OneMail.Stores.Maildir;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>What a conversion does not carry it says, and what the target can hold it carries.</summary>
public class ConversionLossTests
{
    private static MapiMessage Import(string method, string lines)
    {
        string text = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\nMETHOD:" + method + "\r\nBEGIN:VEVENT\r\nUID:u-1@example.com\r\nDTSTAMP:20240301T000000Z\r\n"
            + "DTSTART:20240305T100000Z\r\nDTEND:20240305T110000Z\r\nSUMMARY:Review\r\n" + lines + "END:VEVENT\r\nEND:VCALENDAR\r\n";
        return new IcsToMapiConverter().Convert(IcsDocument.Calendars(ContentDocument.Parse(Encoding.UTF8.GetBytes(text))).First()).Value;
    }

    private static (MapiMessage Back, LossReport Report, string Ics) RoundTrip(MapiMessage m)
    {
        ConversionResult<ContentDocument> ics = new MapiToIcsConverter().Convert(m);
        byte[] bytes = ics.Value.ToArray();
        MapiMessage back = new IcsToMapiConverter().Convert(IcsDocument.Calendars(ContentDocument.Parse(bytes)).First()).Value;
        return (back, ics.Report, Encoding.UTF8.GetString(bytes));
    }

    private static string? Text(MapiMessage m, ushort id) => m.Properties.Get(id, MapiType.UnicodeString)?.AsString();

    private const string People = "ORGANIZER;CN=Alice:mailto:alice@example.com\r\nATTENDEE;CN=Bob:mailto:bob@example.net\r\n";

    [Fact]
    public void ASenderWhoIsTheOrganizerComesBack()
    {
        MapiMessage m = Import("REQUEST", People);
        (MapiMessage back, _, string ics) = RoundTrip(m);

        Assert.Equal("Alice", Text(back, MapiPid.SenderName));
        Assert.Equal("alice@example.com", Text(back, MapiPid.SenderEmailAddress));
        Assert.DoesNotContain("X-MS-OLK-SENDER", ics, StringComparison.Ordinal);
    }

    [Fact]
    public void ADelegateTravelsAsTheSender()
    {
        MapiMessage m = Import("REQUEST", People + "X-MS-OLK-SENDER;CN=Dan:mailto:dan@example.com\r\n");
        Assert.Equal("Dan", Text(m, MapiPid.SenderName));
        Assert.Equal("Alice", Text(m, MapiPid.SentRepresentingName));

        (MapiMessage back, LossReport report, _) = RoundTrip(m);
        Assert.Equal("Dan", Text(back, MapiPid.SenderName));
        Assert.Equal("dan@example.com", Text(back, MapiPid.SenderEmailAddress));
        Assert.DoesNotContain(report, l => l.Code == "SenderNotCarried");

        ConversionResult<ContentDocument> plain = new MapiToIcsConverter(new OxcIcalExportOptions { MicrosoftExtensions = false }).Convert(m);
        Assert.Contains(plain.Report, l => l.Code == "SenderNotCarried");
    }

    private const string Delegated = "ORGANIZER;CN=Alice;SENT-BY=\"mailto:dan@example.com\":mailto:alice@example.com\r\nATTENDEE;CN=Bob:mailto:bob@example.net\r\n";

    private static (MapiMessage Message, LossReport Report) ImportReporting(string method, string lines)
    {
        string text = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\nMETHOD:" + method + "\r\nBEGIN:VEVENT\r\nUID:u-1@example.com\r\nDTSTAMP:20240301T000000Z\r\n"
            + "DTSTART:20240305T100000Z\r\nSUMMARY:Review\r\n" + lines + "END:VEVENT\r\nEND:VCALENDAR\r\n";
        ConversionResult<MapiMessage> r = new IcsToMapiConverter().Convert(IcsDocument.Calendars(ContentDocument.Parse(Encoding.UTF8.GetBytes(text))).First());
        return (r.Value, r.Report);
    }

    [Theory]
    [InlineData("REQUEST", Delegated)]
    [InlineData("REPLY", "ORGANIZER:mailto:bob@example.net\r\nATTENDEE;CN=Alice;PARTSTAT=ACCEPTED;SENT-BY=\"mailto:dan@example.com\":mailto:alice@example.com\r\n")]
    [InlineData("PUBLISH", "ORGANIZER;CN=Alice;SENT-BY=\"mailto:dan@example.com\":mailto:alice@example.com\r\n")]
    public void SentByNamesTheSenderAndComesBack(string method, string people)
    {
        (MapiMessage m, LossReport report) = ImportReporting(method, people);
        Assert.Equal("dan@example.com", Text(m, MapiPid.SenderEmailAddress));
        Assert.Equal("alice@example.com", Text(m, MapiPid.SentRepresentingEmailAddress));
        Assert.DoesNotContain(report, l => l.Code == "SentByNotCarried");

        (MapiMessage back, LossReport exported, string ics) = RoundTrip(m);
        Assert.Contains("SENT-BY=\"mailto:dan@example.com\"", ics.Replace("\r\n ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal("dan@example.com", Text(back, MapiPid.SenderEmailAddress));
        Assert.Equal("alice@example.com", Text(back, MapiPid.SentRepresentingEmailAddress));
        Assert.DoesNotContain(exported, l => l.Code == "SenderNotCarried");
    }

    [Fact]
    public void WithoutTheMicrosoftExtensionsOnlyTheSendersNameIsLost()
    {
        MapiMessage m = Import("REQUEST", People + "X-MS-OLK-SENDER;CN=Dan:mailto:dan@example.com\r\n");
        ConversionResult<ContentDocument> plain = new MapiToIcsConverter(new OxcIcalExportOptions { MicrosoftExtensions = false }).Convert(m);
        string ics = Encoding.UTF8.GetString(plain.Value.ToArray()).Replace("\r\n ", string.Empty, StringComparison.Ordinal);

        Assert.Contains("SENT-BY=\"mailto:dan@example.com\"", ics, StringComparison.Ordinal);
        Assert.DoesNotContain("X-MS-OLK-SENDER", ics, StringComparison.Ordinal);
        Assert.Equal(LossKind.Approximated, Assert.Single(plain.Report, l => l.Code == "SenderNotCarried").Kind);
    }

    [Theory]
    [InlineData("mailto:dan@example.com", "X-MS-OLK-SENDER;CN=Eve:mailto:eve@example.com\r\n", "eve@example.com", true)]
    [InlineData("mailto:dan@example.com", "X-MS-OLK-SENDER;CN=Dan:mailto:DAN@example.com\r\n", "DAN@example.com", false)]
    [InlineData("mailto:dan@example.com", "X-MS-OLK-SENDER:invalid:nomail\r\n", "dan@example.com", false)]
    [InlineData("urn:uuid:1", "", "alice@example.com", true)]
    [InlineData("mailto:", "", "alice@example.com", true)]
    [InlineData("mailto:alice@example.com", "", "alice@example.com", false)]
    public void SentByIsUsedOrReported(string sentBy, string lines, string sender, bool reported)
    {
        (MapiMessage m, LossReport report) = ImportReporting("REQUEST", "ORGANIZER;CN=Alice;SENT-BY=\"" + sentBy + "\":mailto:alice@example.com\r\n" + lines);
        Assert.Equal(sender, Text(m, MapiPid.SenderEmailAddress));
        Assert.Equal(reported, report.Any(l => l.Code == "SentByNotCarried"));
    }

    [Fact]
    public void SentByOfARecipientIsReported()
    {
        (_, LossReport report) = ImportReporting("REQUEST", "ORGANIZER:mailto:alice@example.com\r\nATTENDEE;SENT-BY=\"mailto:dan@example.com\":mailto:bob@example.net\r\n");
        Assert.Equal("ATTENDEE;SENT-BY", Assert.Single(report, l => l.Code == "SentByNotCarried").Name);
    }

    private const string Dan = ";SENT-BY=\"mailto:dan@example.com\"";

    [Theory]
    [InlineData("", Dan, "", "ORGANIZER;SENT-BY")]
    [InlineData(Dan, ";SENT-BY=\"mailto:eve@example.com\"", "", "ORGANIZER;SENT-BY")]
    [InlineData("", "", Dan, "ATTENDEE;SENT-BY")]
    [InlineData(Dan, Dan, "", null)]
    [InlineData(Dan, "", "", null)]
    public void SentByOfAnOverrideIsReportedWhereTheSeriesDoesNotHoldIt(string series, string overridden, string attendee, string? name)
    {
        const string To = ":mailto:alice@example.com\r\n";
        (_, LossReport report) = ImportReporting("REQUEST", "RRULE:FREQ=DAILY;COUNT=3\r\nORGANIZER" + series + To + "END:VEVENT\r\nBEGIN:VEVENT\r\nUID:u-1@example.com\r\n"
            + "RECURRENCE-ID:20240306T100000Z\r\nDTSTART:20240306T120000Z\r\nORGANIZER" + overridden + To + "ATTENDEE" + attendee + ":mailto:bob@example.net\r\n");
        Assert.Equal(name is null ? [] : [name], report.Where(l => l.Code == "SentByNotCarried").Select(l => l.Name));
    }

    [Theory]
    [InlineData("REQUEST", "", "SentByNotCarried")]
    [InlineData("PUBLISH", "", "SentByNotCarried")]
    [InlineData("REPLY", "ATTENDEE;PARTSTAT=ACCEPTED:mailto:carol@example.net\r\n", "AdditionalAttendeesInReply")]
    public void SentByOfAnAttendeeWhoIsNotAnsweringIsReported(string method, string first, string code)
    {
        (_, LossReport report) = ImportReporting(method, "ORGANIZER:mailto:alice@example.com\r\n" + first + "ATTENDEE" + Dan + ":mailto:bob@example.net\r\n");
        Assert.Contains(report, l => l.Code == code && l.Name.StartsWith("ATTENDEE", StringComparison.Ordinal));
    }

    [Fact]
    public void ATaskReportsThePropertiesThatCarrySentBy()
    {
        string text = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\nBEGIN:VTODO\r\nUID:t-1@example.com\r\nDTSTAMP:20240301T000000Z\r\nSUMMARY:Task\r\n"
            + "ORGANIZER" + Dan + ":mailto:alice@example.com\r\nATTENDEE" + Dan + ":mailto:bob@example.net\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        LossReport report = new IcsToMapiConverter().Convert(IcsDocument.Calendars(ContentDocument.Parse(Encoding.UTF8.GetBytes(text))).First()).Report;
        Assert.Equal(["ORGANIZER", "ATTENDEE"], report.Where(l => l.Code == "NoMapiMapping").Select(l => l.Name));
    }

    [Theory]
    [InlineData("3.0", "HOME", "TYPE=home", "TYPE=home,pref")]
    [InlineData("3.0", "WORK", "TYPE=work", "TYPE=work,pref")]
    [InlineData("3.0", "POSTAL", "TYPE=postal", "TYPE=postal,pref")]
    [InlineData("4.0", "HOME", "TYPE=home;PREF=2", "TYPE=home;PREF=1")]
    [InlineData("4.0", "WORK", "TYPE=work", "TYPE=work;PREF=50")]
    public void ThePreferredAddressTakesItsSlot(string version, string kind, string first, string preferred)
    {
        string card = "BEGIN:VCARD\r\nVERSION:" + version + "\r\nFN:A\r\nADR;" + first + ":;;1 Way;Oldtown;ST;1;US\r\nADR;" + preferred + ":;;1 Way;Newtown;ST;1;US\r\nEND:VCARD\r\n";
        var contact = new RecursiveAI.OneMail.Contacts.MapiContact(new VCardToContactConverter().Convert(ContentDocument.Parse(Encoding.UTF8.GetBytes(card)).Components.First()).Value);
        RecursiveAI.OneMail.Contacts.ContactAddressKind slot = kind switch { "HOME" => RecursiveAI.OneMail.Contacts.ContactAddressKind.Home, "WORK" => RecursiveAI.OneMail.Contacts.ContactAddressKind.Business, _ => RecursiveAI.OneMail.Contacts.ContactAddressKind.Other };

        Assert.Equal("Newtown", contact.Address(slot).City);
        Assert.Equal(slot.ToString(), contact.MailingAddress.ToString());
        Assert.Contains("Oldtown", new[] { RecursiveAI.OneMail.Contacts.ContactAddressKind.Business, RecursiveAI.OneMail.Contacts.ContactAddressKind.Home, RecursiveAI.OneMail.Contacts.ContactAddressKind.Other }.Select(k => contact.Address(k).City));
    }

    [Theory]
    [InlineData("Agenda:\r\n- budget", false)]
    [InlineData("Agenda:\n- budget", true)]
    [InlineData("Agenda:\r- budget", true)]
    public void BodyLineBreaksComeBackOrAreReported(string body, bool reported)
    {
        MapiMessage m = Import("PUBLISH", string.Empty);
        m.Properties.Set(MapiProperty.Create(new MapiTag(MapiPid.Body, MapiType.UnicodeString), Encoding.Unicode.GetBytes(body)));

        (MapiMessage back, LossReport report, _) = RoundTrip(m);

        Assert.Equal("Agenda:\r\n- budget", Text(back, MapiPid.Body));
        Assert.Equal(reported, report.Any(l => l.Code == "LineBreaksNormalized"));
    }

    [Fact]
    public void ATaskNamesTheSenderHtmlAndReminderItDoesNotWrite()
    {
        var m = new MapiMessage();
        m.Properties.Set(MapiProperty.Create(new MapiTag(MapiPid.MessageClass, MapiType.UnicodeString), Encoding.Unicode.GetBytes("IPM.Task")));
        m.Properties.Set(MapiProperty.Create(new MapiTag(MapiPid.SenderName, MapiType.UnicodeString), Encoding.Unicode.GetBytes("Dan")));
        m.Properties.Set(MapiProperty.Create(new MapiTag(MapiPid.Html, MapiType.Binary), "<p>x</p>"u8.ToArray()));
        m.Properties.Set(MapiProperty.Create(new MapiTag(0x8503, MapiType.Boolean), [1], new MapiNamedProperty(MapiPropertySets.Common, 0x8503u)));

        LossReport report = new MapiToIcsConverter().Convert(m).Report;

        Assert.Contains(report, l => l.Name == "PidTagSenderName" && l.IsContentLoss);
        Assert.Contains(report, l => l.Name == "PidTagHtml" && l.IsContentLoss);
        Assert.Contains(report, l => l.Name.Contains("8503", StringComparison.OrdinalIgnoreCase) && l.IsContentLoss);
    }

    [Fact]
    public void APhotoLeftOutOnRequestIsReported()
    {
        var contact = new VCardToContactConverter().Convert(ContentDocument.Parse("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:P\r\nN:P\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRg==\r\nEND:VCARD\r\n"u8.ToArray()).Components.First()).Value;

        LossReport with = new ContactToVCardConverter().Convert(contact).Report;
        LossReport without = new ContactToVCardConverter(new ContactToVCardOptions { IncludePhoto = false }).Convert(contact).Report;

        Assert.DoesNotContain(with, l => l.Code == "PhotoNotIncluded");
        Assert.Contains(without, l => l.Code == "PhotoNotIncluded" && l.IsContentLoss);
    }

    [Fact]
    public async Task AFileThatCannotBeReadGetsAResult()
    {
        using var tmp = new TempDir();
        string source = Directory.CreateDirectory(tmp.Sub("source")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "a.eml"), "Subject: a\r\n\r\nx\r\n", TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(source, "b.bin"), [0, 1, 2, 3, 4, 5, 6, 7], TestContext.Current.CancellationToken);
        List<StoreItemResult> results = [];

        StoreConversionReport report = await Mail.ConvertAsync(source, ConvertFormat.Eml, tmp.Sub("out"), progress: new Collect(results), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r is { Outcome: ItemOutcome.Skipped, Reason: "Unreadable" });
        Assert.NotEmpty(report.Errors);
    }

    [Fact]
    public async Task KeywordsPastTheLettersAreLeftAndTheRestKept()
    {
        using var tmp = new TempDir();
        string source = tmp.Sub("many.eml");
        await File.WriteAllTextAsync(source, "Subject: many\r\nX-Keywords: " + string.Join(' ', Enumerable.Range(0, 30).Select(i => $"k{i:00}")) + "\r\n\r\nx\r\n", TestContext.Current.CancellationToken);
        List<StoreItemResult> results = [];

        await Mail.ConvertAsync(source, ConvertFormat.Maildir, tmp.Sub("out"), progress: new Collect(results), cancellationToken: TestContext.Current.CancellationToken);

        var store = new MaildirStore(new PhysicalStoreFileSystem(tmp.Sub("out")));
        Assert.Equal(Enumerable.Range(0, 26).Select(i => $"k{i:00}"), Assert.Single(store.Enumerate()).Keywords.Order(StringComparer.Ordinal));
        Assert.Contains(results.Single().Losses, l => l.Code == "KeywordsNotCarried");
        Assert.Empty(Directory.EnumerateFiles(tmp.Sub("out/tmp")));
    }

    private sealed class Collect(List<StoreItemResult> into) : IProgress<StoreItemResult>
    {
        public void Report(StoreItemResult value) => into.Add(value);
    }
}
