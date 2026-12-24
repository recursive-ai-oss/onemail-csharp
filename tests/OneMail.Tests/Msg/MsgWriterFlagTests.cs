using System.Text;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using static RecursiveAI.OneMail.Tests.Msg.MsgWriterTestHelpers;

namespace RecursiveAI.OneMail.Tests.Msg;

/// <summary>
/// Outlook cannot save an attached message without PidTagMessageFlags, and shows no attachments on a message that has neither
/// MSGFLAG_HASATTACH there nor PidTagHasAttachments, so what the writers make carries the flags.
/// </summary>
public class MsgWriterFlagTests
{
    private const string MailWithAnAttachedMail =
        "From: a@example.com\r\nSubject: outer\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" +
        "--b\r\nContent-Type: text/plain\r\n\r\nbody\r\n" +
        "--b\r\nContent-Type: message/rfc822\r\n\r\nFrom: c@example.com\r\nSubject: inner\r\n\r\ninner body\r\n" +
        "--b--\r\n";

    private static MapiProperty Str(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiProperty Int(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static MapiMessage Message(string subject)
    {
        var m = new MapiMessage();
        m.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(Str(MapiPid.Subject, subject));
        return m;
    }

    /// <summary>A message built by hand, with an attached message and no flags anywhere.</summary>
    private static MapiMessage WithAnAttachedMessage()
    {
        MapiMessage outer = Message("outer");
        var a = new MapiAttachment(outer);
        a.SetEmbeddedMessage(Message("inner"));
        outer.AddAttachment(a);
        return outer;
    }

    private static MsgMessage Read(byte[] file) => OpenAll(file).Message;

    private static int? Flags(MapiMessage m) => m.GetInt32(MapiPid.MessageFlags);

    [Fact]
    public void ABuiltMessageAndItsAttachedMessageGetTheFlags()
    {
        using var ms = new MemoryStream();
        MsgWriteResult result = MsgWriter.Write(WithAnAttachedMessage(), ms);
        MsgMessage back = Read(ms.ToArray());
        Assert.Equal(0x10, Flags(back));
        Assert.Equal(0, Flags(back.Attachments[0].EmbeddedMessage!));
        Assert.Contains(result.Defects, d => d.Kind == MsgWriteDefectKind.PropertyAdjusted && d.Detail.Contains("PidTagMessageFlags", StringComparison.Ordinal));
    }

    [Fact]
    public void FlagsThatDenyTheAttachmentsGetTheAttachmentBit()
    {
        MapiMessage m = WithAnAttachedMessage();
        m.Properties.Add(Int(MapiPid.MessageFlags, 1));
        Assert.Equal(0x11, Flags(Read(MsgWriter.ToArray(m))));
    }

    [Fact]
    public void AMailConvertedWithAnAttachedMailHasTheFlagsOnBoth()
    {
        MapiMessage converted = new MimeToMapiConverter().Convert(MimeEntity.Parse(Encoding.ASCII.GetBytes(MailWithAnAttachedMail))).Value;
        MsgMessage back = Read(MsgWriter.ToArray(converted));
        Assert.Equal(0x10, Flags(back)!.Value & 0x10);
        Assert.NotNull(Flags(back.Attachments[0].EmbeddedMessage!));
    }

    [Fact]
    public void AMessageReadFromAFileIsWrittenBackWithoutAddedFlags()
    {
        byte[] bare = MsgWriter.ToArray(WithAnAttachedMessage(), new MsgWriterOptions { AddRequiredProperties = false });
        MsgMessage again = Read(MsgWriter.ToArray(Read(bare)));
        Assert.Null(Flags(again));
        Assert.Null(Flags(again.Attachments[0].EmbeddedMessage!));
    }

    [Fact]
    public void ThePstWriterGivesBothMessagesTheFlags()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pst");
        try
        {
            using (PstBuilder b = PstBuilder.Create(path))
            {
                b.IpmSubtree.CreateFolder("Inbox").AddMessage(WithAnAttachedMessage());
                b.Complete();
            }

            Assert.True(PstStore.TryOpen(path, out PstStore? store, out _));
            using (store)
            {
                PstMessage m = store!.Root!.EnumerateSubfolders(cancellationToken: TestContext.Current.CancellationToken).SelectMany(Self).SelectMany(f => f.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken)).Single();
                Assert.Equal(0x10, Flags(m)!.Value & 0x10);
                Assert.NotNull(Flags(m.Attachments[0].EmbeddedMessage!));
            }
        }
        finally
        {
            File.Delete(path);
        }

        static IEnumerable<PstFolder> Self(PstFolder f) => f.EnumerateSubfolders(cancellationToken: TestContext.Current.CancellationToken).SelectMany(Self).Prepend(f);
    }
}
