using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>
/// Editing a damaged or malformed store: the edit works and leaves everything else as it was, or it is refused and the file is not touched.
/// </summary>
public sealed class PstDamagedEditTests
{
    private static readonly DateTimeOffset Stamp = new(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private const NdbOpenRisks Everything = NdbOpenRisks.HeaderChecksum | NdbOpenRisks.AllocationMaps | NdbOpenRisks.DensityList | NdbOpenRisks.Damage;

    private sealed record Store(byte[] File, Nid Inbox, Nid Other, Nid Third, Nid Child, Nid[] Items, Nid[] OtherItems, Nid[] ChildItems);

    private static readonly Lazy<Store> Pristine = new(BuildStore);

    private static MapiMessage Message(string subject, int attachments = 0, int body = 300)
    {
        MapiMessage m = PstBuilderTests.Message(subject, 2, attachments, new string('b', body) + subject);
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x8000, MapiType.Integer32), BitConverter.GetBytes(body), new MapiNamedProperty(MapiPropertySets.Common, 0x8510u)));
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x8001, MapiType.Integer32), [2, 0, 0, 0], new MapiNamedProperty(MapiPropertySets.PublicStrings, "x-kept")));
        return m;
    }

    private static Store BuildStore()
    {
        using var ms = new MemoryStream();
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true, new PstBuilderOptions { Timestamp = Stamp, Encryption = NdbEncryption.None, StoreId = Guid.Parse("11111111-2222-3333-4444-555555555555") }))
        {
            PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
            for (int i = 0; i < 6; i++)
            {
                inbox.AddMessage(Message("inbox " + i, attachments: i % 3 == 0 ? 1 : 0, body: i == 1 ? 40_000 : 300 + i));
            }

            PstFolderWriter child = inbox.CreateFolder("Child");
            child.AddMessage(Message("child 0"));
            PstFolderWriter other = b.IpmSubtree.CreateFolder("Other");
            PstFolderWriter third = b.IpmSubtree.CreateFolder("Third");
            for (int i = 0; i < 3; i++)
            {
                other.AddMessage(Message("other " + i, attachments: 1));
                third.AddMessage(Message("third " + i));
            }

            b.Complete();
        }

        byte[] file = ms.ToArray();
        using var read = new MemoryStream(file);
        Assert.True(PstStore.TryOpen(read, true, out PstStore? s, out _));
        using PstStore store = s!;
        List<PstFolder> folders = store.EnumerateFolders().ToList();
        PstFolder F(string name) => folders.Single(f => f.Name == name);
        return new Store(file, F("Inbox").Nid, F("Other").Nid, F("Third").Nid, F("Child").Nid,
            [.. F("Inbox").EnumerateMessageIds()], [.. F("Other").EnumerateMessageIds()], [.. F("Child").EnumerateMessageIds()]);
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------------------------------

    private static Nid Table(Nid folder, NidType type) => PstWritableStore.TableNid(folder, type);

    private static BlockEntry DataOf(byte[] f, Nid nid) => PstSurgery.Block(f, PstSurgery.Node(f, nid).Data);

    private static void AddRow(byte[] f, Nid table, uint rowId, uint newId, uint? newIndex = null)
    {
        // The row index record is (dwRowID, dwRowIndex); the matrix row starts with the same dwRowID.
        using var ms = new MemoryStream(f.ToArray());
        uint index;
        Assert.True(NdbFile.TryOpen(ms, true, out NdbFile? file, out _));
        using (file)
        {
            Assert.True(RecursiveAI.OneMail.Pst.Ltp.TableContext.TryOpen(file!, table, out var t, out _));
            Assert.True(t!.TryFindRow(rowId, out index));
            t.Dispose();
        }

        NodeEntry node = PstSurgery.Node(f, table);
        (Bid bid, int at) = PstSurgery.Locate(f, node.Data, PstSurgery.Pair(rowId, index));
        PstSurgery.PatchBlock(f, bid, (d, _) => PstSurgery.Pair(newId, newIndex ?? index).CopyTo(d, at));
    }

    private static IEnumerable<(string Name, Action<byte[], Store> Change)> Fixtures()
    {
        yield return ("pristine", (_, _) => { });

        // Allocation maps, density list, header.
        yield return ("map: a used block marked free", (f, s) =>
        {
            BlockEntry b = DataOf(f, s.OtherItems[0]);
            PstSurgery.Mark(f, (long)b.Block.Ib, PstSurgery.Total(b.Size), used: false);
        });
        yield return ("map: free space marked used", (f, _) => PstSurgery.Mark(f, 0x4400 + (3000 * 64), 64 * 100, used: true));
        yield return ("map: its own pages marked free", (f, _) => PstSurgery.Mark(f, 0x4400, 1024, used: false));
        yield return ("map: bad checksum", (f, _) => f[0x4400 + 500] ^= 1);
        yield return ("header: wrong free count", (f, _) => PstSurgery.PatchHeader(f, h => h[200] ^= 0x40));
        yield return ("header: fAMapValid 0", (f, _) => PstSurgery.PatchHeader(f, h => h[248] = 0));
        yield return ("header: fAMapValid 1", (f, _) => PstSurgery.PatchHeader(f, h => h[248] = 1));
        yield return ("header: fAMapValid 7", (f, _) => PstSurgery.PatchHeader(f, h => h[248] = 7));
        yield return ("header: ibFileEof short", (f, _) => PstSurgery.PatchHeader(f, h => BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(184), f.Length / 2)));
        yield return ("header: ibFileEof past the end", (f, _) => PstSurgery.PatchHeader(f, h => BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(184), 1L << 40)));
        yield return ("header: ibAMapLast past the end", (f, _) => PstSurgery.PatchHeader(f, h => BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(192), 1L << 40)));
        yield return ("header: wrong bSentinel", (f, _) => PstSurgery.PatchHeader(f, h => h[512] = 0x7F));
        yield return ("header: next BIDs behind", (f, _) => PstSurgery.PatchHeader(f, h =>
        {
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), 1);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(516), 4);
        }));
        yield return ("header: next BID near the end", (f, _) => PstSurgery.PatchHeader(f, h => BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(516), ulong.MaxValue - 7)));
        yield return ("header: NID counters behind", (f, _) => PstSurgery.PatchHeader(f, h => h.AsSpan(44, 128).Clear()));
        yield return ("header: NID counters at the last index", (f, _) => PstSurgery.PatchHeader(f, h =>
        {
            for (int i = 0; i < 32; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(44 + (i * 4)), (1u << 27) - 1);
            }
        }));
        yield return ("header: NID counters all ones", (f, _) => PstSurgery.PatchHeader(f, h => h.AsSpan(44, 128).Fill(0xFF)));
        yield return ("density: full ranges listed with room", (f, _) =>
        {
            f[0x4201] = 3;
            for (int i = 0; i < 3; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(0x4208 + (i * 4)), (uint)(i % 2) | (4000u << 20));
            }

            PstSurgery.Seal(f, 0x4200);
        });
        yield return ("density: bad checksum", (f, _) => f[0x4200 + 500] ^= 1);
        yield return ("file: tail past ibFileEof", (f, _) => { });

        // Sharing and reference counts.
        yield return ("refs: contents table shared, counts too low", (f, s) =>
        {
            NodeEntry n = PstSurgery.Node(f, Table(s.Other, NidType.ContentsTable));
            PstSurgery.SetNode(f, Table(s.Third, NidType.ContentsTable), n.Data.Value, n.Sub.Value);
        });
        yield return ("refs: contents table shared, counts right", (f, s) =>
        {
            NodeEntry n = PstSurgery.Node(f, Table(s.Other, NidType.ContentsTable));
            PstSurgery.SetNode(f, Table(s.Third, NidType.ContentsTable), n.Data.Value, n.Sub.Value);
            PstSurgery.SetRefs(f, n.Data, 3);
            if (!n.Sub.IsNull)
            {
                PstSurgery.SetRefs(f, n.Sub, 3);
            }
        });
        yield return ("refs: two items share blocks, counts too low", (f, s) =>
        {
            NodeEntry n = PstSurgery.Node(f, s.Items[0]);
            PstSurgery.SetNode(f, s.OtherItems[0], n.Data.Value, n.Sub.Value);
        });
        yield return ("refs: two items share blocks, counts right", (f, s) =>
        {
            NodeEntry n = PstSurgery.Node(f, s.Items[0]);
            PstSurgery.SetNode(f, s.OtherItems[0], n.Data.Value, n.Sub.Value);
            PstSurgery.SetRefs(f, n.Data, 3);
            PstSurgery.SetRefs(f, n.Sub, 3);
        });
        yield return ("refs: every count one", (f, s) =>
        {
            foreach (Bid bid in PstSurgery.Tree(f, PstSurgery.Node(f, s.Items[0]).Sub))
            {
                PstSurgery.SetRefs(f, bid, 1);
            }
        });
        yield return ("refs: two block entries at one place", (f, s) =>
        {
            BlockEntry a = DataOf(f, s.Items[0]);
            PstSurgery.PatchBlockEntry(f, DataOf(f, s.OtherItems[0]).Block.Bid,
                (x, at) => BinaryPrimitives.WriteUInt64LittleEndian(x.AsSpan(at + 8), a.Block.Ib));
        });
        yield return ("refs: a block longer than it can be", (f, s) => PstSurgery.PatchBlockEntry(f, DataOf(f, s.Items[0]).Block.Bid,
            (x, at) => BinaryPrimitives.WriteUInt16LittleEndian(x.AsSpan(at + 16), 60_000)));
        yield return ("tree: a node listed twice", (f, s) =>
        {
            uint[] items = [.. s.Items.Select(i => i.Value).Order()];
            PstSurgery.PatchNode(f, new Nid(items[1]), (x, at) => BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(at), items[0]));
        });

        yield return ("tree: an index page names one child twice", (f, _) => NameChildTwice(f, nbt: true));
        yield return ("tree: a block tree index page names one child twice", (f, _) => NameChildTwice(f, nbt: false));
        yield return ("tree: a block where a tree page is", (f, s) =>
        {
            long page = PstSurgery.Read(f, x => (long)x.Header.Root.NodeBTree.Ib);
            PstSurgery.PatchBlockEntry(f, DataOf(f, s.OtherItems[0]).Block.Bid,
                (x, at) => BinaryPrimitives.WriteInt64LittleEndian(x.AsSpan(at + 8), page));
        });

        // Folders.
        yield return ("folders: two contain each other", (f, s) => PstSurgery.SetNode(f, s.Inbox, parent: s.Child.Value));
        yield return ("folders: its own parent", (f, s) => PstSurgery.SetNode(f, s.Inbox, parent: s.Inbox.Value));
        yield return ("folders: no parent", (f, s) => PstSurgery.SetNode(f, s.Inbox, parent: 0));
        yield return ("folders: parent is another than lists it", (f, s) => PstSurgery.SetNode(f, s.Child, parent: s.Other.Value));
        yield return ("folders: the destination is inside a loop", (f, s) =>
        {
            PstSurgery.SetNode(f, s.Other, parent: s.Third.Value);
            PstSurgery.SetNode(f, s.Third, parent: s.Other.Value);
        });
        yield return ("folders: two share their tables, counts too low", (f, s) =>
        {
            foreach (NidType t in new[] { NidType.HierarchyTable, NidType.AssocContentsTable })
            {
                NodeEntry n = PstSurgery.Node(f, Table(s.Other, t));
                PstSurgery.SetNode(f, Table(s.Inbox, t), n.Data.Value, n.Sub.Value);
            }
        });

        yield return ("folders: listed by two folders", (f, s) =>
        {
            NodeEntry n = PstSurgery.Node(f, Table(s.Inbox, NidType.HierarchyTable));
            PstSurgery.SetNode(f, Table(s.Other, NidType.HierarchyTable), n.Data.Value, n.Sub.Value);
            PstSurgery.SetRefs(f, n.Data, 3);
            if (!n.Sub.IsNull)
            {
                PstSurgery.SetRefs(f, n.Sub, 3);
            }
        });

        // Contents tables.
        yield return ("table: a row for a missing message", (f, s) =>
        {
            using var ms = new MemoryStream();
            ms.Write(f);
            using (NdbEditor ed = NdbEditor.Open(ms, leaveOpen: true, new NdbEditorOptions { ZeroFreedSpace = false }))
            {
                Assert.True(ed.RemoveNode(s.Items[0]));
                ed.Commit();
            }

            Assert.Equal(f.Length, ms.Length);
            ms.ToArray().CopyTo(f, 0);
        });
        yield return ("table: a row listed twice", (f, s) => AddRow(f, Table(s.Inbox, NidType.ContentsTable), s.Items[1].Value, s.Items[0].Value));
        yield return ("table: row index and matrix disagree", (f, s) => AddRow(f, Table(s.Inbox, NidType.ContentsTable), s.Items[1].Value, s.Items[1].Value, 0));
        yield return ("table: row index points past the matrix", (f, s) => AddRow(f, Table(s.Inbox, NidType.ContentsTable), s.Items[1].Value, s.Items[1].Value, 500));
        yield return ("table: an item filed under another folder", (f, s) => PstSurgery.SetNode(f, s.Items[0], parent: s.Other.Value));
        yield return ("table: the contents node is gone", (f, s) => PstSurgery.SetNode(f, Table(s.Inbox, NidType.ContentsTable), data: 0, sub: 0));

        // Named properties.
        yield return ("names: a name in a set that is not there", (f, s) => PatchName(f, (d, at) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 4), 200 << 1)));
        yield return ("names: two entries for one ID", (f, s) => PatchName(f, (d, at) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 6), 0)));
        yield return ("names: an ID out of the named range", (f, s) => PatchName(f, (d, at) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 6), 0x7FFF)));
        yield return ("names: an ID far past the others", (f, s) => PatchName(f, (d, at) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 6), 0x7000)));

        yield return ("names: the last name unreadable", (f, _) =>
        {
            // The string-named entry "x-kept", index 1, which every item uses: its set is moved past the end of the GUID stream.
            NodeEntry n = PstSurgery.Node(f, new Nid(0x61));
            (Bid bid, int at) = PstSurgery.Locate(f, n.Sub.IsNull ? n.Data : n.Sub, [0, 0, 0, 0, 5, 0, 1, 0]);
            PstSurgery.PatchBlock(f, bid, (d, _) => BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 4), (200 << 1) | 1));
        });

        // Failed checksums.
        yield return ("crc: the item edited", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, s.Items[0]).Data));
        yield return ("crc: the item's subnode list", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, s.Items[0]).Sub));
        yield return ("crc: another item", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, s.OtherItems[1]).Data));
        yield return ("crc: the folder's properties", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, s.Inbox).Data));
        yield return ("crc: the folder's contents table", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, Table(s.Inbox, NidType.ContentsTable)).Data));
        yield return ("crc: the folder's hierarchy table", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, Table(s.Inbox, NidType.HierarchyTable)).Data));
        yield return ("crc: the folder's associated table", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, Table(s.Inbox, NidType.AssocContentsTable)).Data));
        yield return ("crc: the name-to-ID map", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, new Nid(0x61)).Data));
        yield return ("crc: a subfolder's contents table", (f, s) => PstSurgery.Damage(f, PstSurgery.Node(f, Table(s.Child, NidType.ContentsTable)).Data));
    }

    // Changes the NAMEID record (MS-PST 2.4.7.1) of the numbered name 0x8510.
    private static void PatchName(byte[] f, Action<byte[], int> change)
    {
        NodeEntry n = PstSurgery.Node(f, new Nid(0x61));
        (Bid bid, int at) = PstSurgery.Locate(f, n.Sub.IsNull ? n.Data : n.Sub, [0x10, 0x85, 0, 0]);
        PstSurgery.PatchBlock(f, bid, (d, _) => change(d, at));
    }

    private static void NameChildTwice(byte[] f, bool nbt)
    {
        long root = PstSurgery.Read(f, x => (long)(nbt ? x.Header.Root.NodeBTree : x.Header.Root.BlockBTree).Ib);
        Assert.True(f[root + 491] > 0, "the tree has one page");
        f.AsSpan((int)root + 8, 16).CopyTo(f.AsSpan((int)root + 24 + 8));
        PstSurgery.Seal(f, root);
    }

    public static TheoryData<string> FixtureNames => new(Fixtures().Select(f => f.Name));

    // ---- operations ----------------------------------------------------------------------------------------------------------------------

    private sealed class Edit
    {
        public HashSet<uint> Items { get; } = [];     // edited: their content may differ or be gone

        public HashSet<uint> Folders { get; } = [];   // edited: their properties may differ

        public HashSet<uint> Gone { get; } = [];
    }

    private static readonly (string Name, Func<PstWritableStore, Store, Edit, bool> Run)[] Operations =
    [
        ("add", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            MapiMessage m = Message("added", 1, 20_000);
            m.Properties.Add(MapiProperty.Create(new MapiTag(0x8002, MapiType.Integer32), [1, 0, 0, 0], new MapiNamedProperty(MapiPropertySets.PublicStrings, "x-new")));
            e.Items.Add(w.AddMessage(s.Inbox, m).Value);
            return true;
        }),
        ("replace", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            e.Items.Add(s.Items[0].Value);
            w.ReplaceMessage(s.Items[0], Message("replaced", 1));
            return true;
        }),
        ("move", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            e.Folders.Add(s.Other.Value);
            e.Items.Add(s.Items[0].Value);
            w.MoveMessage(s.Items[0], s.Other);
            return true;
        }),
        ("delete", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            e.Gone.Add(s.Items[0].Value);
            w.DeleteMessage(s.Items[0]);
            return true;
        }),
        ("new folder", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            e.Folders.Add(w.CreateFolder(s.Inbox, "New").Value);
            return true;
        }),
        ("delete folder", (w, s, e) =>
        {
            e.Folders.UnionWith([s.Inbox.Value, s.Child.Value]);
            e.Gone.UnionWith([s.Inbox.Value, s.Child.Value]);
            e.Gone.UnionWith(s.Items.Concat(s.ChildItems).Select(i => i.Value));
            w.DeleteFolder(s.Inbox);
            return true;
        }),
        ("rename folder", (w, s, e) =>
        {
            e.Folders.Add(s.Inbox.Value);
            w.RenameFolder(s.Inbox, "Renamed");
            return true;
        }),
        ("move folder", (w, s, e) =>
        {
            e.Folders.UnionWith([s.Inbox.Value, s.Child.Value, s.Other.Value]);
            w.MoveFolder(s.Inbox, s.Other);
            return true;
        }),
        ("dispose", (w, s, e) =>
        {
            w.AddMessage(s.Other, Message("dropped", 1, 20_000));
            w.DeleteMessage(s.OtherItems[2]);
            return false;
        }),
    ];

    // Compaction writes a new file: every item of the old one is in it, or the report says what is not.
    private static (string Outcome, bool Fault) Compact(byte[] fixture)
    {
        string source = NdbEditorTests.TempFile();
        string destination = NdbEditorTests.TempFile();
        try
        {
            File.WriteAllBytes(source, fixture);
            StoreConversionReport report;
            try
            {
                report = PstCompaction.CompactAsync(source, destination).GetAwaiter().GetResult();
            }
            catch (ArgumentException e)
            {
                return ("refused: " + e.Message, false);
            }

            if (!File.ReadAllBytes(source).AsSpan().SequenceEqual(fixture))
            {
                return ("LOSS: the source changed", true);
            }

            int before = Snapshot(fixture).Keys.Count(k => k[0] == 'm');
            int after = Snapshot(File.ReadAllBytes(destination)).Keys.Count(k => k[0] == 'm');
            bool told = report.Errors.Count > 0 || report.ItemsWithContentLoss > 0 || report.ItemsSkipped > 0;
            return ($"{after} of {before} items" + (told ? ", loss reported" : ""), after < before && !told);
        }
        finally
        {
            File.Delete(source);
            File.Delete(destination);
        }
    }

    private static PstWriteOptions Options(NdbOpenRisks allow) => new() { Allow = allow, Timestamp = Stamp, AutoCommitRows = 0 };

    private static SortedDictionary<string, string> Snapshot(byte[] file)
    {
        using var ms = new MemoryStream(file);
        if (!PstStore.TryOpen(ms, true, out PstStore? s, out _))
        {
            return [];
        }

        using PstStore store = s!;
        return StoreChecks.Snapshot(store);
    }

    private static List<string> Differences(SortedDictionary<string, string> before, SortedDictionary<string, string> after, Edit edit)
    {
        var wrong = new List<string>();
        foreach ((string key, string value) in before)
        {
            uint nid = Convert.ToUInt32(key[(key.IndexOf('/') + 1)..], 16);
            bool folder = key[0] == 'f';
            if (edit.Gone.Contains(nid) || (!folder && edit.Items.Contains(nid)))
            {
                continue;
            }

            if (!after.TryGetValue(key, out string? now))
            {
                wrong.Add(key + " is gone");
            }
            else if (now != value && !(folder && (edit.Folders.Contains(nid) || value.Split('|')[0] != now.Split('|')[0] && Below(value))))
            {
                wrong.Add(key + " changed");
            }
        }

        return wrong;

        // A folder under a renamed or moved one has another path and nothing else different.
        bool Below(string value) => edit.Folders.Count > 0 && value.Contains("Inbox", StringComparison.Ordinal);
    }

    // One fixture, one operation: what happened, and whether it was allowed to.
    private static (string Outcome, bool Fault) Run(byte[] fixture, Store s, string name, Func<PstWritableStore, Store, Edit, bool> op, NdbOpenRisks allow)
    {
        using var ms = new MemoryStream();
        ms.Write(fixture);
        var edit = new Edit();
        PstWritableStore w;
        try
        {
            w = PstStore.OpenForWriting(ms, leaveOpen: true, Options(allow));
        }
        catch (NdbEditRefusedException e)
        {
            string how = e.Refusals.All(r => r.CanAllow) ? "open refused, allowable" : "open refused";
            return ($"{how} ({string.Join(", ", e.Refusals.Select(r => r.Reason).Distinct())})", !ms.ToArray().AsSpan().SequenceEqual(fixture));
        }
        catch (Exception e)
        {
            return ("open threw " + e.GetType().Name + ": " + e.Message, true);
        }

        bool committed;
        try
        {
            using (w)
            {
                committed = op(w, s, edit);
                if (committed)
                {
                    w.Commit();
                }
            }
        }
        catch (PstEditException e)
        {
            bool same = ms.ToArray().AsSpan().SequenceEqual(fixture);
            return ($"refused: {e.Reason}" + (same ? "" : " BUT THE FILE CHANGED"), !same);
        }
        catch (Exception e)
        {
            return ("threw " + e.GetType().Name + ": " + e.Message, true);
        }

        byte[] result = ms.ToArray();
        if (!committed)
        {
            // Free space may have been written, and the file grown; nothing the file holds is different.
            edit = new Edit();
        }

        // A damaged store may file an edited item under another folder than the one that lists it; that folder is edited too.
        foreach (uint item in edit.Items.Concat(edit.Gone))
        {
            PstSurgery.Read(fixture, f => f.Nodes.TryGet(new Nid(item), out NodeEntry n) && edit.Folders.Count > 0 && edit.Folders.Add(n.Parent.Value));
        }

        List<string> wrong = Differences(Snapshot(fixture), Snapshot(result), edit);
        if (wrong.Count > 0)
        {
            return ("LOSS: " + string.Join("; ", wrong.Take(4)) + (wrong.Count > 4 ? $" (+{wrong.Count - 4})" : ""), true);
        }

        // What was written must itself be editable under the same terms: no block written over, no count left too low.
        try
        {
            using var again = new MemoryStream();
            again.Write(result);
            using PstWritableStore next = PstStore.OpenForWriting(again, leaveOpen: true, Options(allow));
        }
        catch (Exception e)
        {
            return ("worked, then refused to open: " + e.Message, true);
        }

        return ("worked", false);
    }

    // ---- the matrix ----------------------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public async Task EveryEditWorksOrIsRefused(string fixture)
    {
        Store s = Pristine.Value;
        byte[] file = s.File.ToArray();
        Fixtures().Single(f => f.Name == fixture).Change(file, s);
        if (fixture.StartsWith("file: tail", StringComparison.Ordinal))
        {
            file = [.. file, .. Enumerable.Repeat((byte)0xAB, 4096)];
        }

        var lines = new List<string>();
        var faults = new List<string>();
        foreach ((string name, Func<PstWritableStore, Store, Edit, bool> op) in Operations)
        {
            foreach (NdbOpenRisks allow in new[] { NdbOpenRisks.None, Everything })
            {
                Task<(string Outcome, bool Fault)> run = Task.Run(() => Run(file, s, name, op, allow));
                (string outcome, bool fault) = await run.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                string line = $"{fixture} | {name}{(allow == NdbOpenRisks.None ? "" : " (allowed)")} | {outcome}";
                lines.Add(line);
                if (fault)
                {
                    faults.Add(line);
                }

                if (!outcome.StartsWith("open refused, allowable", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }

        (string compacted, bool lost) = await Task.Run(() => Compact(file)).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        lines.Add($"{fixture} | compact | {compacted}");
        if (lost)
        {
            faults.Add(lines[^1]);
        }

        if (Environment.GetEnvironmentVariable("ONEMAIL_EDIT_TABLE") is { } table)
        {
            lock (Operations)
            {
                File.AppendAllLines(table, lines);
            }
        }

        Assert.Empty(faults);
    }
}
