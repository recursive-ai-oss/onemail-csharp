using System.IO.Compression;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Olm;

namespace RecursiveAI.OneMail.Tests.Olm;

/// <summary>One entry over a limit costs that entry only.</summary>
public class OlmLimitTests
{
    private static readonly byte[] Zeros = new byte[40 << 20];

    // A record file that is all comment: the XML reader goes through the whole of it.
    private static byte[] Bulk(int length) => System.Text.Encoding.ASCII.GetBytes("<emails><!--" + new string('a', length) + "--></emails>");

    private static string Body(string subject) => OlmTestArchive.El("OPFMessageCopySubject", subject);

    private static List<string?> Subjects(OlmArchive a) => [.. a.Enumerate().Select(i => i.Subject)];

    private static OlmArchive Open(byte[] zip, OlmReaderOptions? o = null) => OlmArchive.Open(new MemorySource(zip), false, null, o);

    [Fact]
    public void EntriesAfterOneOverTheExpansionRatioAreRead()
    {
        byte[] zip = OlmTestArchive.WithFolders()
            .Add(OlmTestArchive.Root + "Inbox/message_00000.xml", Bulk(40 << 20))
            .Message("Inbox", 1, Body("one"))
            .Message("Inbox", 2, Body("two"))
            .Build(CompressionLevel.SmallestSize);
        using OlmArchive a = Open(zip);

        Assert.Equal(["one", "two"], Subjects(a));
        Assert.Contains(a.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded);
        Assert.DoesNotContain(a.Defects, d => d.Entry.EndsWith("00001.xml", StringComparison.Ordinal) || d.Entry.EndsWith("00002.xml", StringComparison.Ordinal));
    }

    [Fact]
    public void ManyEntriesUnderTheRatioDoNotMultiplyTheAllowance()
    {
        // Each is within the 32 MiB an entry may expand to freely; together they are far over the ratio.
        var builder = OlmTestArchive.WithFolders().Add(OlmTestArchive.Root + "Inbox/message_00000.xml", Bulk(40 << 20));
        for (int i = 1; i <= 12; i++)
        {
            builder.Add($"{OlmTestArchive.Root}Inbox/message_{i:D5}.xml", Bulk(30 << 20));
        }

        byte[] zip = builder.Build(CompressionLevel.SmallestSize);
        using OlmArchive a = Open(zip, new OlmReaderOptions { MaxExpansionRatio = 100 });

        Assert.Empty(Subjects(a));
        Assert.True(a.Defects.Count(d => d.Kind == OlmDefectKind.ArchiveLimitExceeded) > 5);
    }

    [Fact]
    public void EntriesTogetherStayWithinATotalAtTheDefaultRatio()
    {
        var builder = OlmTestArchive.WithFolders();
        for (int i = 0; i < 8; i++)
        {
            builder.Add($"{OlmTestArchive.Root}Inbox/message_{i:D5}.xml", Bulk(30 << 20));
        }

        byte[] zip = builder.Message("Inbox", 9, Body("last")).Build(CompressionLevel.SmallestSize);
        using OlmArchive a = Open(zip);

        // 240 MiB from a few hundred KiB: the total is 64 MiB plus 100 times the archive, so what follows the third entry is not opened.
        Assert.Empty(Subjects(a));
        Assert.True(a.Defects.Count(d => d.Kind == OlmDefectKind.ArchiveLimitExceeded) >= 6);
    }

    [Fact]
    public void AnEntryReadAgainIsCountedOnce()
    {
        string url = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/zeros";
        string list = $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}><messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"z.bin\" OPFAttachmentURL=\"{url}\"/></OPFMessageCopyAttachmentList>";
        byte[] zip = OlmTestArchive.WithFolders().Message("Inbox", 0, Body("one") + list).Add(url, new byte[20 << 20]).Build(CompressionLevel.SmallestSize);
        using OlmArchive a = Open(zip);
        IMailAttachment attachment = a.Enumerate().Single().Attachments.Single();

        // 160 MiB in all, from 20 MiB of content.
        for (int i = 0; i < 8; i++)
        {
            using Stream s = attachment.Open();
            var copy = new MemoryStream();
            s.CopyTo(copy);
            Assert.Equal(20 << 20, copy.Length);
        }
    }

    [Fact]
    public void RecoveryStaysWithinTheTotalToo()
    {
        var builder = OlmTestArchive.WithFolders();
        for (int i = 0; i < 8; i++)
        {
            builder.Add($"{OlmTestArchive.Root}Inbox/message_{i:D5}.xml", OlmTestArchive.Emails(Body("s" + i) + "<!--" + new string('a', 30 << 20) + "-->"));
        }

        using OlmArchive a = Open(builder.Build(CompressionLevel.SmallestSize), new OlmReaderOptions { Recovery = true });

        // The total is passed in the third entry. Nothing after it is opened, by either way of reading, and none of it is called damaged.
        Assert.True(Subjects(a).Count <= 3);
        Assert.Equal(["s0", "s1"], Subjects(a).Take(2));
        Assert.Contains(a.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded);
        Assert.DoesNotContain(a.Defects, d => d.Kind is OlmDefectKind.EntryDamaged or OlmDefectKind.EntryUnreadable);
    }

    [Fact]
    public void EntriesPastTheCountAreLeftAndTheFirstKept()
    {
        byte[] zip = OlmTestArchive.WithFolders().Message("Inbox", 0, Body("one")).Message("Inbox", 1, Body("two")).Build();
        using OlmArchive a = Open(zip, new OlmReaderOptions { MaxEntryCount = 2 });

        Assert.Equal(["one"], Subjects(a));
        Assert.Contains(a.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded);
    }

    [Fact]
    public void AnAttachmentRefusedWhileReadIsRecordedAndTheRestReads()
    {
        string url = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/zeros";
        string list = $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}><messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"z.bin\" OPFAttachmentURL=\"{url}\"/></OPFMessageCopyAttachmentList>";
        byte[] zip = OlmTestArchive.WithFolders()
            .Message("Inbox", 0, Body("one") + list)
            .Add(url, Zeros)
            .Message("Inbox", 1, Body("two"))
            .Build(CompressionLevel.SmallestSize);
        using OlmArchive a = Open(zip);

        List<OlmItem> items = [.. a.Enumerate()];
        Assert.Equal(["one", "two"], items.Select(i => i.Subject));
        using Stream s = items[0].Attachments[0].Open();
        Assert.ThrowsAny<Exception>(() => s.CopyTo(Stream.Null));
        Assert.Contains(a.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded && d.Entry == url);
        Assert.Equal(["one", "two"], Subjects(a));
    }
}
