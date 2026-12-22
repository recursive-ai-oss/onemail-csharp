using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using Xunit;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>In-place editing refuses node and block B-trees whose keys would mislead a search.</summary>
public sealed class NdbEditorKeyOrderTests
{
    // Enough items for index pages in both trees.
    private static readonly byte[] Store = BuildStore();

    private static byte[] BuildStore()
    {
        string path = NdbEditorTests.Build(120, 1, 3);
        byte[] bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return bytes;
    }

    // Unicode BTPAGE (MS-PST 2.2.2.7.7.1): entries of cbEnt bytes, cEnt at 488, cLevel at 491, the CRC at 500; a BTENTRY is btkey, BREF.bid, BREF.ib.
    private static int Root(byte[] file, bool nbt)
    {
        using var ms = new MemoryStream(file.ToArray());
        Assert.True(NdbFile.TryOpen(ms, true, out NdbFile? f, out _));
        using NdbFile opened = f!;
        return (int)(nbt ? opened.Header.Root.NodeBTree : opened.Header.Root.BlockBTree).Ib;
    }

    private static int Child(byte[] file, int page, int i) => (int)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(page + (i * 24) + 16));

    private static int Entry(byte[] file, int page, int i) => page + (i * file[page + 490]);

    private static ulong Key(byte[] file, int page, int i) => BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(Entry(file, page, i)));

    private static void SetKey(byte[] file, int page, int i, ulong key)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(Entry(file, page, i)), key);
        Seal(file, page);
    }

    private static void Seal(byte[] file, int page) =>
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(page + 500), NdbChecksums.Crc32(file.AsSpan(page, 496)));

    private static byte[] Broken(bool nbt, string how)
    {
        byte[] file = Store.ToArray();
        int root = Root(file, nbt);
        Assert.True(file[root + 491] >= 1 && file[root + 488] >= 2, "the fixture needs an index page with two children");
        int leaf = root;
        while (file[leaf + 491] != 0)
        {
            leaf = Child(file, leaf, 0);
        }

        int page = how.StartsWith("leaf", StringComparison.Ordinal) ? leaf : root;
        int stride = file[page + 490];
        byte[] first = file.AsSpan(page, stride).ToArray();
        switch (how)
        {
            case "leaf-unsorted" or "index-unsorted":
                file.AsSpan(page + stride, stride).CopyTo(file.AsSpan(page));
                first.CopyTo(file.AsSpan(page + stride));
                Seal(file, page);
                break;
            case "leaf-repeated":
                first.CopyTo(file.AsSpan(page + stride));
                Seal(file, page);
                break;
            case "index-repeated":
                SetKey(file, root, 1, Key(file, root, 0));
                break;
            case "below-range":
                // The second child's first key is now below the key that leads to it.
                SetKey(file, root, 1, Key(file, root, 1) + 2);
                break;
            case "above-range":
                // The first child's last key is now at the key that leads to the second.
                int child = Child(file, root, 0);
                SetKey(file, root, 1, Key(file, child, file[child + 488] - 1));
                break;
        }

        return file;
    }

    public static TheoryData<bool, string> Cases()
    {
        var data = new TheoryData<bool, string>();
        foreach (bool nbt in new[] { true, false })
        {
            foreach (string how in new[] { "leaf-unsorted", "leaf-repeated", "index-unsorted", "index-repeated", "below-range", "above-range" })
            {
                data.Add(nbt, how);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void RefusedUnchangedAndOpenedOnRequest(bool nbt, string how)
    {
        byte[] file = Broken(nbt, how);
        // Bytes past the recorded end are cut off by an accepted open, so their survival shows a refused one wrote nothing.
        byte[] input = [.. file, 1, 2, 3];
        var stream = new MemoryStream();
        stream.Write(input);

        var e = Assert.Throws<NdbEditRefusedException>(() => NdbEditor.Open(stream, true));
        NdbRefusal refusal = Assert.Single(e.Refusals);
        Assert.Equal((NdbRefusalReason.Damage, true), (refusal.Reason, refusal.CanAllow));
        Assert.Contains(nbt ? "node B-tree" : "block B-tree", refusal.Detail, StringComparison.Ordinal);
        Assert.Throws<NdbEditRefusedException>(() => PstStore.OpenForWriting(stream, true));
        Assert.Equal(input, stream.ToArray());

        using var editor = NdbEditor.Open(stream, true, new NdbEditorOptions { Allow = NdbOpenRisks.Damage });
    }

    // A search for a key below every entry of an index page goes to its first child, so this is found all the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeyBelowItsEntryDownTheLeftEdgeIsAccepted(bool nbt)
    {
        byte[] file = Store.ToArray();
        int root = Root(file, nbt);
        SetKey(file, root, 0, Key(file, root, 0) + 2);
        var stream = new MemoryStream();
        stream.Write(file);
        using var editor = NdbEditor.Open(stream, true);
    }
}
