using System.Text;
using RecursiveAI.OneCrypto.OpenPgp;
using RecursiveAI.OneMail.Cryptography.OpenPgp;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Cryptography;

/// <summary>The 10 KiB limit on an Autocrypt header counts the name and the folding.</summary>
public class PgpAutocryptSizeTests
{
    private const string Address = "alice@example.org";

    private static readonly PgpCertificate Alice = PgpFixtures.Key(Address);

    /// <summary>A folded field of exactly <paramref name="size"/> octets with CRLF folds, not counting the line end.</summary>
    private static string Field(int size)
    {
        string key = Convert.ToBase64String(Alice.ToPublicCertificate().ExportPublic(false));
        string keydata = "keydata=" + string.Concat(key.Chunk(64).Select(static c => "\r\n " + new string(c)));
        string head = "Autocrypt: addr=" + Address + ";";
        int padding = size - head.Length - keydata.Length - 1;
        var pad = new StringBuilder();
        // Non-critical attributes, folded, fill the header to the wanted size.
        for (int i = 0; padding > 0; i++)
        {
            string name = "\r\n _" + i + "=";
            int take = padding > 120 ? 60 : padding - name.Length - 1;
            pad.Append(name).Append('x', take).Append(';');
            padding -= name.Length + take + 1;
        }

        string field = head + pad + " " + keydata;
        Assert.Equal(size, field.Length);
        return field;
    }

    [Theory]
    [InlineData(10_239, "\r\n", false)]
    [InlineData(10_240, "\r\n", false)]
    [InlineData(10_241, "\r\n", true)]
    [InlineData(10_240, "\n", false)]
    [InlineData(10_241, "\n", true)]
    public void AHeaderOverTenKibibytesIsInvalidAndLeavesTheSmallOne(int size, string lineEnd, bool tooLarge)
    {
        string message = ("From: " + Address + "\r\n" + Field(size) + "\r\nAutocrypt: addr=" + Address + "; keydata="
            + Convert.ToBase64String(Alice.ToPublicCertificate().ExportPublic(false)) + "\r\n\r\nHi\r\n").Replace("\r\n", lineEnd, StringComparison.Ordinal);
        MimeEntity entity = MimeEntity.Parse(Encoding.ASCII.GetBytes(message));

        PgpAutocryptInfo info = PgpAutocrypt.Read(entity);
        Assert.Equal(tooLarge ? AutocryptHeaderError.TooLarge : AutocryptHeaderError.None, info.Headers[0].Error);
        Assert.Same(tooLarge ? info.Headers[1] : null, info.Selected);

        // The peer state, which OneCrypto updates from what Describe hands it, agrees.
        AutocryptUpdate update = AutocryptPeer.Apply(null, PgpAutocrypt.Describe(entity, PgpFixtures.Now)!);
        Assert.Equal(tooLarge, update.Peer.PublicKey is not null);
    }
}
