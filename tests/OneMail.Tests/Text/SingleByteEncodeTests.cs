using RecursiveAI.OneMail.Text;

namespace RecursiveAI.OneMail.Tests.Text;

/// <summary>Every listed single-byte charset that decodes also encodes.</summary>
public class SingleByteEncodeTests
{
    [Theory]
    [InlineData(28600)]
    [InlineData(28604)]
    [InlineData(28606)]
    public void WhatDecodesEncodesBack(int codePage)
    {
        MailEncoding encoding = MailEncoding.ForCodePage(codePage)!;
        byte[] all = [.. Enumerable.Range(0, 256).Select(i => (byte)i)];
        Assert.Equal(all, encoding.GetBytes(encoding.GetString(all)));

        List<TextIssue> issues = [];
        Assert.Equal("a?"u8.ToArray(), encoding.GetBytes("a\u4E00", issues));
        Assert.Equal(TextIssueKind.Unencodable, Assert.Single(issues).Kind);
    }
}
