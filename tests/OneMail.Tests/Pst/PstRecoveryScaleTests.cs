using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Pst.Recovery;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Stores whose shape makes work multiply: deep folder trees, folders listed under several parents, and values copied many times.</summary>
public sealed class PstRecoveryScaleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstscale-" + Guid.NewGuid().ToString("N"));

    public PstRecoveryScaleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string P(string name) => Path.Combine(_dir, name);

    private string Build(Action<PstBuilder> fill)
    {
        string path = P(Guid.NewGuid().ToString("N") + ".pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            fill(b);
            b.Complete();
        }

        return path;
    }

    private static PstRecovery Open(string path, PstRecoveryOptions? options = null)
    {
        Assert.True(PstRecovery.TryOpen(path, out PstRecovery? r, options, Ct));
        return r!;
    }

    [Fact]
    public void DeeplyNestedFoldersAreRepairedWithTheirPaths()
    {
        const int Depth = 120;
        string path = Build(b =>
        {
            PstFolderWriter f = b.IpmSubtree;
            for (int i = 0; i < Depth; i++)
            {
                f = f.CreateFolder("d" + i);
            }

            f.AddMessage(PstBuilderTests.Message("at the bottom"));
        });

        string repaired = P("deep-repaired.pst");
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (PstRecovery r = Open(path))
        {
            Assert.Equal(1, r.RepairTo(repaired, null, Ct).Written);
        }

        // A path built by asking the parent twice at every level would need more memory than any machine has at this depth.
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64L << 20);

        Assert.True(PstStore.TryOpen(repaired, out PstStore? s, out _));
        using (s)
        {
            PstMessage m = Assert.Single(s!.EnumerateMessages(PstMessageSet.Normal, Ct));
            Assert.Equal("Top of Personal Folders/" + string.Join('/', Enumerable.Range(0, Depth).Select(i => "d" + i)), m.Folder!.Path);
        }
    }

    [Fact]
    public void AFolderListedUnderTwoParentsAtEveryLevelIsWalkedOnce()
    {
        const int Levels = 30;
        string path = Build(b =>
        {
            PstFolderWriter top = b.IpmSubtree;
            for (int i = 0; i < Levels; i++)
            {
                PstFolderWriter left = top.CreateFolder("left" + i);
                PstFolderWriter right = top.CreateFolder("right" + i);
                PstFolderWriter next = left.CreateFolder("level" + i);
                right.AddChild(next);
                top = next;
            }

            top.AddMessage(PstBuilderTests.Message("at the bottom"));
        });

        using PstRecovery r = Open(path);
        var ids = r.Store.EnumerateFolders(Ct).Select(f => f.Nid.Value).ToList();
        Assert.Equal(ids.Distinct().Count(), ids.Count);
        Assert.InRange(ids.Count, 3 * Levels, (3 * Levels) + 10);
        Assert.Contains(r.Store.Defects, d => d.Kind == MapiDefectKind.FolderLoop);
        Assert.Equal(1, r.RepairTo(P("diamond-repaired.pst"), null, Ct).Written);
    }

    [Fact]
    public void LargeValuesOverTheCopyLimitAreLeftOutAndReported()
    {
        string path = Build(b => b.IpmSubtree.CreateFolder("Inbox").AddMessage(PstBuilderTests.Message("big", attachments: 3, body: new string('b', 100_000))));

        using (PstRecovery r = Open(path))
        {
            Assert.Equal(1, r.RepairTo(P("all.pst"), P("all.json"), Ct).Written);
            Assert.DoesNotContain(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
        }

        // Nothing is left of the shared limit, so only the item's own allowance of 64 KiB is there: two attachments of 20,000 bytes and a third fit,
        // the 200,000-byte body does not.
        using (PstRecovery r = Open(path, new PstRecoveryOptions { MaxRepairBytes = 0 }))
        {
            Assert.Equal(1, r.RepairTo(P("cut.pst"), P("cut.json"), Ct).Written);
            Assert.Contains(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
        }

        Assert.Contains("over the limit", File.ReadAllText(P("cut.json")), StringComparison.Ordinal);
        Assert.True(PstStore.TryOpen(P("cut.pst"), out PstStore? s, out _));
        using (s)
        {
            PstMessage m = Assert.Single(s!.EnumerateMessages(PstMessageSet.Normal, Ct));
            Assert.Equal("big", m.Subject);
            Assert.Null(m.Body);
        }
    }

    [Fact]
    public void EmbeddedMessagesOverTheCopyLimitAreLeftOutAndReported()
    {
        string path = Build(b =>
        {
            MapiMessage outer = PstBuilderTests.Message("outer");
            for (int i = 0; i < 200; i++)
            {
                var a = new MapiAttachment(outer);
                a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), [5, 0, 0, 0]));
                a.SetEmbeddedMessage(PstBuilderTests.Message("inner " + i));
                outer.AddAttachment(a);
            }

            b.IpmSubtree.CreateFolder("Inbox").AddMessage(outer);
        });

        using PstRecovery r = Open(path, new PstRecoveryOptions { MaxRepairBytes = 0 });
        Assert.Equal(1, r.RepairTo(P("cut.pst"), null, Ct).Written);
        Assert.Contains(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
        Assert.True(PstStore.TryOpen(P("cut.pst"), out PstStore? s, out _));
        using (s)
        {
            PstMessage m = Assert.Single(s!.EnumerateMessages(PstMessageSet.Normal, Ct));
            Assert.InRange(m.Attachments.Count, 20, 199);
            Assert.NotNull(m.Attachments[0].EmbeddedMessage);
        }
    }

    [Fact]
    public void AHugeFolderNameIsLeftOutOfThePaths()
    {
        string path = Build(b => b.IpmSubtree.CreateFolder(new string('n', 100_000)).AddMessage(PstBuilderTests.Message("inside")));

        using PstRecovery r = Open(path);
        PstRecoveredItem item = Assert.Single(r.EnumerateItems(Ct));
        Assert.True(item.FolderPath.Length < 100);
        Assert.Contains(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
    }

    [Fact]
    public void WalkingATreeOnceForManyNodesFindsTheSameBlocks()
    {
        string path = Build(b =>
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            for (int i = 0; i < 4; i++)
            {
                inbox.AddMessage(PstBuilderTests.Message("m" + i, attachments: 2, body: new string('x', 60_000)));
            }
        });

        AssertSameWalk(path);

        // The same with blocks damaged, so that some are missing or fail their checks.
        for (int seed = 1; seed <= 20; seed++)
        {
            string damaged = P("damaged-" + seed + ".pst");
            File.Copy(path, damaged);
            using (var f = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
            {
                PstDamage.Corrupt(f, 0.05, seed);
            }

            AssertSameWalk(damaged);
        }
    }

    private static void AssertSameWalk(string path)
    {
        if (!NdbFile.TryOpen(path, out NdbFile? file, out _))
        {
            return;
        }

        using (file)
        {
            var shared = new Dictionary<(ulong, bool), PstNodeWalker.Tree>();
            foreach (NodeEntry e in file!.Nodes.Concat(file.Nodes))
            {
                var alone = new PstNodeWalker(file, 1 << 20);
                alone.Walk(e);
                var again = new PstNodeWalker(file, 1 << 20, shared: shared);
                again.Walk(e);
                Assert.Equal(RecoveryProvenance.Merge(alone.Ranges), RecoveryProvenance.Merge(again.Ranges));
                Assert.Equal(RecoveryProvenance.Merge(alone.Lost), RecoveryProvenance.Merge(again.Lost));
                Assert.Equal(alone.Missing, again.Missing);
                Assert.Equal(alone.Damaged, again.Damaged);
            }
        }
    }
}
