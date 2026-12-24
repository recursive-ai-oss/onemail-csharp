using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Stores.Maildir;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>A store's top folder is found by the store's own pointer to it, whatever a client named it.</summary>
public class TopOfStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Pst(TempDir tmp, string top)
    {
        string path = tmp.Sub("source.pst");
        var message = new MapiMessage();
        message.Properties.Set(MapiProperty.Create(new MapiTag((uint)(MapiPid.MessageClass << 16 | 0x1F)), System.Text.Encoding.Unicode.GetBytes("IPM.Note")));
        message.Properties.Set(MapiProperty.Create(new MapiTag((uint)(MapiPid.Subject << 16 | 0x1F)), System.Text.Encoding.Unicode.GetBytes("one")));
        using (PstBuilder b = PstBuilder.Create(path))
        {
            b.IpmSubtree.CreateFolder("Inbox").AddMessage(message);
            b.Complete();
        }

        using PstWritableStore store = PstStore.OpenForWriting(path);
        store.RenameFolder(store.View.EnumerateFolders(Ct).First(f => f.Name == "Top of Personal Folders").Nid, top);
        store.Commit();
        return path;
    }

    private static List<string> MessageFolders(string path)
    {
        Assert.True(PstStore.TryOpen(path, out PstStore? store, out _));
        using (store)
        {
            return [.. store!.EnumerateFolders(Ct).SelectMany(f => f.EnumerateMessages(cancellationToken: Ct).Select(_ => f.Path)).Order(StringComparer.Ordinal)];
        }
    }

    [Theory]
    [InlineData("Top of Personal Folders")]
    [InlineData("Top of Outlook data file")]
    [InlineData("Racine")]
    public async Task CompactionKeepsEachFolderWhereItWas(string top)
    {
        using var tmp = new TempDir();
        string source = Pst(tmp, top);
        string compacted = tmp.Sub("compacted.pst");
        StoreConversionReport report = await PstCompaction.CompactAsync(source, compacted, cancellationToken: Ct);

        Assert.Empty(report.Errors);
        Assert.Equal(["Top of Personal Folders/Inbox"], MessageFolders(compacted));
    }

    [Theory]
    [InlineData("Top of Outlook data file")]
    [InlineData("Racine")]
    public async Task AddsToAStoreWhoseTopHasAnotherName(string top)
    {
        using var tmp = new TempDir();
        string path = Pst(tmp, top);
        string eml = tmp.Sub("two.eml");
        await File.WriteAllTextAsync(eml, "From: a@example.org\r\nSubject: two\r\n\r\nbody\r\n", Ct);

        StoreConversionReport report = await Mail.ConvertAsync(eml, ConvertFormat.Pst, path, new StoreConversionOptions { AddToExistingPst = true }, cancellationToken: Ct);

        Assert.Empty(report.Errors);
        Assert.Equal([top, top + "/Inbox"], MessageFolders(path));
    }

    [Fact]
    public void ARefusedKeywordDeliveryLeavesNothingBehind()
    {
        using var tmp = new TempDir();
        var store = new MaildirStore(new RecursiveAI.OneMail.Stores.PhysicalStoreFileSystem(tmp.Sub("md")));
        IEnumerable<string> keywords = Enumerable.Range(0, 27).Select(i => "k" + i);

        Assert.Throws<InvalidOperationException>(() => store.DeliverPath("Subject: x\n\n"u8.ToArray(), keywords: keywords));
        Assert.Throws<InvalidOperationException>(() => store.Deliver("Subject: x\n\n"u8.ToArray(), keywords: keywords));
        Assert.Empty(Directory.EnumerateFiles(tmp.Sub("md"), "*", SearchOption.AllDirectories));
    }
}
