using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>What a writable store does after an edit that failed or was refused: the next commit keeps everything that was not edited.</summary>
public sealed class PstWritableFailureTests
{
    private static MapiMessage Msg(string subject, bool read = true)
    {
        MapiMessage m = PstBuilderTests.Message(subject, 1, 0, "body " + subject);
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x0E07, MapiType.Integer32), BitConverter.GetBytes(read ? 1 : 0)));
        return m;
    }

    private static (byte[] File, Nid[] Folders, Nid[][] Items) Store()
    {
        string path = NdbEditorTests.Build(4, folders: 2);
        byte[] file = File.ReadAllBytes(path);
        File.Delete(path);
        using PstStore store = Open(file);
        List<PstFolder> folders = store.EnumerateFolders().Where(f => f.Name!.StartsWith("Folder", StringComparison.Ordinal)).ToList();
        return (file, [.. folders.Select(f => f.Nid)], [.. folders.Select(f => f.EnumerateMessageIds().ToArray())]);
    }

    private static PstStore Open(byte[] file)
    {
        Assert.True(PstStore.TryOpen(new MemoryStream(file), false, out PstStore? s, out _));
        return s!;
    }

    private static FailingStream Stream(byte[] file)
    {
        var s = new FailingStream();
        s.Write(file);
        return s;
    }

    private static void AssertSound(byte[] file)
    {
        NdbChecker.Report r = NdbChecker.Check(file);
        Assert.Equal([], r.Errors);
        using PstStore store = Open(file);
        Assert.Equal([], StoreChecks.Consistency(store));
    }

    [Fact]
    public void AFolderThatWasRefusedStaysRefusedAfterALaterCommit()
    {
        (byte[] file, Nid[] folders, Nid[][] items) = Store();
        PstSurgery.Damage(file, PstSurgery.Node(file, PstWritableStore.TableNid(folders[0], NidType.ContentsTable)).Data);
        var ms = new MemoryStream();
        ms.Write(file);
        using PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true);
        Assert.Equal(PstEditFailure.Damaged, Assert.Throws<PstEditException>(() => w.DeleteMessage(items[0][0])).Reason);
        w.AddMessage(folders[1], Msg("elsewhere"));
        w.Commit();
        byte[] committed = ms.ToArray();
        Assert.Equal(PstEditFailure.Damaged, Assert.Throws<PstEditException>(() => w.AddMessage(folders[0], Msg("in the damaged folder"))).Reason);
        Assert.Equal(PstEditFailure.Damaged, Assert.Throws<PstEditException>(() => w.DeleteMessage(items[0][0])).Reason);
        w.Commit();
        Assert.Equal(committed, ms.ToArray());
    }

    [Fact]
    public void AnUnreadItemMovedAwayAndBackAndThenReplacedIsCountedOnce()
    {
        (byte[] file, Nid[] folders, Nid[][] items) = Store();
        var ms = new MemoryStream();
        ms.Write(file);
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            w.MoveMessage(items[0][0], folders[1]);
            w.MoveMessage(items[0][0], folders[0]);
            w.ReplaceMessage(items[0][0], Msg("again", read: false));
            w.Commit();
        }

        AssertSound(ms.ToArray());
    }

    [Fact]
    public void AFolderCanBeDeletedWhileAMoveOutOfItIsWaiting()
    {
        (byte[] file, Nid[] folders, _) = Store();
        var ms = new MemoryStream();
        ms.Write(file);
        Nid moved;
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            moved = w.CreateFolder(folders[0], "Folder child");
            w.AddMessage(moved, Msg("kept"));
            w.Commit();
            w.MoveFolder(moved, folders[1]);
            w.DeleteFolder(folders[0]);
        }

        byte[] after = ms.ToArray();
        AssertSound(after);
        using PstStore store = Open(after);
        List<PstFolder> all = store.EnumerateFolders(TestContext.Current.CancellationToken).ToList();
        Assert.DoesNotContain(all, f => f.Nid == folders[0]);
        Assert.Equal(1, all.Single(f => f.Nid == moved).ContentCount);
    }

    // The writer reads a property once to store it and again for the folder's row; a source can fail at either.
    private sealed class FailingSource(byte[] value, int goodReads) : MapiValueSource
    {
        private int _reads;

        public override int Count => 1;

        public override long GetLength(int index) => value.Length;

        public override byte[] Read(int index) => ++_reads > goodReads ? throw new IOException("the source failed") : value;
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public void AnItemWhoseSourceFailsAtAnyReadLeavesTheStoreAsItWas(bool replace, int goodReads)
    {
        (byte[] file, Nid[] folders, Nid[][] items) = Store();
        var ms = new MemoryStream();
        ms.Write(file);
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            MapiMessage m = PstBuilderTests.Message("replaced", 1, 1, "b");
            m.Properties.Remove(m.Properties.First(p => p.Id == 0x0037).Tag);
            m.Properties.Add(MapiProperty.CreateLazy(new MapiTag(0x0037, MapiType.UnicodeString), new FailingSource(Encoding.Unicode.GetBytes("s"), goodReads)));
            Assert.Throws<IOException>(() =>
            {
                if (replace)
                {
                    w.ReplaceMessage(items[0][0], m);
                }
                else
                {
                    w.AddMessage(folders[0], m);
                }
            });
            w.AddMessage(folders[1], Msg("after"));
            w.Commit();
        }

        byte[] after = ms.ToArray();
        AssertSound(after);
        using PstStore store = Open(after);
        using PstStore before = Open(file);
        Assert.Equal(items[0], store.EnumerateFolders(TestContext.Current.CancellationToken).First(f => f.Nid == folders[0]).EnumerateMessageIds(cancellationToken: TestContext.Current.CancellationToken));
        foreach (Nid id in items[0])
        {
            Assert.True(store.TryOpenMessage(id, out PstMessage? now));
            Assert.True(before.TryOpenMessage(id, out PstMessage? was));
            Assert.Equal(PstStoreCompare.Signature(was!), PstStoreCompare.Signature(now!));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadErrorWhileReplacedBlocksAreReleasedStopsTheStore(bool subnodes)
    {
        (byte[] file, Nid[] folders, Nid[][] items) = Store();
        NodeEntry node = PstSurgery.Node(file, items[0][0]);
        BlockEntry old = PstSurgery.Block(file, subnodes ? node.Sub : node.Data);
        FailingStream ms = Stream(file);
        using PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true);
        ms.FailReadAt = (long)old.Block.Ib + PstSurgery.Total(old.Size) - 16;   // the block trailer, read before it is freed
        Assert.Throws<IOException>(() => w.ReplaceMessage(items[0][0], Msg("r")));
        Assert.Throws<InvalidOperationException>(() => w.AddMessage(folders[1], Msg("after")));
        Assert.Throws<InvalidOperationException>(() => w.Commit());
        using PstStore store = Open(ms.ToArray());
        Assert.True(store.TryOpenMessage(items[0][0], out PstMessage? m));
        Assert.StartsWith("message ", m!.GetString(0x0037), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedBlockWriteStopsTheStoreAndTheFileKeepsTheLastCommit()
    {
        (byte[] file, Nid[] folders, _) = Store();
        FailingStream ms = Stream(file);
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            ms.FailNextWrite = true;
            Assert.Throws<IOException>(() => w.AddMessage(folders[0], Msg("no room")));
            Assert.Throws<InvalidOperationException>(() => w.AddMessage(folders[0], Msg("after")));
        }

        byte[] after = ms.ToArray();
        AssertSound(after);
        using PstStore store = Open(after);
        using PstStore before = Open(file);
        Assert.Equal(StoreChecks.Snapshot(before), StoreChecks.Snapshot(store));
    }

    private sealed class FailingStream : MemoryStream
    {
        public long FailReadAt { get; set; } = -1;

        public bool FailNextWrite { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == FailReadAt)
            {
                FailReadAt = -1;
                throw new IOException("injected read error");
            }

            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            byte[] copy = new byte[buffer.Length];
            int n = Read(copy, 0, copy.Length);
            copy.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("injected full disk");
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }
}
