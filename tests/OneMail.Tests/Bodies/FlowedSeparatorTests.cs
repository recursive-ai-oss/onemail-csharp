using RecursiveAI.OneMail.Bodies;
using RecursiveAI.OneMail.Composition;

namespace RecursiveAI.OneMail.Tests.Bodies;

/// <summary>The signature separator ends a flowed paragraph, and quoting keeps a flowed line's text as it was.</summary>
public class FlowedSeparatorTests
{
    [Theory]
    [InlineData(false, "flowed ")]
    [InlineData(true, "flowed")]
    public void TheSeparatorEndsTheParagraphBeforeIt(bool delSp, string first) =>
        Assert.Equal([new FlowedParagraph(0, first), new FlowedParagraph(0, "-- "), new FlowedParagraph(0, "sig")], FormatFlowed.Parse("flowed \n-- \nsig\n", delSp));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuotingAFlowedBodyDoesNotAddSpaces(bool forward)
    {
        var item = RecursiveAI.OneMail.MimeMailItem.Parse("From: a@example.org\r\nTo: b@example.org\r\nContent-Type: text/plain; format=flowed\r\n\r\nfixed\r\n Fixed line.\r\n>> older \r\n>> words\r\n"u8.ToArray());
        var options = new CompositionOptions { From = new MailAddress(null, "b@example.org") };
        var made = forward ? item.CreateForward(options) : item.CreateReply(options);
        string text = RecursiveAI.OneMail.MimeMailItem.Parse(made.Message.ToArray()).TextBody!.ReadText();
        List<FlowedParagraph> lines = [.. FormatFlowed.Parse(text)];

        int depth = forward ? 0 : 1;
        Assert.Contains(new FlowedParagraph(depth, "Fixed line."), lines);
        Assert.Contains(new FlowedParagraph(depth + 2, "older words"), lines);
    }
}
