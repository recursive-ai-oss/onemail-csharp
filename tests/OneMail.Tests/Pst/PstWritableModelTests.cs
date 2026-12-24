using System.Security.Cryptography;
using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>
/// Random edits of a writable store against a plain model of folders and items. After every commit the file is read afresh and everything is compared, and
/// an independent walk checks the reference counts, the allocation maps and the free count. ONEMAIL_MODEL_SEEDS and ONEMAIL_MODEL_STEPS widen the run.
/// </summary>
public sealed class PstWritableModelTests
{
    private sealed record Folder(Nid Parent, string Name);

    // Signature covers every property; it is taken the first time the item is read back and must not change until the item is replaced.
    private sealed record Item(Nid Folder, bool Associated, string Content, string? Signature);

    private sealed class Model
    {
        public Dictionary<Nid, Folder> Folders { get; init; } = [];

        public Dictionary<Nid, Item> Items { get; init; } = [];

        public Model Copy() => new() { Folders = new(Folders), Items = new(Items) };
    }

    private static string Hash(ReadOnlySpan<byte> b) => Convert.ToHexString(SHA256.HashData(b).AsSpan(0, 8));

    private static string Describe(MapiMessage m)
    {
        var sb = new StringBuilder();
        sb.Append(m.GetString(0x0037)).Append('|').Append(Hash(Encoding.UTF8.GetBytes(m.GetString(0x1000) ?? "")));
        foreach (MapiRecipient r in m.Recipients)
        {
            sb.Append("|r ").Append(r.GetString(0x3003));
        }

        foreach (MapiAttachment a in m.Attachments)
        {
            sb.Append("|a ").Append(a.GetString(0x3707));
            if (a.EmbeddedMessage is { } e)
            {
                sb.Append('{').Append(Describe(e)).Append('}');
            }
            else if (a.Properties.FirstOrDefault(p => p.Id == 0x3701) is { } data)
            {
                sb.Append(' ').Append(Hash(data.GetBytes(0).Span));
            }
        }

        return sb.ToString();
    }

    private static MapiMessage NewMessage(Random random, int step, bool embed = true)
    {
        // Now and then a body or an attachment big enough to need subnodes and data trees.
        int body = random.Next(8) == 0 ? random.Next(4_000, 30_000) : random.Next(0, 300);
        MapiMessage m = PstBuilderTests.Message($"s{step}-{random.Next(1000)}", random.Next(0, 4), random.Next(6) == 0 ? random.Next(1, 3) : 0,
            new string((char)('a' + (step % 26)), body));
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x0E07, MapiType.Integer32), BitConverter.GetBytes(random.Next(2))));
        if (random.Next(5) == 0)
        {
            m.Properties.Add(MapiProperty.Create(new MapiTag(0x8000, MapiType.Integer32), BitConverter.GetBytes(step),
                new MapiNamedProperty(MapiPropertySets.PublicStrings, "model-" + random.Next(4))));
        }

        if (embed && random.Next(10) == 0)
        {
            var a = new MapiAttachment(m);
            a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), BitConverter.GetBytes(5)));
            a.SetEmbeddedMessage(NewMessage(random, step, embed: false));
            m.AddAttachment(a);
        }

        return m;
    }

    [Theory]
    [InlineData(1, 0, false, true)]
    [InlineData(2, 0, true, true)]
    [InlineData(3, 7, false, false)]
    [InlineData(4, 0, true, false)]
    public void RandomEditsAgreeWithAModel(int seed, int autoCommitRows, bool incremental, bool noRollback)
    {
        int extra = int.TryParse(Environment.GetEnvironmentVariable("ONEMAIL_MODEL_SEEDS"), out int n) ? n : 1;
        int steps = int.TryParse(Environment.GetEnvironmentVariable("ONEMAIL_MODEL_STEPS"), out int s) ? s : 120;
        for (int k = 0; k < extra; k++)
        {
            // Rolled-back writes stay in free space, so zeroing is checked only on runs that drop nothing; a run that commits by itself cannot roll back.
            Run(seed + (k * 100), steps, autoCommitRows, incremental, rollback: !noRollback && autoCommitRows == 0);
        }
    }

    private static void Run(int seed, int steps, int autoCommitRows, bool incremental, bool rollback)
    {
        var random = new Random(seed);
        var options = new PstWriteOptions { AutoCommitRows = autoCommitRows, TableUpdates = incremental ? PstTableUpdates.Incremental : PstTableUpdates.Auto };
        string path = NdbEditorTests.Build(3, folders: 3);
        var file = new MemoryStream();
        file.Write(File.ReadAllBytes(path));
        File.Delete(path);

        var model = new Model();
        using (PstStore store = Open(file))
        {
            foreach (PstFolder f in store.EnumerateFolders().Where(f => f.Name!.StartsWith("Folder ", StringComparison.Ordinal)))
            {
                model.Folders[f.Nid] = new Folder(f.ParentFolder!.Nid, f.Name!);
                foreach (PstMessage m in f.EnumerateMessages())
                {
                    model.Items[m.Nid] = new Item(f.Nid, false, Describe(m), PstStoreCompare.Signature(m));
                }
            }
        }

        Nid top = model.Folders.Values.First().Parent;   // the IPM subtree: where top folders go, never changed itself
        Model committed = model.Copy();
        var touched = new HashSet<Nid>();
        var held = new List<(PstMessage Message, string Content)>();
        PstWritableStore w = PstStore.OpenForWriting(file, leaveOpen: true, options);
        var log = new List<string>();
        try
        {
            for (int step = 0; step < steps; step++)
            {
                Step(step);
            }

            Commit();
        }
        catch (Exception e)
        {
            Assert.Fail($"seed {seed}: {e}\n{string.Join("\n", log.TakeLast(25))}");
        }
        finally
        {
            w.Dispose();
        }

        Nid Pick<T>(Dictionary<Nid, T> from) => from.Keys.OrderBy(static x => x.Value).ElementAt(random.Next(from.Count));

        bool Inside(Nid folder, Nid ancestor)
        {
            while (model.Folders.TryGetValue(folder, out Folder? f))
            {
                if (folder == ancestor)
                {
                    return true;
                }

                folder = f.Parent;
            }

            return false;
        }

        void Commit()
        {
            w.Commit();
            committed = model.Copy();
            touched.Clear();
            Check();
        }

        void Check()
        {
            byte[] bytes = file.ToArray();
            NdbChecker.Report r = NdbChecker.Check(bytes);
            Assert.Equal([], r.Errors);
            Assert.Equal([], r.Soft.Where(static x => !x.StartsWith(NdbChecker.AboveCounter, StringComparison.Ordinal)));
            using PstStore store = Open(file);
            Assert.Equal([], store.Defects);
            Assert.Equal([], StoreChecks.Consistency(store));
            if (!rollback)
            {
                string copy = Path.Combine(Path.GetTempPath(), "onemail-model-" + Guid.NewGuid().ToString("N") + ".pst");
                File.WriteAllBytes(copy, bytes);
                Assert.Equal(0, NdbEditorTests.NonZeroFreeBytes(copy));
                File.Delete(copy);
            }

            List<PstFolder> folders = store.EnumerateFolders().ToList();
            Dictionary<Nid, PstFolder> byNid = folders.Where(f => committed.Folders.ContainsKey(f.Nid)).ToDictionary(static f => f.Nid);
            Assert.Equal(committed.Folders.Count, byNid.Count);
            Assert.DoesNotContain(folders, f => f.Name!.StartsWith("Folder ", StringComparison.Ordinal) && !committed.Folders.ContainsKey(f.Nid));
            var seen = new HashSet<Nid>();
            foreach ((Nid nid, Folder expected) in committed.Folders)
            {
                PstFolder f = byNid[nid];
                Assert.Equal(expected, new Folder(f.ParentFolder!.Nid, f.Name!));
                foreach (PstMessage m in f.EnumerateMessages(PstMessageSet.All))
                {
                    Assert.True(seen.Add(m.Nid), $"{m.Nid} is listed twice");
                    Assert.True(committed.Items.TryGetValue(m.Nid, out Item? item), $"{m.Nid} should not be there");
                    Assert.Equal((item.Folder, item.Associated, item.Content), (nid, m.IsAssociated, Describe(m)));
                    Assert.Empty(m.Defects);
                    string signature = PstStoreCompare.Signature(m);
                    if (item.Signature is null)
                    {
                        committed.Items[m.Nid] = item with { Signature = signature };
                        model.Items[m.Nid] = model.Items[m.Nid] with { Signature = signature };
                    }
                    else
                    {
                        Assert.Equal(item.Signature, signature);
                    }
                }
            }

            Assert.Equal(committed.Items.Count, seen.Count);
        }

        void Step(int step)
        {
            int op = random.Next(100);
            log.Add($"step {step} op {op} folders {model.Folders.Count} items {model.Items.Count}");
            if (op < 22 && model.Folders.Count > 0)
            {
                Nid folder = Pick(model.Folders);
                bool associated = random.Next(6) == 0;
                MapiMessage m = NewMessage(random, step);

                // Sometimes a copy of an item read from the store's own view.
                if (random.Next(4) == 0 && committed.Items.Count > 0 && w.View.TryOpenMessage(Pick(committed.Items), out PstMessage? source))
                {
                    m = source!;
                }

                string content = Describe(m);
                Nid nid = w.AddMessage(folder, m, associated);
                log.Add($" add {nid} to {folder}");
                model.Items[nid] = new Item(folder, associated, content, null);
                touched.Add(nid);
                Committed();
            }
            else if (op < 34 && model.Items.Count > 0)
            {
                Nid nid = Pick(model.Items);
                if (touched.Contains(nid))
                {
                    Commit();
                }

                MapiMessage m = NewMessage(random, step);

                // Sometimes the item itself, or another, as the view has it.
                if (random.Next(3) == 0 && committed.Items.Count > 0
                    && w.View.TryOpenMessage(random.Next(2) == 0 && committed.Items.ContainsKey(nid) ? nid : Pick(committed.Items), out PstMessage? source))
                {
                    m = source!;
                }

                string content = Describe(m);
                w.ReplaceMessage(nid, m);
                log.Add($" replace {nid}");
                model.Items[nid] = model.Items[nid] with { Content = content, Signature = null };
                touched.Add(nid);
                Committed();
            }
            else if (op < 46 && model.Items.Count > 0)
            {
                Nid nid = Pick(model.Items);
                Nid to = Pick(model.Folders);
                w.MoveMessage(nid, to);
                log.Add($" move {nid} to {to}");
                model.Items[nid] = model.Items[nid] with { Folder = to };
                Committed();
            }
            else if (op < 56 && model.Items.Count > 0)
            {
                Nid nid = Pick(model.Items);
                w.DeleteMessage(nid);
                log.Add($" delete {nid}");
                model.Items.Remove(nid);
                touched.Remove(nid);
                Committed();
            }
            else if (op < 62 && model.Folders.Count < 12)
            {
                Nid parent = model.Folders.Count == 0 || random.Next(3) == 0 ? top : Pick(model.Folders);
                string name = "Folder n" + step;
                Nid nid = w.CreateFolder(parent, name);
                log.Add($" create {nid} under {parent}");
                model.Folders[nid] = new Folder(parent, name);
                Committed();
            }
            else if (op < 66 && model.Folders.Count > 0)
            {
                Nid nid = Pick(model.Folders);
                w.RenameFolder(nid, "Folder r" + step);
                log.Add($" rename {nid}");
                model.Folders[nid] = model.Folders[nid] with { Name = "Folder r" + step };
                Committed();
            }
            else if (op < 72 && model.Folders.Count > 1)
            {
                Nid nid = Pick(model.Folders);
                Nid to = random.Next(4) == 0 ? top : Pick(model.Folders);
                log.Add($" move folder {nid} to {to}");
                if (Inside(to, nid))
                {
                    Assert.Throws<PstEditException>(() => w.MoveFolder(nid, to));
                }
                else
                {
                    w.MoveFolder(nid, to);
                    model.Folders[nid] = model.Folders[nid] with { Parent = to };
                    Committed();
                }
            }
            else if (op < 75 && model.Folders.Count > 2)
            {
                Nid nid = Pick(model.Folders);
                log.Add($" delete folder {nid}");
                w.DeleteFolder(nid);
                foreach (Nid item in model.Items.Where(i => Inside(i.Value.Folder, nid)).Select(static i => i.Key).ToList())
                {
                    model.Items.Remove(item);
                }

                foreach (Nid folder in model.Folders.Keys.Where(f => Inside(f, nid)).ToList())
                {
                    model.Folders.Remove(folder);
                }

                committed = model.Copy();
                touched.Clear();
                Check();
            }
            else if (op < 84)
            {
                Commit();
            }
            else if (op < 88 && rollback)
            {
                if (random.Next(2) == 0)
                {
                    log.Add(" rollback");
                    w.Rollback();
                }
                else
                {
                    log.Add(" dispose and open again");
                    w.Dispose();
                    held.Clear();
                    w = PstStore.OpenForWriting(file, leaveOpen: true, options);
                }

                model = committed.Copy();
                touched.Clear();
                Check();
            }
            else if (op < 94 && committed.Items.Count > 0)
            {
                Nid nid = Pick(committed.Items);
                // Taken from the view with its attachments not yet read; a pending delete does not show there.
                if (w.View.TryOpenMessage(nid, out PstMessage? m))
                {
                    held.Add((m!, committed.Items[nid].Content));
                }
            }
            else if (held.Count > 0)
            {
                // A held item reads as it was, or says that it is gone; never as anything else.
                int i = random.Next(held.Count);
                try
                {
                    Assert.Equal(held[i].Content, Describe(held[i].Message));
                }
                catch (InvalidOperationException)
                {
                }

                held.RemoveAt(i);
            }
        }

        // With AutoCommitRows the store commits by itself; the model follows when it did.
        void Committed()
        {
            if (autoCommitRows > 0 && !w.HasChanges)
            {
                committed = model.Copy();
                touched.Clear();
                Check();
            }
        }
    }

    private static PstStore Open(MemoryStream file)
    {
        Assert.True(PstStore.TryOpen(new MemoryStream(file.ToArray()), false, out PstStore? s, out _));
        return s!;
    }
}
