using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using static RecursiveAI.OneMail.Tests.Msg.MsgTestHelpers;

namespace RecursiveAI.OneMail.Tests.Msg;

/// <summary>A limit keeps what is within it and reports the rest, and what the writer produces the reader opens.</summary>
public class MsgLimitTests
{
    private static MapiProperty Text(ushort id, string v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v));

    private static MapiProperty Number(ushort id, int v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v));

    private static MapiMessage Message(string subject, MapiObject? parent = null)
    {
        var m = new MapiMessage(parent);
        m.Properties.Add(Text(0x001A, "IPM.Note"));
        m.Properties.Add(Text(MapiPid.Subject, subject));
        return m;
    }

    // A message with the given number of messages embedded one inside the other; the innermost is "leaf".
    private static MapiMessage Nested(int levels)
    {
        MapiMessage top = Message(levels == 0 ? "leaf" : "level 0");
        MapiMessage current = top;
        for (int i = 1; i <= levels; i++)
        {
            var attachment = new MapiAttachment(current);
            attachment.Properties.Add(Number(MapiPid.AttachMethod, 5));
            MapiMessage inner = Message(i == levels ? "leaf" : "level " + i, attachment);
            attachment.SetEmbeddedMessage(inner);
            current.AddAttachment(attachment);
            current = inner;
        }

        return top;
    }

    private static (int Depth, string? Subject) Innermost(MsgFile file)
    {
        MapiMessage m = file.Message;
        int depth = 0;
        while (m.Attachments.Count > 0 && m.Attachments[0].EmbeddedMessage is { } inner)
        {
            m = inner;
            depth++;
        }

        return (depth, m.Subject);
    }

    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    public void WhatTheWriterEmbedsByDefaultReadsBack(int levels)
    {
        byte[] file = MsgWriter.ToArray(Nested(levels));
        using MsgFile f = Open(file);
        Assert.Equal((levels, "leaf"), Innermost(f));
        Assert.Empty(f.Defects);
        using var source = new Sources.MemorySource(file);
        Assert.True(MsgFile.IsMsg(source));
        using MsgFile recovering = Open(file, new MsgReaderOptions { Recovery = true });
        Assert.Equal((levels, "leaf"), Innermost(recovering));
    }

    [Fact]
    public void OneLevelPastTheDefaultIsRefusedByTheWriterAndKeptRawByTheReader()
    {
        MsgWriteException e = Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(Nested(33)));
        Assert.Equal(MsgWriteDefectKind.EmbeddingTooDeep, e.Defects[0].Kind);

        byte[] file = MsgWriter.ToArray(Nested(33), new MsgWriterOptions { MaxEmbeddingDepth = 33 });
        using (MsgFile f = Open(file))
        {
            Assert.Equal(32, Innermost(f).Depth);
            f.ReadEverything();
            Assert.Contains(f.Defects, d => d.Kind == MapiDefectKind.EmbeddingTooDeep);
            Assert.DoesNotContain(f.Defects, d => d.Kind == MapiDefectKind.CompoundFileInvalid);
        }

        using MsgFile deeper = Open(file, new MsgReaderOptions { MaxEmbeddingDepth = 33 });
        Assert.Equal((33, "leaf"), Innermost(deeper));
    }

    [Fact]
    public void TheWriterRefusesAFileNestedDeeperThanIsOpened()
    {
        var options = new MsgWriterOptions { MaxEmbeddingDepth = 1000 };
        using (MsgFile f = Open(MsgWriter.ToArray(Nested(127), options), new MsgReaderOptions { MaxEmbeddingDepth = 127 }))
        {
            Assert.Equal((127, "leaf"), Innermost(f));
        }

        MsgWriteException e = Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(Nested(128), options));
        Assert.Equal(MsgWriteDefectKind.EmbeddingTooDeep, e.Defects[0].Kind);
    }

    [Fact]
    public void AFileWithMoreThanAHundredThousandEntriesReadsBack()
    {
        MapiMessage m = Message("wide");
        for (int i = 0; i < 2048; i++)
        {
            var a = new MapiAttachment(m);
            for (ushort p = 0; p < 50; p++)
            {
                a.Properties.Add(Text((ushort)(0x6100 + p), "v"));
            }

            m.AddAttachment(a);
        }

        using MsgFile f = Open(MsgWriter.ToArray(m));
        Assert.Equal(2048, f.Message.Attachments.Count);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void TooManyPropertiesKeepsTheFirstOnes(int limit)
    {
        MapiMessage m = Message("s");
        m.Properties.Add(Number(0x6000, 1));
        m.Properties.Add(Text(0x6001, "a stream of its own"));
        m.Properties.Add(Number(0x6002, 2));
        byte[] file = MsgWriter.ToArray(m, new MsgWriterOptions { AddRequiredProperties = false });
        List<ushort> all;
        using (MsgFile whole = Open(file))
        {
            all = [.. whole.Message.Properties.Select(p => p.Id)];
        }

        using MsgFile f = Open(file, new MsgReaderOptions { MaxProperties = limit });
        Assert.Equal(all.Take(limit), f.Message.Properties.Select(p => p.Id));
        Assert.Contains(f.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void ANameMapStreamPastTheAddressableEntriesKeepsTheNamesWithinThem()
    {
        BuildObject o = MsgFixtures.Simple("s");
        o.Props.Add(new BuildProp(MsgFixtures.T(0x8000, MapiType.Integer32), 7, new MapiNamedProperty(MapiPropertySets.Common, 1u)));
        (List<(string Path, byte[] Data)> streams, List<string> empty) = MsgTestBuilder.BuildStreams(o, unicode: true);
        int i = streams.FindIndex(x => x.Path == "__nameid_version1.0/__substg1.0_00030102");
        streams[i] = (streams[i].Path, [.. streams[i].Data, .. new byte[0x8000 * 8]]);
        using MsgFile f = Open(MsgTestBuilder.Pack(streams, empty));
        Assert.Equal(1u, Assert.Single(f.Message.Properties, p => p.Id >= 0x8000).Name!.Value.Lid);
        Assert.Contains(f.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void TooManyValuesKeepsTheFirstOnes()
    {
        MapiMessage m = Message("s");
        m.Properties.Add(MapiProperty.CreateMulti(new MapiTag(0x6000, MapiType.MultipleBinary), [[1], [2], [3]]));
        using MsgFile f = Open(MsgWriter.ToArray(m), new MsgReaderOptions { MaxMultiValueCount = 2 });
        MapiProperty p = f.Message.Properties.Get(0x6000)!;
        Assert.Equal(2, p.ValueCount);
        Assert.Equal([2], p.GetBytes(1).ToArray());
        Assert.Contains(f.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }
}
