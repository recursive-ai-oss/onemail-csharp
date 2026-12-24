using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>Which attachments an HTML body names, found in one pass over the body.</summary>
public class ContentIdReferenceTests
{
    [Fact]
    public void TheSameIdentifiersAreFoundAsBySearchingForEachOne()
    {
        string[] ids = ["a", "ab", "abc", "ABD", "b", "img@x", "img@xy", "cid:a", "zz", "\u00e9t\u00e9"];
        string[] bodies = ["", "cid:abcd", "CID:AbD cid:img@x", "x cid:cid:a", "cid:img@xz cid:\u00c9T\u00c9", "cid:", "cid:zcid:b"];
        foreach (string body in bodies)
        {
            var expected = ids.Where(id => body.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal);
            Assert.Equal(expected, ContentIdReferences.Find(body, ids).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void WorkDoesNotGrowWithAttachmentsTimesReferences()
    {
        var ids = Enumerable.Range(0, 10_000).Select(i => "c" + i).ToList();
        string body = string.Concat(Enumerable.Repeat("cid:c", 10_000));
        Assert.Empty(ContentIdReferences.Find(body, ids, out long steps));
        Assert.True(steps <= 10_000 * 40, steps.ToString());
    }

    [Fact]
    public void AReplyKeepsInlineOnlyWhatItsBodyNames()
    {
        var eml = new StringBuilder("From: a@example.test\r\nSubject: s\r\nContent-Type: multipart/related; boundary=b\r\n\r\n--b\r\nContent-Type: text/html\r\n\r\n<img src=\"CID:Pic@x\">\r\n");
        foreach (string id in new[] { "pic@x", "other@x" })
        {
            eml.Append("--b\r\nContent-Type: image/png\r\nContent-ID: <").Append(id).Append(">\r\n\r\nx\r\n");
        }

        ComposedMessage reply = Mail.Parse(Encoding.ASCII.GetBytes(eml.Append("--b--\r\n").ToString())).CreateReply();
        var parts = MimeMailItem.Parse(reply.Message.ToArray()).Attachments;
        Assert.Equal(["pic@x"], parts.Select(a => a.ContentId));
    }
}
