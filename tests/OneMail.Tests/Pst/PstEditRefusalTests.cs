using System.Buffers.Binary;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>What the writable store refuses, and what a refusal or a damaged structure leaves behind.</summary>
public sealed class PstEditRefusalTests
{
    private static readonly DateTimeOffset Stamp = new(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static MemoryStream Build(Action<PstBuilder>? more = null)
    {
        var ms = new MemoryStream();
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true, new PstBuilderOptions { Timestamp = Stamp, Encryption = NdbEncryption.None }))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            for (int i = 0; i < 4; i++)
            {
                inbox.AddMessage(PstBuilderTests.Message($"a long enough subject number {i}", 1, 0, "body"));
            }

            b.IpmSubtree.CreateFolder("Other");
            more?.Invoke(b);
            b.Complete();
        }

        return ms;
    }

    private static PstWritableStore Open(MemoryStream ms, NdbOpenRisks allow = NdbOpenRisks.None, PstTableUpdates updates = PstTableUpdates.Auto) =>
        PstStore.OpenForWriting(ms, leaveOpen: true, new PstWriteOptions { Allow = allow, Timestamp = Stamp, AutoCommitRows = 0, TableUpdates = updates });

    private static Nid Folder(PstWritableStore w, string name) => w.View.EnumerateFolders(TestContext.Current.CancellationToken).First(f => f.Name == name).Nid;

    private static SortedDictionary<string, string> Snapshot(MemoryStream ms)
    {
        using var copy = new MemoryStream(ms.ToArray());
        Assert.True(PstStore.TryOpen(copy, true, out PstStore? s, out _));
        using PstStore store = s!;
        return StoreChecks.Snapshot(store);
    }

    [Fact]
    public void TheDeletedItemsFolderCannotBeDeletedEvenInsideAnother()
    {
        using MemoryStream ms = Build();
        using PstWritableStore w = Open(ms);
        Nid bin = Folder(w, "Deleted Items");
        byte[] before = ms.ToArray();
        Assert.Equal(PstEditFailure.InvalidFolderOperation, Assert.Throws<PstEditException>(() => w.DeleteFolder(bin)).Reason);
        Assert.Equal(before, ms.ToArray());

        w.MoveFolder(bin, Folder(w, "Other"));
        Assert.Equal(PstEditFailure.InvalidFolderOperation, Assert.Throws<PstEditException>(() => w.DeleteFolder(Folder(w, "Other"))).Reason);
        Assert.Contains(w.View.EnumerateFolders(TestContext.Current.CancellationToken), f => f.Name == "Deleted Items");
    }

    [Fact]
    public void ARefusedMoveLeavesNothingToCommit()
    {
        using MemoryStream ms = Build();
        using PstWritableStore w = Open(ms);
        Nid inbox = Folder(w, "Inbox");
        Assert.Throws<PstEditException>(() => w.MoveFolder(inbox, inbox));
        Assert.Throws<PstEditException>(() => w.MoveMessage(new Nid((999u << 5) | 4), inbox));
        Assert.False(w.HasChanges);
    }

    [Fact]
    public void ACommitWritesTheSentinelAsTheFormatHasIt()
    {
        using MemoryStream ms = Build();
        byte[] file = ms.ToArray();
        PstSurgery.PatchHeader(file, h => h[512] = 0x7F);
        using var damaged = new MemoryStream();
        damaged.Write(file);
        using (PstWritableStore w = Open(damaged, NdbOpenRisks.HeaderChecksum))
        {
            w.RenameFolder(Folder(w, "Other"), "Renamed");
            w.Commit();
        }

        Assert.Equal(0x80, damaged.ToArray()[512]);
        Open(damaged).Dispose();
    }

    [Fact]
    public void OpeningAndClosingLeavesTheTailOfAStoppedCommitAndTheNextCommitCutsIt()
    {
        using MemoryStream ms = Build();
        long end = ms.Length;
        ms.Position = end;
        ms.Write(new byte[4096]);
        byte[] before = ms.ToArray();
        using (PstWritableStore w = Open(ms))
        {
            Assert.Throws<PstEditException>(() => w.DeleteMessage(new Nid((999u << 5) | 4)));
        }

        Assert.Equal(before, ms.ToArray());
        using (PstWritableStore w = Open(ms))
        {
            w.RenameFolder(Folder(w, "Other"), "Renamed");
            w.Commit();
        }

        Assert.Equal(end, ms.Length);
    }

    [Fact]
    public void ANewNameNotAddedToAMapThatWasNotReadWholeIsReported()
    {
        using MemoryStream ms = Build();
        byte[] file = ms.ToArray();
        PstSurgery.Damage(file, PstSurgery.Node(file, new Nid(0x61)).Data);
        using var damaged = new MemoryStream();
        damaged.Write(file);
        using PstWritableStore w = Open(damaged);
        MapiMessage m = PstBuilderTests.Message("named", 1, 0, "body");
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x8001, MapiType.Integer32), [1, 0, 0, 0], new MapiNamedProperty(MapiPropertySets.PublicStrings, "x-new")));
        w.AddMessage(Folder(w, "Inbox"), m);
        w.Commit();
        Assert.NotEmpty(w.Defects);
    }

    [Fact]
    public void NodesTheNewFoldersTablesWouldReplaceAreLeftAlone()
    {
        using MemoryStream ms = Build();
        Nid probe;
        using (var copy = new MemoryStream())
        {
            copy.Write(ms.ToArray());
            using PstWritableStore w = Open(copy);
            probe = w.CreateFolder(Folder(w, "Other"), "probe");
        }

        // A contents table left behind by a folder that is gone, at the number the next folder would take.
        Nid orphan = PstWritableStore.TableNid(probe, NidType.ContentsTable);
        NodeEntry kept;
        using (NdbEditor ed = NdbEditor.Open(ms, leaveOpen: true))
        {
            Bid data = ed.Blocks.WriteDataBlock([1, 2, 3, 4]);
            ed.UpsertNode(new NodeEntry(orphan, data, default, default));
            ed.Commit();
            Assert.True(ed.TryGetNode(orphan, out kept));
        }

        using (PstWritableStore w = Open(ms))
        {
            Assert.NotEqual(probe, w.CreateFolder(Folder(w, "Other"), "new"));
            w.Commit();
            Assert.True(w.Database.TryGetNode(orphan, out NodeEntry now));
            Assert.Equal(kept, now);
        }
    }

    [Fact]
    public void DeletingAFolderLeavesTheResultTableOfTheSearchFolderNumberedLikeIt()
    {
        using MemoryStream ms = Build();
        Nid doomed;
        using (var copy = new MemoryStream())
        {
            copy.Write(ms.ToArray());
            using PstWritableStore w = Open(copy);
            doomed = Folder(w, "Other");
        }

        Nid searchFolder = PstWritableStore.TableNid(doomed, NidType.SearchFolder);
        Nid results = PstWritableStore.TableNid(doomed, NidType.SearchContentsTable);
        using (NdbEditor ed = NdbEditor.Open(ms, leaveOpen: true))
        {
            foreach (Nid nid in new[] { searchFolder, results })
            {
                ed.UpsertNode(new NodeEntry(nid, ed.Blocks.WriteDataBlock([1, 2, 3, 4]), default, default));
            }

            ed.Commit();
        }

        using (PstWritableStore w = Open(ms))
        {
            w.DeleteFolder(doomed);
            Assert.False(w.Database.TryGetNode(doomed, out _));
            Assert.True(w.Database.TryGetNode(searchFolder, out _));
            Assert.True(w.Database.TryGetNode(results, out _));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoRowsThatShareAValueKeepItWhenOneGoes(bool incremental)
    {
        using MemoryStream ms = Build();
        byte[] file = ms.ToArray();
        Nid inbox, first, second;
        using (var copy = new MemoryStream(file.ToArray()))
        {
            Assert.True(PstStore.TryOpen(copy, true, out PstStore? s, out _));
            using PstStore store = s!;
            PstFolder f = store.EnumerateFolders(TestContext.Current.CancellationToken).Single(x => x.Name == "Inbox");
            inbox = f.Nid;
            Nid[] items = [.. f.EnumerateMessageIds(cancellationToken: TestContext.Current.CancellationToken)];
            (first, second) = (items[0], items[1]);
        }

        // Give the second row the first row's subject value.
        Nid table = PstWritableStore.TableNid(inbox, NidType.ContentsTable);
        int column;
        byte[] row;
        byte[] other;
        using (var copy = new MemoryStream(file.ToArray()))
        {
            Assert.True(NdbFile.TryOpen(copy, true, out NdbFile? n, out _));
            using NdbFile db = n!;
            Assert.True(TableContext.TryOpen(db, table, out TableContext? t, out _));
            using TableContext tc = t!;
            column = tc.Columns.Single(c => c.Id == 0x0037).Offset;
            row = new byte[tc.RowSize];
            other = new byte[tc.RowSize];
            Assert.True(tc.TryFindRow(first.Value, out uint a) && tc.TryReadRow(a, row));
            Assert.True(tc.TryFindRow(second.Value, out uint b) && tc.TryReadRow(b, other));
        }

        NodeEntry node = PstSurgery.Node(file, table);
        (Bid bid, int at) = PstSurgery.Locate(file, node.Data.IsNull ? node.Sub : node.Data, other);
        PstSurgery.PatchBlock(file, bid, (d, _) => row.AsSpan(column, 4).CopyTo(d.AsSpan(at + column)));

        using var damaged = new MemoryStream();
        damaged.Write(file);
        using (PstWritableStore w = Open(damaged, updates: incremental ? PstTableUpdates.Incremental : PstTableUpdates.Rewrite))
        {
            w.DeleteMessage(first);
            w.Commit();
        }

        using var read = new MemoryStream(damaged.ToArray());
        Assert.True(PstStore.TryOpen(read, true, out PstStore? after, out _));
        using PstStore result = after!;
        using var cells = RecursiveAI.OneMail.Pst.Messaging.OldTable.Open(result.Database, table, []);
        Assert.True(cells.TryGetRow(second.Value, out byte[]?[] values));
        Assert.Equal("a long enough subject number 0", System.Text.Encoding.Unicode.GetString(values[Array.IndexOf(cells.Columns, ((ushort)0x0037, (ushort)0x1F))]!));
    }

    [Fact]
    public void CountsThatWereTooLowStayCorrectedAfterARollback()
    {
        using MemoryStream ms = Build();
        byte[] file = ms.ToArray();
        Nid[] items;
        using (var copy = new MemoryStream(file.ToArray()))
        {
            Assert.True(PstStore.TryOpen(copy, true, out PstStore? s, out _));
            using PstStore store = s!;
            items = [.. store.EnumerateFolders(TestContext.Current.CancellationToken).Single(x => x.Name == "Inbox").EnumerateMessageIds(cancellationToken: TestContext.Current.CancellationToken)];
        }

        NodeEntry source = PstSurgery.Node(file, items[0]);
        PstSurgery.SetNode(file, items[1], source.Data.Value, source.Sub.Value);
        using var damaged = new MemoryStream();
        damaged.Write(file);
        string kept = Snapshot(damaged)["msg/" + items[1].Value.ToString("x8")];
        using (PstWritableStore w = Open(damaged, NdbOpenRisks.Damage))
        {
            w.RenameFolder(Folder(w, "Other"), "gone again");
            w.Rollback();
            w.DeleteMessage(items[0]);
            w.Commit();
        }

        Assert.Equal(kept, Snapshot(damaged)["msg/" + items[1].Value.ToString("x8")]);
        Open(damaged).Dispose();
    }

    [Fact]
    public async Task ACancelledCompactionLeavesNoFile()
    {
        string source = NdbEditorTests.Build(20);
        string destination = NdbEditorTests.TempFile();
        try
        {
            using var cancel = new CancellationTokenSource();
            var progress = new Now(_ => cancel.Cancel());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PstCompaction.CompactAsync(source, destination, progress: progress, cancellationToken: cancel.Token));
            Assert.False(File.Exists(destination));

            File.WriteAllBytes(destination, [1]);
            await Assert.ThrowsAsync<IOException>(() => PstCompaction.CompactAsync(source, destination, cancellationToken: cancel.Token));
            Assert.Equal([1], File.ReadAllBytes(destination));
        }
        finally
        {
            File.Delete(source);
            File.Delete(destination);
        }
    }

    private sealed class Now(Action<StoreItemResult> report) : IProgress<StoreItemResult>
    {
        public void Report(StoreItemResult value) => report(value);
    }
}
