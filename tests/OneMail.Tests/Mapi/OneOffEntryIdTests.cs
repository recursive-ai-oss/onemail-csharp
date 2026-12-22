using System.Text;
using RecursiveAI.OneMail.Contacts;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Tests.Msg;
using Xunit;

namespace RecursiveAI.OneMail.Tests.Mapi;

// One-off entry IDs (MS-OXCDATA 2.2.5.1): the flag bytes, every writer and reader, and the reversed flags that 1.0.1 and earlier wrote.
public sealed class OneOffEntryIdTests
{
    private const string Uid = "812B1FA4BEA310199D6E00DD010F5402";

    // The first member of the personal distribution list example in MS-OXOCNTC section 4 (100 bytes).
    private static readonly byte[] SpecExample = Convert.FromHexString(
        "00000000" + Uid + "0000" + "0180"
        + "540068006F006D00610073002000480061006D0062006F00720067000000"
        + "53004D00540050000000"
        + "7500730065007200310040006500780061006D0070006C0065002E0063006F006D000000");

    private static byte[] Id(string flagBytes, string name, string type, string address, bool unicode = true)
    {
        Encoding e = unicode ? Encoding.Unicode : Encoding.Latin1;
        return [.. Convert.FromHexString("00000000" + Uid + "0000" + flagBytes), .. e.GetBytes($"{name}\0{type}\0{address}\0")];
    }

    private static byte[] Legacy(string name, string address) => Id("9001", name, "SMTP", address);

    private static byte[] Wrapped(byte[] oneOff) => [.. Convert.FromHexString("00000000C091ADD3519DCF11A4A900AA0047FAA400"), .. oneOff];

    private static MapiNamedProperty Address(uint lid) => new(MapiPropertySets.Address, lid);

    private static byte[] Value(MapiMessage m, uint lid, int index) => m.Properties.Get(Address(lid))!.GetBytes(index).ToArray();

    private static MapiMessage List(params byte[][] oneOffs)
    {
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.MessageClass, MapiType.UnicodeString), Encoding.Unicode.GetBytes("IPM.DistList")));
        m.Properties.Add(MapiProperty.CreateMulti(new MapiTag(0x8000, MapiType.MultipleBinary), oneOffs.Select(Wrapped).ToList(), Address(0x8055)));
        m.Properties.Add(MapiProperty.CreateMulti(new MapiTag(0x8001, MapiType.MultipleBinary), oneOffs.ToList(), Address(0x8054)));
        return m;
    }

    private static DistributionListMember New(string name, string address) => new(DistributionListMemberKind.OneOff, name, "SMTP", address, null, []);

    [Fact]
    public void TheSpecificationExampleReadsAndIsBuiltByteForByte()
    {
        Assert.Equal(100, SpecExample.Length);
        Assert.True(OneOffEntryId.TryParse(SpecExample, out string name, out string type, out string address, out bool swapped));
        Assert.Equal(("Thomas Hamborg", "SMTP", "user1@example.com", false), (name, type, address, swapped));
        Assert.Equal(SpecExample, OneOffEntryId.Build(name, type, address, OneOffEntryId.SendAsMime));
    }

    [Fact]
    public void BuildWritesTheFlagBytesInTheSpecifiedOrder()
    {
        Assert.Equal(Id("0190", "Бабидж", "SMTP", "cb@example.com"), OneOffEntryId.Build("Бабидж", "SMTP", "cb@example.com"));
        Assert.Equal(Id("0080", "Ann", "SMTP", "a@example.com"), OneOffEntryId.Build("Ann", "SMTP", "a@example.com", flags: 0));
    }

    [Theory]
    [InlineData("0080", true)]
    [InlineData("0180", true)]
    [InlineData("0190", true)]
    [InlineData("1790", true)]
    [InlineData("0000", false)]
    [InlineData("0100", false)]
    public void UnicodeAndEightBitStringsFollowTheUBit(string flags, bool unicode)
    {
        string shown = unicode ? "Zoë Бабидж" : "Zoë";
        Assert.True(OneOffEntryId.TryParse(Id(flags, shown, "SMTP", "z@example.com", unicode), out string name, out _, out string address, out bool swapped));
        Assert.Equal((shown, "z@example.com", false), (name, address, swapped));
    }

    [Fact]
    public void ReversedFlagsAreReadOnlyWhenUtf16StringsFillTheEntryId()
    {
        Assert.True(OneOffEntryId.TryParse(Legacy("Бабидж", "cb@example.com"), out string name, out _, out string address, out bool swapped));
        Assert.Equal(("Бабидж", "cb@example.com", true), (name, address, swapped));

        // With anything left over it is not that writer's layout: the U bit of 90 01 is clear, so the strings are 8-bit.
        byte[] longer = [.. Legacy("Ann", "a@example.com"), 1];
        Assert.True(OneOffEntryId.TryParse(longer, out name, out _, out _, out swapped));
        Assert.Equal(("A", false), (name, swapped));
        Assert.True(OneOffEntryId.TryParse(Id("9001", "Ann", "SMTP", "a@example.com", unicode: false), out name, out _, out address, out swapped));
        Assert.Equal(("Ann", "a@example.com", false), (name, address, swapped));
    }

    [Fact]
    public void ADistributionListWritesBothMemberPropertiesAndTheStreamCorrectly()
    {
        MapiMessage small = MapiDistributionList.Create("Team", [New("Бабидж", "cb@example.com")]);
        byte[] expected = Id("0190", "Бабидж", "SMTP", "cb@example.com");
        Assert.Equal(expected, Value(small, 0x8054, 0));
        Assert.Equal(Wrapped(expected), Value(small, 0x8055, 0));
        Assert.Empty(new MapiDistributionList(small).Defects);

        MapiMessage large = MapiDistributionList.Create("All", Enumerable.Range(0, 400).Select(i => New("M" + i, $"m{i}@example.com")));
        byte[] stream = large.Properties.Get(Address(0x8064))!.GetBytes().ToArray();
        Assert.True(stream.AsSpan().IndexOf(Id("0190", "M399", "SMTP", "m399@example.com")) > 0);
        Assert.True(stream.AsSpan().IndexOf(Convert.FromHexString(Uid + "00009001")) < 0);
    }

    [Fact]
    public void AListWrittenBy101ReadsItsNamesWithADefectAndKeepsItsBytes()
    {
        byte[] legacy = Legacy("Бабидж", "cb@example.com");
        MapiMessage m = List(legacy);
        var list = new MapiDistributionList(m);
        DistributionListMember member = Assert.Single(list.Members);
        Assert.Equal((DistributionListMemberKind.OneOff, "Бабидж", "cb@example.com"), (member.Kind, member.DisplayName, member.Address));
        Assert.Equal(MapiDefectKind.OneOffFlagsSwapped, Assert.Single(list.Defects).Kind);
        Assert.Contains(new MapiMailItem(m, default).Defects, d => d.Code == nameof(MapiDefectKind.OneOffFlagsSwapped));

        using MsgFile f = MsgWriterTestHelpers.OpenAll(MsgWriter.ToArray(m));
        Assert.Equal(legacy, Value(f.Message, 0x8054, 0));
        Assert.Equal(Wrapped(legacy), Value(f.Message, 0x8055, 0));
    }

    [Fact]
    public void CreatingAListFromOldMembersWritesTheFlagsInOrder()
    {
        byte[] legacy = Legacy("Ann", "a@example.com");
        byte[] expected = Id("0190", "Ann", "SMTP", "a@example.com");
        var wrapped = new MapiDistributionList(List(legacy)).Members[0];
        var bare = wrapped with { EntryId = legacy };
        MapiMessage again = MapiDistributionList.Create("Team", [wrapped, bare]);
        Assert.Equal(Wrapped(expected), Value(again, 0x8055, 0));
        Assert.Equal(expected, Value(again, 0x8055, 1));
        Assert.Empty(new MapiDistributionList(again).Defects);
    }

    [Theory]
    [InlineData("0180", false)]
    [InlineData("9001", true)]
    public void ReplyToEntriesAreReadByTheViewAndTheConverter(string flags, bool defect)
    {
        var m = new MapiMessage();
        byte[] list = OneOffEntryId.BuildList([Id(flags, "Rae Бабидж", "SMTP", "rae@example.com")]);
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.ReplyRecipientEntries, MapiType.Binary), list));
        var view = new MapiMailItem(m, default);
        Assert.Equal("Rae Бабидж", Assert.Single(view.ReplyTo).Name);
        Assert.Equal(defect, view.Defects.Any(d => d.Code == nameof(MapiDefectKind.OneOffFlagsSwapped)));
        MimeMailItem back = MimeMailItem.Parse(new MapiToMimeConverter().Convert(m).Value.ToArray());
        Assert.Equal(("Rae Бабидж", "rae@example.com"), (back.ReplyTo[0].Name, back.ReplyTo[0].Address));
    }

    [Fact]
    public void ConvertingMimeWritesReplyToEntriesCorrectly()
    {
        MimeEntity mime = MimeEntity.Parse("From: a@example.com\r\nReply-To: Rae <rae@example.com>\r\n\r\nx\r\n"u8.ToArray());
        MapiMessage m = new MimeToMapiConverter().Convert(mime).Value;
        byte[] entry = Assert.Single(OneOffEntryId.ParseList(m.Properties.Get(MapiPid.ReplyRecipientEntries)!.GetBytes().Span));
        Assert.Equal(Id("0190", "Rae", "SMTP", "rae@example.com"), entry);
    }
}
