using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Pst.Recovery;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Stores whose shape makes work multiply: deep folder trees and folders listed under several parents.</summary>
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
}
