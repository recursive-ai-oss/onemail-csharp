using System.Text;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using static RecursiveAI.OneMail.Tests.Msg.MsgWriterTestHelpers;

namespace RecursiveAI.OneMail.Tests.Msg;

/// <summary>Attachments and recipients added to a message read from an MSG or PST file are listed after the file's own and written with them.</summary>
public class AddedToReadMessageTests
{
    private static MapiProperty Str(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiProperty Int(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static void AddFile(MapiMessage m)
    {
        var a = new MapiAttachment(m);
        a.Properties.Add(Int(MapiPid.AttachMethod, 1));
        a.Properties.Add(Str(MapiPid.AttachLongFilename, "added.txt"));
        a.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), [1, 2, 3]));
        m.AddAttachment(a);
    }

    private static void AddCopy(MapiMessage m)
    {
        var r = new MapiRecipient(m);
        r.Properties.Add(Int(MapiPid.RecipientType, 2));
        r.Properties.Add(Str(MapiPid.DisplayName, "Added Person"));
        r.Properties.Add(Str(MapiPid.AddressType, "SMTP"));
        r.Properties.Add(Str(MapiPid.EmailAddress, "added@example.com"));
        r.Properties.Add(Str(MapiPid.SmtpAddress, "added@example.com"));
        m.AddRecipient(r);
    }

    private static MsgMessage Fixture(string name) => MsgTestHelpers.Open(MsgFixtures.All()[name]).Message;

    private static byte[] Msg(MapiMessage m, out MsgWriteResult result)
    {
        using var ms = new MemoryStream();
        result = MsgWriter.Write(m, ms);
        return ms.ToArray();
    }

    private static (byte[] File, List<PstWriteDefect> Defects) Pst(MapiMessage m)
    {
        using var ms = new MemoryStream();
        List<PstWriteDefect> defects;
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true))
        {
            b.IpmSubtree.CreateFolder("Inbox").AddMessage(m);
            b.Complete();
            defects = b.Defects;
        }

        return (ms.ToArray(), defects);
    }

    private static PstStore OpenPst(byte[] file)
    {
        Assert.True(PstStore.TryOpen((ReadOnlyMemory<byte>)file, out PstStore? store, out _));
        return store!;
    }

    private static void AssertHasAdded(MapiMessage m, int recipients, int attachments)
    {
        Assert.Equal(recipients + 1, m.Recipients.Count);
        Assert.Equal(attachments + 1, m.Attachments.Count);
        Assert.Equal("added@example.com", m.Recipients[^1].SmtpAddress);
        Assert.Equal("added.txt", m.Attachments[^1].FileName);
        Assert.Equal(0x10, m.GetInt32(MapiPid.MessageFlags)!.Value & 0x10);
    }

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (string name in new[] { "recipients-attachments.msg", "recipients-embedded.msg", "empty.msg", "ansi-cp1251.msg" })
        {
            data.Add(name, false);
            data.Add(name, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AnMsgMessageListsAndWritesWhatIsAdded(string name, bool readFirst)
    {
        MsgMessage m = Fixture(name);
        MsgMessage untouched = Fixture(name);
        int recipients = untouched.Recipients.Count;
        int attachments = untouched.Attachments.Count;
        var view = new MapiMailItem(m, default);
        if (readFirst)
        {
            Assert.Equal(recipients, m.Recipients.Count);
            Assert.Equal(attachments, view.Attachments.Count);
        }

        AddFile(m);
        AddCopy(m);

        AssertHasAdded(m, recipients, attachments);
        Assert.Equal(attachments + 1, view.Attachments.Count);
        Assert.Contains(view.Cc, a => a.Address == "added@example.com");

        Msg(untouched, out MsgWriteResult plain);
        MsgMessage back = OpenAll(Msg(m, out MsgWriteResult result)).Message;
        AssertHasAdded(back, recipients, attachments);
        Assert.True(back.GetBoolean(MapiPid.HasAttachments));

        // The additions bring no defect of their own.
        Assert.Equal(plain.Defects.Select(d => d.ToString()), result.Defects.Select(d => d.ToString()));
        Assert.Equal(back.Attachments.Count, back.Attachments.Select(a => a.GetInt32(MapiPid.AttachNumber)).Distinct().Count());

        (byte[] pst, List<PstWriteDefect> defects) = Pst(m);
        using PstStore store = OpenPst(pst);
        AssertHasAdded(store.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single(), recipients, attachments);
        Assert.DoesNotContain(defects, d => d.Detail.Contains("MSGFLAG", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APstMessageListsAndWritesWhatIsAdded(bool readFirst)
    {
        using PstStore store = OpenPst(Pst(Fixture("recipients-attachments.msg")).File);
        PstMessage m = store.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single();
        if (readFirst)
        {
            Assert.Equal(3, m.Recipients.Count);
            Assert.Equal(3, m.Attachments.Count);
        }

        AddFile(m);
        AddCopy(m);
        AssertHasAdded(m, 3, 3);
        Assert.Contains("Added Person", m.GetString(MapiPid.DisplayCc), StringComparison.Ordinal);
        AssertHasAdded(OpenAll(Msg(m, out _)).Message, 3, 3);
        using PstStore again = OpenPst(Pst(m).File);
        PstMessage back = again.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single();
        AssertHasAdded(back, 3, 3);
        Assert.Contains("Added Person", back.GetString(MapiPid.DisplayCc), StringComparison.Ordinal);

        // An attached message of the store takes additions too.
        PstMessage inner = back.Attachments.Select(a => a.EmbeddedMessage).OfType<PstMessage>().First();
        int recipients = inner.Recipients.Count;
        int attachments = inner.Attachments.Count;
        AddFile(inner);
        AddCopy(inner);
        AssertHasAdded(OpenAll(Msg(back, out _)).Message.Attachments.Select(a => a.EmbeddedMessage).OfType<MapiMessage>().First(), recipients, attachments);
    }

    [Fact]
    public void AStoreMessageWithAdditionsReplacesItself()
    {
        using var file = new MemoryStream();
        file.Write(Pst(Fixture("recipients-attachments.msg")).File);
        using PstWritableStore writable = PstStore.OpenForWriting(file, leaveOpen: true);
        PstMessage m = writable.View.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single();
        AddFile(m);
        AddCopy(m);
        writable.ReplaceMessage(m.Nid, m);
        writable.Commit();
        AssertHasAdded(writable.View.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single(), 3, 3);
    }

    [Fact]
    public void AnAttachedMessageTakesAdditions()
    {
        MsgMessage m = Fixture("recipients-embedded.msg");
        MapiMessage inner = m.Attachments.Select(a => a.EmbeddedMessage).OfType<MsgMessage>().First();
        int recipients = inner.Recipients.Count;
        int attachments = inner.Attachments.Count;
        AddFile(inner);
        AddCopy(inner);

        MapiMessage back = OpenAll(Msg(m, out _)).Message.Attachments.Select(a => a.EmbeddedMessage).OfType<MsgMessage>().First();
        AssertHasAdded(back, recipients, attachments);
    }

    [Fact]
    public void AnAttachmentTakenFromAnotherMessageGetsANumberOfItsOwn()
    {
        // Both messages' first attachment is number 0 once written.
        MsgMessage m = OpenAll(Msg(Fixture("recipients-attachments.msg"), out _)).Message;
        MsgMessage other = OpenAll(Msg(Fixture("recipients-embedded.msg"), out _)).Message;
        m.AddAttachment(other.Attachments[0]);
        m.AddRecipient(other.Recipients[0]);

        MsgMessage back = OpenAll(Msg(m, out MsgWriteResult result)).Message;
        Assert.Equal([0, 1, 2, 3], back.Attachments.Select(a => a.GetInt32(MapiPid.AttachNumber)!.Value));
        Assert.Equal([0, 1, 2, 3], back.Recipients.Select(r => r.GetInt32(0x3000)!.Value));
        Assert.Empty(result.Defects);
        Assert.Equal(0, other.Attachments[0].GetInt32(MapiPid.AttachNumber));
    }

    [Fact]
    public void EmlRepliesAndForwardsCarryWhatIsAdded()
    {
        MsgMessage m = Fixture("recipients-embedded.msg");
        var item = new MapiMailItem(m, default);
        Assert.Equal(2, item.Attachments.Count);
        AddFile(m);
        AddCopy(m);

        ConversionResult<byte[]?> eml = Mail.Convert(item, ConvertFormat.Eml);
        string text = Encoding.UTF8.GetString(eml.Value!);
        Assert.Contains("added.txt", text, StringComparison.Ordinal);
        Assert.Contains("added@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain(eml.Report, e => e.Path.Contains("[2]", StringComparison.Ordinal));
        Assert.Contains("added.txt", Encoding.UTF8.GetString(item.CreateForward().Message.ToArray()), StringComparison.Ordinal);
        Assert.Contains(item.CreateReplyAll().Cc, a => a.Address == "added@example.com");
    }
}
