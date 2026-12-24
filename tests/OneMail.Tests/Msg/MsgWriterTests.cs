using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using static RecursiveAI.OneMail.Tests.Msg.MsgWriterTestHelpers;

namespace RecursiveAI.OneMail.Tests.Msg;

public class MsgWriterTests
{
    private static MapiProperty Str(ushort id, string v, MapiNamedProperty? name = null) =>
        MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(v), name);

    private static MapiProperty Int(ushort id, int v, MapiNamedProperty? name = null) =>
        MapiProperty.CreateOwned(new MapiTag(id, MapiType.Integer32), BitConverter.GetBytes(v), name);

    private static MapiProperty Bin(ushort id, byte[] v) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.Binary), v);

    private static MapiMessage Simple(string subject = "Hello")
    {
        var m = new MapiMessage();
        m.Properties.Add(Str(MapiPid.MessageClass, "IPM.Note"));
        m.Properties.Add(Str(MapiPid.Subject, subject));
        return m;
    }

    private static MsgMessage Read(byte[] file)
    {
        MsgFile f = OpenAll(file);
        Assert.Empty(f.Defects);
        return f.Message;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void AValueThatDoesNotHaveItsDeclaredLengthIsRefusedAndLeavesNoFile(int declared)
    {
        // Four bytes declared as three or five: writing what fits would cut the value without a word.
        var m = Simple();
        m.Properties.Add(MapiProperty.CreateLazy(new MapiTag(0x6001, (ushort)MapiType.Binary), new MapiStreamValue(() => new MemoryStream([1, 2, 3, 4]), declared)));
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".msg");

        Assert.Throws<ArgumentException>(() => MsgWriter.Write(m, path));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(MapiType.Integer32, 4, 6)]
    [InlineData(MapiType.Integer64, 8, 12)]
    [InlineData(MapiType.Time, 8, 12)]
    [InlineData(MapiType.Integer64, 8, 4)]
    [InlineData((MapiType)0x1003, 4, 6)]
    public void ANumberThatDoesNotHaveItsDeclaredLengthIsRefused(MapiType type, int declared, int actual)
    {
        var m = Simple();
        m.Properties.Add(MapiProperty.CreateLazy(new MapiTag(0x6600, (ushort)type), new MapiStreamValue(() => new MemoryStream(new byte[actual]), declared)));

        Assert.Throws<ArgumentException>(() => MsgWriter.ToArray(m));
    }

    [Fact]
    public void EveryFixtureReadsBackPropertyExact()
    {
        foreach ((string name, byte[] bytes) in MsgFixtures.All())
        {
            using MsgFile f = MsgTestHelpers.Open(bytes);
            f.ReadEverything();
            byte[] written = MsgWriter.ToArray(f.Message, Exact);
            using MsgFile g = OpenAll(written);
            List<string> diffs = Differences(f.Message, g.Message);
            Assert.True(diffs.Count == 0, name + ": " + string.Join("; ", diffs.Take(4)));
            Assert.Equal(f.Defects.Count(d => d.Kind == MapiDefectKind.AmbiguousStringType), g.Defects.Count(d => d.Kind == MapiDefectKind.AmbiguousStringType));
        }
    }

    [Fact]
    public void FixtureStreamsAreTheSameBytesTheReaderRoundTripCheckExpects()
    {
        // The written property streams, not just the model, equal what Encode makes from the file the fixture builder wrote.
        byte[] original = MsgFixtures.All()["recipients-attachments.msg"];
        using MsgFile f = MsgTestHelpers.Open(original);
        f.ReadEverything();
        byte[] written = MsgWriter.ToArray(f.Message, Exact);
        using MsgFile g = MsgTestHelpers.Open(written);
        g.ReadEverything();
        Assert.Empty(MsgTestHelpers.RoundTripDifferences(written, g));
    }

    [Fact]
    public async Task OutputIsDeterministicAndAsyncGivesTheSameBytes()
    {
        MapiMessage m = Simple();
        m.Properties.Add(Str(0x8000, "x", new MapiNamedProperty(MapiPropertySets.Common, 0x8501u)));
        byte[] a = MsgWriter.ToArray(m);
        byte[] b = MsgWriter.ToArray(m);
        Assert.Equal(a, b);
        using var ms = new MemoryStream();
        await MsgWriter.WriteAsync(m, ms, null, TestContext.Current.CancellationToken);
        Assert.Equal(a, ms.ToArray());
    }

    [Fact]
    public void UnicodeByDefaultSetsTheStoreSupportMaskAndConvertsEightBitStrings()
    {
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(MapiPid.Subject, MapiType.String8), Encoding.Latin1.GetBytes("caf\u00e9")));
        m.Properties.Add(MapiProperty.CreateMulti(new MapiTag(0x6105, MapiType.MultipleString8), [Encoding.Latin1.GetBytes("a\u00e9"), "b"u8.ToArray()]));
        MsgWriteResult result = default!;
        using var ms = new MemoryStream();
        result = MsgWriter.Write(m, ms);
        Assert.Contains(result.Defects, d => d.Kind == MsgWriteDefectKind.StringConverted);
        using MsgFile f = OpenAll(ms.ToArray());
        Assert.Empty(f.Defects);
        Assert.True(f.HasUnicodeStrings);
        Assert.Equal("caf\u00e9", f.Message.Subject);
        MapiProperty multi = f.Message.Properties.Get(new MapiTag(0x6105, MapiType.MultipleString))!;
        Assert.Equal(["a\u00e9", "b"], [multi.AsString(index: 0), multi.AsString(index: 1)]);
        Assert.Null(f.Message.Properties.Get(new MapiTag(MapiPid.Subject, MapiType.String8)));
    }

    [Fact]
    public void AnsiModeWritesTheCodePageAndReportsWhatItCannotHold()
    {
        MapiMessage m = Simple("\u041f\u0440\u0438\u0432\u0435\u0442 \u65e5");
        var o = new MsgWriterOptions { Strings = MsgStringMode.Ansi, AnsiCodePage = 1251 };
        using var ms = new MemoryStream();
        MsgWriteResult r = MsgWriter.Write(m, ms, o);
        Assert.Contains(r.Defects, d => d.Kind == MsgWriteDefectKind.StringNotRepresentable);
        using MsgFile f = OpenAll(ms.ToArray());
        Assert.Empty(f.Defects);
        Assert.NotEqual(true, f.HasUnicodeStrings);
        Assert.Equal(1251, f.Message.GetInt32(MapiPid.MessageCodepage));
        Assert.Equal("\u041f\u0440\u0438\u0432\u0435\u0442 ?", f.Message.Subject);
        Assert.Equal(MapiType.String8, f.Message.Properties.Get(MapiPid.Subject)!.Type);
    }

    [Fact]
    public void NamedPropertiesGetConsecutiveIdsAndTheirNamesRead()
    {
        var n1 = new MapiNamedProperty(MapiPropertySets.Common, 0x8503u);
        var n2 = new MapiNamedProperty(MapiPropertySets.PublicStrings, "Keywords");
        var n3 = new MapiNamedProperty(MapiPropertySets.InternetHeaders, "X-Mailer");
        var n4 = new MapiNamedProperty(MapiPropertySets.Mapi, 0x1234u);
        var m = Simple();
        m.Properties.Add(Int(0x9999, 1, n1));
        m.Properties.Add(Str(0x9998, "k", n2));
        m.Properties.Add(Str(0x9997, "mail", n3));
        m.Properties.Add(Int(0x9996, 4, n4));
        m.Properties.Add(Int(0x9999 - 1000, 5, n1)); // the same name again: one ID, the later value
        MsgWriteResult r = default!;
        using var ms = new MemoryStream();
        r = MsgWriter.Write(m, ms);
        Assert.Equal(4, r.NamedProperties);
        Assert.Contains(r.Defects, d => d.Kind == MsgWriteDefectKind.DuplicateProperty);
        MapiMessage back = Read(ms.ToArray());
        Assert.Equal(5, back.Properties.Get(n1)!.AsInt32());
        Assert.Equal("k", back.Properties.Get(n2)!.AsString());
        Assert.Equal("mail", back.Properties.Get(n3)!.AsString());
        Assert.Equal(4, back.Properties.Get(n4)!.AsInt32());
        Assert.All(back.Properties.Where(p => p.Name is not null), p => Assert.InRange(p.Id, (ushort)0x8000, (ushort)0x8003));
    }

    [Fact]
    public void ANamedPropertyWithoutANameIsLeftOutAndReported()
    {
        var m = Simple();
        m.Properties.Add(Int(0x8123, 9));
        using var ms = new MemoryStream();
        MsgWriteResult r = MsgWriter.Write(m, ms);
        Assert.Contains(r.Defects, d => d.Kind == MsgWriteDefectKind.NamedPropertyUnmapped);
        Assert.Equal(0, r.NamedProperties);
        Assert.Null(Read(ms.ToArray()).Properties.Get(0x8123));
    }

    [Fact]
    public void EmptyStringsAreLeftOutUnlessKept()
    {
        var m = Simple();
        m.Properties.Add(Str(0x6001, string.Empty));
        using var ms = new MemoryStream();
        Assert.Contains(MsgWriter.Write(m, ms).Defects, d => d.Kind == MsgWriteDefectKind.EmptyStringDropped);
        Assert.Null(Read(ms.ToArray()).Properties.Get(0x6001));
        byte[] kept = MsgWriter.ToArray(m, new MsgWriterOptions { KeepEmptyStrings = true });
        Assert.Equal(0, Read(kept).Properties.Get(0x6001)!.GetBytes().Length);
    }

    [Fact]
    public void ShortFixedValuesArePaddedAndReported()
    {
        var m = Simple();
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(0x6002, MapiType.Integer32), [1, 2]));
        m.Properties.Add(MapiProperty.CreateOwned(new MapiTag(0x6003, MapiType.Time), new byte[12]));
        using var ms = new MemoryStream();
        MsgWriteResult r = MsgWriter.Write(m, ms);
        Assert.Equal(2, r.Defects.Count(d => d.Kind == MsgWriteDefectKind.FixedValueResized));
        MapiMessage back = Read(ms.ToArray());
        Assert.Equal(0x0201, back.Properties.Get(0x6002)!.AsInt32());
        Assert.Equal(8, back.Properties.Get(0x6003)!.GetBytes().Length);
    }

    [Fact]
    public void TemplateSetsTheUnsentFlag()
    {
        var m = Simple();
        m.Properties.Add(Int(MapiPid.MessageFlags, 0x1));
        MapiMessage back = Read(MsgWriter.ToArray(m, new MsgWriterOptions { Template = true }));
        Assert.Equal(0x9, back.GetInt32(MapiPid.MessageFlags));
        Assert.Equal(0x1, Read(MsgWriter.ToArray(m)).GetInt32(MapiPid.MessageFlags));
    }

    [Fact]
    public void AttachmentsRecipientsAndEmbeddedMessagesRoundTrip()
    {
        var m = Simple("outer");
        var r = new MapiRecipient(m);
        r.Properties.Add(Int(MapiPid.RecipientType, 1));
        r.Properties.Add(Str(MapiPid.DisplayName, "Ann"));
        m.AddRecipient(r);

        var a = new MapiAttachment(m);
        a.Properties.Add(Int(MapiPid.AttachMethod, 1));
        a.Properties.Add(Str(MapiPid.AttachLongFilename, "a.bin"));
        a.Properties.Add(Bin(MapiPid.AttachDataBinary, [1, 2, 3, 4]));
        m.AddAttachment(a);

        var e = new MapiAttachment(m);
        MapiMessage inner = new(e);
        inner.Properties.Add(Str(MapiPid.Subject, "inner"));
        var ia = new MapiAttachment(inner);
        ia.Properties.Add(Bin(MapiPid.AttachDataBinary, [9]));
        inner.AddAttachment(ia);
        e.SetEmbeddedMessage(inner);
        m.AddAttachment(e);

        using var ms = new MemoryStream();
        MsgWriteResult res = MsgWriter.Write(m, ms);
        Assert.Equal((1, 3), (res.Recipients, res.Attachments));
        using MsgFile f = OpenAll(ms.ToArray());
        Assert.Empty(f.Defects);
        Assert.Equal("Ann", f.Message.Recipients[0].DisplayName);
        Assert.Equal(2, f.Message.Attachments.Count);
        Assert.Equal(5, f.Message.Attachments[1].AttachMethodValue);
        Assert.Equal("inner", f.Message.Attachments[1].EmbeddedMessage!.Subject);
        Assert.Single(f.Message.Attachments[1].EmbeddedMessage!.Attachments);
        Assert.Contains(res.Defects, d => d.Kind == MsgWriteDefectKind.PropertyAdjusted && d.Location.EndsWith("#00000001", StringComparison.Ordinal));
    }

    [Fact]
    public void OleStorageIsCopiedWithItsClassId()
    {
        byte[] original = MsgFixtures.All()["recipients-attachments.msg"];
        using MsgFile f = MsgTestHelpers.Open(original);
        f.ReadEverything();
        MapiAttachment? ole = f.Message.Attachments.FirstOrDefault(x => x.ObjectStorage is not null);
        Assert.NotNull(ole);
        using MsgFile g = OpenAll(MsgWriter.ToArray(f.Message, Exact));
        MapiRawStorage? back = g.Message.Attachments[f.Message.Attachments.ToList().IndexOf(ole)].ObjectStorage;
        Assert.NotNull(back);
        Assert.Equal(ole.ObjectStorage!.ClassId, back.ClassId);
        Assert.Equal(ole.ObjectStorage.Entries.Count, back.Entries.Count);
    }

    [Fact]
    public void LargeAttachmentDataIsCopiedFromTheCallersStream()
    {
        const int Size = 3_000_000;
        byte[] data = new byte[Size];
        new Random(5).NextBytes(data);
        int opened = 0;
        var m = Simple();
        var a = new MapiAttachment(m);
        a.Properties.Add(MapiProperty.CreateLazy(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), new MapiStreamValue(() =>
        {
            opened++;
            return new MemoryStream(data, writable: false);
        }, Size)));
        m.AddAttachment(a);
        byte[] file = MsgWriter.ToArray(m);
        Assert.Equal(1, opened);
        using MsgFile f = OpenAll(file);
        using Stream s = f.Message.Attachments[0].OpenData()!;
        var back = new byte[Size];
        s.ReadExactly(back);
        Assert.True(back.AsSpan().SequenceEqual(data));
    }

    [Fact]
    public void HostileModelsAreRefusedBeforeAnythingIsWritten()
    {
        var m = Simple();
        for (int i = 0; i < 3; i++)
        {
            m.AddRecipient(new MapiRecipient(m));
        }

        var tight = new MsgWriterOptions { MaxRecipients = 2 };
        using var ms = new MemoryStream();
        MsgWriteException e = Assert.Throws<MsgWriteException>(() => MsgWriter.Write(m, ms, tight));
        Assert.Equal(MsgWriteDefectKind.TooManyRecipients, e.Defects[0].Kind);
        Assert.Equal(0, ms.Length);
        Assert.Equal(MsgWriteDefectKind.TooManyRecipients, MsgWriter.Check(m, tight)[0].Kind);

        var big = Simple();
        big.Properties.Add(Bin(0x6001, new byte[2000]));
        Assert.Equal(MsgWriteDefectKind.ValueTooLarge, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(big, new MsgWriterOptions { MaxValueBytes = 1000 })).Defects[0].Kind);
        Assert.Equal(MsgWriteDefectKind.TotalTooLarge, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(big, new MsgWriterOptions { MaxTotalBytes = 1000 })).Defects[0].Kind);

        var many = Simple();
        for (ushort i = 0; i < 20; i++)
        {
            many.Properties.Add(Int((ushort)(0x6100 + i), i));
        }

        Assert.Equal(MsgWriteDefectKind.TooManyProperties, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(many, new MsgWriterOptions { MaxProperties = 10 })).Defects[0].Kind);

        // A message embedded in itself nests without end; the depth limit stops it.
        var loop = Simple();
        var att = new MapiAttachment(loop);
        att.SetEmbeddedMessage(loop);
        loop.AddAttachment(att);
        Assert.Equal(MsgWriteDefectKind.EmbeddingTooDeep, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(loop)).Defects[0].Kind);

        var names = Simple();
        names.Properties.Add(Int(0x8000, 1, new MapiNamedProperty(MapiPropertySets.Common, 1u)));
        names.Properties.Add(Int(0x8001, 1, new MapiNamedProperty(MapiPropertySets.Common, 2u)));
        Assert.Equal(MsgWriteDefectKind.TooManyNamedProperties, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(names, new MsgWriterOptions { MaxNamedProperties = 1 })).Defects[0].Kind);

        Assert.Equal(MsgWriteDefectKind.UnsupportedCodePage, Assert.Throws<MsgWriteException>(() => MsgWriter.ToArray(Simple(), new MsgWriterOptions { Strings = MsgStringMode.Ansi, AnsiCodePage = 99999 })).Defects[0].Kind);
    }

    [Fact]
    public void WritingToAPathCreatesNoFileWhenTheModelIsRefused()
    {
        string path = Path.Combine(Path.GetTempPath(), "onemail-msgwriter-" + Guid.NewGuid().ToString("N") + ".msg");
        var m = Simple();
        m.AddRecipient(new MapiRecipient(m));
        Assert.Throws<MsgWriteException>(() => MsgWriter.Write(m, path, new MsgWriterOptions { MaxRecipients = 0 }));
        Assert.False(File.Exists(path));
        MsgWriter.Write(Simple(), path);
        try
        {
            Assert.True(MsgFile.TryOpen(path, out MsgFile? f, out _));
            f.Dispose();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecipientAndAttachmentNumbersAndTheSubjectMarkerAreResolvedForOutlook()
    {
        // Found with Outlook: it cannot save a message whose recipients have no PidTagRowid, cannot open one whose attachments have no
        // PidTagAttachNumber, and shows a PST item's U+0001 subject marker as two stray characters.
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x001A, MapiType.UnicodeString), Encoding.Unicode.GetBytes("IPM.Note")));
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x0037, MapiType.UnicodeString), Encoding.Unicode.GetBytes("\u0001\u0005Re: Feature")));
        var r = new MapiRecipient(m);
        r.Properties.Add(MapiProperty.Create(new MapiTag(0x3001, MapiType.UnicodeString), Encoding.Unicode.GetBytes("Ann")));
        m.AddRecipient(r);
        var a = new MapiAttachment(m);
        a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), BitConverter.GetBytes(1)));
        a.Properties.Add(MapiProperty.Create(new MapiTag(0x3701, MapiType.Binary), [1, 2, 3]));
        m.AddAttachment(a);

        MsgWriteResult written = MsgWriter.Write(m, new MemoryStream());
        foreach (string what in new[] { "PidTagRowid", "PidTagAttachNumber", "PidTagSubject " })
        {
            Assert.Contains(written.Defects, d => d.Kind == MsgWriteDefectKind.PropertyAdjusted && d.Detail.Contains(what, StringComparison.Ordinal));
        }

        MapiMessage back = Read(MsgWriter.ToArray(m));
        Assert.Equal(0, back.Recipients[0].GetInt32(0x3000));
        Assert.Equal(0, back.Attachments[0].GetInt32(0x0E21));
        Assert.Equal("Re: Feature", back.GetString(0x0037));
        Assert.Equal("Re: ", back.GetString(0x003D));
        Assert.Equal("Feature", back.GetString(0x0E1D));

        // Off, the model is written as it is.
        MapiMessage plain = Read(MsgWriter.ToArray(m, new MsgWriterOptions { AddRequiredProperties = false }));
        Assert.Null(plain.Recipients[0].GetInt32(0x3000));
        Assert.Null(plain.Attachments[0].GetInt32(0x0E21));
        Assert.Equal("\u0001\u0005Re: Feature", plain.GetString(0x0037));
    }

    [Fact]
    public void WhatOutlookRefusesIsRepairedAndReported()
    {
        // Each found with Outlook 16: no message class or no store support mask on a message file ("Cannot read the item"), an error-typed property
        // (same), a recipient with no type (saving a copy fails), an embedded message with no store support mask (saving a copy fails).
        var m = new MapiMessage();
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x6007, MapiType.ErrorCode), BitConverter.GetBytes(0x8004010F)));
        var r = new MapiRecipient(m);
        r.Properties.Add(MapiProperty.Create(new MapiTag(0x3001, MapiType.UnicodeString), Encoding.Unicode.GetBytes("Ann")));
        m.AddRecipient(r);
        var a = new MapiAttachment(m);
        var inner = new MapiMessage();
        inner.Properties.Add(MapiProperty.Create(new MapiTag(0x001A, MapiType.UnicodeString), Encoding.Unicode.GetBytes("IPM.Note")));
        a.SetEmbeddedMessage(inner);
        m.AddAttachment(a);

        foreach (MsgStringMode mode in new[] { MsgStringMode.Unicode, MsgStringMode.AsGiven })
        {
            MsgWriteResult written = MsgWriter.Write(m, new MemoryStream(), new MsgWriterOptions { Strings = mode });
            foreach (string what in new[] { "PidTagMessageClass", "PidTagRecipientType", "PidTagStoreSupportMask", "error type" })
            {
                Assert.Contains(written.Defects, d => d.Kind == MsgWriteDefectKind.PropertyAdjusted && d.Detail.Contains(what, StringComparison.Ordinal));
            }

            MapiMessage back = Read(MsgWriter.ToArray(m, new MsgWriterOptions { Strings = mode }));
            Assert.Equal("IPM.Note", back.MessageClass);
            Assert.Equal(0x00040000, back.GetInt32(0x340D));
            Assert.Null(back.Properties.Get(0x6007));
            Assert.Equal(1, back.Recipients[0].GetInt32(0x0C15));
            Assert.Equal(0x00040000, back.Attachments[0].EmbeddedMessage!.GetInt32(0x340D));
        }

        // Off, none of it is touched.
        MapiMessage plain = Read(MsgWriter.ToArray(m, new MsgWriterOptions { AddRequiredProperties = false, Strings = MsgStringMode.AsGiven }));
        Assert.Null(plain.MessageClass);
        Assert.Null(plain.Recipients[0].GetInt32(0x0C15));
        Assert.NotNull(plain.Properties.Get(0x6007));
    }

    [Fact]
    public void ATemplateGetsTheClassIdOutlookGivesTemplates()
    {
        // Found by saving mail, appointments, contacts, tasks and notes as templates in Outlook 16: all have 0006F046, a message file has 00020D0B.
        byte[] file = MsgWriter.ToArray(Simple());
        byte[] template = MsgWriter.ToArray(Simple(), new MsgWriterOptions { Template = true });
        using (var r = new RecursiveAI.OneArchive.Cfb.CompoundFileReader(new MemoryStream(template), null, leaveOpen: false))
        {
            Assert.Equal(new Guid("0006F046-0000-0000-C000-000000000046"), r.Root.ClassId);
        }

        using (var r = new RecursiveAI.OneArchive.Cfb.CompoundFileReader(new MemoryStream(file), null, leaveOpen: false))
        {
            Assert.Equal(new Guid("00020D0B-0000-0000-C000-000000000046"), r.Root.ClassId);
        }
    }

    [Fact]
    public void AModelWithBothKindsOfStringIsWrittenAsUnicodeForOutlook()
    {
        // Found with Outlook 16: "Cannot read the item" for a file that mixes Unicode and 8-bit strings.
        var m = Simple();
        m.Properties.Add(MapiProperty.Create(new MapiTag(0x600D, MapiType.String8), Encoding.ASCII.GetBytes("narrow")));
        var options = new MsgWriterOptions { Strings = MsgStringMode.AsGiven };
        MsgWriteResult written = MsgWriter.Write(m, new MemoryStream(), options);
        Assert.Contains(written.Defects, d => d.Kind == MsgWriteDefectKind.PropertyAdjusted && d.Detail.Contains("8-bit strings were written as Unicode", StringComparison.Ordinal));
        Assert.Equal(MapiType.UnicodeString, Read(MsgWriter.ToArray(m, options)).Properties.Get(0x600D)!.Tag.PropertyType);

        // All 8-bit stays as it is, with the code page and a store support mask.
        var narrowOnly = new MapiMessage();
        narrowOnly.Properties.Add(MapiProperty.Create(new MapiTag(0x001A, MapiType.String8), Encoding.ASCII.GetBytes("IPM.Note")));
        narrowOnly.Properties.Add(MapiProperty.Create(new MapiTag(0x600D, MapiType.String8), Encoding.ASCII.GetBytes("narrow")));
        MapiMessage back = Read(MsgWriter.ToArray(narrowOnly, options));
        Assert.Equal(MapiType.String8, back.Properties.Get(0x600D)!.Tag.PropertyType);
        Assert.Equal(0, back.GetInt32(0x340D));
    }
}
