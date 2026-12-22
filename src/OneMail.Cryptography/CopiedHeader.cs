using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Cryptography;

/// <summary>
/// Header values taken from a received message and written into a new one. Reading keeps whatever the message held (an encoded word
/// can even decode to a line break), but a new header never has a line break or a NUL.
/// </summary>
internal static class CopiedHeader
{
    public static string Value(MimeHeader header) => Clean(header.Value);

    public static string Clean(string value) => value.AsSpan().ContainsAny('\r', '\n', '\0')
        ? value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Replace("\0", string.Empty, StringComparison.Ordinal)
        : value;
}
