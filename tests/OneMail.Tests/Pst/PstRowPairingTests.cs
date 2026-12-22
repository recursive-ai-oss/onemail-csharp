using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Pst.Recovery;
using RecursiveAI.OneMail.Recovery;
using RecursiveAI.OneMail.Sources;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Table rows that disagree with the nodes they stand for (docs/ambiguities.md P3): the node decides and nothing that is stored is dropped.</summary>
public class PstRowPairingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const uint NoAttachment = (0x999u << 5) | 5;
    private const uint NoMessage = (0x7777u << 5) | 4;
    private const uint NoFolder = (0x7777u << 5) | 2;

    private static PstStore Open(FxFolder inbox) =>
        PstMessagingTests.Open(PstMessagingTests.Build(NdbFormat.Unicode, new FxFolder { Name = "top", Children = [inbox] }));

    private static FxAttachment File(string name, uint? row = null, bool unlisted = false) =>
        new() { Name = name, Data = Encoding.ASCII.GetBytes(name), RowNid = row, Unlisted = unlisted };

    private static (List<string> Names, PstMessage Message) Attachments(PstStore s)
    {
        PstMessage m = s.EnumerateMessages(cancellationToken: Ct).Single();
        return ([.. m.Attachments.Select(a => a.FileName!)], m);
    }

    private static FxFolder Mail(params FxAttachment[] attachments) =>
        new() { Name = "Inbox", Messages = [new FxMessage { Subject = "s", Attachments = [.. attachments] }] };

    [Fact]
    public void ARowNamingNoSubnodeTakesTheSubnodeNoRowNames()
    {
        using PstStore s = Open(Mail(File("one.txt"), File("real.txt", NoAttachment), File("three.txt")));
        (List<string> names, PstMessage m) = Attachments(s);
        Assert.Equal(["one.txt", "real.txt", "three.txt"], names);
        Assert.Equal("real.txt", Encoding.ASCII.GetString(m.Attachments[1].Properties.Get(MapiPid.AttachDataBinary)!.GetBytes().ToArray()));
        Assert.Equal([MapiDefectKind.RowIdMismatch], s.Defects.Select(d => d.Kind));
    }

    [Fact]
    public void ARowNamingATableIsNotReadAsAnAttachment()
    {
        using PstStore s = Open(Mail(File("one.txt", 0x671), File("two.txt")));
        Assert.Equal(["one.txt", "two.txt"], Attachments(s).Names.Order(StringComparer.Ordinal));
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.RowIdMismatch);
    }

    [Fact]
    public void ARowNamingAnAttachmentTwiceDoesNotReadItTwice()
    {
        // The first attachment's subnode is (0x100000 << 5) | 5.
        using PstStore s = Open(Mail(File("one.txt"), File("two.txt", (0x100000u << 5) | 5)));
        Assert.Equal(["one.txt", "two.txt"], Attachments(s).Names);
        // The repeated key is also a defect of the table's row index.
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.RowIdMismatch);
    }

    [Fact]
    public void AnAttachmentSubnodeWithoutARowIsRead()
    {
        using PstStore s = Open(Mail(File("one.txt"), File("unlisted.txt", unlisted: true)));
        Assert.Equal(["one.txt", "unlisted.txt"], Attachments(s).Names);
        Assert.Equal([MapiDefectKind.RowIdMismatch], s.Defects.Select(d => d.Kind));
    }

    [Fact]
    public void AnEmbeddedMessageNamedByAnotherNidIsReadFromItsSubnode()
    {
        var embedded = new FxAttachment { Name = "inner", Embedded = new FxMessage { Subject = "inside" }, ObjectNid = (0x999u << 5) | 4 };
        using PstStore s = Open(Mail(embedded));
        Assert.Equal("inside", Attachments(s).Message.Attachments[0].EmbeddedMessage!.Subject);
        Assert.Equal([MapiDefectKind.RowIdMismatch], s.Defects.Select(d => d.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AContentsRowNamingNoNodeGivesWayToTheFoldersUnlistedMessage(bool associated)
    {
        List<FxMessage> messages = [new FxMessage { Subject = "first" }, new FxMessage { Subject = "moved", RowNid = associated ? NoMessage + 4 : NoMessage }];
        var inbox = associated ? new FxFolder { Name = "Inbox", Associated = messages } : new FxFolder { Name = "Inbox", Messages = messages };
        using PstStore s = Open(inbox);
        PstMessageSet set = associated ? PstMessageSet.Associated : PstMessageSet.Normal;
        Assert.Equal(["first", "moved"], s.EnumerateMessages(set, Ct).Select(m => m.Subject));
        Assert.Equal([MapiDefectKind.RowIdMismatch], s.Defects.Select(d => d.Kind));
    }

    [Fact]
    public void AHierarchyRowNamingNoNodeGivesWayToTheUnlistedFolder()
    {
        var sub = new FxFolder { Name = "sub", RowNid = NoFolder, Messages = [new FxMessage { Subject = "inside" }] };
        using PstStore s = Open(new FxFolder { Name = "Inbox", Children = [sub] });
        Assert.Equal(["", "Inbox", "Inbox/sub"], s.EnumerateFolders(Ct).Select(f => f.Path));
        Assert.Equal(["inside"], s.EnumerateMessages(cancellationToken: Ct).Select(m => m.Subject));
        Assert.All(s.Defects, d => Assert.Equal(MapiDefectKind.RowIdMismatch, d.Kind));
        Assert.NotEmpty(s.Defects);
    }

    [Fact]
    public void MoreUnlistedNodesThanRowsWithoutOneAreNotGuessedBetween()
    {
        // Two messages have no row of their own and one row names nothing: which of the two it meant cannot be told.
        using PstStore s = Open(new FxFolder
        {
            Name = "Inbox",
            Messages = [new FxMessage { Subject = "a" }, new FxMessage { Subject = "b", NoRow = true }, new FxMessage { Subject = "c", RowNid = NoMessage }],
        });
        Assert.DoesNotContain("b", s.EnumerateMessages(cancellationToken: Ct).Select(m => m.Subject));
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.NodeMissing);
        Assert.DoesNotContain(s.Defects, d => d.Kind == MapiDefectKind.RowIdMismatch);
    }

    [Fact]
    public void NamedPropertiesAndValuesPastALimitAreReported()
    {
        var message = new FxMessage { Subject = "s", NamedNumbers = { (MapiPropertySets.PublicStrings, 1, 1), (MapiPropertySets.PublicStrings, 2, 2) } };
        byte[] bytes = PstMessagingTests.Build(NdbFormat.Unicode, new FxFolder { Name = "top", Messages = [message] });
        Assert.True(PstStore.TryOpen(bytes, out PstStore? opened, out _, new PstReaderOptions { MaxNamedProperties = 1 }));
        using PstStore s = opened!;
        Assert.Contains(s.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void RecoveryDoesNotCallAnUnlistedMessageLive()
    {
        byte[] bytes = PstMessagingTests.Build(NdbFormat.Unicode, new FxFolder
        {
            Name = "top",
            Messages = [new FxMessage { Subject = "kept" }, new FxMessage { Subject = "unlisted", RowNid = NoMessage }],
        });
        Assert.True(PstRecovery.TryOpen(new MemorySource(bytes), false, out PstRecovery? opened, new PstRecoveryOptions { Forensic = true }, Ct));
        using PstRecovery r = opened!;
        List<PstRecoveredItem> items = [.. r.EnumerateItems(Ct)];
        Assert.Equal(RecoveryStatus.SoftDeleted, items.Single(i => i.Message.Subject == "unlisted").Provenance.Status);
        Assert.Equal(RecoveryStatus.Live, items.Single(i => i.Message.Subject == "kept").Provenance.Status);
    }
}
