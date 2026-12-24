using RecursiveAI.OneMail.Cli;

namespace RecursiveAI.OneMail.Tests.Conversion;

// The command line part, apart from the rest because the browser tests leave the tool out.
public sealed partial class SourceLossTests
{
    private static int Convert(out string said, params string[] args)
    {
        StringWriter o = new(), e = new();
        int code = ConvertCommand.Convert(args, o, e);
        said = o.ToString() + e;
        return code;
    }

    [Theory]
    [InlineData(600)]
    [InlineData(20_000)]
    public void ConvertingACutStoreFails(int keep)
    {
        string path = Pst(null);
        using (FileStream f = new(path, FileMode.Open))
        {
            f.SetLength(keep);
        }

        Assert.Equal(1, Convert(out string said, "--to", "eml", path, Path.Combine(_work, "out")));
        Assert.Contains("error", said, StringComparison.Ordinal);
    }

    [Fact]
    public void ConvertingAFolderThatIsNotThereFails()
    {
        string path = Pst(null);
        Assert.Equal(1, Convert(out string said, "--to", "eml", "--folder", "Top of Personal Folders/Nowhere", path, Path.Combine(_work, "a")));
        Assert.Contains("there is no folder", said, StringComparison.Ordinal);
        Assert.Equal(0, Convert(out _, "--to", "eml", "--folder", "Top of Personal Folders/Empty", path, Path.Combine(_work, "b")));
        Assert.Equal(0, Convert(out _, "--to", "eml", "--folder", "Top of Personal Folders/Inbox", path, Path.Combine(_work, "c")));
    }
}
