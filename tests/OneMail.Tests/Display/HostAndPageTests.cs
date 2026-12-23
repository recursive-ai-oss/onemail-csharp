using System.Text;
using RecursiveAI.OneHtml;
using RecursiveAI.OneHtml.Dom;
using RecursiveAI.OneMail.Display;

namespace RecursiveAI.OneMail.Tests.Display;

/// <summary>What a message's markup and style can reach beyond its own box: a host element and the page's fonts.</summary>
public class HostAndPageTests
{
    private static CancellationToken T => TestContext.Current.CancellationToken;

    private static IMailItem Msg(string headersAndBody) => Mail.Parse(Encoding.UTF8.GetBytes(headersAndBody.Replace("\n", "\r\n", StringComparison.Ordinal)));

    [Fact]
    public void ContentStaysInTheBoxWhenTheHostIsARubyElement()
    {
        string html = HtmlSanitizer.Sanitize("<dt><div><li><rp></rp><dd></dd></li></div></dt><div title=last>x</div>").Html;
        Document doc = Document.Parse("<!DOCTYPE html><body><ruby>" + html + "</ruby>", cancellationToken: T);
        Node last = doc.Root.Descendants.First(n => n.IsElement && n.GetAttribute("title") == "last");
        Node p = last.Parent;
        while (p.IsElement && p.GetAttribute("class") != "omx-box")
        {
            p = p.Parent;
        }

        Assert.True(p.IsElement, "outside omx-box");
    }

    [Fact]
    public void AMessageCannotRenameAnInstalledFontForThePage()
    {
        string html = HtmlSanitizer.Sanitize("<style>@font-face{font-family:Arial;src:local(\"DejaVu Serif\")}</style>x").Html;
        Assert.DoesNotContain("font-family:\"Arial\"", html.Replace("font-family:Arial", "font-family:\"Arial\"", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void APartReferencedManyTimesIsNotReadEachTime()
    {
        string part = Convert.ToBase64String(new byte[1_000_000], Base64FormattingOptions.InsertLineBreaks);
        IMailItem item = Msg("MIME-Version: 1.0\nContent-Type: multipart/related; boundary=r\n\n--r\nContent-Type: text/html\n\n"
            + string.Concat(Enumerable.Repeat("<img src=cid:a>", 200))
            + "\n--r\nContent-Type: image/png\nContent-ID: <a>\nContent-Transfer-Encoding: base64\n\n" + part.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n--r--\n");
        long before = GC.GetAllocatedBytesForCurrentThread();
        item.ToDisplayHtml();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000_000);
    }

    private static IMailItem Referencing(int times, byte[] part)
    {
        string encoded = Convert.ToBase64String(part, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n", StringComparison.Ordinal);
        return Msg("MIME-Version: 1.0\nContent-Type: multipart/related; boundary=r\n\n--r\nContent-Type: text/html\n\n"
            + string.Concat(Enumerable.Repeat("<img src=cid:a>", times))
            + "\n--r\nContent-Type: image/png\nContent-ID: <a>\nContent-Transfer-Encoding: base64\n\n" + encoded + "\n--r--\n");
    }

    private static byte[] Image(int length)
    {
        byte[] data = new byte[length];
        byte[] signature = [0x89, (byte)'P', (byte)'N', (byte)'G'];
        signature.CopyTo(data, 0);
        return data;
    }

    [Fact]
    public void EveryReferenceStillCountsAgainstTheInlineTotal()
    {
        DisplayResult d = Referencing(5, Image(1000)).ToDisplayHtml(new DisplayOptions { MaxInlineTotalBytes = 3500, IncludeAttachmentList = false });
        Assert.Equal(3, d.ResolvedAttachments.Count);
        Assert.Equal(2, d.UnresolvedReferences.Count);
    }

    [Fact]
    public void TheAttachmentUrlCallbackIsAskedOncePerPart()
    {
        int calls = 0;
        var options = new DisplayOptions { ReferenceForm = ContentReferenceForm.Callback, AttachmentUrl = _ => { calls++; return null; } };
        DisplayResult d = Referencing(50, Image(100)).ToDisplayHtml(options);
        Assert.Equal(1, calls);
        Assert.Equal(50, d.UnresolvedReferences.Count);
    }
}
