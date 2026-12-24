using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneArchive;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress.Ppmd;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Olm;

namespace RecursiveAI.OneMail.Tests.Olm;

/// <summary>What the OLM reader does with zip shapes that Outlook does not write.</summary>
public class OlmZipFormatTests
{
    private const int Messages = 3;

    private static OlmArchive Open(byte[] zip, bool recovery = false) => OlmArchive.Open(new MemorySource(zip), false, null, new OlmReaderOptions { Recovery = recovery });

    private static byte[] ThreeMessages()
    {
        var a = OlmTestArchive.WithFolders();
        for (int i = 0; i < Messages; i++)
        {
            a.Message("Inbox", i, OlmTestArchive.El("OPFMessageCopySubject", "m" + i) + OlmTestArchive.El("OPFMessageGetHasHTML", "0E0"));
        }

        return a.Build();
    }

    // The end record states the number of entries twice (APPNOTE 4.3.16); both are changed, so the archive does not look split.
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void AnEndRecordThatMiscountsTheDirectoryIsReportedAndStillRecovers(int change)
    {
        byte[] zip = ThreeMessages();
        int end = zip.Length - 22;
        Assert.Equal(0x06054B50u, BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end)));
        ushort count = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10)) + change);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 10), count);

        var refused = Assert.Throws<InvalidDataException>(() => Open(zip).Dispose());
        Assert.Contains("zip directory cannot be read", refused.Message);

        using OlmArchive recovered = Open(zip, recovery: true);
        Assert.Equal(["m0", "m1", "m2"], recovered.Enumerate().Select(i => i.Subject).Order());
        TestContext.Current.TestOutputHelper?.WriteLine($"recovery {change}: {string.Join(" | ", recovered.Defects)}");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void MailOpenSaysAMiscountedArchiveLooksLikeOlm(int change)
    {
        byte[] zip = ThreeMessages();
        int end = zip.Length - 22;
        ushort count = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10)) + change);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 8), count);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(end + 10), count);

        var e = Assert.Throws<UnsupportedMailFormatException>(() => Mail.Open(new MemoryStream(zip)).Dispose());
        Assert.Equal(MailFormat.Unknown, e.Format);
        Assert.Contains("looks like an OLM archive that cannot be read whole", e.Message);
        Assert.Contains("onemail recover", e.Message);
    }

    // Past 65,535 entries an archive without zip64 records can only state the count modulo 65,536 (here 4).
    [Fact]
    public void AnArchiveWhoseEntryCountWrappedIsReadInFull()
    {
        const int count = 65_540;
        byte[] data = Encoding.UTF8.GetBytes(OlmTestArchive.Emails(OlmTestArchive.El("OPFMessageCopySubject", "m") + OlmTestArchive.El("OPFMessageGetHasHTML", "0E0")));
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
            }
        }

        using var zip = new MemoryStream();
        using var directory = new MemoryStream();
        using var local = new BinaryWriter(zip);
        using var central = new BinaryWriter(directory);

        // Version, flags, method (stored), time, date, CRC, both sizes, name and extra lengths: APPNOTE 4.3.7 and 4.3.12.
        void Common(BinaryWriter w, int nameLength)
        {
            w.Write((ushort)20);
            w.Write(0UL);
            w.Write(~crc);
            w.Write(data.Length);
            w.Write(data.Length);
            w.Write((ushort)nameLength);
            w.Write((ushort)0);
        }

        for (int i = 0; i < count; i++)
        {
            byte[] name = Encoding.ASCII.GetBytes(OlmTestArchive.Root + $"Inbox/message_{i:D5}.xml");
            uint at = (uint)zip.Position;
            local.Write(0x04034B50u);
            Common(local, name.Length);
            local.Write(name);
            local.Write(data);

            // Comment length, disk, both attribute fields, then where the local header is.
            central.Write(0x02014B50u);
            central.Write((ushort)20);
            Common(central, name.Length);
            central.Write(0UL);
            central.Write((ushort)0);
            central.Write(at);
            central.Write(name);
        }

        uint directoryAt = (uint)zip.Position;
        local.Write(directory.ToArray());
        local.Write(0x06054B50u);
        local.Write(0u);
        local.Write(unchecked((ushort)count));
        local.Write(unchecked((ushort)count));
        local.Write((uint)directory.Length);
        local.Write(directoryAt);
        local.Write((ushort)0);

        using OlmArchive olm = Open(zip.ToArray());
        Assert.Equal(count, olm.Enumerate().Count());
        Assert.Empty(olm.Defects);
    }

    [Fact]
    public void AnEntryThatAsksForALargeWindowIsRefused()
    {
        // 10 MiB of XML packed with zstd at its highest level: the frame's window is the whole content.
        string xml = OlmTestArchive.Emails(OlmTestArchive.El("OPFMessageCopyBody", string.Concat(Enumerable.Repeat("word ", 2 << 20))) + OlmTestArchive.El("OPFMessageGetHasHTML", "0E0"));
        byte[] data = Encoding.UTF8.GetBytes(xml);
        using var ms = new MemoryStream();
        using (var w = new ZipWriter(ms, new ZipWriterOptions { Method = ZipMethod.Zstd, Level = 22 }, leaveOpen: true))
        {
            w.WriteEntry(new ArchiveEntry { Name = OlmTestArchive.Root + "Inbox/message_00000.xml", Kind = ArchiveEntryKind.File, Size = data.Length }, data);
        }

        using OlmArchive olm = Open(ms.ToArray());
        Assert.Empty(olm.Enumerate());
        Assert.Contains(olm.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APpmdEntryOverTheModelMemoryLimitIsRefusedAndItsNeighboursAreRead(bool recovery)
    {
        // Three messages packed with PPMd at 1 MiB, the limit; the middle one is then made to ask for 2 MiB.
        using var ms = new MemoryStream();
        using (var w = new ZipWriter(ms, new ZipWriterOptions { Method = ZipMethod.Ppmd, Ppmd = new PpmdIOptions { MemorySize = 1 << 20 } }, leaveOpen: true))
        {
            for (int i = 0; i < Messages; i++)
            {
                byte[] data = Encoding.UTF8.GetBytes(OlmTestArchive.Emails(OlmTestArchive.El("OPFMessageCopySubject", "m" + i) + OlmTestArchive.El("OPFMessageGetHasHTML", "0E0")));
                w.WriteEntry(new ArchiveEntry { Name = OlmTestArchive.Root + $"Inbox/message_{i:D5}.xml", Kind = ArchiveEntryKind.File, Size = data.Length }, data);
            }
        }

        byte[] zip = ms.ToArray();
        int header = zip.AsSpan(4).IndexOf("PK\u0003\u0004"u8) + 4;
        int parameters = header + 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(header + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(header + 28));
        ushort word = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(parameters));
        Assert.Equal(0, (word >> 4) & 0xFF); // APPNOTE 5.10: bits 4 to 11 hold the model size in MiB, less one
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(parameters), (ushort)(word | (1 << 4)));

        using OlmArchive olm = Open(zip, recovery);
        Assert.Equal(["m0", "m2"], olm.Enumerate().Select(i => i.Subject).Order());
        Assert.Contains(olm.Defects, d => d.Kind == OlmDefectKind.ArchiveLimitExceeded && d.Entry.EndsWith("message_00001.xml", StringComparison.Ordinal));
    }
}
