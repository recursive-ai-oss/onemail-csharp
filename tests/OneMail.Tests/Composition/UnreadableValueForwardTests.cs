using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Olm;
using RecursiveAI.OneMail.Tests.Olm;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>What a forward does with an attachment that is empty, and with one whose value the file no longer holds whole.</summary>
public class UnreadableValueForwardTests
{
    private const int Length = 60_000;

    private static CompositionOptions Options => new() { From = new MailAddress("Me", "me@me.example") };

    private static MapiProperty Property(ushort id, MapiType type, byte[] value) => MapiProperty.CreateOwned(new MapiTag(id, type), value);

    private static MapiMessage WithLargeAttachment()
    {
        MapiMessage m = new();
        m.Properties.Add(Property(MapiPid.MessageClass, MapiType.UnicodeString, Encoding.Unicode.GetBytes("IPM.Note")));
        MapiAttachment a = new(m);
        a.Properties.Add(Property(MapiPid.AttachMethod, MapiType.Integer32, BitConverter.GetBytes(1)));
        a.Properties.Add(Property(MapiPid.AttachLongFilename, MapiType.UnicodeString, Encoding.Unicode.GetBytes("large.bin")));
        a.Properties.Add(Property(MapiPid.AttachDataBinary, MapiType.Binary, [.. Enumerable.Range(0, Length).Select(i => (byte)(i * 7))]));
        m.AddAttachment(a);
        return m;
    }

    // Either the whole attachment goes, or none of it and the forward says so.
    private static void CarriedWholeOrReported(IMailItem item)
    {
        ComposedMessage c = item.CreateForward(Options);
        long[] carried = [.. MimeMailItem.Parse(c.Message.ToArray()).Attachments.Select(a => a.Size)];
        if (carried.Length == 0)
        {
            Assert.Contains(c.Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
        }
        else
        {
            Assert.Equal([Length], carried);
        }
    }

    [Fact]
    public void AnEmptyAttachmentOfAnOlmRecordIsCarriedAsAnEmptyFile()
    {
        string url = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/id@x_0000";
        string list = $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}><messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"empty.bin\" OPFAttachmentURL=\"{url}\"/></OPFMessageCopyAttachmentList>";
        byte[] zip = OlmTestArchive.WithFolders().Add(url, []).Message("Inbox", 0, OlmTestArchive.El("OPFMessageCopyBody", "text") + list).Build();
        using OlmArchive olm = OlmArchive.Open(new MemorySource(zip), false, null, null);
        ComposedMessage c = olm.Enumerate().Single().CreateForward(Options);
        Assert.Equal([("empty.bin", 0L)], MimeMailItem.Parse(c.Message.ToArray()).Attachments.Select(a => (a.FileName!, a.Size)));
        Assert.DoesNotContain(c.Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
    }

    [Fact]
    public void APstValueWhoseBlockListIsDamagedIsNotCarriedAsAnEmptyFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pst");
        try
        {
            using (PstBuilder b = PstBuilder.Create(path))
            {
                b.IpmSubtree.CreateFolder("Inbox").AddMessage(WithLargeAttachment());
                b.Complete();
            }

            // The XBLOCK of the value (MS-PST 2.2.2.8.3.2.1): btype 1, cLevel 1, eight data blocks, lcbTotal 60000.
            byte[] file = System.IO.File.ReadAllBytes(path);
            int at = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[1, 1, 8, 0, 0x60, 0xEA, 0, 0]);
            Assert.True(at > 0);
            file[at] ^= 0xFF;
            System.IO.File.WriteAllBytes(path, file);
            using MailContainer box = MailContainer.Open(path);
            CarriedWholeOrReported(box.Enumerate().Single());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The reader lists the blocks the file still has, so the value is shorter and nothing on the attachment says so.
    [Fact(Skip = "Not yet met.")]
    public void APstValueWithABlockNoLongerListedIsNotCarriedShort()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pst");
        try
        {
            using (PstBuilder b = PstBuilder.Create(path))
            {
                b.IpmSubtree.CreateFolder("Inbox").AddMessage(WithLargeAttachment());
                b.Complete();
            }

            byte[] file = System.IO.File.ReadAllBytes(path);
            int at = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[1, 1, 8, 0, 0x60, 0xEA, 0, 0]);
            Assert.True(at > 0);
            file[at + 8 + 7] ^= 0x40;   // the first of the eight block IDs now names no block
            System.IO.File.WriteAllBytes(path, file);
            using MailContainer box = MailContainer.Open(path);
            CarriedWholeOrReported(box.Enumerate().Single());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void AnEmptyAttachmentOfAPstIsCarriedAsAnEmptyFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pst");
        try
        {
            MapiMessage m = new();
            m.Properties.Add(Property(MapiPid.MessageClass, MapiType.UnicodeString, Encoding.Unicode.GetBytes("IPM.Note")));
            MapiAttachment a = new(m);
            a.Properties.Add(Property(MapiPid.AttachMethod, MapiType.Integer32, BitConverter.GetBytes(1)));
            a.Properties.Add(Property(MapiPid.AttachDataBinary, MapiType.Binary, []));
            m.AddAttachment(a);
            using (PstBuilder b = PstBuilder.Create(path))
            {
                b.IpmSubtree.CreateFolder("Inbox").AddMessage(m);
                b.Complete();
            }

            using MailContainer box = MailContainer.Open(path);
            ComposedMessage c = box.Enumerate().Single().CreateForward(Options);
            Assert.Equal([0L], MimeMailItem.Parse(c.Message.ToArray()).Attachments.Select(x => x.Size));
            Assert.DoesNotContain(c.Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void ATnefAttachmentCutShortIsNotCarriedAsAWholeFile()
    {
        MemoryStream written = new();
        TnefMessageWriter.Write(WithLargeAttachment(), written);
        byte[] file = written.ToArray();
        int at = file.AsSpan().IndexOf((ReadOnlySpan<byte>)[0, 7, 14, 21, 28, 35, 42, 49]);
        Assert.True(at > 0);
        TnefMessage tnef = TnefMessage.Read(file.AsMemory(0, at + 4000));
        CarriedWholeOrReported(new MapiMailItem(tnef, new MailProvenance(MailFormat.Tnef, null, null, 0, -1, -1)));
    }

    private static MapiMessage Around(MapiMessage inner)
    {
        MapiMessage m = new();
        m.Properties.Add(Property(MapiPid.MessageClass, MapiType.UnicodeString, Encoding.Unicode.GetBytes("IPM.Note")));
        MapiAttachment a = new(m);
        a.Properties.Add(Property(MapiPid.AttachMethod, MapiType.Integer32, BitConverter.GetBytes(5)));
        a.Properties.Add(Property(MapiPid.AttachLongFilename, MapiType.UnicodeString, Encoding.Unicode.GetBytes("inner.msg")));
        a.SetEmbeddedMessage(inner);
        m.AddAttachment(a);
        return m;
    }

    // The property stream (MS-OXMSG 2.4.2.2) is made to state 70,000 bytes where the value's stream holds 60,000.
    [Theory]
    [InlineData(false, ForwardStyle.Inline)]
    [InlineData(false, ForwardStyle.Attachment)]
    [InlineData(true, ForwardStyle.Inline)]
    [InlineData(true, ForwardStyle.Attachment)]
    public void AnMsgValueShorterThanItsStatedSizeIsLeftOut(bool embedded, ForwardStyle style)
    {
        byte[] file = MsgWriter.ToArray(embedded ? Around(WithLargeAttachment()) : WithLargeAttachment());
        int patched = 0;
        for (int i = 0; i + 16 <= file.Length; i += 8)
        {
            if (file.AsSpan(i, 4).SequenceEqual((ReadOnlySpan<byte>)[2, 1, 1, 0x37]) && BitConverter.ToInt32(file, i + 8) == Length)
            {
                BitConverter.GetBytes(70_000).CopyTo(file, i + 8);
                patched++;
            }
        }

        Assert.Equal(1, patched);
        Assert.True(MsgFile.TryOpen(file, out MsgFile? msg, out _));
        using MsgFile open = msg!;
        ComposedMessage c = new MapiMailItem(open.Message, new MailProvenance(MailFormat.Msg, null, null, 0, -1, -1))
            .CreateForward(new CompositionOptions { From = Options.From, ForwardStyle = style });
        Assert.Equal(["large.bin"], c.Defects.Where(d => d.Kind == CompositionDefectKind.AttachmentSkipped).Select(d => d.Detail));
        Assert.DoesNotContain("large.bin", Encoding.ASCII.GetString(c.Message.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmbeddedMessagePastTheLimitIsLeftOutBeforeItIsEncoded()
    {
        MapiMessage inner = new();
        inner.Properties.Add(Property(MapiPid.MessageClass, MapiType.UnicodeString, Encoding.Unicode.GetBytes("IPM.Note")));
        MapiAttachment a = new(inner);
        a.Properties.Add(Property(MapiPid.AttachMethod, MapiType.Integer32, BitConverter.GetBytes(1)));
        a.Properties.Add(Property(MapiPid.AttachDataBinary, MapiType.Binary, new byte[8 << 20]));
        inner.AddAttachment(a);
        var item = new MapiMailItem(Around(inner), new MailProvenance(MailFormat.Msg, null, null, 0, -1, -1));
        CompositionOptions options = new() { From = Options.From, MaxCarriedBytes = 1 << 20, CreateMapi = false };

        long before = GC.GetAllocatedBytesForCurrentThread();
        ComposedMessage c = item.CreateForward(options);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(["inner.msg"], c.Defects.Where(d => d.Kind == CompositionDefectKind.AttachmentSkipped).Select(d => d.Detail));
        Assert.True(allocated < 4 << 20, $"{allocated} bytes");
    }

    // The least an export can take is what is counted before it is made, so what fits is never left out for it.
    [Fact]
    public void AnEmbeddedMessageThatJustFitsIsCarried()
    {
        var item = new MapiMailItem(Around(WithLargeAttachment()), new MailProvenance(MailFormat.Msg, null, null, 0, -1, -1));
        CompositionOptions Limit(long bytes) => new() { From = Options.From, MaxCarriedBytes = bytes };
        long size = MimeMailItem.Parse(item.CreateForward(Options).Message.ToArray()).Attachments.Single().Size;
        Assert.Contains(item.CreateForward(Limit(size / 2)).Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
        Assert.DoesNotContain(item.CreateForward(Limit(size + 64)).Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
    }

}
