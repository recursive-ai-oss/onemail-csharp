using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Pst.Recovery;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>What a repair copies, and what it keeps in memory, against the size of the source.</summary>
public sealed class PstCopyLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onemail-pstcopy-" + Guid.NewGuid().ToString("N"));

    public PstCopyLimitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string P(string name) => Path.Combine(_dir, name);

    private static PstRecovery Open(string path, PstRecoveryOptions? options = null)
    {
        Assert.True(PstRecovery.TryOpen(path, out PstRecovery? r, options, Ct));
        return r!;
    }

    [Fact]
    public void TheDefaultLimitKeepsEveryAttachmentOfACompressedStore()
    {
        var inbox = new FxFolder { Name = "Inbox" };
        for (int i = 0; i < 96; i++)
        {
            byte[] data = new byte[1 << 20];
            data.AsSpan(0, 64).Fill((byte)i);
            inbox.Messages.Add(new FxMessage { Subject = "m" + i, Attachments = [new FxAttachment { Data = data }] });
        }

        var root = new FxFolder { Children = [new FxFolder { Name = "Top of Outlook data file", Children = [inbox] }] };
        File.WriteAllBytes(P("compressed.ost"), new PstFixtureBuilder(NdbFormat.Unicode4K).Build(root, compress: true).Bytes);

        using PstRecovery r = Open(P("compressed.ost"));
        r.RepairTo(P("repaired.pst"), null, Ct);
        Assert.DoesNotContain(r.Defects, d => d.Kind == PstRecoveryDefectKind.LimitReached);
    }

    [Fact]
    public void SmallValuesCountTowardTheCopyLimit()
    {
        using (PstBuilder b = PstBuilder.Create(P("small-values.pst")))
        {
            MapiMessage m = PstBuilderTests.Message("many small values");
            for (int i = 0; i < 100; i++)
            {
                var a = new MapiAttachment(m);
                a.Properties.Add(MapiProperty.Create(new MapiTag(0x3705, MapiType.Integer32), [1, 0, 0, 0]));
                for (int j = 0; j < 20; j++)
                {
                    a.Properties.Add(MapiProperty.Create(new MapiTag((ushort)(0x6800 + j), MapiType.Binary), new byte[3000]));
                }

                m.AddAttachment(a);
            }

            b.IpmSubtree.CreateFolder("Inbox").AddMessage(m);
            b.Complete();
        }

        using PstRecovery r = Open(P("small-values.pst"), new PstRecoveryOptions { MaxRepairBytes = 0 });
        r.RepairTo(P("cut.pst"), null, Ct);

        // Six million bytes of values, and nothing but the item's own 64 KiB to copy them with.
        Assert.InRange(new FileInfo(P("cut.pst")).Length, 0, 2L << 20);
    }

    [Fact]
    public void RecoveredFolderPathsStayBounded()
    {
        using (PstBuilder b = PstBuilder.Create(P("long-names.pst")))
        {
            PstFolderWriter f = b.IpmSubtree;
            for (int i = 0; i < 60; i++)
            {
                f = f.CreateFolder(i + new string('n', 30_000));
            }

            f.AddMessage(PstBuilderTests.Message("at the bottom"));
            b.Complete();
        }

        using PstRecovery r = Open(P("long-names.pst"));
        Assert.InRange(Assert.Single(r.EnumerateItems(Ct)).FolderPath.Length, 0, 1 << 20);
    }
}
