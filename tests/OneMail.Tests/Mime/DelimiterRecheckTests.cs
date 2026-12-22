using System.Text;
using RecursiveAI.OneMail.Mime;
using static RecursiveAI.OneMail.Tests.Mime.T;

namespace RecursiveAI.OneMail.Tests.Mime;

public class DelimiterRecheckTests
{
    private static MimePart Text(string content)
    {
        var p = new MimePart("text/plain");
        p.SetRawContent(B(content));
        return p;
    }

    private static string Nested(List<string> boundaries)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < boundaries.Count; i++)
        {
            sb.Append("Content-Type: multipart/mixed; boundary=\"").Append(boundaries[i]).Append("\"\r\n\r\n--").Append(boundaries[i]).Append("\r\n");
        }

        sb.Append("\r\nfirst\r\n");
        for (int i = boundaries.Count - 1; i >= 0; i--)
        {
            sb.Append("--").Append(boundaries[i]).Append("--\r\n");
        }

        return sb.ToString();
    }

    // Adds a footer beside the innermost text, wrapped in a new multipart, and reports what writing did.
    private static async Task<string> FooterEdit(string received)
    {
        MimeEntity root = MimeEntity.Parse(B(received));
        MimeEntity at = root;
        int depth = 0;
        while (at is MimeMultipart m && m.Children.Count > 0 && m.Children[0] is MimeMultipart next)
        {
            at = next;
            depth++;
        }

        if (at is not MimeMultipart target)
        {
            return "not a multipart";
        }

        var wrapper = new MimeMultipart("alternative");
        wrapper.Add(Text("footer"));
        target.Add(wrapper);
        try
        {
            byte[] written = await Task.Run(root.ToArray, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return TreeEditTests.Shape(root) == TreeEditTests.Shape(MimeEntity.Parse(written)) ? "ok" : "read back differs at depth " + depth;
        }
        catch (Exception e)
        {
            return e.GetType().Name + " at depth " + depth;
        }
    }

    [Fact]
    public async Task FooterEditsOverShortReceivedBoundaries()
    {
        var output = new StringBuilder();
        List<string> boundaries = ["", " ", "\t", "  ", "=", "=_", "--", "= "];
        boundaries.AddRange(Enumerable.Range(33, 94).Select(c => ((char)c).ToString()).Where(c => c is not ("\"" or "\\")));
        foreach (string b in boundaries)
        {
            string result = await FooterEdit(Nested([b]));
            if (result != "ok")
            {
                output.Append('[').Append(b).Append("] ").Append(result).Append("; ");
            }
        }

        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        foreach (int count in new[] { 8, 32, 63, 64 })
        {
            List<string> deep = ["=", .. alphabet.Take(count).Select(c => c.ToString())];
            output.Append("deep ").Append(deep.Count).Append(": ").Append(await FooterEdit(Nested(deep))).Append("; ");
        }

        // Every write returns. "" is not read as a multipart. Near the reader's nesting limit, where one-character boundaries cover
        // nearly every letter a replacement could start with, the outcome is either the typed refusal or the depth limit on reading.
        Assert.StartsWith("[] not a multipart; deep 9: ok; deep 33: ok; deep 64: ", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("TimeoutException", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("b")]
    [InlineData("=")]
    [InlineData(" ")]
    public async Task ABoundaryFactoryThatRepeatsItselfEnds(string boundary)
    {
        var m = new RecursiveAI.OneMail.Mapi.MapiMessage();
        m.Properties.Add(RecursiveAI.OneMail.Mapi.MapiProperty.CreateOwned(new RecursiveAI.OneMail.Mapi.MapiTag(RecursiveAI.OneMail.Mapi.MapiPid.Body, RecursiveAI.OneMail.Mapi.MapiType.UnicodeString), Encoding.Unicode.GetBytes("--" + boundary + "\r\ntext")));
        m.Properties.Add(RecursiveAI.OneMail.Mapi.MapiProperty.CreateOwned(new RecursiveAI.OneMail.Mapi.MapiTag(RecursiveAI.OneMail.Mapi.MapiPid.Html, RecursiveAI.OneMail.Mapi.MapiType.Binary), B("<p>x</p>")));
        var options = new RecursiveAI.OneMail.Conversion.OxcMail.OxcMailExportOptions { BoundaryFactory = () => boundary };
        Task<byte[]> write = Task.Run(() => new RecursiveAI.OneMail.Conversion.OxcMail.MapiToMimeConverter(options).Convert(m).Value.ToArray(), TestContext.Current.CancellationToken);
        Exception? error = await Record.ExceptionAsync(() => write.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(error is null or MimeBoundaryCollisionException, error?.ToString());
    }

    // A sender's parameter name that is not a token, with a boundary that has to be rebuilt and a footer that collides with it.
    [Fact(Skip = "Writing throws ArgumentException for a parameter name that is not a token.")]
    public void AFooterCollidingWithAnOddlySpelledBoundaryIsWritten()
    {
        var root = (MimeMultipart)MimeEntity.Parse(B("Content-Type: multipart/mixed; x@y=1; boundary=\"\\-\"\r\n\r\n---\r\n\r\nfirst\r\n-----\r\n"));
        root.Add(Text("---\r\nfooter"));
        Assert.Equal(2, ((MimeMultipart)MimeEntity.Parse(root.ToArray())).Children.Count);
    }

    // Chosen boundaries that start alike, with delimiter-like content: refused, or no content line starts with an enclosing delimiter.
    [Fact]
    public void ContentNeverPassesUnderChosenBoundariesThatStartAlike()
    {
        string[] boundaries = ["b", "b2", "b--", "b----", "b -", "x", "x--"];
        string[] lines = ["--b", "--b--", "--b2", "--b2--", "--b----", "--b -", "--x", "--x--", "text", "", "-", "--", " --b"];
        string[] breaks = ["\r\n", "\n", "\r", ""];
        var random = new Random(11);
        int written = 0;
        int refused = 0;
        for (int n = 0; n < 40_000; n++)
        {
            var root = new MimeMultipart("mixed", boundaries[random.Next(boundaries.Length)]);
            List<(MimeMultipart M, string[] Around)> open = [(root, [root.Boundary])];
            List<(string Content, string[] Around)> contents = [];
            for (int k = random.Next(1, 6); k > 0; k--)
            {
                (MimeMultipart into, string[] around) = open[random.Next(open.Count)];
                string content = string.Concat(Enumerable.Range(0, random.Next(1, 3)).Select(_ => lines[random.Next(lines.Length)] + breaks[random.Next(breaks.Length)]));
                if (random.Next(2) == 0)
                {
                    var m = new MimeMultipart("mixed", boundaries[random.Next(boundaries.Length)]);
                    into.Insert(random.Next(into.Children.Count + 1), m);
                    open.Add((m, [.. around, m.Boundary]));
                }
                else
                {
                    into.Add(Text(content));
                    contents.Add((content, around));
                }
            }

            byte[] bytes;
            try
            {
                bytes = root.ToArray();
            }
            catch (MimeBoundaryCollisionException)
            {
                refused++;
                continue;
            }

            written++;
            foreach ((string content, string[] around) in contents)
            {
                foreach (string line in content.Split(['\r', '\n']))
                {
                    Assert.DoesNotContain(around, b => line.StartsWith("--" + b.TrimEnd(), StringComparison.Ordinal));
                }
            }

            if (open.All(o => o.M.Children.Count > 0))
            {
                Assert.True(TreeEditTests.Shape(root) == TreeEditTests.Shape(MimeEntity.Parse(bytes)), "case " + n + ": " + Encoding.Latin1.GetString(bytes));
            }
        }

        Assert.True(written > 1000 && refused > 1000, written + " written, " + refused + " refused");
    }
}
