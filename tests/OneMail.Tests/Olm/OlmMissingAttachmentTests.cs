using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Msg;

namespace RecursiveAI.OneMail.Tests.Olm;

/// <summary>An attachment whose file the archive lacks is reported; one whose file is empty is written as an empty file.</summary>
public class OlmMissingAttachmentTests
{
    private static byte[] Archive(bool inline)
    {
        string folder = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/";
        string Entry(string name, string file) => $"<messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"{name}\" OPFAttachmentURL=\"{folder}{file}\""
            + (inline ? $" OPFAttachmentContentID=\"{name}@x\"" : string.Empty) + "/>";
        string body = OlmTestArchive.El("OPFMessageCopySubject", "s") + OlmTestArchive.El("OPFMessageCopyBody", "<p>text</p>")
            + OlmTestArchive.El("OPFMessageGetHasHTML", "1E0")
            + $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}>{Entry("empty.bin", "a")}{Entry("gone.bin", "nothing")}</OPFMessageCopyAttachmentList>";
        return OlmTestArchive.WithFolders().Add(folder + "a", Array.Empty<byte>()).Message("Inbox", 0, body).Build();
    }

    [Theory]
    [InlineData(ConvertFormat.Eml, false)]
    [InlineData(ConvertFormat.Eml, true)]
    [InlineData(ConvertFormat.Mbox, false)]
    [InlineData(ConvertFormat.Maildir, false)]
    [InlineData(ConvertFormat.AppleMail, false)]
    [InlineData(ConvertFormat.Msg, false)]
    [InlineData(ConvertFormat.Pst, false)]
    public async Task AMissingFileIsALossAndAnEmptyOneIsCarried(ConvertFormat format, bool inline)
    {
        string work = Directory.CreateTempSubdirectory("olm-missing").FullName;
        try
        {
            string source = Path.Combine(work, "source.olm");
            File.WriteAllBytes(source, Archive(inline));
            string destination = Path.Combine(work, format == ConvertFormat.Mbox ? "out.mbox" : format == ConvertFormat.Pst ? "out.pst" : "out");
            StoreConversionReport report = await new StoreConverter().ConvertAsync(source, format, destination, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1L, report.ItemsWritten);
            Assert.Contains(report.Losses, l => l.Code == "AttachmentWithoutData");

            string[] names;
            if (format == ConvertFormat.Msg)
            {
                Assert.True(MsgFile.TryOpen(File.ReadAllBytes(Directory.EnumerateFiles(destination, "*.msg", SearchOption.AllDirectories).Single()), out MsgFile? msg, out _));
                using (msg)
                {
                    names = [.. msg!.Message.Attachments.Select(a => a.FileName!)];
                }
            }
            else if (format == ConvertFormat.Eml)
            {
                // A folder of .eml files is not a store; each file is read by itself.
                string file = Directory.EnumerateFiles(destination, "*.eml", SearchOption.AllDirectories).Single();
                names = [.. MimeMailItem.Parse(File.ReadAllBytes(file)).Attachments.Select(a => a.FileName!)];
            }
            else
            {
                names = await Names(destination);
            }

            Assert.Equal(["empty.bin"], names);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<string[]> Names(string store)
    {
        List<string> names = [];
        await using MailContainer container = Mail.Open(store);
        await foreach (IMailItem item in container.WithCancellation(TestContext.Current.CancellationToken))
        {
            names.AddRange(item.Attachments.Select(a => a.FileName!));
        }

        return [.. names];
    }
}
