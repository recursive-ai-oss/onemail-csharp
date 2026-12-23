using System.Buffers.Binary;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Reading stays in proportion to the file when blocks, names and objects are named many times.</summary>
public sealed class PstSharedStructureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstshare-" + Guid.NewGuid().ToString("N"));

    public PstSharedStructureTests() => Directory.CreateDirectory(_dir);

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

    private string Store(params FxFolder[] folders)
    {
        string path = Path.Combine(_dir, "s.pst");
        var root = new FxFolder { Children = [new FxFolder { Name = "Top of Outlook data file", Children = [.. folders] }] };
        File.WriteAllBytes(path, new PstFixtureBuilder(NdbFormat.Unicode).Build(root).Bytes);
        return path;
    }

    private static PstStore Open(string path, PstReaderOptions? options = null)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _, options));
        return s!;
    }

    [Fact]
    public void ATreeListingBlocksAgainHoldsNoMoreThanTheFile()
    {
        const int Size = 200_000;
        var message = new FxMessage { Subject = "s", Attachments = [new FxAttachment { Data = new byte[Size] }, new FxAttachment { Data = new byte[Size] }] };
        string path = Store(new FxFolder { Name = "Inbox", Messages = [message] });

        var trees = new List<BlockEntry>();
        using (PstStore built = Open(path))
        {
            PstMessage m = built.EnumerateMessages(cancellationToken: Ct).Single();
            Assert.True(built.Database.Nodes.TryGet(m.Nid, out NodeEntry node));
            SubnodeTree attachments = built.Database.OpenSubnodes(node.Sub)!;
            foreach (MapiAttachment a in m.Attachments)
            {
                Assert.True(attachments.TryGet(((PstAttachment)a).Nid, out SubnodeEntry entry));
                SubnodeEntry value = Assert.Single(built.Database.OpenSubnodes(entry.Sub)!.Entries);
                Assert.True(built.Database.Blocks.TryGet(value.Data, out BlockEntry tree));
                trees.Add(tree);
            }
        }

        // The first XBLOCK becomes an XXBLOCK that lists the second as many times as it has room for.
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            int total = (trees[0].Size + 16 + 63) / 64 * 64;
            byte[] bytes = new byte[total];
            f.Position = (long)trees[0].Block.Ib;
            f.ReadExactly(bytes);
            int entries = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2));
            bytes[1] = 2;
            for (int i = 0; i < entries; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8 + (i * 8)), trees[1].Bid.Value);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(total - 12), NdbChecksums.Crc32(bytes.AsSpan(0, trees[0].Size)));
            f.Position = (long)trees[0].Block.Ib;
            f.Write(bytes);
        }

        long length = new FileInfo(path).Length;
        using PstStore s = Open(path);
        PstMessage message2 = s.EnumerateMessages(cancellationToken: Ct).Single();
        MapiProperty data = message2.Attachments[0].Properties.Get(MapiPid.AttachDataBinary)!;
        Assert.InRange(data.GetByteLength(), Size, length);
        Assert.Contains(s.DatabaseDefects, d => d.Kind == NdbDefectKind.DataTreeTooLarge);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void TheMessagesOfOneWalkLoadSoManyObjectsTogether()
    {
        var messages = Enumerable.Range(0, 4)
            .Select(i => new FxMessage { Subject = "m" + i, Attachments = [new FxAttachment { Data = [1] }, new FxAttachment { Data = [2] }] })
            .ToList();
        string path = Store(new FxFolder { Name = "Inbox", Messages = messages });

        using PstStore s = Open(path, new PstReaderOptions { MaxWalkObjects = 3 });
        Assert.Equal(3, s.EnumerateMessages(cancellationToken: Ct).Sum(m => m.Attachments.Count));
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        Assert.Equal(3, s.ReadEverything(Ct).Attachments + s.ReadEverything(Ct).Recipients);

        // A message opened by itself is not counted against a walk.
        PstFolder inbox = s.EnumerateFolders(Ct).Single(f => f.Name == "Inbox");
        Assert.True(s.TryOpenMessage(inbox.EnumerateMessageIds(cancellationToken: Ct).Last(), out PstMessage? last));
        Assert.Equal(2, last!.Attachments.Count);
    }

    [Fact]
    public void LongFolderNamesStayOutOfPathsPastTheLimit()
    {
        string path = Path.Combine(_dir, "long.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            b.IpmSubtree.CreateFolder(new string('b', 20_000)).CreateFolder(new string('c', 20_000));
            b.IpmSubtree.CreateFolder(new string('a', 40_000));
            b.Complete();
        }

        using PstStore s = Open(path);
        List<PstFolder> folders = [.. s.EnumerateFolders(Ct)];
        Assert.All(folders, f => Assert.True(f.Path.Length <= 32 * 1024));
        Assert.Contains(folders, f => f.Name is { Length: 20_000 } name && name[0] == 'c' && !f.Path.Contains('c'));
        Assert.DoesNotContain(folders, f => f.Name is { Length: 40_000 });
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void ANameLongerThanTheLimitIsNotResolved()
    {
        var set = new Guid("0f4e3a1c-9d8b-4c6f-8a2d-5b7e1c3f9a10");
        string path = Path.Combine(_dir, "names.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            MapiMessage message = PstBuilderTests.Message("s");
            foreach (string name in new[] { new string('n', 5000), "short" })
            {
                message.Properties.Add(MapiProperty.Create(new MapiTag(name.Length > 10 ? (ushort)0x8000 : (ushort)0x8001, MapiType.UnicodeString), System.Text.Encoding.Unicode.GetBytes("v"), new MapiNamedProperty(set, name)));
            }

            b.IpmSubtree.CreateFolder("Inbox").AddMessage(message);
            b.Complete();
        }

        using PstStore s = Open(path);
        PstMessage read = s.EnumerateMessages(cancellationToken: Ct).Single();
        Assert.Contains(read.Properties, p => p.Name == new MapiNamedProperty(set, "short"));
        Assert.DoesNotContain(read.Properties, p => p.Name is { } n && n.Equals(new MapiNamedProperty(set, new string('n', 5000))));
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }
}
