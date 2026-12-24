using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using static RecursiveAI.OneMail.Tests.Msg.MsgWriterTestHelpers;

namespace RecursiveAI.OneMail.Tests.Msg;

/// <summary>Every order of adding, reading and writing, up to four steps, on a message read from a file.</summary>
public class AddOrderTests
{
    private static MapiProperty Str(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiProperty Int(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static void Add(MapiMessage m, bool recipient, string name)
    {
        if (recipient)
        {
            var r = new MapiRecipient(m);
            r.Properties.Add(Int(MapiPid.RecipientType, 1));
            r.Properties.Add(Str(MapiPid.DisplayName, name));
            m.AddRecipient(r);
        }
        else
        {
            var a = new MapiAttachment(m);
            a.Properties.Add(Int(MapiPid.AttachMethod, 1));
            a.Properties.Add(Str(MapiPid.AttachLongFilename, name));
            a.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), [1]));
            m.AddAttachment(a);
        }
    }

    private static string[] Names(MapiMessage m, bool recipient) =>
        recipient ? [.. m.Recipients.Select(r => r.DisplayName!)] : [.. m.Attachments.Select(a => a.FileName!)];

    private static byte[] Source(int own)
    {
        var m = new MapiMessage();
        m.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(Str(MapiPid.DisplayTo, own == 0 ? string.Empty : "own"));
        if (own > 0)
        {
            Add(m, true, "own");
            Add(m, false, "own");
        }

        return MsgWriter.ToArray(m);
    }

    private static byte[] Pst(MapiMessage m)
    {
        using var ms = new MemoryStream();
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true))
        {
            b.IpmSubtree.CreateFolder("Inbox").AddMessage(m);
            b.Complete();
        }

        return ms.ToArray();
    }

    private static PstMessage Single(PstStore store) => store.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single();

    private static void CheckWritten(MapiMessage back, bool recipient, List<string> expected, string what)
    {
        Assert.True(expected.SequenceEqual(Names(back, recipient)), $"{what}: wrote {string.Join(",", Names(back, recipient))}");
        if (recipient)
        {
            // A message with nobody to list may have no display list at all; one it has, or a writer derives, names them all.
            string? to = back.GetString(MapiPid.DisplayTo)?.TrimEnd('\0');
            Assert.True(to == string.Join("; ", expected) || (to is null && expected.FirstOrDefault() != "own"), $"{what}: To is {to}");
        }
        else if (expected.Count > 0)
        {
            Assert.Equal(0x10, (back.GetInt32(MapiPid.MessageFlags) ?? 0) & 0x10);
        }
    }

    private static void CheckMsg(MapiMessage m, bool recipient, List<string> expected, string what) =>
        CheckWritten(OpenAll(MsgWriter.ToArray(m)).Message, recipient, expected, what);

    private static void CheckPst(MapiMessage m, bool recipient, List<string> expected, string what)
    {
        Assert.True(PstStore.TryOpen((ReadOnlyMemory<byte>)Pst(m), out PstStore? store, out _));
        using (store)
        {
            CheckWritten(Single(store!), recipient, expected, what);
        }
    }

    private static readonly string[] Steps = ["add", "read", "write"];

    private static IEnumerable<string[]> Orders()
    {
        List<string[]> last = [[]];
        for (int n = 0; n < 4; n++)
        {
            last = [.. last.SelectMany(o => Steps.Select(s => (string[])[.. o, s]))];
            foreach (string[] order in last)
            {
                yield return order;
            }
        }
    }

    private static void Run(MapiMessage m, bool recipient, int own, string[] order, Action<MapiMessage, List<string>, string> write)
    {
        string what = string.Join(",", order);
        List<string> expected = own > 0 ? ["own"] : [];
        var view = new MapiMailItem(m, default);
        int added = 0;
        foreach (string step in order)
        {
            if (step == "add")
            {
                string name = "new" + ++added;
                Add(m, recipient, name);
                expected.Add(name);
            }
            else if (step == "read")
            {
                Assert.True(expected.SequenceEqual(Names(m, recipient)), $"{what}: read {string.Join(",", Names(m, recipient))}");
                CheckView();
            }
            else
            {
                write(m, expected, what);
            }
        }

        Assert.True(expected.SequenceEqual(Names(m, recipient)), $"{what}: ends with {string.Join(",", Names(m, recipient))}");
        CheckView();
        write(m, expected, what);
        Assert.DoesNotContain(m.Defects, d => d.Kind is MapiDefectKind.AttachmentCountMismatch or MapiDefectKind.RecipientCountMismatch);

        void CheckView()
        {
            // The view keeps its attachment list between calls; it builds the recipient lists afresh each time.
            Assert.True(recipient || expected.SequenceEqual(view.Attachments.Select(a => a.FileName!)), $"{what}: the view differs");
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void MsgAndOft(bool recipient, int own)
    {
        byte[] file = Source(own);
        using var template = new MemoryStream();
        MsgWriter.Write(OpenAll(file).Message, template, new MsgWriterOptions { Template = true });
        foreach (byte[] source in new[] { file, template.ToArray() })
        {
            foreach (string[] order in Orders())
            {
                Run(MsgTestHelpers.Open(source).Message, recipient, own, order, (m, expected, what) =>
                {
                    CheckMsg(m, recipient, expected, what);
                    CheckPst(m, recipient, expected, what);
                });
            }
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void ReadOnlyPst(bool recipient, int own)
    {
        byte[] file = Pst(OpenAll(Source(own)).Message);
        foreach (string[] order in Orders())
        {
            Assert.True(PstStore.TryOpen((ReadOnlyMemory<byte>)file, out PstStore? store, out _));
            using (store)
            {
                Run(Single(store!), recipient, own, order, (m, expected, what) =>
                {
                    CheckMsg(m, recipient, expected, what);
                    CheckPst(m, recipient, expected, what);
                });
            }
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    public void PstOpenForWriting(bool recipient, int own)
    {
        byte[] file = Pst(OpenAll(Source(own)).Message);
        foreach (string[] order in Orders())
        {
            using var stream = new MemoryStream();
            stream.Write(file);
            using PstWritableStore writable = PstStore.OpenForWriting(stream, leaveOpen: true);
            PstMessage message = writable.View.EnumerateMessages(cancellationToken: TestContext.Current.CancellationToken).Single();
            bool replaced = false;
            Run(message, recipient, own, order, (m, expected, what) =>
            {
                // The object read before the first replacement is what gets written each time.
                writable.ReplaceMessage(message.Nid, m);
                writable.Commit();
                replaced = true;
                CheckWritten(Single(writable.View), recipient, expected, what);
            });
            Assert.True(replaced);
        }
    }
}
