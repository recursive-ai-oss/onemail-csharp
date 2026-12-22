using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Conversion.OxcMail;
using RecursiveAI.OneMail.Conversion.Stores;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Mhtml;
using RecursiveAI.OneMail.Mime.Reports;
using RecursiveAI.OneMail.Mime.Transfer;
using RecursiveAI.OneMail.Sources;
using static RecursiveAI.OneMail.Tests.Mime.T;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>
/// RFC 2046 section 5.1.1: the delimiter of a multipart must not appear inside it. Written output is checked two ways: it reads
/// back as the tree that was written, and for a reader that matches delimiters as line prefixes (the RFC allows it) the only
/// lines starting with a boundary's delimiter are that multipart's own.
/// </summary>
public class DelimiterContentTests
{
    private const string Parsed = "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nfirst\r\n--b--\r\n";

    private static void AssertSound(MimeEntity root, byte[]? written = null)
    {
        written ??= root.ToArray();
        MimeEntity back = MimeEntity.Parse(written);
        Assert.Equal(TreeEditTests.Shape(root), TreeEditTests.Shape(back));
        string[] lines = Encoding.Latin1.GetString(written).Split(['\r', '\n']);
        List<MimeMultipart> multiparts = [.. TreeEditTests.All(root).OfType<MimeMultipart>()];
        foreach (MimeMultipart m in multiparts)
        {
            Assert.Equal(m.Children.Count + 1, lines.Count(l => l.StartsWith("--" + m.Boundary, StringComparison.Ordinal)));
        }
    }

    private static MimePart Part(string content, ContentTransferEncoding encoding)
    {
        var p = new MimePart("text/plain");
        p.SetDecodedContent(B(content), encoding);
        return p;
    }

    public static TheoryData<string, ContentTransferEncoding> Contents()
    {
        var data = new TheoryData<string, ContentTransferEncoding>();
        foreach (string content in new[] { "x\r\n--b\r\ny", "--b--\r\ny", "x\n--b\nContent-Type: text/html\n\nhidden", "x\r--b\ry", "--boundary", "x\r\n--b \t\r\ny" })
        {
            foreach (ContentTransferEncoding e in new[] { ContentTransferEncoding.SevenBit, ContentTransferEncoding.EightBit, ContentTransferEncoding.Binary, ContentTransferEncoding.QuotedPrintable, ContentTransferEncoding.Base64 })
            {
                data.Add(content, e);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Contents))]
    public void AddedPartsNeverSplit(string content, ContentTransferEncoding encoding)
    {
        var root = (MimeMultipart)MimeEntity.Parse(B(Parsed));
        MimePart added = Part(content, encoding);
        root.Add(added);
        AssertSound(root);
        Assert.Equal(added.GetDecodedContent(), ((MimePart)((MimeMultipart)MimeEntity.Parse(root.ToArray())).Children[1]).GetDecodedContent());
    }

    public static TheoryData<string> Edits => ["raw", "decoded", "borrowed", "preamble", "epilogue", "header-name", "message", "deep", "file", "moved-raw"];

    [Theory]
    [MemberData(nameof(Edits))]
    public void EveryWayInGetsAnotherBoundary(string edit)
    {
        var root = (MimeMultipart)MimeEntity.Parse(B(Parsed));
        var first = (MimePart)root.Children[0];
        const string Hostile = "x\r\n--b\r\ny";
        switch (edit)
        {
            case "raw":
                first.SetRawContent(B(Hostile));
                break;
            case "decoded":
                first.SetDecodedContent(B(Hostile), ContentTransferEncoding.EightBit);
                break;
            case "borrowed":
                first.SetDecodedContentBorrowed(B(Hostile), ContentTransferEncoding.Binary);
                break;
            case "preamble":
                root.SetPreamble(B(Hostile));
                break;
            case "epilogue":
                root.SetEpilogue(B(Hostile));
                break;
            case "header-name":
                first.Headers.Add("--b", "value");
                break;
            case "message":
                // Parsed on its own, so nothing has split it at the delimiters it is now put between.
                root.Add(new MimeMessagePart { Message = MimeEntity.Parse(B("Subject: s\r\n\r\n--b\r\n\r\nnot a part\r\n--b--")) });
                break;
            case "deep":
            {
                var inner = new MimeMultipart("alternative");
                var middle = new MimeMultipart("related");
                middle.Add(Part(Hostile, ContentTransferEncoding.SevenBit));
                inner.Add(middle);
                root.Add(inner);
                break;
            }

            case "file":
            {
                // Read in pieces from a file: the delimiter lies across a piece boundary at several of these lengths.
                string path = Path.Combine(Path.GetTempPath(), "onemail-" + Guid.NewGuid().ToString("N"));
                try
                {
                    foreach (int length in Enumerable.Range(65536 - 8, 16).Concat(Enumerable.Range(131072 - 8, 16)))
                    {
                        File.WriteAllBytes(path, B("Content-Type: text/plain\r\n\r\n" + new string('a', length) + "\r\n--b\r\n"));
                        using FileSource source = FileSource.Open(path);
                        var target = (MimeMultipart)MimeEntity.Parse(B(Parsed));
                        target.Add(MimeEntity.Load(source));
                        AssertSound(target);
                        Assert.NotEqual("b", target.Boundary);
                    }
                }
                finally
                {
                    File.Delete(path);
                }

                return;
            }

            case "moved-raw":
            {
                // Content that was fine where it was read is checked again where it is moved to.
                var other = (MimeMultipart)MimeEntity.Parse(B("Content-Type: multipart/mixed; boundary=c\r\n\r\n--c\r\n\r\n--b\r\n--c--"));
                MimeEntity moved = other.Children[0];
                other.RemoveAt(0);
                root.Add(moved);
                break;
            }
        }

        AssertSound(root);
        Assert.NotEqual("b", root.Boundary);
        Assert.Equal(root.Boundary, root.GetContentTypeParameter("boundary"));

        // The second write has nothing left to change.
        Assert.Equal(root.ToArray(), root.ToArray());
    }

    [Theory]
    [InlineData("multipart/mixed; boundary=b; x=y", "multipart/mixed; boundary=\"*\"; x=y")]
    [InlineData("multipart/mixed; boundary=\"b\"; name=\"b\"", null)]
    [InlineData("multipart/mixed; boundary=\"\\b\"", null)]
    public void TheNewBoundaryIsDeclared(string contentType, string? expected)
    {
        const string boundary = "b";
        var root = (MimeMultipart)MimeEntity.Parse(B("Content-Type: " + contentType + "\r\n\r\n--" + boundary + "\r\n\r\nfirst\r\n--" + boundary + "--\r\n"));
        root.Add(Part("--" + boundary, ContentTransferEncoding.SevenBit));
        AssertSound(root);
        Assert.NotEqual(boundary, root.Boundary);
        Assert.Equal(root.Boundary, root.GetContentTypeParameter("boundary"));
        if (expected is not null)
        {
            Assert.Equal(expected.Replace("*", root.Boundary, StringComparison.Ordinal), root.Headers.GetFirst("Content-Type")!.Value);
        }
    }

    [Theory]
    [InlineData("same", "same")]
    [InlineData("same ", "same")]
    public void NestedBoundariesDoNotRepeatEachOther(string outer, string inner)
    {
        var root = new MimeMultipart("mixed", outer);
        var nested = new MimeMultipart("alternative", inner);
        nested.Add(Part("text", ContentTransferEncoding.SevenBit));
        root.Add(nested);
        Assert.Throws<MimeBoundaryCollisionException>(() => root.ToArray());

        var generated = new MimeMultipart("mixed");
        var same = new MimeMultipart("alternative", generated.Boundary);
        same.Add(Part("text", ContentTransferEncoding.SevenBit));
        generated.Add(same);
        AssertSound(generated);
    }

    [Fact]
    public async Task ACallersBoundaryIsNeverChangedAndNothingIsWritten()
    {
        var root = new MimeMultipart("mixed", "b");
        root.Add(Part("--boundary", ContentTransferEncoding.EightBit));
        using var output = new MemoryStream();
        Assert.Equal("b", Assert.Throws<MimeBoundaryCollisionException>(() => root.WriteTo(output)).Boundary);
        await Assert.ThrowsAsync<MimeBoundaryCollisionException>(() => root.WriteToAsync(output, TestContext.Current.CancellationToken));
        Assert.Throws<MimeBoundaryCollisionException>(() => root.ToArray());
        Assert.Equal(0, output.Length);
        Assert.Equal("b", root.Boundary);
    }

    [Fact]
    public void UnchangedParsedContentKeepsItsBytes()
    {
        // A message carried whole inside a new one may use the same boundary. Its own lines are not rewritten: the new one gives way.
        byte[] carried = B(Parsed);
        var wrapper = new MimeMultipart("mixed");
        var same = (MimeMultipart)MimeEntity.Parse(B(Parsed.Replace("\"b\"", "\"" + wrapper.Boundary + "\"", StringComparison.Ordinal).Replace("--b", "--" + wrapper.Boundary, StringComparison.Ordinal)));
        byte[] sameBytes = same.ToArray();
        wrapper.Add(new MimeMessagePart { Message = same });
        AssertSound(wrapper);
        Assert.Equal(sameBytes, same.ToArray());

        var fixedOuter = new MimeMultipart("mixed", "b");
        fixedOuter.Add(new MimeMessagePart { Message = MimeEntity.Parse(carried) });
        Assert.Throws<MimeBoundaryCollisionException>(() => fixedOuter.ToArray());

        // Parsed input that already repeats a boundary, or holds lines that only start like one, is written back as it was.
        const string Odd = "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n\r\n--bx\r\n--b\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n\r\nz\r\n--b--\r\n--b--\r\n";
        MimeEntity odd = MimeEntity.Parse(B(Odd));
        odd.Headers.Add("X-Added", "1");
        Assert.Equal(Odd.Replace("boundary=b\r\n\r\n--b\r\n\r\n--bx", "boundary=b\r\nX-Added: 1\r\n\r\n--b\r\n\r\n--bx", StringComparison.Ordinal), Encoding.Latin1.GetString(odd.ToArray()));
    }

    [Fact]
    public void ReportAndMhtmlBuildersGiveWayOrRefuse()
    {
        MimeMultipart report = MimeReport.CreateFeedbackReport("text", FeedbackReport.Create("abuse", "Gen/1", System.Net.IPAddress.Loopback, DateTimeOffset.UnixEpoch), B("Subject: s\r\n\r\nbody"));
        string chosen = report.Boundary;
        ((MimePart)((MimeMessagePart)report.Children[2]).Message!).SetRawContent(B("--" + chosen));
        AssertSound(report);
        Assert.NotEqual(chosen, report.Boundary);

        MimeMultipart fixedReport = MimeReport.CreateFeedbackReport("--bb", FeedbackReport.Create("abuse", "Gen/1", System.Net.IPAddress.Loopback, DateTimeOffset.UnixEpoch), boundary: "bb");
        Assert.Throws<MimeBoundaryCollisionException>(() => fixedReport.ToArray());

        var mhtml = new MhtmlBuilder { Boundary = "bb" }.SetRoot("<p></p>", "http://x.example/").AddResource(B("--bb"), "text/css", "http://x.example/s");
        AssertSound(mhtml.Build()); // base64 has no hyphen
        var rooted = new MhtmlBuilder { Boundary = "bb" }.SetRoot("<p>\r\n--bb</p>", "http://x.example/");
        Assert.Throws<MimeBoundaryCollisionException>(() => rooted.Build().ToArray()); // quoted-printable keeps hyphens
    }

    [Theory]
    [InlineData(ForwardStyle.Inline)]
    [InlineData(ForwardStyle.Attachment)]
    public void RepliesAndForwardsWithPredictableBoundaries(ForwardStyle style)
    {
        // A caller that supplies the random bytes for reproducible output makes the boundaries guessable.
        string guess = "--=_onemail_" + string.Concat(Enumerable.Repeat("5a", 12));
        var options = new CompositionOptions { RandomBytes = b => b.Fill(0x5A), ForwardStyle = style };
        MimeMailItem parent = MimeMailItem.Parse(B("From: a@x.example\r\nSubject: s\r\nContent-Type: multipart/mixed; boundary=p\r\n\r\n--p\r\n\r\nquoted\r\n" + guess
            + "\r\n--p\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=a.txt\r\n\r\n" + guess + "--\r\n--p--\r\n"));
        foreach (ComposedMessage composed in new[] { parent.CreateForward(options), parent.CreateReply(options) })
        {
            MimeEntity root = composed.Message;
            byte[] written = root.ToArray();
            Assert.Equal(TreeEditTests.Shape(root), TreeEditTests.Shape(MimeEntity.Parse(written)));
        }
    }

    [Fact]
    public void ViewAndMapiConversions()
    {
        const string Head = "From: a@x.example\r\nMessage-ID: <guess@x.example>\r\nContent-Type: multipart/mixed; boundary=p\r\n\r\n--p\r\n\r\n";
        const string Tail = "\r\n--p\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=a.txt\r\n\r\nfile\r\n--p--\r\n";
        var plain = (MimeMultipart)ViewMimeBuilder.Build(MimeMailItem.Parse(B(Head + "hello" + Tail)), new LossReport());
        string guess = plain.Boundary;
        var view = (MimeMultipart)ViewMimeBuilder.Build(MimeMailItem.Parse(B(Head + "hello\r\n--" + guess + "\r\n\r\ninjected" + Tail)), new LossReport());
        AssertSound(view);
        Assert.Equal(2, view.Children.Count);

        var message = new MapiMessage();
        message.Properties.Add(Unicode(MapiPid.MessageClass, "IPM.Note"));
        message.Properties.Add(Unicode(MapiPid.Body, "hello\r\n--guess"));
        message.Properties.Add(Unicode(MapiPid.Html, "<p>\r\n--guess</p>"));
        foreach (OxcMailTnefExport tnef in new[] { OxcMailTnefExport.PureMime, OxcMailTnefExport.TnefMessage })
        {
            AssertSound(new MapiToMimeConverter(new OxcMailExportOptions { Tnef = tnef }).Convert(message).Value);
            MimeEntity guessed = new MapiToMimeConverter(new OxcMailExportOptions { Tnef = tnef, BoundaryFactory = () => "guess" }).Convert(message).Value;
            if (guessed is MimeMultipart)
            {
                Assert.Throws<MimeBoundaryCollisionException>(() => guessed.ToArray());
            }
        }
    }

    private static MapiProperty Unicode(ushort id, string value) => MapiProperty.CreateOwned(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(value));
}
