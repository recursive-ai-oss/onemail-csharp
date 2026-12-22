using System.Text;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Transfer;
using static RecursiveAI.OneMail.Tests.Mime.T;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>Writing must end, whatever boundary the input chose: a short one is a prefix of every boundary that could be generated.</summary>
public class DelimiterTerminationTests
{
    private static byte[] Received(string boundary) =>
        B("Content-Type: multipart/mixed; boundary=\"" + boundary + "\"\r\n\r\n--" + boundary + "\r\n\r\nfirst\r\n--" + boundary + "--\r\n");

    [Theory]
    [InlineData("=")]
    [InlineData("=_")]
    [InlineData(" ")]
    public async Task ANewMultipartInsideAShortBoundaryIsWritten(string boundary)
    {
        var root = (MimeMultipart)MimeEntity.Parse(Received(boundary));
        var inner = new MimeMultipart("alternative");
        var text = new MimePart("text/plain");
        text.SetDecodedContent(B("hello"), ContentTransferEncoding.SevenBit);
        inner.Add(text);
        root.Add(inner);

        byte[] written = await Task.Run(root.ToArray, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var back = (MimeMultipart)MimeEntity.Parse(written);
        Assert.Equal(2, back.Children.Count);
        Assert.Single(Assert.IsType<MimeMultipart>(back.Children[1]).Children);
    }

    // Boundaries the program chose for its own multiparts may start alike. Every pair, nested three deep, with and without
    // parts, reads back as written.
    [Fact]
    public void CallerBoundariesThatStartAlikeAreWritten()
    {
        string[] boundaries = ["b", "b2", "b--", "b----", "b -", "part-1", "part-10", "x--", "x"];
        foreach (string a in boundaries)
        {
            foreach (string b in boundaries.Where(b => b != a))
            {
                foreach (string c in boundaries.Where(c => c != a && c != b))
                {
                    foreach (bool empty in new[] { false, true })
                    {
                        var innermost = new MimeMultipart("mixed", c);
                        if (!empty)
                        {
                            innermost.Add(Text("three"));
                        }

                        var middle = new MimeMultipart("mixed", b);
                        middle.Add(innermost);
                        middle.Add(Text("two"));
                        var root = new MimeMultipart("mixed", a);
                        root.Add(middle);
                        root.Add(Text("one"));

                        byte[] written = root.ToArray();

                        Assert.Equal([a, b, c], [root.Boundary, middle.Boundary, innermost.Boundary]);
                        Assert.True(TreeEditTests.Shape(root) == TreeEditTests.Shape(MimeEntity.Parse(written)), a + "/" + b + "/" + c + ": " + Encoding.Latin1.GetString(written));
                    }
                }
            }
        }
    }

    // The exemption is for two chosen boundaries only: content, and a multipart that came with a message, are still checked.
    [Fact]
    public void ContentAndReceivedMultipartsThatStartAlikeAreStillRefused()
    {
        var outer = new MimeMultipart("mixed", "b");
        var inner = new MimeMultipart("alternative", "b2");
        inner.Add(Text("x\r\n--b2x"));
        outer.Add(inner);
        Assert.Throws<MimeBoundaryCollisionException>(() => outer.ToArray());

        var wrapper = new MimeMultipart("mixed", "b");
        wrapper.Add(MimeEntity.Parse(Received("b2")));
        Assert.Throws<MimeBoundaryCollisionException>(() => wrapper.ToArray());
    }

    // A replaced boundary that was given with a trailing blank has a closing delimiter with the blank inside it.
    [Theory]
    [InlineData("b ")]
    [InlineData(" ")]
    [InlineData("=")]
    public void AReplacedShortOrBlankBoundaryReadsBack(string boundary)
    {
        foreach (string close in new[] { "--" + boundary + "--", "--" + boundary.TrimEnd() + "--" }.Distinct().Where(c => c != "----"))
        {
            var root = (MimeMultipart)MimeEntity.Parse(B("Content-Type: multipart/mixed; boundary=\"" + boundary + "\"\r\n\r\n--" + boundary + "\r\n\r\nfirst\r\n" + close + "\r\n"));
            Assert.Single(root.Children);
            root.Add(Text("--" + boundary + "\r\nsecond"));

            byte[] written = root.ToArray();

            Assert.NotEqual(boundary, root.Boundary);
            var back = (MimeMultipart)MimeEntity.Parse(written);
            Assert.Equal(TreeEditTests.Shape(root), TreeEditTests.Shape(back));
            Assert.Empty(back.EnumerateDefects());
        }
    }

    private static MimePart Text(string content)
    {
        var p = new MimePart("text/plain");
        p.SetRawContent(B(content));
        return p;
    }

    // Random trees over received messages, with content made of delimiter-like lines: what is written reads back with the same shape.
    [Fact]
    public void RandomEditsReadBackAsWritten()
    {
        string[] boundaries = ["b", "bb", "b c", "x", "_", "--", "b--", "outer"];
        string[] lines = ["--b", "--b--", "--bb", "--x", "--_", "----", "--outer--", "--b c", "text", "", "Content-Type: text/html", "-", "--"];
        string[] breaks = ["\r\n", "\n", "\r", ""];
        var random = new Random(5);
        for (int n = 0; n < 4_000; n++)
        {
            string boundary = boundaries[random.Next(boundaries.Length)];
            var root = (MimeMultipart)MimeEntity.Parse(Received(boundary));
            List<MimeMultipart> open = [root];
            for (int k = random.Next(1, 6); k > 0; k--)
            {
                MimeMultipart into = open[random.Next(open.Count)];
                string content = string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => lines[random.Next(lines.Length)] + breaks[random.Next(breaks.Length)]));
                switch (random.Next(4))
                {
                    case 0:
                        var m = new MimeMultipart("mixed");
                        into.Insert(random.Next(into.Children.Count + 1), m);
                        open.Add(m);
                        break;
                    case 1:
                        into.SetPreamble(B(content));
                        break;
                    default:
                        var p = new MimePart("text/plain");
                        p.SetRawContent(B(content));
                        into.Insert(random.Next(into.Children.Count + 1), p);
                        break;
                }
            }

            foreach (MimeMultipart m in open.Where(m => m.Children.Count == 0))
            {
                var p = new MimePart("text/plain");
                p.SetRawContent(B("z"));
                m.Add(p);
            }

            byte[] written = root.ToArray();
            MimeEntity back = MimeEntity.Parse(written);
            Assert.True(TreeEditTests.Shape(root) == TreeEditTests.Shape(back), "case " + n + ": " + Encoding.Latin1.GetString(written));
        }
    }
}
