using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Tests.Pst;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A reply or forward of an original that is not whole names what is missing, and only that.</summary>
public sealed class IncompleteOriginalTests
{
    private const CompositionDefectKind Body = CompositionDefectKind.BodyNotAvailable;
    private const CompositionDefectKind Skipped = CompositionDefectKind.AttachmentSkipped;
    private const CompositionDefectKind Other = CompositionDefectKind.OriginalIncomplete;

    private static CompositionDefectKind[] Missing(ComposedMessage m) =>
        [.. m.Defects.Select(static d => d.Kind).Where(static k => k is Body or Skipped or Other).Distinct().Order()];

    private static void Check(IMailItem item, CompositionDefectKind[] inline, CompositionDefectKind[] attached, CompositionDefectKind[] reply, CompositionDefectKind[] replyAll)
    {
        Assert.Equal(inline, Missing(item.CreateForward()));
        Assert.Equal(attached, Missing(item.CreateForward(new CompositionOptions { ForwardStyle = ForwardStyle.Attachment })));
        Assert.Equal(reply, Missing(item.CreateReply()));
        Assert.Equal(replyAll, Missing(item.CreateReplyAll()));
    }

    private static MapiMessage Original()
    {
        MapiMessage m = PstBuilderTests.Message("cut", 2, 2, new string('b', 3_000));
        var a = new MapiAttachment(m);
        a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), [5, 0, 0, 0]));
        a.SetEmbeddedMessage(PstBuilderTests.Message("inner", 1, 0, new string('i', 3_000)));
        m.AddAttachment(a);
        return m;
    }

    private static MapiMailItem Tnef(int cut)
    {
        var ms = new MemoryStream();
        TnefMessageWriter.Write(Original(), ms);
        return new MapiMailItem(TnefMessage.Read(ms.ToArray().AsMemory(0, cut)), default);
    }

    [Fact]
    public void AReplyWhoseTextQuoteTheHtmlParserCutSaysSo()
    {
        string html = string.Concat(System.Linq.Enumerable.Repeat("<div>x", 6000));
        byte[] eml = System.Text.Encoding.ASCII.GetBytes("From: a@example.test\r\nSubject: s\r\nContent-Type: text/html\r\n\r\n" + html);
        var reply = Mail.Parse(eml).CreateReply();
        Assert.Contains(reply.Defects, d => d.Kind == RecursiveAI.OneMail.Composition.CompositionDefectKind.QuoteTruncated);
    }

    [Fact]
    public void ATnefStreamCutInAnAttachmentLacksOnlyTheAttachment() => Check(Tnef(30_000), [Skipped], [Skipped], [], []);

    [Fact]
    public void ATnefStreamCutBeforeItsBodyLacksTheBody() => Check(Tnef(400), [Body], [Body], [Body], [Body]);

    // A stream that has the message's properties first and ends inside the recipient table (MS-OXTNEF 2.1.3 allows either order).
    private static MapiMailItem TnefCutInItsRecipients()
    {
        var ms = new MemoryStream();
        TnefMessageWriter.Write(PstBuilderTests.Message("cut", 2, 0, "one two"), ms);
        byte[] bytes = ms.ToArray();
        IReadOnlyList<TnefAttributeRecord> all = TnefDocument.Read(bytes).Attributes;
        TnefAttributeRecord table = all.Single(static a => (a.Id & 0xFFFF) == 0x9004);
        var cut = new MemoryStream();
        cut.Write(bytes, 0, 6);
        foreach (TnefAttributeRecord a in all.Where(a => a != table))
        {
            cut.Write(bytes, (int)a.Offset, (int)a.RawLength);
        }

        cut.Write(bytes, (int)table.Offset, 9 + ((int)table.Length / 2) + 4);
        return new MapiMailItem(TnefMessage.Read(cut.ToArray()), default);
    }

    [Fact]
    public void ATnefStreamCutInItsRecipientsIsIncompleteForThoseItReaches() => Check(TnefCutInItsRecipients(), [Other], [Other], [], [Other]);

    // The MSG file with one value stream renamed away, so that the property is listed and has no value.
    private static MapiMailItem Msg(string stream, int occurrence = 0)
    {
        var ms = new MemoryStream();
        MsgWriter.Write(Original(), ms);
        byte[] file = ms.ToArray();
        byte[] name = Encoding.Unicode.GetBytes("__substg1.0_" + stream);
        int at = -1;
        for (int i = 0; i <= occurrence; i++)
        {
            at += 1 + file.AsSpan(at + 1).IndexOf(name);
        }

        file[at + name.Length - 2]++;
        Assert.True(MsgFile.TryOpen(file, out MsgFile? f, out _));
        return new MapiMailItem(f!.Message, default);
    }

    [Fact]
    public void AnMsgWithoutItsBodyLacksTheBody() => Check(Msg("1000001F"), [Body], [Body], [Body], [Body]);

    [Fact]
    public void AnMsgWithoutTheBodyOfAnEmbeddedMessageSaysSoOnAForwardOnly() => Check(Msg("1000001F", 1), [Body], [Body], [], []);

    [Fact]
    public void AnMsgWithoutAnAttachmentsDataLacksOnlyTheAttachment() => Check(Msg("37010102"), [Skipped], [Skipped], [], []);

    [Fact]
    public void AnMsgWithoutARecipientsNameIsIncompleteForThoseItReaches() => Check(Msg("3003001F"), [Other], [Other], [], [Other]);

    [Fact]
    public void AnMsgWithoutItsSubjectIsIncompleteWhenForwarded() => Check(Msg("0037001F"), [Other], [Other], [], []);

    private static IMailItem CutMime(string at)
    {
        string text = "From: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nContent-Type: multipart/mixed; boundary=x\r\n\r\n--x\r\nContent-Type: text/plain\r\n\r\n"
            + new string('t', 500) + "\r\n--x\r\nContent-Disposition: attachment; filename=a.bin\r\n\r\n" + new string('a', 500) + "\r\n--x--\r\n";
        int length = text.IndexOf(at, StringComparison.Ordinal) + 100;
        return Mail.Parse(Encoding.ASCII.GetBytes(text), new RecursiveAI.OneMail.Mime.Reading.MimeReaderOptions { Limits = new() { MaxTotalBytes = length } });
    }

    [Fact]
    public void AMimeMessageCutInItsBodyLacksTheBody() => Check(CutMime("ttttt"), [Body], [Skipped], [Body], [Body]);

    [Fact]
    public void AMimeMessageCutInAnAttachmentLacksOnlyTheAttachment() => Check(CutMime("aaaaa"), [Skipped], [Skipped], [], []);
}
