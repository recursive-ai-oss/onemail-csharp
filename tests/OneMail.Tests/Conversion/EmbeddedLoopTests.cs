using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>Models built in memory whose embedded messages loop back or are shared: every walk over them ends.</summary>
public class EmbeddedLoopTests
{
    private static MapiProperty Int(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static MapiProperty Str(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiMessage Message(string subject)
    {
        MapiMessage m = new();
        m.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(Str(MapiPid.Subject, subject));
        m.Properties.Add(Str(MapiPid.Body, "text"));
        return m;
    }

    private static MapiAttachment Embed(MapiMessage owner, MapiMessage inner)
    {
        MapiAttachment a = new(owner);
        a.Properties.Add(Int(MapiPid.AttachMethod, 5));
        a.SetEmbeddedMessage(inner);
        owner.AddAttachment(a);
        return a;
    }

    // "self" holds itself twice; "mutual" is two messages each holding the other twice.
    private static MapiMessage Loop(string shape)
    {
        MapiMessage a = Message("a");
        MapiMessage b = shape == "self" ? a : Message("b");
        Embed(a, b);
        Embed(a, b);
        if (b != a)
        {
            Embed(b, a);
            Embed(b, a);
        }

        return a;
    }

    // Each level attaches the next one's single attachment object twice, so the copies double with every level.
    private static MapiMessage Doubling(int levels)
    {
        MapiMessage root = Message("0");
        MapiMessage current = root;
        for (int i = 1; i <= levels; i++)
        {
            MapiMessage next = Message(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            current.AddAttachment(Embed(current, next));
            current = next;
        }

        return root;
    }

    private static int Messages(IMailItem item) => 1 + item.Attachments.Sum(a => a.Embedded is { } e ? Messages(e) : 0);

    private static MapiMailItem View(MapiMessage m) => new(m, new MailProvenance(MailFormat.Msg, null, null, 0, -1, -1));

    private static CompositionOptions Options(ForwardStyle style) => new() { From = new MailAddress("Me", "me@me.example"), ForwardStyle = style, IncludeAttachments = true };

    [Theory]
    [InlineData("self")]
    [InlineData("mutual")]
    public void ALoopIsCutWhereItComesRound(string shape)
    {
        var mime = new MapiToMimeConverter().Convert(Loop(shape));
        Assert.Equal(shape == "self" ? 2 : 4, mime.Report.Count(e => e.Code == "EmbeddedMessageTooDeep"));

        using var tnef = new MemoryStream();
        Assert.Equal(shape == "self" ? 2 : 4, TnefMessageWriter.Write(Loop(shape), tnef).Count(w => w.Contains("contains itself", StringComparison.Ordinal)));

        var refused = Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(Loop(shape)));
        Assert.Equal(MsgWriteDefectKind.EmbeddingTooDeep, refused.Defects[0].Kind);

        using var pst = new MemoryStream();
        using (PstBuilder builder = PstBuilder.Create(pst, leaveOpen: true))
        {
            builder.IpmSubtree.CreateFolder("f").AddMessage(Loop(shape));
            Assert.Equal(shape == "self" ? 2 : 4, builder.Defects.Count(d => d.Kind == PstWriteDefectKind.EmbeddingTooDeep));
            builder.Complete();
        }

        Assert.Empty(View(Loop(shape)).Defects);
    }

    [Theory]
    [InlineData("self", ForwardStyle.Inline)]
    [InlineData("self", ForwardStyle.Attachment)]
    [InlineData("mutual", ForwardStyle.Inline)]
    [InlineData("mutual", ForwardStyle.Attachment)]
    public void ForwardingALoopReportsWhatIsLeftOut(string shape, ForwardStyle style)
    {
        ComposedMessage forward = View(Loop(shape)).CreateForward(Options(style));
        Assert.Contains(forward.Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
        Assert.InRange(forward.Message.ToArray().Length, 1, 100_000);
        Assert.Contains(View(Loop(shape)).CreateReply(Options(style)).Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
    }

    [Fact]
    public void AnAttachmentObjectUsedTwiceIsConvertedWhole()
    {
        MapiMessage m = Doubling(3);   // 1 + 2 + 4 + 8 messages
        var mime = new MapiToMimeConverter().Convert(m);
        Assert.DoesNotContain(mime.Report, e => e.Code == "EmbeddedMessageTooDeep");
        Assert.Equal(15, Messages(MimeMailItem.Parse(mime.Value.ToArray())));

        using var tnef = new MemoryStream();
        Assert.Empty(TnefMessageWriter.Write(m, tnef));

        Assert.True(MsgFile.TryOpen(MsgWriter.ToArray(m), out MsgFile? msg, out _));
        using (msg)
        {
            Assert.Equal(15, Messages(View(msg!.Message)));
        }

        using var pst = new MemoryStream();
        using (PstBuilder builder = PstBuilder.Create(pst, leaveOpen: true))
        {
            builder.IpmSubtree.CreateFolder("f").AddMessage(m);
            Assert.DoesNotContain(builder.Defects, d => d.Kind == PstWriteDefectKind.EmbeddingTooDeep);
            builder.Complete();
        }

        ComposedMessage forward = View(m).CreateForward(Options(ForwardStyle.Attachment));
        Assert.DoesNotContain(forward.Defects, d => d.Kind == CompositionDefectKind.AttachmentSkipped);
    }

    [Fact]
    public void CopiesThatDoubleWithEveryLevelStopAtTheLimit()
    {
        // Without a limit on copies this is 131,071 messages for the depth-16 writers and billions for the depth-32 ones.
        var mime = new MapiToMimeConverter().Convert(Doubling(40));
        Assert.Contains(mime.Report, e => e.Code == "EmbeddedMessageTooDeep");
        Assert.InRange(Messages(MimeMailItem.Parse(mime.Value.ToArray())), 17, 17 + EmbeddedExpansion.MaxRepeats);

        using var tnef = new MemoryStream();
        Assert.InRange(TnefMessageWriter.Write(Doubling(40), tnef).Count, 1, 3000);

        Assert.Equal(MsgWriteDefectKind.EmbeddingTooDeep, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(Doubling(40))).Defects[0].Kind);

        using var pst = new MemoryStream();
        using (PstBuilder builder = PstBuilder.Create(pst, leaveOpen: true))
        {
            builder.IpmSubtree.CreateFolder("f").AddMessage(Doubling(30));
            Assert.InRange(builder.Defects.Count(d => d.Kind == PstWriteDefectKind.EmbeddingTooDeep), 1, 3000);
            builder.Complete();
        }

        ComposedMessage forward = View(Doubling(40)).CreateForward(Options(ForwardStyle.Inline));
        Assert.InRange(forward.Message.ToArray().Length, 1, 2_000_000);
        Assert.Empty(View(Doubling(40)).Defects);
    }

    [Fact]
    public void ASecondCopyIsAlwaysWrittenAndLaterOnesAreLimitedBySize()
    {
        MapiMessage big = Message("big");
        MapiAttachment data = new(big);
        data.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), new byte[(int)(EmbeddedExpansion.MaxRepeatedBytes / 2) + 1]));
        big.AddAttachment(data);
        var expansion = new EmbeddedExpansion(Message("root"));
        EmbeddedRefusal[] answers = [.. Enumerable.Range(0, 4).Select(_ =>
        {
            EmbeddedRefusal r = expansion.Enter(big);
            if (r == EmbeddedRefusal.None)
            {
                expansion.Leave(big);
            }

            return r;
        })];
        Assert.Equal([EmbeddedRefusal.None, EmbeddedRefusal.None, EmbeddedRefusal.None, EmbeddedRefusal.RepeatedTooOften], answers);
    }

    [Theory]
    [InlineData("multipart")]
    [InlineData("two multiparts")]
    [InlineData("message")]
    [InlineData("message in multipart")]
    public void AnEntityCannotBePutInsideItself(string shape)
    {
        var outer = new MimeMultipart("mixed");
        Action put;
        switch (shape)
        {
            case "multipart":
                put = () => outer.Add(outer);
                break;
            case "two multiparts":
                var inner = new MimeMultipart("mixed");
                outer.Add(inner);
                put = () => inner.Add(outer);
                break;
            case "message":
                var part = new MimeMessagePart();
                put = () => part.Message = part;
                break;
            default:
                var held = new MimeMessagePart();
                outer.Add(held);
                put = () => held.Message = outer;
                break;
        }

        Assert.Throws<ArgumentException>(put);
        Assert.Null(outer.Parent);
        Assert.NotEmpty(new MimeMultipart("mixed").ToArray());
    }
}
