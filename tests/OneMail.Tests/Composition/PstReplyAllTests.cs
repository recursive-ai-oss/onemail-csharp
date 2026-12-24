using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Tests.Pst;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A PST message whose recipients or attachments cannot be read whole says so, on the item, in a reply to all, a forward, conversions and a copy into another store.</summary>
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
        if (what == "attachments")
        {
            Lose(file, node.Sub);
            return;
        }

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
        TestContext.Current.TestOutputHelper?.WriteLine(item.ToRecipients.Count + " | " + string.Join("; ", item.Defects.Select(d => d.Code)) + " | " + string.Join("; ", item.Message.Defects.Select(d => d.Kind + " [" + d.Location + "] " + d.Detail)));
        Assert.Equal(what != "none", reply.Defects.Any(d => d.Kind == CompositionDefectKind.OriginalIncomplete));
        Assert.Equal(what != "none", item.Message.Defects.Any(static d => d.Detail.Contains("recipient", StringComparison.Ordinal)));
        Assert.Equal(what != "none", item.Defects.Any());
        Assert.Equal(what != "none", SaysDamaged(item));
        SaysSoEverywhereElse(item, what != "none");
    }

    [Fact]
    public void AttachmentsLostWithTheSubnodeTreeAreReported()
    {
        byte[] file = new PstFixtureBuilder(NdbFormat.Unicode).Build(new FxFolder
        {
            Children = [new FxFolder { Name = "in", Messages = [new FxMessage { Subject = "target", Body = "text", Attachments = [new FxAttachment { Data = [1, 2, 3] }] }] }],
        }).Bytes;
        Harm(file, "attachments");
        using PstStore store = PstMessagingTests.Open(file);
        var item = new MapiMailItem(store.EnumerateMessages(PstMessageSet.Normal, Ct).Single(), default);

        Assert.Empty(item.Attachments);
        Assert.NotEmpty(item.Defects);
        Assert.Contains(item.Message.Defects, static d => d.Detail.Contains("the attachments are lost", StringComparison.Ordinal));
        Assert.True(SaysDamaged(item));
        SaysSoEverywhereElse(item, true);
    }

    // A forward, a message file, a new PST and an edited one. ReplaceMessage frees what it replaces, so it refuses such an item.
    private static void SaysSoEverywhereElse(MapiMailItem item, bool lost)
    {
        Assert.Equal(lost, item.CreateForward().Defects.Any(static d => d.Kind == CompositionDefectKind.OriginalIncomplete));
        using var msg = new MemoryStream();
        Assert.Equal(lost, MsgWriter.Write(item.Message, msg).Defects.Any(static d => d.Kind == MsgWriteDefectKind.SourceIncomplete));

        using var ms = new MemoryStream();
        Nid old;
        using (PstBuilder b = PstBuilder.Create(ms, leaveOpen: true, new PstBuilderOptions { Encryption = NdbEncryption.None }))
        {
            old = b.IpmSubtree.CreateFolder("Inbox").AddMessage(PstBuilderTests.Message("to be replaced", 1, 0, "body"));
            b.IpmSubtree.CreateFolder("Copies").AddMessage(item.Message);
            Assert.Equal(lost, b.Defects.Any(static d => d.Kind == PstWriteDefectKind.SourceIncomplete));
            b.Complete();
        }

        using PstWritableStore w = PstStore.OpenForWriting(ms, leaveOpen: true);
        Exception? refused = Record.Exception(() => w.ReplaceMessage(old, item.Message));
        if (lost)
        {
            Assert.Equal(PstEditFailure.Damaged, Assert.IsType<PstEditException>(refused).Reason);
        }
        else
        {
            Assert.Null(refused);
        }
    }

    private static bool SaysDamaged(MapiMailItem item) => new MapiToMimeConverter().Convert(item.Message).Report.Any(static e => e.Code == "SourceDamaged");

    // MS-PST 2.4.5.3 requires a recipient table and 2.4.6.1 an attachment table where mfHasAttach is set. What the case gives the message
    // says whether someone or something should be in the table it does not have.
    [Theory]
    [InlineData("IPM.Note", 0x0E04, "Ann", true, false)]
    [InlineData("IPM.Note", 0x0E03, "Cy", true, false)]
    [InlineData("IPM.Note", 0x0E02, "Dee", true, false)]
    [InlineData("IPM.Appointment", 0x0E04, "Ann; Bob", true, false)]
    [InlineData("IPM.Note", 0x0E07, "17", false, true)]
    [InlineData("IPM.Note", 0x0E1B, "true", false, true)]
    [InlineData("IPM.Note", 0x0E04, "", false, false)]
    [InlineData("IPM.Note", 0x0E04, "; ", false, false)]
    [InlineData("IPM.Note", 0x0E07, "8", false, false)]
    [InlineData("IPM.Note", 0x0E1B, "false", false, false)]
    [InlineData("IPM.Contact", 0x0E04, "", false, false)]
    [InlineData("IPM.StickyNote", 0x0E07, "1", false, false)]
    [InlineData("IPM.Appointment", 0x0E03, "", false, false)]
    public void AnAbsentTableIsALossOnlyWhenTheMessageSaysSomethingIsInIt(string messageClass, int id, string value, bool recipientsLost, bool attachmentsLost)
    {
        (ushort, ushort, byte[]) property = id switch
        {
            0x0E07 => ((ushort)id, 0x0003, BitConverter.GetBytes(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture))),
            0x0E1B => ((ushort)id, 0x000B, [value == "true" ? (byte)1 : (byte)0]),
            _ => ((ushort)id, 0x001F, System.Text.Encoding.Unicode.GetBytes(value)),
        };

        // Once in a message with no subnode tree at all, once in one whose tree holds a large body and no table.
        foreach (string body in new[] { "text", new string('b', 4_000) })
        {
            byte[] file = new PstFixtureBuilder(NdbFormat.Unicode).Build(new FxFolder
            {
                Children = [new FxFolder { Name = "in", Messages = [new FxMessage { Subject = "target", MessageClass = messageClass, Body = body, Extra = [property] }] }],
            }).Bytes;
            using PstStore store = PstMessagingTests.Open(file);
            var item = new MapiMailItem(store.EnumerateMessages(PstMessageSet.Normal, Ct).Single(), default);

            MapiDefectKind[] expected = recipientsLost ? [MapiDefectKind.RecipientCountMismatch] : attachmentsLost ? [MapiDefectKind.AttachmentCountMismatch] : [];
            Assert.Equal(expected.Select(static k => k.ToString()), item.Defects.Select(static d => d.Code));
            Assert.Equal(recipientsLost, item.CreateReplyAll().Defects.Any(static d => d.Kind == CompositionDefectKind.OriginalIncomplete));
            Assert.Equal(recipientsLost || attachmentsLost, SaysDamaged(item));
            SaysSoEverywhereElse(item, recipientsLost || attachmentsLost);
        }
    }
}
