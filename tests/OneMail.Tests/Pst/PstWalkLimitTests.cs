using System.Buffers.Binary;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>What many messages, folders and opens of one store load together, when their nodes share blocks.</summary>
public sealed class PstWalkLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstwalk-" + Guid.NewGuid().ToString("N"));

    public PstWalkLimitTests() => Directory.CreateDirectory(_dir);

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

    private static PstStore Open(string path, PstReaderOptions? options = null)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _, options));
        return s!;
    }

    // Gives each target node the blocks of the source node, in the node B-tree's leaf pages (MS-PST 2.2.2.7.7.4).
    private static void Share(string path, Nid source, IReadOnlyCollection<Nid> targets)
    {
        byte[] file = File.ReadAllBytes(path);
        NodeEntry from;
        using (PstStore s = Open(path))
        {
            Assert.True(s.Database.Nodes.TryGet(source, out from));
        }

        var wanted = targets.Select(t => t.Value).ToHashSet();
        var done = new HashSet<uint>();
        for (int page = 0; page + 512 <= file.Length; page += 512)
        {
            Span<byte> p = file.AsSpan(page, 512);
            if (p[496] != 0x81 || p[497] != 0x81 || p[491] != 0 || NdbChecksums.Crc32(p[..496]) != BinaryPrimitives.ReadUInt32LittleEndian(p[500..]))
            {
                continue;
            }

            for (int i = 0; i < p[488]; i++)
            {
                Span<byte> entry = p.Slice(i * 32, 32);
                uint nid = BinaryPrimitives.ReadUInt32LittleEndian(entry);
                if (wanted.Contains(nid))
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], from.Data.Value);
                    BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], from.Sub.Value);
                    done.Add(nid);
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(p[500..], NdbChecksums.Crc32(p[..496]));
        }

        Assert.Equal(wanted.Count, done.Count);
        File.WriteAllBytes(path, file);
    }

    // Messages that all have the eight 1 MiB attachments of the first.
    private string SharingStore(int messages)
    {
        string path = Path.Combine(_dir, "shared.pst");
        var ids = new List<Nid>();
        using (PstBuilder b = PstBuilder.Create(path))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            MapiMessage first = PstBuilderTests.Message("shared", recipients: 1);
            for (int i = 0; i < 8; i++)
            {
                var a = new MapiAttachment(first);
                a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachMethod, MapiType.Integer32), [1, 0, 0, 0]));
                a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), new byte[1 << 20]));
                first.AddAttachment(a);
            }

            ids.Add(inbox.AddMessage(first));
            for (int i = 1; i < messages; i++)
            {
                ids.Add(inbox.AddMessage(PstBuilderTests.Message("m" + i)));
            }

            b.Complete();
        }

        Share(path, ids[0], ids[1..]);
        return path;
    }

    private static long DataBytes(PstMessage m) => m.Attachments.Sum(a => a.Properties.Get(MapiPid.AttachDataBinary)!.GetByteLength());

    private const long WalkFloor = 1L << 30;

    [Fact]
    public void TheMessagesOfOneWalkLoadSoManyBytesTogether()
    {
        using PstStore s = Open(SharingStore(150));
        int messages = 0;
        long bytes = 0;
        foreach (PstMessage m in s.EnumerateMessages(cancellationToken: Ct))
        {
            messages++;
            bytes += DataBytes(m);
            Assert.Equal("shared", m.Subject);
        }

        // 1,200 MiB are listed; the file holds 8.
        Assert.Equal(150, messages);
        Assert.InRange(bytes, WalkFloor / 2, WalkFloor);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached && d.Detail.Contains("one walk", StringComparison.Ordinal));

        // The next walk has its own allowance.
        Assert.Equal(8L << 20, DataBytes(s.EnumerateMessages(cancellationToken: Ct).First()));
    }

    [Fact]
    public void MessagesOpenedByIdCountAgainstTheStoreOnce()
    {
        using PstStore s = Open(SharingStore(150));
        List<Nid> ids = [.. s.EnumerateFolders(Ct).Single(f => f.Name == "Inbox").EnumerateMessageIds(cancellationToken: Ct)];

        // One message opened again and again is one message.
        for (int i = 0; i < 40; i++)
        {
            Assert.True(s.TryOpenMessage(ids[0], out PstMessage? again));
            Assert.Equal(8L << 20, DataBytes(again!));
        }

        Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);

        long bytes = ids.Sum(id => s.TryOpenMessage(id, out PstMessage? m) ? DataBytes(m!) : 0);
        Assert.InRange(bytes, WalkFloor / 2, WalkFloor);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);

        // Coming back to a message starts the count again: a store held open is not used up.
        Assert.True(s.TryOpenMessage(ids[0], out PstMessage? back));
        Assert.Equal(8L << 20, DataBytes(back!));
    }

    [Fact]
    public void AFolderListedAgainLoadsAsBefore()
    {
        using PstStore s = Open(SharingStore(10));
        PstFolder inbox = s.EnumerateFolders(Ct).Single(f => f.Name == "Inbox");
        for (int pass = 0; pass < 3; pass++)
        {
            Assert.Equal(80L << 20, inbox.EnumerateMessages(cancellationToken: Ct).Sum(DataBytes));
        }

        Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    // Copies of one message, each a node of its own over the same blocks, as copying within a store makes them.
    private string Copies(int count, MapiMessage original)
    {
        string path = Path.Combine(_dir, "copies.pst");
        var ids = new List<Nid>();
        using (PstBuilder b = PstBuilder.Create(path))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            ids.Add(inbox.AddMessage(original));
            for (int i = 1; i < count; i++)
            {
                ids.Add(inbox.AddMessage(PstBuilderTests.Message("m" + i)));
            }

            b.Complete();
        }

        Share(path, ids[0], ids[1..]);
        return path;
    }

    private async Task ReadsOpensAndConvertsWhole(string path, int copies, int recipients, long attachmentBytes)
    {
        using (PstStore s = Open(path))
        {
            PstWalkCounts counts = s.ReadEverything(Ct);
            Assert.Equal((copies, copies * recipients), (counts.Messages, counts.Recipients));
            Assert.Equal(copies * attachmentBytes, s.EnumerateMessages(cancellationToken: Ct).Sum(DataBytes));
            Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        }

        using (PstStore s = Open(path))
        {
            List<Nid> ids = [.. s.EnumerateFolders(Ct).Single(f => f.Name == "Inbox").EnumerateMessageIds(cancellationToken: Ct)];
            Assert.Equal(copies, ids.Count);
            foreach (Nid id in ids)
            {
                Assert.True(s.TryOpenMessage(id, out PstMessage? m));
                Assert.Equal((recipients, attachmentBytes), (m!.Recipients.Count, DataBytes(m)));
            }

            Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        }

        var report = await Mail.ConvertAsync(path, ConvertFormat.Mbox, Path.Combine(_dir, "mbox"), cancellationToken: Ct);
        Assert.Equal(copies, report.ItemsWritten);
        Assert.DoesNotContain(report.Losses, l => l.Code is "SourceLimit" or "AttachmentIncomplete" or "AttachmentWithoutData");
    }

    [Fact]
    public async Task ALargeAttachmentSharedByManyMessagesComesThroughWhole()
    {
        const int Size = 15 << 20;
        MapiMessage m = PstBuilderTests.Message("big", recipients: 1);
        var a = new MapiAttachment(m);
        a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachMethod, MapiType.Integer32), [1, 0, 0, 0]));
        a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), new byte[Size]));
        m.AddAttachment(a);

        await ReadsOpensAndConvertsWhole(Copies(40, m), 40, 1, Size);
    }

    [Fact]
    public async Task AMessageToManyRecipientsSharedByManyMessagesComesThroughWhole() =>
        await ReadsOpensAndConvertsWhole(Copies(50, PstBuilderTests.Message("all", recipients: 2000)), 50, 2000, 0);

    [Fact]
    public void ObjectsOfSharedCopiesAreBoundedMoreTightlyThanTheirValues()
    {
        using PstStore s = Open(Copies(200, PstBuilderTests.Message("all", recipients: 2000)));
        Assert.InRange(s.EnumerateMessages(cancellationToken: Ct).Sum(m => m.Recipients.Count), 100_000, 262_144);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void FoldersSharingOneLargeHeapAreNotAllReadInFull()
    {
        const int Folders = 100;
        string path = Path.Combine(_dir, "folders.pst");
        var folders = new List<Nid>();
        Nid large;
        using (PstBuilder b = PstBuilder.Create(path))
        {
            for (int i = 0; i < Folders; i++)
            {
                folders.Add(b.IpmSubtree.CreateFolder("f" + i).Nid);
            }

            MapiMessage m = PstBuilderTests.Message("large", recipients: 0);
            for (ushort id = 0x6600; id < 0x6600 + 320; id++)
            {
                m.Properties.Add(MapiProperty.Create(new MapiTag(id, MapiType.Binary), new byte[3000]));
            }

            large = b.IpmSubtree.CreateFolder("Inbox").AddMessage(m);
            b.Complete();
        }

        Share(path, large, folders);
        using PstStore s = Open(path);
        List<PstFolder> read = [.. s.EnumerateFolders(Ct).Where(f => folders.Contains(f.Nid))];
        Assert.Equal(Folders, read.Count);
        int full = read.Count(f => f.Properties.Count > 100);
        Assert.InRange(full, 1, 40);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);

        // The same folders are read the same way again.
        Assert.Equal(full, s.EnumerateFolders(Ct).Count(f => folders.Contains(f.Nid) && f.Properties.Count > 100));
    }

    [Fact]
    public async Task FolderNamesTooLongForTheFileSystemAreShortened()
    {
        string path = Path.Combine(_dir, "names.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            PstFolderWriter f = b.IpmSubtree.CreateFolder(new string('\u6F22', 200));
            for (int i = 0; i < 60; i++)
            {
                f = f.CreateFolder(new string('a', 90) + i);
            }

            f.AddMessage(PstBuilderTests.Message("deep"));
            b.IpmSubtree.CreateFolder(new string('b', 30_000)).AddMessage(PstBuilderTests.Message("long"));
            b.Complete();
        }

        foreach (ConvertFormat format in new[] { ConvertFormat.Mbox, ConvertFormat.Maildir, ConvertFormat.AppleMail, ConvertFormat.Eml })
        {
            var report = await Mail.ConvertAsync(path, format, Path.Combine(_dir, format.ToString()), cancellationToken: Ct);
            Assert.Equal(2, report.ItemsWritten);
        }
    }
}
