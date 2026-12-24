#pragma warning disable xUnit1051 // Short, local enumerations.
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Items read from a writable store's view and used after the store has committed: whole, or refused.</summary>
public sealed class PstWritableViewTests
{
    private const int DataLength = 100_000;
    private const int BodyLength = 20_000;

    public enum Read
    {
        Nothing,
        Lists,
        Everything,
    }

    public enum Change
    {
        AnotherItem,
        EmptyFolderDeleted,
        FullFolderDeleted,
        OwnFolderDeleted,
        Moved,
        Deleted,
        Replaced,
        RolledBack,
    }

    private static byte[] Data() => [.. Enumerable.Range(0, DataLength).Select(static i => (byte)(i * 31 + i / 8191))];

    // Recipients, an attachment in a subnode, an embedded message with its own recipient, and a body too large for a heap.
    private static MapiMessage Rich(string subject)
    {
        MapiMessage m = PstBuilderTests.Message(subject, recipients: 3, attachments: 2, body: new string('b', BodyLength));
        m.Attachments[0].Properties.Set(MapiProperty.Create(new MapiTag(0x3701, MapiType.Binary), Data(), null));
        MapiAttachment second = m.Attachments[1];
        second.Properties.Set(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), BitConverter.GetBytes(5), null));
        second.Properties.Remove(new MapiTag(0x3701, MapiType.Binary));
        second.SetEmbeddedMessage(PstBuilderTests.Message("inner", recipients: 1, attachments: 0, body: "inner body"));
        return m;
    }

    private static (string Path, Nid Inbox, Nid Old) Build(int messages = 1)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "view-" + Guid.NewGuid().ToString("N") + ".pst");
        using PstBuilder b = PstBuilder.Create(path);
        PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
        for (int i = 0; i < messages; i++)
        {
            inbox.AddMessage(Rich("m" + i));
        }

        PstFolderWriter old = b.IpmSubtree.CreateFolder("Old");
        b.Complete();
        return (path, inbox.Nid, old.Nid);
    }

    private static PstFolder Folder(PstStore s, Nid nid) => s.TryGetFolder(nid, out PstFolder? f) ? f! : throw new InvalidOperationException("no folder");

    private static void AssertWhole(MapiMessage m)
    {
        Assert.Equal(3, m.Recipients.Count);
        Assert.Equal(2, m.Attachments.Count);
        using (var copy = new MemoryStream())
        {
            using Stream s = m.Attachments[0].OpenData()!;
            s.CopyTo(copy);
            Assert.Equal(Data(), copy.ToArray());
        }

        Assert.Single(m.Attachments[1].EmbeddedMessage!.Recipients);
        Assert.Equal("inner body", m.Attachments[1].EmbeddedMessage!.Body);
        Assert.Equal(BodyLength, m.Body!.Length);
    }

    private static void AssertFile(string path, Nid item)
    {
        NdbEditorTests.AssertClean(path);
        Assert.Equal(0, NdbEditorTests.NonZeroFreeBytes(path));
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using PstStore store = s!;
        Assert.True(store.TryOpenMessage(item, out PstMessage? m));
        AssertWhole(m!);
        Assert.Empty(store.Defects);
        Assert.Equal([], StoreChecks.Consistency(store));
    }

    private static void Apply(PstWritableStore w, Change change, Nid item, Nid inbox, Nid old)
    {
        switch (change)
        {
            case Change.AnotherItem:
                w.AddMessage(inbox, Rich("another"));
                w.Commit();
                break;
            case Change.EmptyFolderDeleted:
                w.DeleteFolder(old);
                break;
            case Change.FullFolderDeleted:
                w.AddMessage(old, Rich("in the folder to delete"));
                w.Commit();
                w.DeleteFolder(old);
                break;
            case Change.OwnFolderDeleted:
                w.DeleteFolder(inbox);
                break;
            case Change.Moved:
                w.MoveMessage(item, old);
                w.Commit();
                break;
            case Change.Deleted:
                w.DeleteMessage(item);
                w.Commit();
                break;
            case Change.Replaced:
                w.ReplaceMessage(item, PstBuilderTests.Message("new content", recipients: 1));
                w.Commit();
                break;
            default:
                w.AddMessage(inbox, Rich("dropped"));
                w.Rollback();
                break;
        }
    }

    public static TheoryData<Read, Change> Orders()
    {
        var data = new TheoryData<Read, Change>();
        foreach (Read r in Enum.GetValues<Read>())
        {
            foreach (Change c in Enum.GetValues<Change>())
            {
                data.Add(r, c);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public void AnItemUsedAfterACommitIsWholeOrRefused(Read read, Change change)
    {
        (string path, Nid inbox, Nid old) = Build();
        try
        {
            Nid item;
            bool gone = change is Change.Deleted or Change.Replaced or Change.OwnFolderDeleted;
            Nid target = change == Change.OwnFolderDeleted ? old : inbox;
            using (PstWritableStore w = PstStore.OpenForWriting(path))
            {
                PstMessage m = Folder(w.View, inbox).EnumerateMessages().Single();
                item = m.Nid;
                if (read >= Read.Lists)
                {
                    _ = m.Recipients.Count;
                    _ = m.Attachments.Count;
                }

                if (read == Read.Everything)
                {
                    AssertWhole(m);
                }

                Apply(w, change, item, inbox, old);
                if (!gone)
                {
                    w.ReplaceMessage(item, m);
                    w.Commit();
                }
                else
                {
                    // Its attachment data is in the blocks the commit freed, so nothing can write it: every writer says so.
                    InvalidOperationException Refused(Action a) => Assert.ThrowsAny<InvalidOperationException>(a);
                    string why = Refused(() => w.AddMessage(target, m)).Message;
                    Assert.Contains("A commit has replaced or deleted this item", why);
                    Refused(() =>
                    {
                        using var o = new MemoryStream();
                        using PstBuilder b = PstBuilder.Create(o, true);
                        b.IpmSubtree.CreateFolder("X").AddMessage(m);
                    });
                    Refused(() => MsgWriter.Write(m, new MemoryStream()));
                    Refused(() => TnefMessageWriter.Write(m, new MemoryStream()));
                    var parent = new MapiMailItem(m, new MailProvenance(MailFormat.Pst, "x", null, 0, 0, 0));
                    Refused(() => parent.CreateForward(new CompositionOptions { From = new MailAddress("Me", "me@me.example") }));
                    Refused(() => Mail.Convert(parent, RecursiveAI.OneMail.Conversion.Stores.ConvertFormat.Eml));
                    Refused(() => Mail.Convert(parent, RecursiveAI.OneMail.Conversion.Stores.ConvertFormat.Msg));
                    Refused(() => Mail.Convert(parent, RecursiveAI.OneMail.Conversion.Stores.ConvertFormat.Tnef));
                    Refused(() => parent.CreateForward(new CompositionOptions { From = new MailAddress("Me", "me@me.example"), ForwardStyle = ForwardStyle.Attachment }));
                    Refused(() => _ = m.Attachments[0].OpenData());
                    if (read != Read.Everything)
                    {
                        Refused(() => _ = m.Attachments[1].EmbeddedMessage);
                    }

                    if (read == Read.Nothing)
                    {
                        Refused(() => _ = m.Recipients);
                        Refused(() => _ = m.Attachments);
                        Refused(() => _ = m.Body);
                        Refused(() => _ = ((IMailItem)parent).BestBody);
                        Refused(() => ((IMailItem)parent).ToDisplayHtml());
                        Refused(() => parent.CreateReply());
                    }

                    if (change == Change.Replaced)
                    {
                        Refused(() => w.ReplaceMessage(item, m));
                    }
                    else
                    {
                        Assert.Throws<PstEditException>(() => w.ReplaceMessage(item, m));
                    }

                    // What was refused left nothing for the next commit to take along.
                    w.AddMessage(target, Rich("after"));
                    w.Commit();
                    NdbFile file = w.Database.Committed;
                    Assert.Equal(change == Change.Replaced, file.Nodes.TryGet(item, out _));
                }
            }

            if (!gone)
            {
                AssertFile(path, item);
            }
            else
            {
                NdbEditorTests.AssertClean(path);
                Assert.Equal(0, NdbEditorTests.NonZeroFreeBytes(path));
                Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
                using PstStore store = s!;
                Assert.Equal([], StoreChecks.Consistency(store));
                if (change == Change.Replaced)
                {
                    Assert.True(store.TryOpenMessage(item, out PstMessage? kept));
                    Assert.Equal("new content", kept!.Subject);
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    public enum Damage
    {
        AttachmentDataBlockUnlisted,
        SubnodeBlockMissing,
    }

    // Damage is reported as damage, however many commits have passed: it is not content a commit removed.
    [Theory]
    [InlineData(Damage.AttachmentDataBlockUnlisted)]
    [InlineData(Damage.SubnodeBlockMissing)]
    public void ADamagedItemOfTheViewIsReportedAsDamagedAfterACommit(Damage damage)
    {
        (string path, Nid inbox, _) = Build();
        try
        {
            Nid item;
            Bid sub;
            Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
            using (PstStore store = s!)
            {
                item = Folder(store, inbox).EnumerateMessageIds().Single();
                Assert.True(store.Database.Nodes.TryGet(item, out NodeEntry e));
                sub = e.Sub;
            }

            if (damage == Damage.SubnodeBlockMissing)
            {
                using FileStream f = File.Open(path, FileMode.Open);
                Assert.Equal(1, PstDamage.RemoveFromTrees(f, [], [sub.Value], keepStalePages: false));
            }
            else
            {
                // The XBLOCK (MS-PST 2.2.2.8.3.2.1) of the attachment's data: one of its block IDs no longer names a block.
                byte[] file = File.ReadAllBytes(path);
                byte[] header = [1, 1, (DataLength + 8175) / 8176, 0, .. BitConverter.GetBytes(DataLength)];
                int at = file.AsSpan().IndexOf(header);
                Assert.True(at > 0);
                file[at + 8 + 7] ^= 0x40;
                File.WriteAllBytes(path, file);
            }

            using PstWritableStore w = PstStore.OpenForWriting(path);
            PstMessage m = Folder(w.View, inbox).EnumerateMessages().Single();
            w.AddMessage(inbox, Rich("another"));
            w.Commit();
            var parent = new MapiMailItem(m, new MailProvenance(MailFormat.Pst, "x", null, 0, 0, 0));
            var report = Mail.Convert(parent, RecursiveAI.OneMail.Conversion.Stores.ConvertFormat.Msg).Report;
            Assert.Contains(report, static l => l.Code is "AttachmentIncomplete" or "SourceDamaged");
            if (damage == Damage.AttachmentDataBlockUnlisted)
            {
                Assert.Contains(m.Attachments[0].Defects, static d => d.Kind == MapiDefectKind.ValueUnreadable);
            }
            else
            {
                Assert.NotEmpty(m.Defects);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheViewCanBeEnumeratedWhileEachItemIsReplacedOrDeletedAndCommitted(bool delete)
    {
        (string path, Nid inbox, _) = Build(messages: 12);
        try
        {
            int seen = 0;
            using (PstWritableStore w = PstStore.OpenForWriting(path))
            {
                PstStore view = w.View;
                foreach (PstFolder f in view.EnumerateFolders())
                {
                    foreach (PstMessage m in f.EnumerateMessages())
                    {
                        seen++;
                        if (delete)
                        {
                            w.DeleteMessage(m.Nid);
                        }
                        else
                        {
                            m.Properties.Set(MapiProperty.Create(new MapiTag(0x0037, MapiType.UnicodeString), System.Text.Encoding.Unicode.GetBytes("seen"), null));
                            w.ReplaceMessage(m.Nid, m);
                        }

                        w.Commit();
                    }
                }

                // A folder object of an earlier view lists the folder as it is now.
                Assert.Equal(delete ? 0 : 12, Folder(view, inbox).EnumerateMessageIds().Count());
            }

            Assert.Equal(12, seen);
            NdbEditorTests.AssertClean(path);
            Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
            using PstStore store = s!;
            var after = store.EnumerateMessages().ToList();
            Assert.Equal(delete ? 0 : 12, after.Count);
            Assert.All(after, static m =>
            {
                Assert.Equal("seen", m.Subject);
                AssertWhole(m);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AWalkOfTheStorePassesOverAFolderDeletedOnTheWay()
    {
        (string path, Nid inbox, Nid old) = Build(messages: 3);
        try
        {
            using PstWritableStore w = PstStore.OpenForWriting(path);
            var names = new List<string?>();
            foreach (PstFolder f in w.View.EnumerateFolders())
            {
                names.Add(f.Name);
                if (f.Nid == inbox)
                {
                    int seen = 0;
                    foreach (PstMessage m in f.EnumerateMessages())
                    {
                        seen++;
                        w.DeleteFolder(inbox);
                    }

                    Assert.Equal(1, seen);
                }
            }

            Assert.Contains("Old", names);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(Change.AnotherItem)]
    [InlineData(Change.Deleted)]
    public void AStreamOpenAcrossACommitReadsTheSameBytesOrThrows(Change change)
    {
        (string path, Nid inbox, Nid old) = Build();
        try
        {
            using PstWritableStore w = PstStore.OpenForWriting(path);
            PstMessage m = Folder(w.View, inbox).EnumerateMessages().Single();
            using Stream s = m.Attachments[0].OpenData()!;
            byte[] got = new byte[DataLength];
            s.ReadExactly(got, 0, 10_000);
            Apply(w, change, m.Nid, inbox, old);
            if (change == Change.Deleted)
            {
                Assert.ThrowsAny<InvalidOperationException>(() => s.ReadExactly(got, 10_000, DataLength - 10_000));
            }
            else
            {
                s.ReadExactly(got, 10_000, DataLength - 10_000);
                Assert.Equal(Data(), got);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ADeletedFolderAndADisposedStoreRefuseInsteadOfListingNothing()
    {
        (string path, Nid inbox, Nid old) = Build();
        try
        {
            PstMessage unread;
            PstFolder folder;
            using (PstWritableStore w = PstStore.OpenForWriting(path))
            {
                PstFolder gone = Folder(w.View, old);
                w.DeleteFolder(old);
                Assert.ThrowsAny<InvalidOperationException>(() => gone.EnumerateMessages().ToList());
                Assert.ThrowsAny<InvalidOperationException>(() => gone.EnumerateSubfolders().ToList());
                folder = Folder(w.View, inbox);
                unread = folder.EnumerateMessages().Single();
            }

            Assert.Throws<ObjectDisposedException>(() => unread.Recipients);
            Assert.Throws<ObjectDisposedException>(() => unread.Attachments);
            Assert.Throws<ObjectDisposedException>(() => unread.Body);
            Assert.Throws<ObjectDisposedException>(() => folder.EnumerateMessages().ToList());
            Assert.Throws<ObjectDisposedException>(() => MsgWriter.Write(unread, new MemoryStream()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A source that is not the store being edited: nothing it cannot deliver is written, and the item it was to replace stays.
    [Theory]
    [InlineData("msg")]
    [InlineData("pst")]
    public void AnItemOfAClosedSourceIsRefusedAndTheTargetIsUnchanged(string kind)
    {
        (string path, Nid inbox, _) = Build();
        (string other, Nid otherInbox, _) = Build();
        try
        {
            MapiMessage source;
            IDisposable owner;
            if (kind == "msg")
            {
                var o = new MemoryStream();
                MsgWriter.Write(Rich("from msg"), o);
                Assert.True(MsgFile.TryOpen(o, leaveOpen: false, out MsgFile? file, out _));
                (source, owner) = (file!.Message, file);
            }
            else
            {
                Assert.True(PstStore.TryOpen(other, out PstStore? s, out _));
                (source, owner) = (Folder(s!, otherInbox).EnumerateMessages().Single(), s!);
            }

            _ = source.Recipients.Count;
            _ = source.Attachments.Count;
            owner.Dispose();

            Nid item;
            using (PstWritableStore w = PstStore.OpenForWriting(path))
            {
                item = Folder(w.View, inbox).EnumerateMessageIds().Single();
                Assert.Throws<ObjectDisposedException>(() => w.ReplaceMessage(item, source));
                Assert.Throws<ObjectDisposedException>(() => w.AddMessage(inbox, source));
                w.AddMessage(inbox, Rich("after"));
                w.Commit();
                Assert.Equal(2, Folder(w.View, inbox).EnumerateMessageIds().Count());
            }

            AssertFile(path, item);
        }
        finally
        {
            File.Delete(path);
            File.Delete(other);
        }
    }
}
