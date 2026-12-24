using System.Buffers.Binary;
using System.Text.Json;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Pst.Recovery;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>A recovered item tagged <c>Live</c> is whole: whatever is cut, missing or written over makes it less than that, and is said.</summary>
public sealed class PstRecoveryWholeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstwhole-" + Guid.NewGuid().ToString("N"));

    public PstRecoveryWholeTests() => Directory.CreateDirectory(_dir);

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

    private static readonly string LongBody = new('b', 30_000);

    private string Build()
    {
        string path = P("s.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            inbox.AddMessage(PstBuilderTests.Message("whole"));
            inbox.AddMessage(PstBuilderTests.Message("target", recipients: 3, attachments: 3, body: LongBody));
            b.Complete();
        }

        return path;
    }

    private static List<PstRecoveredItem> Items(string path, PstRecoveryOptions? options = null, Action<PstRecovery, List<PstRecoveredItem>>? then = null)
    {
        Assert.True(PstRecovery.TryOpen(path, out PstRecovery? r, options, Ct));
        using (r)
        {
            List<PstRecoveredItem> items = r!.EnumerateItems(Ct).ToList();
            then?.Invoke(r, items);
            return items;
        }
    }

    private static PstRecoveredItem Target(List<PstRecoveredItem> items) => Assert.Single(items, i => i.Message.Nid != default && i.Message.Subject == "target");

    private static void AssertCut(string path, PstRecoveryOptions? options = null, PstRecoveryDefectKind? kind = null) => Items(path, options, (_, items) =>
    {
        PstRecoveredItem t = Target(items);
        Assert.Equal(RecoveryStatus.Partial, t.Provenance.Status);
        if (kind is { } k)
        {
            Assert.Contains(t.Provenance.Defects, d => d.Code == k.ToString());
        }

        Assert.Equal(RecoveryStatus.Live, Assert.Single(items, i => i.Message.Subject == "whole").Provenance.Status);
    });

    [Fact]
    public void AnUndamagedStoreIsAllLiveWithNoDefects() => Items(Build(), null, (r, items) =>
    {
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(RecoveryStatus.Live, i.Provenance.Status));
        Assert.All(items, i => Assert.Empty(i.Provenance.Defects));
        Assert.Empty(r.Defects);
    });

    [Theory]
    [InlineData("recipients")]
    [InlineData("attachments")]
    [InlineData("values")]
    public void AnItemAReaderLimitCutIsPartial(string limit)
    {
        PstReaderOptions reader = limit switch
        {
            "recipients" => new PstReaderOptions { MaxRecipients = 2 },
            "attachments" => new PstReaderOptions { MaxAttachments = 2 },
            _ => new PstReaderOptions { Ltp = new LtpOptions { MaxValueBytes = 25_000 } },
        };
        AssertCut(Build(), new PstRecoveryOptions { Reader = reader }, PstRecoveryDefectKind.LimitReached);
    }

    [Fact]
    public void AnItemOverTheBlockLimitIsPartial() => Items(Build(), new PstRecoveryOptions { MaxBlocksPerItem = 1 }, (_, items) =>
    {
        PstRecoveredItem t = Target(items);
        Assert.Equal(RecoveryStatus.Partial, t.Provenance.Status);
        Assert.Contains(t.Provenance.Defects, d => d.Code == nameof(PstRecoveryDefectKind.LimitReached));
    });

    private static (NodeEntry Node, Bid BodyData) Locate(string path)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using (s)
        {
            Nid nid = s!.EnumerateMessages(PstMessageSet.Normal, Ct).First(m => m.Subject == "target").Nid;
            NdbFile f = s.Database;
            Assert.True(f.Nodes.TryGet(nid, out NodeEntry e));
            SubnodeTree subs = f.OpenSubnodes(e.Sub)!;
            Bid body = subs.Entries.Select(x => x.Data).First(d =>
            {
                using NdbDataTree? t = f.OpenDataTree(d);
                return t is { Length: 60_000 };
            });
            return (e, body);
        }
    }

    private static BlockEntry Block(string path, Bid bid)
    {
        Assert.True(NdbFile.TryOpen(path, out NdbFile? f, out _));
        using (f)
        {
            Assert.True(f!.Blocks.TryGet(bid, out BlockEntry e));
            return e;
        }
    }

    // Changes the data of an internal (never encoded) block and gives it the checksum of what it then holds.
    private static void Rewrite(string path, Bid bid, Action<byte[]> change)
    {
        BlockEntry e = Block(path, bid);
        using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var block = new byte[(e.Size + 16 + 63) / 64 * 64];
        f.Position = (long)e.Block.Ib;
        f.ReadExactly(block);
        byte[] data = block[..e.Size];
        change(data);
        data.CopyTo(block, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(block.Length - 12), NdbChecksums.Crc32(data));
        f.Position = (long)e.Block.Ib;
        f.Write(block);
    }

    [Fact]
    public void ASubnodeIndexThatNamesItselfMakesTheItemPartial()
    {
        string path = Build();
        (NodeEntry node, _) = Locate(path);
        Rewrite(path, node.Sub, d =>
        {
            d[0] = 2;
            d[1] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(8), 0x671);
            BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(16), node.Sub.Value);
        });
        Items(path, null, (_, items) =>
        {
            // The subject may be all that is left of it.
            PstRecoveredItem t = Target(items);
            Assert.Equal(RecoveryStatus.Partial, t.Provenance.Status);
        });
    }

    private void AssertRepairLeavesTheBodyOut(string path)
    {
        string repaired = P("repaired.pst"), report = P("repaired.json");
        Assert.True(PstRecovery.TryOpen(path, out PstRecovery? r, null, Ct));
        using (r)
        {
            Assert.Equal(2, r!.RepairTo(repaired, report, Ct).Written);
        }

        using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(report));
        Assert.Contains(
            json.RootElement.GetProperty("items").EnumerateArray(),
            i => i.TryGetProperty("droppedProperties", out JsonElement d) && d.ToString().Contains("0x1000", StringComparison.Ordinal));
        Assert.True(PstStore.TryOpen(repaired, out PstStore? s, out _));
        using (s)
        {
            PstMessage m = s!.EnumerateMessages(PstMessageSet.Normal, Ct).First(x => x.Subject == "target");
            Assert.Null(m.Body);
        }
    }

    [Fact]
    public void BytesWrittenOverABlockNeverReachAValue()
    {
        string path = Build();
        (_, Bid body) = Locate(path);
        Bid leaf;
        Assert.True(NdbFile.TryOpen(path, out NdbFile? file, out _));
        using (file)
        {
            using NdbDataTree tree = file!.OpenDataTree(body)!;
            leaf = tree.GetLeaf(1).Bid;
        }

        BlockEntry e = Block(path, leaf);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            f.Position = (long)e.Block.Ib;
            f.Write("NEWER-DATA NEWER-DATA NEWER-DATA"u8);
        }

        Items(path, null, (_, items) =>
        {
            PstRecoveredItem t = Target(items);
            Assert.Equal(RecoveryStatus.Partial, t.Provenance.Status);
            Assert.NotEmpty(t.Provenance.Lost);

            // Only what came before the damaged block is left, all of it the original.
            string text = t.Message.Body ?? string.Empty;
            Assert.True(text.Length < LongBody.Length);
            Assert.All(text, c => Assert.Equal('b', c));
        });
        AssertRepairLeavesTheBodyOut(path);
    }

    [Fact]
    public void AValueWithABlockNoLongerListedIsLeftOutOfTheRepairAndSaid()
    {
        string path = Build();
        (_, Bid body) = Locate(path);
        Rewrite(path, body, d => BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(16), 0x7FFFF0));
        AssertCut(path);
        AssertRepairLeavesTheBodyOut(path);
    }

    [Fact]
    public void AScanFindsABlockThatEndsInTheLastPartialUnit()
    {
        string path = Build();
        List<NdbScanItem> blocks;
        Assert.True(NdbFile.TryOpen(path, out NdbFile? file, out _));
        using (file)
        {
            blocks = file!.Scan(null, Ct).Where(i => i.Kind == NdbScanKind.Block).ToList();
        }

        NdbScanItem last = blocks.Last(b => (b.Ib + b.Size) % 512 != 0);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            f.SetLength(last.Ib + last.Size);
        }

        Assert.True(NdbFile.TryOpen(path, out file, out _));
        using (file)
        {
            Assert.Contains(file!.Scan(null, Ct), i => i.Ib == last.Ib && i.Bid == last.Bid);
        }
    }

    private string BuildShort()
    {
        string path = P("short.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            inbox.AddMessage(PstBuilderTests.Message("whole"));
            inbox.AddMessage(PstBuilderTests.Message("target", recipients: 2, attachments: 1, body: "short body"));
            b.Complete();
        }

        return path;
    }

    // The blocks of the short message that hold structure: its properties, its subnode index and the tables below it.
    private static BlockEntry StructureBlock(string path, string which)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using (s)
        {
            Nid nid = s!.EnumerateMessages(PstMessageSet.Normal, Ct).First(m => m.Subject == "target").Nid;
            NdbFile f = s.Database;
            Assert.True(f.Nodes.TryGet(nid, out NodeEntry e));
            Bid bid = which switch
            {
                "properties" => e.Data,
                "subnodes" => e.Sub,
                _ => f.OpenSubnodes(e.Sub)!.Entries.First(x => x.Nid.Value == 0x692).Data,   // the recipient table
            };
            Assert.True(f.Blocks.TryGet(bid, out BlockEntry block));
            return block;
        }
    }

    // Where in a block the damage goes: its data, or a field of its trailer (cb, wSig, dwCRC, bid).
    private static int Position(BlockEntry e, string at)
    {
        int trailer = ((e.Size + 16 + 63) / 64 * 64) - 16;
        return at switch
        {
            "middle" => e.Size / 2,
            "end" => e.Size - 1,
            "cb" => trailer,
            "sig" => trailer + 2,
            "crc" => trailer + 4,
            "bid" => trailer + 9,
            "bid-high" => trailer + 12,
            _ => trailer,
        };
    }

    public static TheoryData<string, string, bool> Damage()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (string which in new[] { "properties", "subnodes", "recipients" })
        {
            foreach (string at in new[] { "middle", "end", "cb", "sig", "crc", "bid", "bid-high", "trailer" })
            {
                data.Add(which, at, false);
            }

            data.Add(which, "trailer", true);
        }

        data.Add("properties", "middle", true);
        return data;
    }

    [Theory]
    [MemberData(nameof(Damage))]
    public void ADamagedStructureBlockLeavesTheMessageReturnedAndPartial(string which, string at, bool overwrite)
    {
        string path = BuildShort();
        BlockEntry e = StructureBlock(path, which);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            f.Position = (long)e.Block.Ib + Position(e, at);
            var bytes = new byte[overwrite ? (at == "trailer" ? 16 : 4) : 1];
            f.ReadExactly(bytes);
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= (byte)(overwrite ? 0xA5 : 0x04);
            }

            f.Position -= bytes.Length;
            f.Write(bytes);
        }

        foreach (bool forensic in new[] { false, true })
        {
            Items(path, new PstRecoveryOptions { Forensic = forensic }, (_, items) =>
            {
                Assert.Equal(2, items.Count(i => i.Provenance.Status != RecoveryStatus.FreeSpace && i.Provenance.Status != RecoveryStatus.Orphaned));
                PstRecoveredItem t = items.First(i => i.Provenance.Status == RecoveryStatus.Partial);
                Assert.NotEmpty(t.Provenance.Lost);
                Assert.Contains(t.Provenance.Defects, d => d.Code == nameof(PstRecoveryDefectKind.BlockDamaged));
            });
        }

        RepairsBoth(path);
    }

    private void RepairsBoth(string path)
    {
        Assert.True(PstRecovery.TryOpen(path, out PstRecovery? r, null, Ct));
        using (r)
        {
            PstRepairSummary s = r!.RepairTo(P("repaired-" + Guid.NewGuid().ToString("N") + ".pst"), P("repaired.json"), Ct);
            Assert.Equal((2, 0), (s.Written, s.Failed));
        }
    }

    [Fact]
    public void AnotherBlocksBytesAreNeverUsed()
    {
        string path = BuildShort();
        BlockEntry target = StructureBlock(path, "properties");
        BlockEntry other;
        Assert.True(PstStore.TryOpen(path, out PstStore? s, out _));
        using (s)
        {
            Nid nid = s!.EnumerateMessages(PstMessageSet.Normal, Ct).First(m => m.Subject == "whole").Nid;
            Assert.True(s.Database.Nodes.TryGet(nid, out NodeEntry e));
            Assert.True(s.Database.Blocks.TryGet(e.Data, out other));
        }

        // A whole, sound block of the other message, written where the target's properties were.
        int size = (target.Size + 16 + 63) / 64 * 64;
        Assert.Equal(size, (other.Size + 16 + 63) / 64 * 64);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            var block = new byte[size];
            f.Position = (long)other.Block.Ib;
            f.ReadExactly(block);
            f.Position = (long)target.Block.Ib;
            f.Write(block);
        }

        Items(path, null, (r, items) =>
        {
            Assert.Equal("whole", Assert.Single(items).Message.Subject);
            Assert.Contains(r.Defects, d => d.Kind == PstRecoveryDefectKind.NodeUnreadable);
        });
    }

    [Fact]
    public void AStoreWithBadChecksumsThroughoutGivesEveryItemAsPartial()
    {
        string path = BuildShort();
        List<NdbScanItem> blocks;
        Assert.True(NdbFile.TryOpen(path, out NdbFile? file, out _));
        using (file)
        {
            blocks = file!.Scan(null, Ct).Where(i => i.Kind == NdbScanKind.Block).ToList();
        }

        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            foreach (NdbScanItem b in blocks)
            {
                f.Position = b.Ib + b.Size - 12;
                int crc = f.ReadByte();
                f.Position--;
                f.WriteByte((byte)(crc ^ 0xFF));
            }
        }

        foreach (bool forensic in new[] { false, true })
        {
            Items(path, new PstRecoveryOptions { Forensic = forensic }, (_, items) =>
            {
                Assert.Equal(["target", "whole"], items.Where(i => i.Provenance.Status == RecoveryStatus.Partial).Select(i => i.Message.Subject).Order());
                Assert.DoesNotContain(items, i => i.Provenance.Status == RecoveryStatus.Live);
            });
        }

        RepairsBoth(path);
    }
}
