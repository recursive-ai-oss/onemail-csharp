using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Tests.Pst;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>TNEF streams cut in a recipient table's header, and after a body held only in attBody.</summary>
public class CutTnefTests
{
    // The writer's stream with the recipient table moved to the end and cut to `keep` of its bytes. With legacy, the property list
    // is left out and the body is in attBody alone.
    private static MapiMailItem Cut(int keep, bool legacy = false)
    {
        var ms = new MemoryStream();
        TnefMessageWriter.Write(PstBuilderTests.Message("cut", 2, 0, "one two"), ms);
        byte[] bytes = ms.ToArray();
        IReadOnlyList<TnefAttributeRecord> all = TnefDocument.Read(bytes).Attributes;
        TnefAttributeRecord table = all.Single(static a => (a.Id & 0xFFFF) == 0x9004);
        var cut = new MemoryStream();
        cut.Write(bytes, 0, 6);
        foreach (TnefAttributeRecord a in all.Where(a => a != table && !(legacy && (a.Id & 0xFFFF) is 0x9003 or 0x800C)))
        {
            cut.Write(bytes, (int)a.Offset, (int)a.RawLength);
        }

        if (legacy)
        {
            byte[] body = "one two\0"u8.ToArray();
            var w = new BinaryWriter(cut);
            w.Write((byte)1);
            w.Write(0x0002800Cu);
            w.Write(body.Length);
            w.Write(body);
            w.Write((ushort)body.Sum(static b => b));
        }

        cut.Write(bytes, (int)table.Offset, keep);
        return new MapiMailItem(TnefMessage.Read(cut.ToArray()), default);
    }

    private static CompositionDefectKind[] Missing(ComposedMessage m) =>
        [.. m.Defects.Select(static d => d.Kind).Where(static k => k is CompositionDefectKind.BodyNotAvailable or CompositionDefectKind.OriginalIncomplete)];

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(8)]
    public void ACutInTheRecipientTablesHeaderIsSaid(int keep)
    {
        MapiMailItem item = Cut(keep);
        Assert.Equal([CompositionDefectKind.OriginalIncomplete], Missing(item.CreateReplyAll()));
        Assert.Equal([CompositionDefectKind.OriginalIncomplete], Missing(item.CreateForward()));
        Assert.Empty(Missing(item.CreateReply()));
    }

    [Fact]
    public void ABodyHeldOnlyInAttBodyAndReadWholeIsNotCalledIncomplete()
    {
        MapiMailItem item = Cut(30, legacy: true);
        Assert.Equal("one two", item.TextBody!.ReadText().Trim());
        Assert.Empty(Missing(item.CreateReply()));
        Assert.Equal([CompositionDefectKind.OriginalIncomplete], Missing(item.CreateReplyAll()));
        Assert.Equal([CompositionDefectKind.OriginalIncomplete], Missing(item.CreateForward()));
    }
}
