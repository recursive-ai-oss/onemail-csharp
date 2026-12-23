using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Recovery;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Stores whose messages and folders list the same blocks many times over.</summary>
public sealed class PstExpansionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstexp-" + Guid.NewGuid().ToString("N"));

    public PstExpansionTests() => Directory.CreateDirectory(_dir);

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

    // A message holding the same inner message several times at each level, stored once per level.
    private static FxMessage Fan(int depth, int width)
    {
        var m = new FxMessage { Subject = "leaf" };
        for (int level = 0; level < depth; level++)
        {
            var a = new FxAttachment { Embedded = m };
            m = new FxMessage { Subject = "level " + level, Attachments = [.. Enumerable.Repeat(a, width)] };
        }

        return m;
    }

    private string Store(string name, params FxFolder[] folders)
    {
        var root = new FxFolder { Children = [new FxFolder { Name = "Top of Outlook data file", Children = [.. folders] }] };
        File.WriteAllBytes(P(name), new PstFixtureBuilder(RecursiveAI.OneMail.Pst.Ndb.NdbFormat.Unicode).Build(root).Bytes);
        return P(name);
    }

    private static PstStore Open(string path, PstReaderOptions? options = null)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _, options));
        return s!;
    }

    [Fact]
    public void EmbeddedMessagesThatMultiplyAreOpenedUpToTheLimit()
    {
        var inbox = new FxFolder { Name = "Inbox", Messages = [Fan(3, 10)] };
        string path = Store("fan.pst", inbox);

        using PstStore s = Open(path, new PstReaderOptions { MaxEmbeddedMessages = 100 });
        PstWalkCounts counts = s.ReadEverything(Ct);
        Assert.InRange(counts.EmbeddedMessages, 1, 100);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        var item = new MapiMailItem(s.EnumerateMessages(cancellationToken: Ct).Single(), new MailProvenance(MailFormat.Pst, null, null, -1, -1, 0));
        Assert.Contains(item.Defects, d => d.Code == nameof(MapiDefectKind.LimitReached));
    }

    [Fact]
    public void EmbeddedMessagesUnderTheLimitAreAllOpened()
    {
        using PstStore s = Open(Store("chain.pst", new FxFolder { Name = "Inbox", Messages = [Fan(3, 4)] }));
        Assert.Equal(4 + 16 + 64, s.ReadEverything(Ct).EmbeddedMessages);
        Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void ValuesOverTheLoadLimitAreLeftOutAndReported()
    {
        using (PstBuilder b = PstBuilder.Create(P("big.pst")))
        {
            b.IpmSubtree.CreateFolder("Inbox").AddMessage(PstBuilderTests.Message("big", attachments: 6));
            b.Complete();
        }

        using PstStore s = Open(P("big.pst"), new PstReaderOptions { MaxExpandedBytes = 50_000 });
        PstMessage m = s.EnumerateMessages(cancellationToken: Ct).Single();
        Assert.Equal("big", m.Subject);
        Assert.InRange(m.Attachments.Count(a => a.Properties.Get(MapiPid.AttachDataBinary)!.GetByteLength() > 0), 1, 2);
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public async Task AMessageListedByManyFoldersIsReturnedOnceByWalksOfTheStore()
    {
        var messages = Enumerable.Range(0, 5).Select(i => new FxMessage { Subject = "m" + i }).ToList();
        var folders = new[] { new FxFolder { Name = "a", Messages = messages }, new FxFolder { Name = "b" }, new FxFolder { Name = "c" } };
        string path = P("shared.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            foreach (FxFolder f in folders)
            {
                PstFolderWriter w = b.IpmSubtree.CreateFolder(f.Name);
                foreach (FxMessage m in f.Messages)
                {
                    w.AddMessage(PstBuilderTests.Message(m.Subject!));
                }
            }

            b.Complete();
        }

        // The second and third folders' contents tables are pointed at the first one's blocks.
        PstDamage.ShareContentsTable(path, "a", ["b", "c"]);

        using (PstStore s = Open(path))
        {
            Assert.Equal(5, s.EnumerateMessages(cancellationToken: Ct).Count());
            Assert.Equal(5, s.ReadEverything(Ct).Messages);
            Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.DuplicateListing);
            foreach (PstFolder f in s.EnumerateFolders(Ct).Where(f => f.Name is "a" or "b" or "c"))
            {
                Assert.Equal(5, f.EnumerateMessages(cancellationToken: Ct).Count());
            }
        }

        using MailContainer c = Mail.Open(path);
        Assert.Equal(5, c.Enumerate().Count());
        StoreConversionReport report = await Mail.ConvertAsync(path, ConvertFormat.Mbox, P("mbox"), cancellationToken: Ct);
        Assert.NotNull(report);
    }

    [Fact]
    public void OneMessageFarLargerThanItsCompressedStoreIsReadAndRepairedInFull()
    {
        const int Count = 70;
        var attachments = Enumerable.Range(0, Count).Select(i =>
        {
            byte[] data = new byte[1 << 20];
            new Random(i).NextBytes(data.AsSpan(0, 32 << 10));
            return new FxAttachment { Data = data };
        }).ToList();
        var inbox = new FxFolder { Name = "Inbox", Messages = [new FxMessage { Subject = "large", Attachments = attachments }] };
        var root = new FxFolder { Children = [new FxFolder { Name = "Top of Outlook data file", Children = [inbox] }] };
        File.WriteAllBytes(P("large.ost"), new PstFixtureBuilder(RecursiveAI.OneMail.Pst.Ndb.NdbFormat.Unicode4K).Build(root, compress: true).Bytes);
        // The message is larger than the floor of 64 MiB, and about thirty times the file.
        Assert.InRange(new FileInfo(P("large.ost")).Length, 1 << 20, 8 << 20);

        using (PstStore s = Open(P("large.ost")))
        {
            Assert.Equal(Count, s.EnumerateMessages(cancellationToken: Ct).Single().Attachments.Count(a => a.Properties.Get(MapiPid.AttachDataBinary) is not null));
            Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
        }

        Assert.True(PstRecovery.TryOpen(P("large.ost"), out PstRecovery? r, cancellationToken: Ct));
        using (r)
        {
            Assert.Equal(1, r!.RepairTo(P("repaired.pst"), null, Ct).Written);
            Assert.DoesNotContain(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
        }

        Assert.InRange(new FileInfo(P("repaired.pst")).Length, (long)Count << 20, long.MaxValue);
    }

    // Counts the reads made of the file.
    private sealed class CountingSource(byte[] bytes) : IRandomAccessSource
    {
        private readonly MemorySource _inner = new(bytes);

        public int Reads { get; private set; }

        public long Length => _inner.Length;

        public bool SupportsSyncRead => true;

        public int Read(long offset, Span<byte> destination)
        {
            Reads++;
            return _inner.Read(offset, destination);
        }

        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => new(Read(offset, destination.Span));

        public void Dispose() => _inner.Dispose();
    }

    private int ReadsToLoad(int attachmentBytes)
    {
        var attachments = Enumerable.Range(0, 20).Select(_ => new FxAttachment { Data = new byte[attachmentBytes] }).ToList();
        var inbox = new FxFolder { Name = "Inbox", Messages = [new FxMessage { Subject = "s", Attachments = attachments }] };
        var source = new CountingSource(File.ReadAllBytes(Store("load" + attachmentBytes + ".pst", inbox)));
        Assert.True(PstStore.TryOpen(source, leaveOpen: false, out PstStore? s, out _));
        using (s)
        {
            PstMessage m = s!.EnumerateMessages(cancellationToken: Ct).Single();
            Assert.Equal(20, m.Attachments.Count);
            return source.Reads;
        }
    }

    [Fact]
    public void LoadingAMessageDoesNotListTheDataOfItsValues()
    {
        // One block of data each, against a tree of twelve blocks each: the same number of reads, since no tree is opened.
        Assert.Equal(ReadsToLoad(6_000), ReadsToLoad(90_000));
    }

    [Fact]
    public void ARowNamingNoNodeDoesNotMakeEveryFolderReadTheSharedTableAgain()
    {
        string path = P("missing.pst");
        uint first = 0;
        using (PstBuilder b = PstBuilder.Create(path))
        {
            foreach (string name in new[] { "a", "b", "c" })
            {
                PstFolderWriter w = b.IpmSubtree.CreateFolder(name);
                for (int i = 0; i < 5; i++)
                {
                    Nid id = w.AddMessage(PstBuilderTests.Message(name + i));
                    first = first == 0 ? id.Value : first;
                }
            }

            b.Complete();
        }

        PstDamage.ShareContentsTable(path, "a", ["b", "c"]);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.Equal(1, PstDamage.RemoveFromTrees(f, [first], [], keepStalePages: false));
        }

        using PstStore s = Open(path);
        Assert.Equal(4, s.EnumerateMessages(cancellationToken: Ct).Count());

        // The row is followed to its missing node once; the other folders only note that the table has such a row.
        Assert.Single(s.Defects, d => d.Detail.Contains("is not in the node tree", StringComparison.Ordinal));
        Assert.Equal(2, s.Defects.Count(d => d.Detail.Contains("shared with an earlier folder", StringComparison.Ordinal)));
    }
}
