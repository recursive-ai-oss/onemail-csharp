using System.Text;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>A header line holding an encoded word is at most 76 characters (RFC 2047 section 2).</summary>
public class EncodedLineLengthTests
{
    [Theory]
    [InlineData("Subject")]
    [InlineData("X-A-Rather-Long-Field-Name")]
    public void EveryLineWithAnEncodedWordFits(string name)
    {
        foreach (string value in new[] { new string('\u00e9', 200), "plain words and then " + new string('\u65e5', 60) + " and more plain words " + new string('x', 40) })
        {
            var header = new MimeHeader(name, value);
            string raw = Encoding.ASCII.GetString(header.Raw.Span);

            Assert.All(raw.Split("\r\n").Where(l => l.Contains("=?", StringComparison.Ordinal)), l => Assert.True(l.Length <= 76, l));
            Assert.Equal(value, MimeEntity.Parse(Encoding.ASCII.GetBytes(raw + "\r\n")).Headers[0].Value);
        }
    }
}
