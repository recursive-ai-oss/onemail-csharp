using System.Text;
using RecursiveAI.OneMail.Bodies;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Rtf;
using RecursiveAI.OneMail.Sources;
using RecursiveAI.OneMail.Stores.Mbox;
using RecursiveAI.OneMail.Tests.Msg;

namespace RecursiveAI.OneMail.Tests;

/// <summary>A limit a caller sets holds, and what it drops is reported.</summary>
public class OutputLimitTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(27)]
    public void HtmlToTextStaysWithinItsLimit(int max)
    {
        BodyConversion r = HtmlToText.Convert("<p>aaaa bbbb cccc</p><p>dddd \U0001F600 eeee</p>", new HtmlToTextOptions { MaxOutputChars = max });
        Assert.True(r.Text.Length <= max);
        Assert.False(r.Text.Length > 0 && char.IsHighSurrogate(r.Text[^1]));
        Assert.Contains(r.Issues, i => i.Kind == BodyIssueKind.OutputTruncated);
    }

    [Theory]
    [InlineData("&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&&END")]
    [InlineData("see http://example.org/a/very/long/path/that/does/not/fit/in/the/limit/at/all/because/it/is/long END")]
    public void TextToHtmlCutsWithinALine(string line)
    {
        BodyConversion r = TextToHtml.Convert(line, new TextToHtmlOptions { MaxOutputChars = 60, FullDocument = false });
        Assert.True(r.Text.Length <= 60 + "</p>\n".Length, r.Text);
        Assert.DoesNotContain("END", r.Text, StringComparison.Ordinal);
        Assert.EndsWith("</p>\n", r.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("&am</", r.Text, StringComparison.Ordinal);
        Assert.Single(r.Issues, i => i.Kind == BodyIssueKind.OutputTruncated);
    }

    [Fact]
    public void TextToHtmlWithinItsLimitReportsNothing()
    {
        BodyConversion r = TextToHtml.Convert("abc\n\n", new TextToHtmlOptions { MaxOutputChars = 6, FullDocument = false });
        Assert.Equal("<p>abc</p>\n", r.Text);
        Assert.Empty(r.Issues);
    }

    [Theory]
    [InlineData(@"start\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par more\par theEnd\par")]
    [InlineData(@"start aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa theEnd\par")]
    [InlineData(@"start\trowd\cellx1000\cellx2000 aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\cell bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\cell\row\pard theEnd\par")]
    public void RtfOutputsStayWithinTheirLimit(string body)
    {
        RtfHtmlResult r = RtfHtmlConverter.Convert(Encoding.Latin1.GetBytes(@"{\rtf1\ansi " + body + "}"), new RtfHtmlOptions { MaxOutputChars = 100 });
        Assert.True(r.Text.Length <= 100, r.Text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(r.Text.EndsWith('\r'));
        Assert.DoesNotContain("theEnd", r.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("theEnd", r.Text, StringComparison.Ordinal);
        Assert.EndsWith("</div>\n", r.Html, StringComparison.Ordinal);
        Assert.True(r.Html.Length <= 160, r.Html);
        Assert.Contains(r.Defects, d => d.Kind == RtfDefectKind.ContentLimitExceeded);
    }

    [Fact]
    public void MsgFixedMultiValueIsCappedAndReported()
    {
        var m = new MapiMessage();
        m.Properties.Set(MapiProperty.CreateMulti(new MapiTag(0x1234_1003), [[1, 0, 0, 0], [2, 0, 0, 0], [3, 0, 0, 0]]));
        byte[] file = MsgWriter.ToArray(m);

        using MsgFile f = MsgTestHelpers.Open(file, new MsgReaderOptions { MaxMultiValueCount = 2 });
        Assert.Equal(2, f.Message.Properties.Get(0x1234, MapiType.MultipleInteger32)!.ValueCount);
        Assert.Contains(f.Message.Defects, d => d.Kind == MapiDefectKind.LimitReached);
    }

    [Fact]
    public void MboxHeaderLimitBelowAKilobyteHolds()
    {
        byte[] data = Encoding.ASCII.GetBytes("From a@b Thu Jan  1 00:00:00 2026\nX-Pad: " + new string('p', 100) + "\nContent-Length: 5\n\nbody\n\n");
        using var source = new MemorySource(data);
        using var r = new MboxReader(source, new MboxReaderOptions { MaxHeaderBytes = 64 });
        Assert.True(r.Read());
        Assert.False(r.Current.EndedByContentLength);
    }

    [Fact]
    public void DefectsOfDeeplyNestedMessagesDoNotExhaustTheStack()
    {
        var root = new MapiMessage();
        MapiMessage m = root;
        for (int i = 0; i < 20_000; i++)
        {
            var a = new MapiAttachment(m);
            var inner = new MapiMessage();
            a.SetEmbeddedMessage(inner);
            m.AddAttachment(a);
            m = inner;
        }

        Assert.Empty(new MapiMailItem(root, default).Defects);
    }
}
