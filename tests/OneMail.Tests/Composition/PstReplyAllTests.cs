using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Tests.Pst;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A PST message whose recipients or attachments cannot be read whole says so, on the item, in a reply to all and in a conversion.</summary>
public sealed class PstReplyAllTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Store(int recipients) => new PstFixtureBuilder(NdbFormat.Unicode).Build(new FxFolder
    {
        Children =
        [
            new FxFolder
            {
                Name = "in",
                Messages =
                [
                    new FxMessage
                    {
                        Subject = "target",
                        Body = "text",
                        Recipients = [.. Enumerable.Range(0, recipients).Select(i => new FxRecipient { Name = "Recipient number " + i, Smtp = "r" + i + "@example.com" })],
                    },
                ],
            },
        ],
    }).Bytes;

    // The block is listed at a place past the end of the file, so it cannot be read.
    private static void Lose(byte[] file, Bid bid) => PstSurgery.PatchBlockEntry(file, bid, (f, at) => System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(at + 8), f.Length + 0x10000L));

    private static void Harm(byte[] file, string what)
    {
        Nid nid;
        using (PstStore s = PstMessagingTests.Open(file))
        {
            nid = s.EnumerateMessages(PstMessageSet.Normal, Ct).Single().Nid;
        }

        NodeEntry node = PstSurgery.Node(file, nid);
        SubnodeEntry table = PstSurgery.Read(file, f => f.OpenSubnodes(node.Sub)!.Entries.Single(x => x.Nid.Value == 0x692));
        switch (what)
        {
            case "table":
                Lose(file, table.Data);
                break;
            case "rows":
                SubnodeEntry rows = PstSurgery.Read(file, f => f.OpenSubnodes(table.Sub)!.Entries.Single());
                Lose(file, rows.Data);
                break;
            case "row index":
                Lose(file, table.Sub);
                break;
            case "subnodes":
                Lose(file, node.Sub);
                break;
        }
    }

    [Theory]
    [InlineData("none", 3)]
    [InlineData("none", 60)]
    [InlineData("table", 3)]
    [InlineData("rows", 60)]
    [InlineData("row index", 60)]
    [InlineData("subnodes", 3)]
    public void AReplyToAllSaysWhenRecipientsMayBeMissing(string what, int recipients)
    {
        byte[] file = Store(recipients);
        if (what != "none")
        {
            Harm(file, what);
        }

        using PstStore store = PstMessagingTests.Open(file);
        var item = new MapiMailItem(store.EnumerateMessages(PstMessageSet.Normal, Ct).Single(), default);
        ComposedMessage reply = item.CreateReplyAll();
        TestContext.Current.TestOutputHelper!.WriteLine(item.ToRecipients.Count + " | " + string.Join("; ", item.Defects.Select(d => d.Code)) + " | " + string.Join("; ", item.Message.Defects.Select(d => d.Kind + " [" + d.Location + "] " + d.Detail)));
        Assert.Equal(what != "none", reply.Defects.Any(d => d.Kind == CompositionDefectKind.OriginalIncomplete));
        Assert.Equal(what != "none", item.Message.Defects.Any(static d => d.Detail.Contains("recipient", StringComparison.Ordinal)));
        Assert.Equal(what != "none", item.Defects.Any());
        Assert.Equal(what != "none", SaysDamaged(item));
    }

    private static bool SaysDamaged(MapiMailItem item) => new MapiToMimeConverter().Convert(item.Message).Report.Any(static e => e.Code == "SourceDamaged");
}
