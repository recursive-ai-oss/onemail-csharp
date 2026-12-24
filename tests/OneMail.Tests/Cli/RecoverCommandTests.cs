using System.Text.Json;
using RecursiveAI.OneMail.Cli;
using RecursiveAI.OneMail.Tests.Stores;

namespace RecursiveAI.OneMail.Tests.Cli;

public sealed class RecoverCommandTests
{
    private static string Temp()
    {
        string dir = Path.Combine(Path.GetTempPath(), "onemail-recover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void RecoversDeletedDbxMessagesAndWritesTheReport()
    {
        string dir = Temp();
        try
        {
            var msgs = Enumerable.Range(0, 5).Select(i => new DbxTestMessage
            {
                Text = System.Text.Encoding.ASCII.GetBytes("From: a@example.com\r\nSubject: m" + i + "\r\n\r\n" + new string('x', 900)),
                Subject = "m" + i,
            }).ToList();
            string input = Path.Combine(dir, "Inbox.dbx");
            File.WriteAllBytes(input, DbxTestBuilder.MessageDatabase(msgs, new DbxBuild { Deleted = new HashSet<int> { 1 }, Unlinked = new HashSet<int> { 3 } }));
            string before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input)));
            string output = Path.Combine(dir, "out");
            StringWriter o = new(), e = new();
            Assert.Equal(0, RecoverCommand.Run([input, output], o, e));
            Assert.Equal(2, Directory.GetFiles(output, "*.eml", SearchOption.AllDirectories).Length);
            using JsonDocument report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "recovery-report.json")));
            Assert.Equal("dbx", report.RootElement.GetProperty("format").GetString());
            var statuses = report.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("status").GetString()).Order().ToArray();
            Assert.Equal(["FreeSpace", "Orphaned"], statuses);
            Assert.All(report.RootElement.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("ranges").GetArrayLength() > 0));
            // The input is untouched, and an output inside the input is refused.
            Assert.Equal(before, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input))));
            Assert.Equal(2, RecoverCommand.Run([dir, Path.Combine(dir, "inside")], new StringWriter(), new StringWriter()));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RecoversADamagedPstIntoANewOneAndLeavesTheInputAlone()
    {
        string dir = Temp();
        try
        {
            string input = Path.Combine(dir, "damaged.pst");
            using (RecursiveAI.OneMail.Pst.Messaging.PstBuilder b = RecursiveAI.OneMail.Pst.Messaging.PstBuilder.Create(input))
            {
                RecursiveAI.OneMail.Pst.Messaging.PstFolderWriter inbox = b.IpmSubtree.CreateFolder("Inbox");
                for (int i = 0; i < 6; i++)
                {
                    inbox.AddMessage(Pst.PstBuilderTests.Message("m" + i));
                }

                b.Complete();
            }

            using (var f = new FileStream(input, FileMode.Open, FileAccess.ReadWrite))
            {
                Pst.PstDamage.ZeroHeader(f);
            }

            string before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input)));
            string output = Path.Combine(dir, "out");
            StringWriter o = new(), e = new();
            Assert.Equal(0, RecoverCommand.Run(["--pst", input, output], o, e));
            Assert.True(RecursiveAI.OneMail.Pst.Messaging.PstStore.TryOpen(Path.Combine(output, "recovered.pst"), out RecursiveAI.OneMail.Pst.Messaging.PstStore? s, out _));
            using (s)
            {
                Assert.Equal(6, s!.EnumerateMessages(RecursiveAI.OneMail.Pst.Messaging.PstMessageSet.All, TestContext.Current.CancellationToken).Count());
            }

            using JsonDocument report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "recovery-report.json")));
            Assert.Equal(6, report.RootElement.GetProperty("written").GetInt32());
            Assert.False(report.RootElement.GetProperty("headerUsable").GetBoolean());
            Assert.Equal(before, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(input))));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ReportsUsageAndMissingInput()
    {
        Assert.Equal(2, RecoverCommand.Run([], new StringWriter(), new StringWriter()));
        Assert.Equal(1, RecoverCommand.Run(["/no/such/file.olm", Path.Combine(Path.GetTempPath(), "never")], new StringWriter(), new StringWriter()));
        Assert.Equal(2, RecoverCommand.Run(["--bogus", "a", "b"], new StringWriter(), new StringWriter()));
    }

    [Fact]
    public void NothingAlreadyInTheOutputDirectoryIsReplacedAndAFileThatIsNoStoreFails()
    {
        string dir = Temp();
        try
        {
            string input = Path.Combine(dir, "Inbox.dbx");
            File.WriteAllBytes(input, DbxTestBuilder.MessageDatabase([new DbxTestMessage { Text = "Subject: a\r\n\r\nb"u8.ToArray(), Subject = "a" }], new DbxBuild { Deleted = new HashSet<int> { 0 } }));
            string output = Path.Combine(dir, "out");
            Directory.CreateDirectory(output);
            string kept = Path.Combine(output, "recovery-report.json");
            File.WriteAllText(kept, "mine");
            StringWriter error = new();
            Assert.Equal(1, RecoverCommand.Run([input, output], new StringWriter(), error));
            Assert.Contains("not empty", error.ToString(), StringComparison.Ordinal);
            Assert.Equal("mine", File.ReadAllText(kept));
            Assert.Single(Directory.GetFileSystemEntries(output));

            foreach ((string name, byte[] bytes) in new[] { ("one.eml", "Subject: a\r\n\r\nb"u8.ToArray()), ("other.zip", OtherZip()) })
            {
                string other = Path.Combine(dir, name);
                File.WriteAllBytes(other, bytes);
                error = new StringWriter();
                Assert.Equal(1, RecoverCommand.Run([other, Path.Combine(dir, name + ".out")], new StringWriter(), error));
                Assert.NotEmpty(error.ToString());
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static byte[] OtherZip()
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream s = z.CreateEntry("word/document.xml").Open();
            s.Write("<document/>"u8);
        }

        return ms.ToArray();
    }
}
