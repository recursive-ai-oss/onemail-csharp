using System.Text;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Items copied from a damaged store, and the other ways an edit of an existing PST could keep less than it says.</summary>
public sealed class PstWritableSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)((i * 31) + (i >> 8) + 1)).ToArray();

    private static byte[] Built(Action<PstBuilder> fill)
    {
        using var ms = new MemoryStream();
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true, new PstBuilderOptions { Encryption = NdbEncryption.None }))
        {
            fill(b);
            b.Complete();
        }

        return ms.ToArray();
    }

    // A message with a body, an attachment and an embedded message, each value of the given size kept outside its heap.
    internal static byte[] Source(int body, int attachment, int inner) => Built(b =>
    {
        MapiMessage m = PstBuilderTests.Message("cut", 1, 0, new string('b', body));
        var a = new MapiAttachment(m);
        a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), [1, 0, 0, 0]));
        a.Properties.Add(MapiProperty.Create(new MapiTag(0x3701, MapiType.Binary), Bytes(attachment)));
        m.AddAttachment(a);
        var e = new MapiAttachment(m);
        e.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), [5, 0, 0, 0]));
        e.SetEmbeddedMessage(PstBuilderTests.Message("inner", 1, 0, new string('i', inner)));
        m.AddAttachment(e);
        b.IpmSubtree.CreateFolder("Folder src").AddMessage(m);
    });

    internal static Bid Value(byte[] file, int size) => PstSurgery.Read(file, f =>
    {
        var next = new Stack<Bid>(f.Nodes.Where(n => n.Nid.Type == NidType.NormalMessage).Select(n => n.Sub));
        while (next.TryPop(out Bid sub))
        {
            if (sub.IsNull)
            {
                continue;
            }

            foreach (SubnodeEntry s in f.OpenSubnodes(sub)!.Entries)
            {
                if (f.TryGetDataSize(s.Data, out long length, out _, out _, out _) && length == size)
                {
                    return s.Data;
                }

                next.Push(s.Sub);
            }
        }

        throw new InvalidOperationException("no value of " + size);
    });

    // Loses, or flips a byte of, a data block in the middle of the value of that size.
    internal static byte[] Harm(byte[] file, int size, bool missing)
    {
        List<Bid> leaves = PstSurgery.Tree(file, Value(file, size)).Where(b => !b.IsInternal).ToList();
        Bid victim = leaves[leaves.Count / 2];
        if (!missing)
        {
            PstSurgery.Damage(file, victim);
            return file;
        }

        var ms = new MemoryStream();
        ms.Write(file);
        PstDamage.RemoveFromTrees(ms, [], [victim.Value], keepStalePages: false);
        return ms.ToArray();
    }

    internal static PstStore Open(byte[] file)
    {
        Assert.True(PstStore.TryOpen(new MemoryStream(file), false, out PstStore? s, out _));
        return s!;
    }

    internal static PstMessage Only(PstStore s) => s.EnumerateFolders(Ct).First(f => f.Name == "Folder src").EnumerateMessages(cancellationToken: Ct).Single();

    private static bool SaysIncomplete(IEnumerable<PstWriteDefect> defects) => defects.Any(d => d.Kind.ToString() == "SourceIncomplete");

    // 0: the body, 1: the attachment, 2: the body of the embedded message.
    internal static (int Body, int Attachment, int Inner, int Harmed) Sizes(int part, bool large)
    {
        (int body, int attachment, int inner) = large ? (20_000, 30_000, 10_000) : (2_500, 6_000, 2_100);
        return (body, attachment, inner, part == 0 ? body * 2 : part == 1 ? attachment : inner * 2);
    }

    private static int? Length(PstMessage m, int part) => part switch
    {
        0 => m.GetString(0x1000)?.Length * 2,
        1 => m.Attachments[0].Properties.Get(0x3701)?.GetBytes(0).Length,
        _ => m.Attachments[1].EmbeddedMessage!.GetString(0x1000)?.Length * 2,
    };

    public static TheoryData<int, bool, bool> Harms()
    {
        var all = new TheoryData<int, bool, bool>();
        foreach (int part in new[] { 0, 1, 2 })
        {
            foreach (bool large in new[] { true, false })
            {
                all.Add(part, large, true);
                all.Add(part, large, false);
            }
        }

        return all;
    }

    [Theory]
    [MemberData(nameof(Harms))]
    public void AnItemFromADamagedStoreIsReportedAndACutValueIsNotWrittenShort(int part, bool large, bool missing)
    {
        (int body, int attachment, int inner, int harmed) = Sizes(part, large);
        byte[] file = Harm(Source(body, attachment, inner), harmed, missing);
        foreach (bool builder in new[] { false, true })
        {
            using PstStore source = Open(file);
            PstMessage m = Only(source);
            byte[] written;
            Nid nid;
            if (builder)
            {
                var defects = new List<PstWriteDefect>();
                nid = default;
                written = Built(b =>
                {
                    nid = b.IpmSubtree.CreateFolder("Folder src").AddMessage(m);
                    defects.AddRange(b.Defects);
                });
                Assert.True(SaysIncomplete(defects));
            }
            else
            {
                var ms = new MemoryStream();
                ms.Write(Built(b => b.IpmSubtree.CreateFolder("Folder src")));
                using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
                {
                    nid = w.AddMessage(w.View.EnumerateFolders(Ct).First(f => f.Name == "Folder src").Nid, m);
                    Assert.True(SaysIncomplete(w.Defects));
                    w.Commit();
                }

                written = ms.ToArray();
            }

            using PstStore after = Open(written);
            Assert.True(after.TryOpenMessage(nid, out PstMessage? copy));

            // Cut: left out. A failed checksum: all the bytes there are, and the report.
            Assert.Equal(missing ? null : harmed, Length(copy!, part));
        }
    }

    [Fact]
    public void AValueWhoseBlockCannotBeReadIsLeftOutNotWrittenEmpty()
    {
        byte[] file = Source(2_500, 6_000, 2_100);
        PstSurgery.PatchBlockEntry(file, Value(file, 5_000), (f, at) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(at + 8), 1UL << 40));
        using PstStore source = Open(file);
        PstMessage m = Only(source);
        var defects = new List<PstWriteDefect>();
        Nid nid = default;
        byte[] written = Built(b =>
        {
            nid = b.IpmSubtree.CreateFolder("Folder src").AddMessage(m);
            defects.AddRange(b.Defects);
        });
        Assert.True(SaysIncomplete(defects));
        using PstStore after = Open(written);
        Assert.True(after.TryOpenMessage(nid, out PstMessage? copy));
        Assert.Null(copy!.Properties.Get(0x1000));
    }

    [Theory]
    [MemberData(nameof(Harms))]
    public void AnItemIsNotReplacedByAStoreItemThatWouldKeepLess(int part, bool large, bool missing)
    {
        (int body, int attachment, int inner, int harmed) = Sizes(part, large);
        var ms = new MemoryStream();
        ms.Write(Harm(Source(body, attachment, inner), harmed, missing));
        byte[] before = ms.ToArray();
        using PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true, new PstWriteOptions { Allow = NdbOpenRisks.Damage });
        PstMessage held = Only(w.View);
        if (missing)
        {
            Assert.Equal(PstEditFailure.Damaged, Assert.Throws<PstEditException>(() => w.ReplaceMessage(held.Nid, held)).Reason);
            w.Commit();
            using PstStore was = Open(before);
            using PstStore now = Open(ms.ToArray());
            Assert.Equal(StoreChecks.Snapshot(was), StoreChecks.Snapshot(now));
        }
        else
        {
            // Every byte that is there goes into the replacement.
            w.ReplaceMessage(held.Nid, held);
            Assert.True(SaysIncomplete(w.Defects));
            w.Commit();
            Assert.Equal(harmed, Length(Only(w.View), part));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommittingOrRollingBackTheDatabaseUnderWaitingChangesIsRefused(bool rollback)
    {
        var ms = new MemoryStream();
        ms.Write(Built(b => b.IpmSubtree.CreateFolder("Folder src")));
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            Nid folder = w.View.EnumerateFolders(Ct).First(f => f.Name == "Folder src").Nid;
            w.AddMessage(folder, PstBuilderTests.Message("kept"));
            Assert.Throws<InvalidOperationException>(rollback ? w.Database.Rollback : w.Database.Commit);
            w.Commit();

            // With nothing waiting the database is the caller's again.
            w.Database.Rollback();
            w.Database.Commit();
        }

        NdbChecker.Report r = NdbChecker.Check(ms.ToArray());
        Assert.Equal([], r.Errors);
        using PstStore store = Open(ms.ToArray());
        Assert.Equal([], StoreChecks.Consistency(store));
        Assert.Single(Only(store).Recipients.Take(1));
    }

    [Fact]
    public void AFolderNameKeptAsString8SurvivesAnEditOfTheFolder()
    {
        const string Name = "Dossier-abcdefgh";   // as many bytes as "Folder 0" has in UTF-16
        byte[] file = Built(b => b.IpmSubtree.CreateFolder("Folder 0"));
        Nid folder;
        using (PstStore s = Open(file))
        {
            folder = s.EnumerateFolders(Ct).First(f => f.Name == "Folder 0").Nid;
        }

        Bid data = PstSurgery.Node(file, folder).Data;
        (Bid block, int at) = PstSurgery.Locate(file, data, [0x01, 0x30, 0x1F, 0x00]);
        PstSurgery.PatchBlock(file, block, (d, _) => d[at + 2] = 0x1E);
        (block, at) = PstSurgery.Locate(file, data, Encoding.Unicode.GetBytes("Folder 0"));
        PstSurgery.PatchBlock(file, block, (d, _) => Encoding.ASCII.GetBytes(Name).CopyTo(d, at));
        var ms = new MemoryStream();
        ms.Write(file);
        using (PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true))
        {
            Assert.Equal(Name, w.View.EnumerateFolders(Ct).First(f => f.Nid == folder).Name);
            w.AddMessage(folder, PstBuilderTests.Message("one"));
            w.Commit();
        }

        using PstStore after = Open(ms.ToArray());
        PstFolder renamed = after.EnumerateFolders(Ct).First(f => f.Nid == folder);
        Assert.Equal(Name, renamed.Name);
        Assert.Equal(MapiType.String8, renamed.Properties.Get(0x3001)!.Type);
        using OldTable rows = OldTable.Open(after.Database, PstWritableStore.TableNid(renamed.ParentFolder!.Nid, NidType.HierarchyTable), PstItemWriter.HierarchyColumns);
        Assert.True(rows.TryGetRow(folder.Value, out byte[]?[] cells));
        Assert.Equal(Name, Encoding.Unicode.GetString(cells[Array.IndexOf(rows.Columns, ((ushort)0x3001, (ushort)0x1F))]!));
    }

    [Fact]
    public async Task ACancelledAppendKeepsExactlyWhatWasReportedWritten()
    {
        string directory = Path.Combine(Path.GetTempPath(), "onemail-append-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(directory, "mail");
        string target = Path.Combine(directory, "target.pst");
        Directory.CreateDirectory(source);
        try
        {
            for (int i = 0; i < 6; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(source, i + ".eml"), $"Subject: s{i}\r\nFrom: a@example.com\r\n\r\nbody\r\n", Ct);
            }

            await File.WriteAllBytesAsync(target, Built(_ => { }), Ct);
            using var cancel = new CancellationTokenSource();
            int written = 0;
            var progress = new Immediate<StoreItemResult>(_ =>
            {
                if (++written == 3)
                {
                    cancel.Cancel();
                }
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Mail.ConvertAsync(source, ConvertFormat.Pst, target, new StoreConversionOptions { AddToExistingPst = true }, progress, cancel.Token));
            using PstStore store = Open(await File.ReadAllBytesAsync(target, Ct));
            Assert.Equal(3, store.EnumerateMessages(cancellationToken: Ct).Count());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AnAppendThatCannotWriteReportsTheWriteErrorNotTheCommitAfterIt()
    {
        string source = Path.Combine(Path.GetTempPath(), "onemail-append-" + Guid.NewGuid().ToString("N") + ".eml");
        await File.WriteAllTextAsync(source, "Subject: s\r\nFrom: a@example.com\r\n\r\nbody\r\n", Ct);
        try
        {
            var file = new FullDisk();
            file.Write(Built(_ => { }));
            await using var sink = new PstAppendSink(PstStore.OpenForWriting(file, leaveOpen: true));
            file.Full = true;
            await Assert.ThrowsAsync<IOException>(() => new StoreConverter().ConvertAsync(source, ConvertFormat.Pst, sink, cancellationToken: Ct));
        }
        finally
        {
            File.Delete(source);
        }
    }

    private sealed class FullDisk : MemoryStream
    {
        public bool Full { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Full)
            {
                throw new IOException("injected full disk");
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }

    private sealed class Immediate<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
