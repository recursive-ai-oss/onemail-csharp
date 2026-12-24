using System.Runtime.Versioning;
using System.Text;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Stores.Maildir;

namespace RecursiveAI.OneMail.Tests.Conversion;

/// <summary>A file or folder of a store that cannot be read is named in the report, and the rest is converted.</summary>
public sealed class UnreadableFileTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("unreadable").FullName;
    private readonly List<string> _closed = [];

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            foreach (string path in _closed)
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Directory.Delete(_work, true);
    }

    // Permission bits are what makes a file unreadable here; they do not exist on Windows and do not bind the superuser.
    [UnsupportedOSPlatformGuard("windows")]
    private static bool CanClose => !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

    private void Close(string path)
    {
        Assert.SkipUnless(CanClose, "needs a file system and a user that permissions bind");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            _closed.Add(path);
        }
    }

    // Windows file names cannot hold the colon before a Maildir name's flags (NTFS would make a stream of it), so Maildirs there use a
    // semicolon. Names written with a semicolon are read on every platform.
    private string At(string relative) => Path.Combine(_work, "source", relative.Replace(':', MaildirName.DefaultInfoSeparator));

    private string Put(string relative, string subject)
    {
        string path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] message = Encoding.ASCII.GetBytes($"Subject: {subject}\r\n\r\nbody\r\n");
        File.WriteAllBytes(path, relative.EndsWith(".emlx", StringComparison.Ordinal) ? [.. Encoding.ASCII.GetBytes(message.Length + "\n"), .. message] : message);
        return path;
    }

    private void Maildir(string folder)
    {
        foreach (string sub in new[] { "cur", "new", "tmp" })
        {
            Directory.CreateDirectory(Path.Combine(_work, "source", folder, sub));
        }
    }

    private async Task<(StoreConversionReport Report, string[] Subjects)> Convert(Action<StoreItemResult>? after = null)
    {
        var subjects = new List<string>();
        var progress = new Each(r =>
        {
            if (r.Outcome == ItemOutcome.Written)
            {
                subjects.Add(r.Subject!);
            }

            after?.Invoke(r);
        });
        StoreConversionReport report = await new StoreConverter().ConvertAsync(Path.Combine(_work, "source"), ConvertFormat.Mbox, Path.Combine(_work, "out"), progress, TestContext.Current.CancellationToken);
        return (report, [.. subjects.Order(StringComparer.Ordinal)]);
    }

    [Theory]
    [InlineData("cur/{0}.x:2,S")]
    [InlineData("Messages/{0}.emlx")]
    [InlineData("tree/{0}.eml")]
    [InlineData("tree/{0}.emlx")]
    public async Task AFileWithoutPermissionIsNamed(string layout)
    {
        if (layout.StartsWith("cur", StringComparison.Ordinal))
        {
            Maildir(string.Empty);
        }

        Put(string.Format(null, layout, 1), "one");
        string closed = Put(string.Format(null, layout, 2), "two");
        Put(string.Format(null, layout, 3), "three");
        Close(closed);
        (StoreConversionReport report, string[] subjects) = await Convert();
        Assert.Equal(["one", "three"], subjects);
        Assert.Equal(1L, report.ItemsSkipped);
        Assert.Contains(Path.GetFileName(closed), Assert.Single(report.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("maildir", ".Closed")]
    [InlineData("maildir", ".Closed/cur")]
    [InlineData("bundle", "Closed.mbox")]
    [InlineData("tree", "Closed")]
    public async Task AFolderWithoutPermissionIsNamed(string store, string closed)
    {
        if (store == "maildir")
        {
            Maildir(string.Empty);
            Maildir(".Closed");
            Maildir(".Open");
            Put("cur/1.x:2,S", "one");
            Put(".Closed/cur/2.x:2,S", "two");
            Put(".Open/cur/3.x:2,S", "three");
        }
        else
        {
            Put(store == "bundle" ? "Messages/1.emlx" : "a.eml", "one");
            Put(store == "bundle" ? "Closed.mbox/Messages/2.emlx" : "Closed/b.eml", "two");
            Put(store == "bundle" ? "Open.mbox/Messages/3.emlx" : "Open/c.eml", "three");
        }

        Close(Path.Combine(_work, "source", closed));
        (StoreConversionReport report, string[] subjects) = await Convert();
        Assert.Equal(["one", "three"], subjects);
        Assert.Contains("Closed", Assert.Single(report.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMboxWithoutPermissionAmongOthersIsNamed()
    {
        foreach (string name in new[] { "a", "b" })
        {
            string path = Put(name, name);
            File.WriteAllText(path, $"From x@y.example Mon Jan  1 00:00:00 2024\nSubject: {name}\n\nbody\n\n");
        }

        Close(Path.Combine(_work, "source", "a"));
        (StoreConversionReport report, string[] subjects) = await Convert();
        Assert.Equal(["b"], subjects);
        Assert.Contains("a'", Assert.Single(report.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cur/2.x:2,S", "cur/2.x:2,RS")]
    [InlineData("new/2.x", "cur/2.x:2,S")]
    [InlineData("cur/2.x;2,S", "cur/2.x;2,RS")]
    [InlineData("new/2.x", "cur/2.x;2,S")]
    public async Task AMessageRenamedForItsFlagsIsFound(string before, string renamed)
    {
        Maildir(string.Empty);
        Put("cur/1.x:2,S", "one");
        string two = Put(before, "two");
        Put("cur/3.x:2,S", "three");
        (StoreConversionReport report, string[] subjects) = await Convert(r =>
        {
            if (r.Subject == "one")
            {
                File.Move(two, At(renamed));
            }
        });
        Assert.Equal(["one", "three", "two"], subjects);
        Assert.Empty(report.Errors);
    }

    [Theory]
    [InlineData("cur/2.x:2,S")]
    [InlineData("cur/2.x;2,S")]
    public async Task AMessageDeletedWhileReadingIsNamed(string name)
    {
        Maildir(string.Empty);
        Put("cur/1.x:2,S", "one");
        string two = Put(name, "two");
        (StoreConversionReport report, string[] subjects) = await Convert(r => File.Delete(two));
        Assert.Equal(["one"], subjects);
        Assert.Contains("2.x", Assert.Single(report.Errors), StringComparison.Ordinal);
    }

    private sealed class Each(Action<StoreItemResult> action) : IProgress<StoreItemResult>
    {
        public void Report(StoreItemResult value) => action(value);
    }
}
