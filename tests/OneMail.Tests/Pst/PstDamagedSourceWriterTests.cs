using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Tnef;
using S = RecursiveAI.OneMail.Tests.Pst.PstWritableSourceTests;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Writing an item of a damaged store as a file, or forwarding it: the call says what the source did not give.</summary>
public sealed class PstDamagedSourceWriterTests
{
    // The value that was harmed, as the written item has it.
    private static int? Length(MapiMessage m, int part) => part switch
    {
        0 => m.GetString(0x1000)?.Length * 2,
        1 => m.Attachments[0].Properties.Get(0x3701)?.GetBytes(0).Length,
        _ => m.Attachments[1].EmbeddedMessage!.GetString(0x1000)?.Length * 2,
    };

    private static (byte[] File, int Harmed) Damaged(int part, bool large, bool missing)
    {
        (int body, int attachment, int inner, int harmed) = S.Sizes(part, large);
        return (S.Harm(S.Source(body, attachment, inner), harmed, missing), harmed);
    }

    private static void AssertKept(int? written, int harmed, bool missing)
    {
        // Cut: left out, never short. A failed checksum: all the bytes there are.
        if (missing)
        {
            Assert.True(written is null or 0, $"written short: {written}");
        }
        else
        {
            Assert.Equal(harmed, written);
        }
    }

    [Theory]
    [MemberData(nameof(PstWritableSourceTests.Harms), MemberType = typeof(PstWritableSourceTests))]
    public void TheMsgWriterSaysWhatTheSourceDidNotGive(int part, bool large, bool missing)
    {
        (byte[] file, int harmed) = Damaged(part, large, missing);
        using PstStore source = S.Open(file);
        var ms = new MemoryStream();
        MsgWriteResult result = MsgWriter.Write(S.Only(source), ms);
        Assert.Contains(result.Defects, d => d.Kind.ToString() == "SourceIncomplete" && !d.IsError);
        Assert.True(MsgFile.TryOpen(ms.ToArray(), out MsgFile? back, out _));
        using (back)
        {
            AssertKept(Length(back!.Message, part), harmed, missing);
        }
    }

    [Theory]
    [MemberData(nameof(PstWritableSourceTests.Harms), MemberType = typeof(PstWritableSourceTests))]
    public void TheTnefWriterSaysWhatTheSourceDidNotGive(int part, bool large, bool missing)
    {
        (byte[] file, int harmed) = Damaged(part, large, missing);
        using PstStore source = S.Open(file);
        var ms = new MemoryStream();
        IReadOnlyList<string> warnings = TnefMessageWriter.Write(S.Only(source), ms);
        Assert.NotEmpty(warnings);
        AssertKept(Length(TnefMessage.Read(ms.ToArray()), part), harmed, missing);
    }

    [Fact]
    public void ABlockThatCannotBeReadIsToldByBothWriters()
    {
        byte[] file = S.Source(2_500, 6_000, 2_100);
        PstSurgery.PatchBlockEntry(file, S.Value(file, 5_000), (f, at) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(at + 8), 1UL << 40));
        using PstStore source = S.Open(file);
        var msg = new MemoryStream();
        Assert.Contains(MsgWriter.Write(S.Only(source), msg).Defects, d => d.Kind.ToString() == "SourceIncomplete");
        using PstStore again = S.Open(file);
        var tnef = new MemoryStream();
        Exception? thrown = Record.Exception(() => Assert.NotEmpty(TnefMessageWriter.Write(S.Only(again), tnef)));
        Assert.True(thrown is null or IOException or InvalidOperationException, thrown?.ToString());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public void AForwardOfAnOriginalThatIsNotWholeSaysSo(int part, bool asAttachment)
    {
        (byte[] file, _) = Damaged(part, large: true, missing: true);
        using PstStore source = S.Open(file);
        var item = new MapiMailItem(S.Only(source), default);
        ComposedMessage forward = item.CreateForward(new CompositionOptions { ForwardStyle = asAttachment ? ForwardStyle.Attachment : ForwardStyle.Inline });
        Assert.Contains(forward.Defects, d => d.Kind == CompositionDefectKind.BodyNotAvailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadingAnItemWithAFailedChecksumShowsInItsDefects(bool body)
    {
        (byte[] file, _) = Damaged(body ? 0 : 1, large: true, missing: false);
        using PstStore source = S.Open(file);
        var item = new MapiMailItem(S.Only(source), default);
        if (body)
        {
            _ = item.TextBody!.ReadText();
        }
        else
        {
            using Stream s = item.Attachments[0].Open();
            s.CopyTo(Stream.Null);
        }

        Assert.Contains(item.Defects, d => d.Code == nameof(MapiDefectKind.LowerLayerDefect));
    }

    [Fact]
    public void AHealthyItemIsWrittenAndForwardedAsBefore()
    {
        using PstStore source = S.Open(S.Source(20_000, 30_000, 10_000));
        PstMessage m = S.Only(source);
        Assert.DoesNotContain(MsgWriter.Write(m, new MemoryStream()).Defects, d => d.Kind == MsgWriteDefectKind.SourceIncomplete);
        Assert.Empty(TnefMessageWriter.Write(m, new MemoryStream()));
        var item = new MapiMailItem(m, default);
        foreach (ForwardStyle style in new[] { ForwardStyle.Inline, ForwardStyle.Attachment })
        {
            Assert.DoesNotContain(item.CreateForward(new CompositionOptions { ForwardStyle = style }).Defects, d => d.Kind == CompositionDefectKind.BodyNotAvailable);
        }

        Assert.DoesNotContain(item.Defects, d => d.Code == nameof(MapiDefectKind.LowerLayerDefect));
    }

    [Fact]
    public void TheMsgWriterSaysThatATnefSourceWasCutShort()
    {
        MapiMessage m = PstBuilderTests.Message("cut", 1, 1);
        var ms = new MemoryStream();
        TnefMessageWriter.Write(m, ms);
        TnefMessage cut = TnefMessage.Read(ms.ToArray().AsMemory(0, (int)ms.Length - 8_000));
        Assert.Contains(MsgWriter.Write(cut, new MemoryStream()).Defects, d => d.Kind.ToString() == "SourceIncomplete");
    }
}
