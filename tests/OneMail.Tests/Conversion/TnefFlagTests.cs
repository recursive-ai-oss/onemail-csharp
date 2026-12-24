using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Mapi;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>A TNEF stream holds an Outlook item's flags; a MIME source's flags have no place in it.</summary>
public class TnefFlagTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlagsAreReportedOnlyWhereTheyAreDropped(bool outlook)
    {
        using var tmp = new TempDir();
        string source;
        if (outlook)
        {
            var message = new MapiMessage();
            message.Properties.Set(MapiProperty.Create(new MapiTag(0x0E07_0003), [1, 0, 0, 0]));
            source = tmp.Sub("read.msg");
            await File.WriteAllBytesAsync(source, MsgWriter.ToArray(message), TestContext.Current.CancellationToken);
        }
        else
        {
            source = tmp.Sub("md");
            var store = new RecursiveAI.OneMail.Stores.Maildir.MaildirStore(new RecursiveAI.OneMail.Stores.PhysicalStoreFileSystem(source));
            store.DeliverPath("Subject: x\n\nbody\n"u8.ToArray(), marks: RecursiveAI.OneMail.Stores.MessageMarks.Seen);
        }

        List<StoreItemResult> results = [];
        StoreConversionReport report = await Mail.ConvertAsync(source, ConvertFormat.Tnef, tmp.Sub("out"), progress: new Collect(results), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(report.Errors);
        Assert.Equal(!outlook, results.Single().Losses.Any(l => l.Code == "FlagsNotCarried"));
    }

    private sealed class Collect(List<StoreItemResult> into) : IProgress<StoreItemResult>
    {
        public void Report(StoreItemResult value) => into.Add(value);
    }
}
