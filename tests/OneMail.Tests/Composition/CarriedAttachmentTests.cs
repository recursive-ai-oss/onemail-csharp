using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Olm;
using RecursiveAI.OneMail.Tests.Olm;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A forward or reply carries an attachment whole or leaves it out and says so.</summary>
public class CarriedAttachmentTests
{
    private static CompositionOptions Options(ForwardStyle style = ForwardStyle.Inline) => new() { From = new MailAddress("Me", "me@me.example"), ForwardStyle = style };

    private static OlmArchive Archive()
    {
        string url = OlmTestArchive.Root + "Inbox/com.microsoft.__Attachments/id@x_0000";
        string att = $"<OPFMessageCopyAttachmentList{OlmTestArchive.X}><messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"kept.bin\" OPFAttachmentURL=\"{url}\"/>"
            + $"<messageAttachment{OlmTestArchive.X} OPFAttachmentName=\"gone.bin\" OPFAttachmentURL=\"{OlmTestArchive.Root}Inbox/com.microsoft.__Attachments/nothing\"/></OPFMessageCopyAttachmentList>";
        string body = OlmTestArchive.El("OPFMessageCopySubject", "s") + OlmTestArchive.El("OPFMessageCopyBody", "text") + att;
        byte[] zip = OlmTestArchive.WithFolders().Add(url, "content"u8.ToArray()).Message("Inbox", 0, body).Build();
        return OlmArchive.Open(new MemorySource(zip), false, null, null);
    }

    private static List<string?> Files(ComposedMessage c) =>
        [.. MimeMailItem.Parse(c.Message.ToArray()).Attachments.Select(a => a.FileName)];

    private static List<string> Skipped(ComposedMessage c) => [.. c.Defects.Where(d => d.Kind == CompositionDefectKind.AttachmentSkipped).Select(d => d.Detail)];

    [Fact]
    public void AForwardFromAnOlmArchiveLeavesOutTheAttachmentThatIsNotThere()
    {
        using OlmArchive olm = Archive();
        ComposedMessage c = olm.Enumerate().Single().CreateForward(Options());
        Assert.Equal(["kept.bin"], Files(c));
        Assert.Equal(["gone.bin"], Skipped(c));
    }

    [Fact]
    public void AnOlmRecordForwardedAsAnAttachmentKeepsItsFiles()
    {
        using OlmArchive olm = Archive();
        ComposedMessage c = olm.Enumerate().Single().CreateForward(Options(ForwardStyle.Attachment));
        MimeEntity m = MimeEntity.Parse(c.Message.ToArray());
        var original = ((MimeMultipart)m).Children.OfType<MimeMessagePart>().Single().Message!;
        Assert.Equal("s", original.Headers.GetFirst("Subject")!.Value);
        Assert.Equal(["kept.bin"], MimeMailItem.Parse(original.ToArray()).Attachments.Select(a => a.FileName));
        Assert.Equal(["gone.bin"], Skipped(c));
    }

    [Theory]
    [InlineData(ForwardStyle.Inline)]
    [InlineData(ForwardStyle.Attachment)]
    public void APartialEmlxAttachmentIsNotCarriedAsAnEmptyFile(ForwardStyle style)
    {
        const string Source = "From: a@x.example\r\nSubject: s\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nhi\r\n"
            + "--b\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=gone.pdf\r\nContent-Transfer-Encoding: base64\r\nX-Apple-Content-Length: 4096\r\n\r\n\r\n"
            + "--b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=empty.txt\r\n\r\n\r\n--b--\r\n";
        ComposedMessage c = MimeMailItem.Parse(Encoding.ASCII.GetBytes(Source)).CreateForward(Options(style));
        Assert.Equal(["gone.pdf"], Skipped(c));
        if (style == ForwardStyle.Inline)
        {
            Assert.Equal(["empty.txt"], Files(c));
        }
    }

    private static MapiProperty Int(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static MapiProperty Str(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiAttachment File(MapiMessage m, string name, int method, byte[]? data)
    {
        MapiAttachment a = new(m);
        a.Properties.Add(Int(MapiPid.AttachMethod, method));
        a.Properties.Add(Str(MapiPid.AttachLongFilename, name));
        if (data is not null)
        {
            a.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), data));
        }

        m.AddAttachment(a);
        return a;
    }

    private static MapiMessage Outlook()
    {
        MapiMessage inner = new();
        inner.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        inner.Properties.Add(Str(MapiPid.Subject, "inner"));
        inner.Properties.Add(Str(MapiPid.Body, "inner text"));
        File(inner, "inner-gone.bin", 6, null);

        MapiMessage m = new();
        m.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(Str(MapiPid.Subject, "outer"));
        m.Properties.Add(Str(MapiPid.Body, "outer text"));
        File(m, "data.bin", 1, [1, 2, 3]);
        File(m, "empty.bin", 1, []);
        File(m, "linked.bin", 2, null);
        MapiAttachment e = File(m, "inner.msg", 5, null);
        e.SetEmbeddedMessage(inner);
        return m;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOutlookForwardCarriesEmbeddedMessagesAndReportsWhatHasNoContent(bool fromMsg)
    {
        MsgFile? msg = null;
        if (fromMsg)
        {
            Assert.True(MsgFile.TryOpen(MsgWriter.ToArray(Outlook()), out msg, out _));
        }

        using MsgFile? open = msg;
        ComposedMessage c = new MapiMailItem(msg?.Message ?? Outlook(), new MailProvenance(MailFormat.Msg, null, null, 0, -1, -1)).CreateForward(Options());
        Assert.Equal(["inner-gone.bin", "linked.bin"], Skipped(c).Order(StringComparer.Ordinal));
        var view = MimeMailItem.Parse(c.Message.ToArray());
        Assert.Equal(["data.bin", "empty.bin", "inner.msg"], view.Attachments.Select(a => a.FileName));
        Assert.Equal("inner", view.Attachments[2].Embedded!.Subject);
        Assert.Contains("inner text", view.Attachments[2].Embedded!.TextBody!.ReadText(), StringComparison.Ordinal);
    }
}
