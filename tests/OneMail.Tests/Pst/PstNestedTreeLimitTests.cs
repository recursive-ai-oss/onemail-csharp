using System.Buffers.Binary;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Values whose data trees are built from one another, read under a load limit.</summary>
public sealed class PstNestedTreeLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstnest-" + Guid.NewGuid().ToString("N"));

    public PstNestedTreeLimitTests() => Directory.CreateDirectory(_dir);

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

    [Fact]
    public void AValueIsCountedInFullWhenItsTreeWasFirstMetBelowAnotherTree()
    {
        (string path, List<BlockEntry> trees) = ThreeTrees();

        // The first becomes an XXBLOCK over the second, which becomes an XXBLOCK over the third.
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            MakeXxBlock(f, trees[0], trees[1].Bid);
            MakeXxBlock(f, trees[1], trees[2].Bid);
        }

        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _, new PstReaderOptions { MaxExpandedBytes = 100_000 }));
        using (s)
        {
            PstMessage m = s!.EnumerateMessages(cancellationToken: Ct).Single();
            byte[][] read = [.. m.Attachments.Select(a => ReadAll(a))];

            // The second holds what the third holds, which is over the limit.
            Assert.Empty(read[1]);
            Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        }
    }

    [Fact]
    public void AChildThatCannotBeListedIsReportedOnceHoweverOftenItIsNamed()
    {
        (string path, List<BlockEntry> trees) = ThreeTrees();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            // An XXBLOCK may not list an XXBLOCK.
            MakeXxBlock(f, trees[0], [.. Enumerable.Repeat(trees[1].Bid, 20)]);
            MakeXxBlock(f, trees[1], trees[2].Bid);
        }

        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using (s)
        {
            using NdbDataTree? tree = s!.Database.OpenDataTree(trees[0].Bid);
            Assert.Equal(0, tree!.Length);
            Assert.Single(s.Database.Defects, d => d.Kind == NdbDefectKind.DataTreeTooDeep);
        }
    }

    [Fact]
    public void AListedTreeKeepsOnlyItsFirstDefectsToReportAgain()
    {
        (string path, List<BlockEntry> trees) = ThreeTrees();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            MakeXxBlock(f, trees[0], [.. Enumerable.Range(0, 20).Select(i => new Bid((ulong)(0x100000 + (4 * i))))]);
        }

        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using (s)
        {
            int Missing() => s!.Database.Defects.Count(d => d.Kind == NdbDefectKind.DataTreeChildMissing);
            int before = Missing();
            s!.Database.OpenDataTree(trees[0].Bid)!.Dispose();
            Assert.Equal(20, Missing() - before);

            // The first sixteen again, and one for the rest.
            s.Database.OpenDataTree(trees[0].Bid)!.Dispose();
            Assert.Equal(20 + 17, Missing() - before);
        }
    }

    // A store of one message with three attachments, and the data tree of each: an XBLOCK.
    private (string Path, List<BlockEntry> Trees) ThreeTrees()
    {
        const int Size = 200_000;
        string path = Path.Combine(_dir, "nested.pst");
        var message = new FxMessage { Subject = "s", Attachments = [.. Enumerable.Range(0, 3).Select(_ => new FxAttachment { Data = new byte[Size] })] };
        var inbox = new FxFolder { Name = "Inbox", Messages = [message] };
        var root = new FxFolder { Children = [new FxFolder { Name = "Top of Outlook data file", Children = [inbox] }] };
        File.WriteAllBytes(path, new PstFixtureBuilder(NdbFormat.Unicode).Build(root).Bytes);

        var trees = new List<BlockEntry>();
        Assert.True(PstStore.TryOpen(path, out PstStore? built, out _));
        using (built)
        {
            PstMessage m = built!.EnumerateMessages(cancellationToken: Ct).Single();
            Assert.True(built.Database.Nodes.TryGet(m.Nid, out NodeEntry node));
            SubnodeTree attachments = built.Database.OpenSubnodes(node.Sub)!;
            foreach (MapiAttachment a in m.Attachments)
            {
                Assert.True(attachments.TryGet(((PstAttachment)a).Nid, out SubnodeEntry entry));
                SubnodeEntry value = Assert.Single(built.Database.OpenSubnodes(entry.Sub)!.Entries);
                Assert.True(built.Database.Blocks.TryGet(value.Data, out BlockEntry tree));
                Assert.True(tree.Bid.IsInternal);
                trees.Add(tree);
            }
        }

        return (path, trees);
    }

    private static byte[] ReadAll(MapiAttachment a)
    {
        using Stream data = a.OpenData()!;
        var copy = new MemoryStream();
        data.CopyTo(copy);
        return copy.ToArray();
    }

    // MS-PST 2.2.2.8.3.2: an XXBLOCK has btype 1, cLevel 2 and lists XBLOCKs. The block keeps its size, so only its checksum changes.
    private static void MakeXxBlock(FileStream f, BlockEntry block, params Bid[] children)
    {
        int total = (block.Size + 16 + 63) / 64 * 64;
        byte[] bytes = new byte[total];
        f.Position = (long)block.Block.Ib;
        f.ReadExactly(bytes);
        bytes[1] = 2;
        Assert.True(8 + (8 * children.Length) <= block.Size);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)children.Length);
        for (int i = 0; i < children.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8 + (8 * i)), children[i].Value);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(total - 12), NdbChecksums.Crc32(bytes.AsSpan(0, block.Size)));
        f.Position = (long)block.Block.Ib;
        f.Write(bytes);
    }
}
