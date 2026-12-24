using System.IO.Compression;
using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime.Reading;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Olm;
using RecursiveAI.OneMail.Tests.Olm;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>A conversion says what its source could not give it whole.</summary>
public sealed partial class SourceLossTests : IDisposable
{
    private const int Length = 60_000;
    private readonly string _work = Directory.CreateTempSubdirectory("source-loss").FullName;

    public void Dispose() => Directory.Delete(_work, true);

    private static MapiProperty Property(ushort id, MapiType type, byte[] value) => MapiProperty.CreateOwned(new MapiTag(id, type), value);

    private static MapiMessage Message(int body = 0)
    {
        MapiMessage m = new();
        m.Properties.Add(Property(MapiPid.MessageClass, MapiType.UnicodeString, Encoding.Unicode.GetBytes("IPM.Note")));
        m.Properties.Add(Property(MapiPid.Subject, MapiType.UnicodeString, Encoding.Unicode.GetBytes("Filed")));
        if (body > 0)
        {
            m.Properties.Add(Property(MapiPid.Body, MapiType.UnicodeString, Encoding.Unicode.GetBytes(new string('b', body))));
        }

        MapiAttachment a = new(m);
        a.Properties.Add(Property(MapiPid.AttachMethod, MapiType.Integer32, BitConverter.GetBytes(1)));
        a.Properties.Add(Property(MapiPid.AttachLongFilename, MapiType.UnicodeString, Encoding.Unicode.GetBytes("large.bin")));
        a.Properties.Add(Property(MapiPid.AttachDataBinary, MapiType.Binary, [.. Enumerable.Range(0, Length).Select(i => (byte)(i * 7))]));
        m.AddAttachment(a);
        return m;
    }

    // A store with one message; the XBLOCK (MS-PST 2.2.2.8.3.2.1) of the value of 'total' bytes is then damaged.
    private string Pst(Action<byte[], int>? damage, int body = 0, int total = Length)
    {
        string path = Path.Combine(_work, "source.pst");
        using (PstBuilder b = PstBuilder.Create(path))
        {
            b.IpmSubtree.CreateFolder("Inbox").AddMessage(Message(body));
            b.IpmSubtree.CreateFolder("Empty");
            b.Complete();
        }

        if (damage is not null)
        {
            byte[] file = File.ReadAllBytes(path);
            byte[] header = [1, 1, (byte)((total + 8175) / 8176), 0, .. BitConverter.GetBytes(total)];
            int at = file.AsSpan().IndexOf(header);
            Assert.True(at > 0);
            damage(file, at);
            File.WriteAllBytes(path, file);
        }

        return path;
    }

    private static void Unlisted(byte[] file, int at) => file[at + 8 + 7] ^= 0x40;

    private static void Unreadable(byte[] file, int at) => file[at] ^= 0xFF;

    private static bool Incomplete(LossEntry e) => e is { Code: "AttachmentIncomplete", Name: "large.bin", Path: "attachment[0]" };

    [Theory]
    [InlineData(ConvertFormat.Msg, false)]
    [InlineData(ConvertFormat.Msg, true)]
    [InlineData(ConvertFormat.Tnef, false)]
    [InlineData(ConvertFormat.Tnef, true)]
    [InlineData(ConvertFormat.Eml, false)]
    [InlineData(ConvertFormat.Eml, true)]
    public void APstAttachmentThatIsNotWholeIsALoss(ConvertFormat format, bool unreadable)
    {
        using MailContainer box = MailContainer.Open(Pst(unreadable ? Unreadable : Unlisted));
        ConversionResult<byte[]?> r = StoreConverter.ConvertItem(box.Enumerate().Single(), format);
        Assert.Contains(r.Report, Incomplete);
    }

    [Theory]
    [InlineData(ConvertFormat.Msg)]
    [InlineData(ConvertFormat.Mbox)]
    [InlineData(ConvertFormat.Pst)]
    public async Task AStoreConversionSaysSoToo(ConvertFormat format)
    {
        var items = new List<StoreItemResult>();
        StoreConversionReport report = await new StoreConverter().ConvertAsync(Pst(Unlisted), format, Path.Combine(_work, "out." + format), new Collect(items), TestContext.Current.CancellationToken);
        Assert.Equal(1L, report.ItemsWithContentLoss);
        Assert.Contains(Assert.Single(items).Losses, Incomplete);
    }

    [Theory]
    [InlineData(ConvertFormat.Msg)]
    [InlineData(ConvertFormat.Tnef)]
    [InlineData(ConvertFormat.Eml)]
    [InlineData(ConvertFormat.Pst)]
    public async Task AWholeSourceAddsNothing(ConvertFormat format)
    {
        StoreConversionReport report = await new StoreConverter().ConvertAsync(Pst(null, body: 20_000), format, Path.Combine(_work, "out." + format), cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(report.Losses, l => l.Code is "AttachmentIncomplete" or "SourceDamaged" or "SourceLimit" or "SourceTruncated");
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void TheMimeConverterAloneSaysSo()
    {
        using MailContainer box = MailContainer.Open(Pst(Unlisted));
        var item = (MapiMailItem)box.Enumerate().Single();
        Assert.Contains(new MapiToMimeConverter().Convert(item.Message).Report, Incomplete);
    }

    [Fact]
    public void AForwardSaysItsBodyIsNotWhole()
    {
        using MailContainer box = MailContainer.Open(Pst(Unlisted, body: 40_000, total: 80_000));
        ComposedMessage c = box.Enumerate().Single().CreateForward(new CompositionOptions { From = new MailAddress("Me", "me@me.example") });
        Assert.Contains(c.Defects, d => d.Kind == CompositionDefectKind.BodyNotAvailable);
    }

    private static byte[] LongMessage() => Encoding.ASCII.GetBytes("From: a@x.example\r\nSubject: long\r\n\r\n" + new string('x', 5000) + "\r\n");

    [Theory]
    [InlineData(ConvertFormat.Eml)]
    [InlineData(ConvertFormat.Msg)]
    public async Task ASourceCutByTheSizeLimitIsALoss(ConvertFormat format)
    {
        string source = Path.Combine(_work, "long.eml");
        File.WriteAllBytes(source, LongMessage());
        var options = new StoreConversionOptions { Mime = new MimeReaderOptions { Limits = new MimeLimits { MaxTotalBytes = 2000 } } };
        StoreConversionReport report = await new StoreConverter(options).ConvertAsync(source, format, Path.Combine(_work, "out"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(report.Losses, l => l.Code == "SourceTruncated");
        Assert.Equal(1L, report.ItemsWithContentLoss);
    }

    [Theory]
    [InlineData(ConvertFormat.Eml)]
    [InlineData(ConvertFormat.Msg)]
    [InlineData(ConvertFormat.Pst)]
    public async Task AnAttachmentAppleMailKeptOutsideTheMessageIsALoss(ConvertFormat format)
    {
        byte[] message = Encoding.ASCII.GetBytes("From: a@x.example\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nhi\n--b\n"
            + "Content-Type: application/pdf\nContent-Disposition: attachment; filename=kept.pdf\nX-Apple-Content-Length: 1234\n\n\n--b--\n");
        string source = Path.Combine(_work, "1.partial.emlx");
        File.WriteAllBytes(source, [.. Encoding.ASCII.GetBytes(message.Length + "\n"), .. message]);
        StoreConversionReport report = await new StoreConverter().ConvertAsync(source, format, Path.Combine(_work, "out"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(report.Losses, l => l is { Code: "AttachmentWithoutData", Example: "kept.pdf" });
    }

    // The archive ends inside the attachment's entry, which is the last one; what comes before it is whole.
    [Theory]
    [InlineData(ConvertFormat.Eml, CompressionLevel.NoCompression)]
    [InlineData(ConvertFormat.Msg, CompressionLevel.NoCompression)]
    [InlineData(ConvertFormat.Eml, CompressionLevel.Fastest)]
    public void AnOlmAttachmentCutShortIsALoss(ConvertFormat format, CompressionLevel level)
    {
        string url = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/a";
        string list = $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}><messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"cut.bin\" OPFAttachmentURL=\"{url}\"/></OPFMessageCopyAttachmentList>";
        byte[] data = new byte[40_000];
        new Random(1).NextBytes(data);
        byte[] zip = OlmTestArchive.WithFolders().Message("Inbox", 0, OlmTestArchive.El("OPFMessageCopyBody", "text") + list).Add(url, data).Build(level);
        int entry = zip.AsSpan().IndexOf((ReadOnlySpan<byte>)data.AsSpan(0, 16));
        int end = entry > 0 ? entry + 20_000 : zip.Length - 25_000;

        using OlmArchive olm = OlmArchive.Open(new MemorySource(zip.AsMemory(0, end)), false, null, new OlmReaderOptions { Recovery = true });
        ConversionResult<byte[]?> r = StoreConverter.ConvertItem(olm.Enumerate().Single(), format);
        Assert.True(r.Report.Any(l => l is { Code: "AttachmentIncomplete", Name: "cut.bin" }), string.Join(" ; ", r.Report));
        Assert.NotNull(r.Value);
    }

    private sealed class Collect(List<StoreItemResult> into) : IProgress<StoreItemResult>
    {
        public void Report(StoreItemResult value) => into.Add(value);
    }
}
