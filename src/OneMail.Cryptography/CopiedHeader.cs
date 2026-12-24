using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Cryptography;

/// <summary>
/// Header values taken from a received message and written into a new one. Reading keeps whatever the message held (an encoded word
/// can even decode to a line break), but a new header never has a line break or a NUL.
/// </summary>
internal static class CopiedHeader
{
    public static string Value(MimeHeader header) => Clean(header.Value);

    // Adds a copy of a received field. A field that the writer refuses (a word too long for any line) is carried as its own bytes.
    public static void AddCopy(MimeHeaderList to, MimeHeader header)
    {
        try
        {
            to.Add(header.Name, Value(header));
        }
        catch (ArgumentException)
        {
            ReadOnlySpan<byte> raw = header.Raw.Span;
            byte[] block = raw.EndsWith("\n"u8) ? [.. raw, .. "\r\n"u8] : [.. raw, .. "\r\n\r\n"u8];
            MimeHeaderList parsed = MimeEntity.Parse(block).Headers;
            if (parsed.Count > 0 && parsed[0] is { } copy)
            {
                parsed.Remove(copy);
                to.Add(copy);
            }
        }
    }

    public static string Clean(string value) => value.AsSpan().ContainsAny('\r', '\n', '\0')
        ? value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Replace("\0", string.Empty, StringComparison.Ordinal)
        : value;
}
