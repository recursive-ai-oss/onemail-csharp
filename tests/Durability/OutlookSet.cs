using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Tests.Pst;

namespace RecursiveAI.OneMail.Durability;

/// <summary>
/// Generated files for the checks in Outlook (tools/outlook): stores whose items were written back, copied and moved through
/// <see cref="PstWritableStore.View"/>, a folder with an 8-bit name, copies from damaged stores, MSG and OFT files, and additions to an
/// existing store. Everything in them is made up.
/// </summary>
internal static class OutlookSet
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly bool[] FalseThenTrue = [false, true];
    private static readonly string[] SourceFolders = ["Copies", "Moved", "Empty", "Folder 0", "Folder 1"];
    private static readonly byte[] DisplayNameUnicode = [0x01, 0x30, 0x1F, 0x00];

    public static int Make(string dir)
    {
        string pst = Path.Combine(dir, "edit"), msg = Path.Combine(dir, "msg");
        Directory.CreateDirectory(pst);
        Directory.CreateDirectory(msg);
        byte[] source = Source();
        File.WriteAllBytes(Path.Combine(pst, "source.pst"), source);
        foreach (PstTableUpdates mode in new[] { PstTableUpdates.Incremental, PstTableUpdates.Rewrite })
        {
            var options = new PstWriteOptions { TableUpdates = mode };
            string tag = mode.ToString().ToLowerInvariant();
            Replaced(source, Path.Combine(pst, $"replaced-{tag}.pst"), options);
            Moved(source, Path.Combine(pst, $"moved-{tag}.pst"), options);
            EightBit(source, Path.Combine(pst, $"string8-{tag}.pst"), options);
            Damaged(source, pst, tag, options);
        }

        DamagedBuilder(pst);
        Msgs(source, msg);
        return 0;
    }

    // Messages read from View and not looked at further, written back after commits.
    private static void Replaced(byte[] source, string path, PstWriteOptions options)
    {
        File.WriteAllBytes(path, source);
        using PstWritableStore w = PstStore.OpenForWriting(path, options);
        Nid copies = Folder(w, "Copies"), moved = Folder(w, "Moved"), empty = Folder(w, "Empty");
        List<PstMessage> held = Messages(w.View, "Source");
        w.AddMessage(moved, Plain("added before the commit"));
        w.Commit();
        for (int i = 0; i < held.Count; i++)
        {
            if (i == held.Count / 2)
            {
                w.DeleteFolder(empty);
            }

            w.AddMessage(copies, held[i]);
            Retitle(held[i], "replaced: ");
            w.ReplaceMessage(held[i].Nid, held[i]);
            w.Commit();
        }

        Report(path, w.Defects);
    }

    private static void Moved(byte[] source, string path, PstWriteOptions options)
    {
        File.WriteAllBytes(path, source);
        using PstWritableStore w = PstStore.OpenForWriting(path, options);
        Nid moved = Folder(w, "Moved");
        List<PstMessage> held = Messages(w.View, "Source");
        for (int i = 0; i < held.Count; i++)
        {
            w.MoveMessage(held[i].Nid, moved);
            if (i % 2 == 0)
            {
                w.Commit();
            }

            Retitle(held[i], "moved: ");
            w.ReplaceMessage(held[i].Nid, held[i]);
        }

        w.Commit();
        Report(path, w.Defects);
    }

    // The folders "Folder 0" and "Folder 1" get names kept as 8-bit strings, then are edited.
    private static void EightBit(byte[] source, string path, PstWriteOptions options)
    {
        byte[] file = source.ToArray();
        To8Bit(file, "Folder 0", "R\u00e9pertoire-\u00e0\u00e9\u00ee\u00e7\u00f1");
        To8Bit(file, "Folder 1", "Dossier-abcdefgh");
        File.WriteAllBytes(path, file);
        // The same store before any edit, to tell what a finding owes to the edit.
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path)!, "string8-unedited.pst"), file);
        using PstWritableStore w = PstStore.OpenForWriting(path, options);
        List<PstMessage> held = Messages(w.View, "Source");
        foreach (Nid folder in w.View.EnumerateFolders(None).Where(f => f.Name is "R\u00e9pertoire-\u00e0\u00e9\u00ee\u00e7\u00f1" or "Dossier-abcdefgh").Select(f => f.Nid).ToList())
        {
            w.AddMessage(folder, held[0]);
            w.AddMessage(folder, held[2]);
            w.Commit();
            PstMessage first = w.View.EnumerateFolders(None).First(f => f.Nid == folder).EnumerateMessages().First();
            w.Commit();
            Retitle(first, "replaced: ");
            w.ReplaceMessage(first.Nid, first);
            w.Commit();
        }

        Report(path, w.Defects);
    }

    // An attachment, a body and an embedded body harmed in turn (a failed checksum, or a block gone), then copied into a sound store.
    private static IEnumerable<(string Name, byte[] File)> Harmed()
    {
        const int Body = 40_000, Attachment = 100_000, Inner = 24_000;
        byte[] sound = Built(b => b.IpmSubtree.CreateFolder("Damaged source").AddMessage(Cut(Body, Attachment, Inner)), NdbEncryption.None);
        (string, int)[] parts = [("body", Body * 2), ("attachment", Attachment), ("embedded", Inner * 2)];
        foreach ((string part, int size) in parts)
        {
            foreach (bool missing in FalseThenTrue)
            {
                yield return ($"{part}-{(missing ? "missing" : "checksum")}", Harm(sound.ToArray(), size, missing));
            }
        }
    }

    private static void Damaged(byte[] source, string dir, string tag, PstWriteOptions options)
    {
        string path = Path.Combine(dir, $"from-damaged-{tag}.pst");
        File.WriteAllBytes(path, source);
        using PstWritableStore w = PstStore.OpenForWriting(path, options);
        Nid copies = Folder(w, "Copies");
        foreach ((string name, byte[] file) in Harmed())
        {
            using var ms = new MemoryStream(file);
            using PstStore damaged = Open(ms);
            PstMessage m = damaged.EnumerateMessages().Single();
            Retitle(m, name + ": ");
            int before = w.Defects.Count;
            w.AddMessage(copies, m);
            Require(w.Defects.Skip(before), path + " " + name);
            w.Commit();
        }

        Report(path, w.Defects);
    }

    private static void DamagedBuilder(string dir)
    {
        string path = Path.Combine(dir, "from-damaged-builder.pst");
        using PstBuilder b = PstBuilder.Create(path);
        PstFolderWriter copies = b.IpmSubtree.CreateFolder("Copies");
        foreach ((string name, byte[] file) in Harmed())
        {
            using var ms = new MemoryStream(file);
            using PstStore damaged = Open(ms);
            PstMessage m = damaged.EnumerateMessages().Single();
            Retitle(m, name + ": ");
            int before = b.Defects.Count;
            copies.AddMessage(m);
            Require(b.Defects.Skip(before), path + " " + name);
        }

        b.Complete();
        Report(path, b.Defects);
    }

    private static void Msgs(byte[] source, string dir)
    {
        using var ms = new MemoryStream(source);
        using PstStore store = Open(ms);
        int i = 0;
        foreach (PstMessage m in store.EnumerateMessages())
        {
            i++;
            MsgWriter.Write(m, Path.Combine(dir, $"item-{i}.msg"));
            MsgWriter.Write(m, Path.Combine(dir, $"item-{i}.oft"), new MsgWriterOptions { Template = true });
            MsgWriter.Write(m, Path.Combine(dir, $"item-{i}-8bit.msg"), new MsgWriterOptions { Strings = MsgStringMode.Ansi });
        }

        foreach ((string name, byte[] file) in Harmed())
        {
            using var dms = new MemoryStream(file);
            using PstStore damaged = Open(dms);
            PstMessage m = damaged.EnumerateMessages().Single();
            Retitle(m, name + ": ");
            MsgWriteResult result = MsgWriter.Write(m, Path.Combine(dir, $"damaged-{name}.msg"));
            if (!result.Defects.Any(d => d.Kind == MsgWriteDefectKind.SourceIncomplete))
            {
                throw new InvalidOperationException("no SourceIncomplete: msg " + name);
            }
        }
    }

    /// <summary>Adds the messages of a file or directory to a copy of an existing store, by conversion.</summary>
    public static async Task<int> Append(string existing, string input, string output)
    {
        File.Copy(existing, output, overwrite: true);
        var result = await Mail.ConvertAsync(input, ConvertFormat.Pst, output, new StoreConversionOptions { AddToExistingPst = true }).ConfigureAwait(false);
        Console.WriteLine($"{output}: {result}");
        return 0;
    }

    /// <summary>Messages as files, for conversion.</summary>
    public static int Eml(string dir)
    {
        Directory.CreateDirectory(dir);
        string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhWpcHwAAAABJRU5ErkJggg==";
        const string Head = "From: Ada Sender <ada@example.com>\r\nTo: Bo One <bo@example.com>, Cy Two <cy@example.com>\r\nCc: Di Three <di@example.com>\r\nDate: Tue, 3 Mar 2026 10:15:00 +0000\r\n";
        File.WriteAllText(Path.Combine(dir, "1-plain.eml"), Head + "Subject: converted plain =?utf-8?B?w6nDoCDml6XmnKw=?=\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nA plain body.\r\nSecond line \u00e9\u00e8.\r\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "2-mixed.eml"), Head + "Subject: converted with attachments\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b1\r\n\r\n"
            + "--b1\r\nContent-Type: multipart/related; boundary=b2\r\n\r\n--b2\r\nContent-Type: multipart/alternative; boundary=b3\r\n\r\n"
            + "--b3\r\nContent-Type: text/plain\r\n\r\nText part.\r\n--b3\r\nContent-Type: text/html\r\n\r\n<html><body><p>HTML <b>part</b>.</p><img src=\"cid:dot@example.com\"></body></html>\r\n--b3--\r\n"
            + $"--b2\r\nContent-Type: image/png; name=dot.png\r\nContent-ID: <dot@example.com>\r\nContent-Disposition: inline; filename=dot.png\r\nContent-Transfer-Encoding: base64\r\n\r\n{png}\r\n--b2--\r\n"
            + "--b1\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename*=utf-8''r%C3%A9sum%C3%A9.bin\r\nContent-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(Bytes(70_000), Base64FormattingOptions.InsertLineBreaks) + "\r\n"
            + "--b1\r\nContent-Type: message/rfc822\r\n\r\nFrom: ed@example.com\r\nTo: flo@example.com\r\nSubject: the inner message\r\nDate: Mon, 2 Mar 2026 09:00:00 +0000\r\n\r\nInner body.\r\n\r\n--b1--\r\n", new UTF8Encoding(false));
        return 0;
    }

    private static byte[] Source() => Built(
        b =>
        {
            PstFolderWriter source = b.IpmSubtree.CreateFolder("Source");
            foreach (string name in SourceFolders)
            {
                b.IpmSubtree.CreateFolder(name);
            }

            MapiMessage files = Plain("two files \u00e9\u00e0 \u65e5\u672c \u2709");
            Recipients(files, 3);
            AddFile(files, "first.bin", Bytes(900));
            AddFile(files, "second r\u00e9sum\u00e9.bin", Bytes(100_000));
            source.AddMessage(files);

            MapiMessage html = Plain("html with a picture");
            Recipients(html, 2);
            html.Properties.Add(Bin(0x1013, Encoding.UTF8.GetBytes("<html><body><p>Hello <b>world</b> \u00e9\u65e5.</p><img src=\"cid:dot@example.com\"></body></html>")));
            html.Properties.Set(Str(0x1000, "Hello world \u00e9\u65e5."));
            html.Properties.Add(Int(0x3FDE, 65001));
            MapiAttachment picture = AddFile(html, "dot.png", Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhWpcHwAAAABJRU5ErkJggg=="));
            picture.Properties.Add(Str(0x3712, "dot@example.com"));
            source.AddMessage(html);

            MapiMessage outer = Plain("carries a message");
            Recipients(outer, 1);
            var carried = new MapiAttachment(outer);
            carried.Properties.Add(Int(0x3705, 5));
            carried.Properties.Add(Str(0x3001, "the inner one"));
            MapiMessage inner = Plain("the inner one");
            Recipients(inner, 2);
            AddFile(inner, "inner.bin", Bytes(12_000));
            carried.SetEmbeddedMessage(inner);
            outer.AddAttachment(carried);
            AddFile(outer, "after.bin", Bytes(3_000));
            source.AddMessage(outer);

            MapiMessage many = Plain("sixty recipients and a long body", string.Concat(Enumerable.Range(0, 1500).Select(i => $"line {i} of the long body\r\n")));
            Recipients(many, 60);
            source.AddMessage(many);
        },
        NdbEncryption.None);

    private static MapiMessage Cut(int body, int attachment, int inner)
    {
        MapiMessage m = Plain("cut", new string('b', body));
        Recipients(m, 2);
        AddFile(m, "large.bin", Bytes(attachment));
        var e = new MapiAttachment(m);
        e.Properties.Add(Int(0x3705, 5));
        MapiMessage i = Plain("inside the cut one", new string('i', inner));
        Recipients(i, 1);
        e.SetEmbeddedMessage(i);
        m.AddAttachment(e);
        return m;
    }

    private static MapiMessage Plain(string subject, string? body = null)
    {
        var m = new MapiMessage();
        m.Properties.Add(Str(0x001A, "IPM.Note"));
        m.Properties.Add(Str(0x0037, subject));
        long time = new DateTime(2026, 3, 3, 10, 15, 0, DateTimeKind.Utc).ToFileTimeUtc();
        m.Properties.Add(Time(0x0039, time));
        m.Properties.Add(Time(0x0E06, time));
        m.Properties.Add(Int(0x0E07, 1));
        foreach ((ushort name, ushort type, ushort address) in new (ushort, ushort, ushort)[] { (0x0C1A, 0x0C1E, 0x0C1F), (0x0042, 0x0064, 0x0065) })
        {
            m.Properties.Add(Str(name, "Ada Sender"));
            m.Properties.Add(Str(type, "SMTP"));
            m.Properties.Add(Str(address, "ada@example.com"));
        }

        m.Properties.Add(Str(0x1000, body ?? "A short body for " + subject + ".\r\nSecond line."));
        return m;
    }

    private static void Recipients(MapiMessage m, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var r = new MapiRecipient(m);
            r.Properties.Add(Int(0x0C15, 1 + (i % 3)));
            r.Properties.Add(Str(0x3001, "Person " + i));
            r.Properties.Add(Str(0x3002, "SMTP"));
            r.Properties.Add(Str(0x3003, $"p{i}@example.com"));
            m.AddRecipient(r);
        }
    }

    private static MapiAttachment AddFile(MapiMessage m, string name, byte[] data)
    {
        var a = new MapiAttachment(m);
        a.Properties.Add(Int(0x3705, 1));
        a.Properties.Add(Str(0x3707, name));
        a.Properties.Add(Str(0x3704, name));
        a.Properties.Add(Str(0x3001, name));
        a.Properties.Add(Bin(0x3701, data));
        m.AddAttachment(a);
        return a;
    }

    private static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)((i * 31) + (i >> 8) + 1)).ToArray();

    private static MapiProperty Str(ushort id, string v) => MapiProperty.Create(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiProperty Int(ushort id, int v) => MapiProperty.Create(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static MapiProperty Bin(ushort id, byte[] v) => MapiProperty.Create(new MapiTag(id, MapiType.Binary), v);

    private static MapiProperty Time(ushort id, long ft) => MapiProperty.Create(new MapiTag(id, MapiType.Time), BitConverter.GetBytes(ft));

    private static void Retitle(MapiMessage m, string prefix) => m.Properties.Set(Str(0x0037, prefix + m.Subject));

    private static byte[] Built(Action<PstBuilder> fill, NdbEncryption encryption)
    {
        using var ms = new MemoryStream();
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true, new PstBuilderOptions { Encryption = encryption }))
        {
            fill(b);
            b.Complete();
        }

        return ms.ToArray();
    }

    private static PstStore Open(Stream s) => PstStore.TryOpen(s, true, out PstStore? store, out var why) && store is not null
        ? store
        : throw new InvalidOperationException("cannot open: " + string.Join("; ", why ?? []));

    private static Nid Folder(PstWritableStore w, string name) => w.View.EnumerateFolders(None).First(f => f.Name == name).Nid;

    private static List<PstMessage> Messages(PstStore view, string folder) => view.EnumerateFolders(None).First(f => f.Name == folder).EnumerateMessages().ToList();

    private static void Require(IEnumerable<PstWriteDefect> added, string what)
    {
        if (!added.Any(d => d.Kind == PstWriteDefectKind.SourceIncomplete))
        {
            throw new InvalidOperationException("no SourceIncomplete: " + what);
        }
    }

    private static void Report(string path, IEnumerable<PstWriteDefect> defects) =>
        Console.WriteLine(Path.GetFileName(path) + ": " + string.Join(", ", defects.GroupBy(d => d.Kind).Select(g => $"{g.Key} x{g.Count()}")));

    // Rewrites a folder's display name, in its property context, as an 8-bit string of as many bytes (MS-PST 2.3.3); the store must not be encoded.
    private static void To8Bit(byte[] file, string folder, string name)
    {
        long at;
        int size;
        using (var ms = new MemoryStream(file.ToArray()))
        {
            Nid nid;
            using (PstStore s = Open(ms))
            {
                nid = s.EnumerateFolders(None).First(f => f.Name == folder).Nid;
            }

            ms.Position = 0;
            (at, size) = Block(file, f => f.Nodes.TryGet(nid, out NodeEntry n) ? n.Data : default);
        }

        Span<byte> data = file.AsSpan((int)at, size);
        data[data.IndexOf(DisplayNameUnicode.AsSpan()) + 2] = 0x1E;
        Encoding.Latin1.GetBytes(name).CopyTo(data[data.IndexOf(Encoding.Unicode.GetBytes(folder))..]);
        Seal(file, at, size);
    }

    private static (long At, int Size) Block(byte[] file, Func<NdbFile, Bid> pick)
    {
        using var ms = new MemoryStream(file.ToArray());
        if (!NdbFile.TryOpen(ms, true, out NdbFile? f, out _) || f is null)
        {
            throw new InvalidOperationException("cannot open the node database");
        }

        using (f)
        {
            return f.Blocks.TryGet(pick(f), out BlockEntry b) ? ((long)b.Block.Ib, b.Size) : throw new InvalidOperationException("no block");
        }
    }

    private static void Seal(byte[] file, long at, int size) =>
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)at + ((size + 16 + 63) / 64 * 64) - 12), NdbChecksums.Crc32(file.AsSpan((int)at, size)));

    // Loses, or flips a byte of, a data block in the middle of the value of that size.
    private static byte[] Harm(byte[] file, int size, bool missing)
    {
        List<Bid> leaves = [];
        using (var ms = new MemoryStream(file.ToArray()))
        {
            if (!NdbFile.TryOpen(ms, true, out NdbFile? f, out _) || f is null)
            {
                throw new InvalidOperationException("cannot open the node database");
            }

            using (f)
            {
                var next = new Stack<Bid>(f.Nodes.Where(n => n.Nid.Type == NidType.NormalMessage).Select(n => n.Sub));
                while (leaves.Count == 0 && next.TryPop(out Bid sub))
                {
                    if (sub.IsNull)
                    {
                        continue;
                    }

                    foreach (SubnodeEntry s in f.OpenSubnodes(sub)!.Entries)
                    {
                        if (f.TryGetDataSize(s.Data, out long length, out _, out _, out _) && length == size)
                        {
                            if (s.Data.IsInternal && f.Blocks.TryGet(s.Data, out BlockEntry x))
                            {
                                // MS-PST 2.2.2.8.3.2.1: an XBLOCK's rgbid lists the data blocks in order.
                                ReadOnlySpan<byte> list = file.AsSpan((int)x.Block.Ib, x.Size);
                                int count = BinaryPrimitives.ReadUInt16LittleEndian(list[2..]);
                                for (int i = 0; i < count; i++)
                                {
                                    leaves.Add(new Bid(BinaryPrimitives.ReadUInt64LittleEndian(list[(8 + (i * 8))..])));
                                }
                            }
                            else
                            {
                                leaves.Add(s.Data);
                            }

                            break;
                        }

                        next.Push(s.Sub);
                    }
                }
            }
        }

        Bid victim = leaves.Count > 0 ? leaves[leaves.Count / 2] : throw new InvalidOperationException("no value of " + size);
        if (!missing)
        {
            (long at, int length) = Block(file, _ => victim);
            file[at + (length / 2)] ^= 0x5A;
            return file;
        }

        var copy = new MemoryStream();
        copy.Write(file);
        PstDamage.RemoveFromTrees(copy, [], [victim.Value], keepStalePages: false);
        return copy.ToArray();
    }
}
