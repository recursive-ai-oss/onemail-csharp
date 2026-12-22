using System.Buffers;
using System.Text;

namespace RecursiveAI.OneMail.Mime;

/// <summary>
/// Thrown when writing a tree would put a line starting with <c>--boundary</c> inside a multipart whose boundary cannot be
/// replaced (the caller chose it, or it belongs to an unchanged parsed multipart), which a reader would take as a delimiter
/// (RFC 2046 section 5.1.1). Also thrown if no replacement boundary that avoids the collision is found. Nothing has been
/// written. Choose another boundary, let the library generate one (pass null), or encode the content with base64.
/// </summary>
public sealed class MimeBoundaryCollisionException : InvalidOperationException
{
    internal MimeBoundaryCollisionException(string boundary)
        : base("The content holds a line that starts with the delimiter of the multipart boundary \"" + boundary + "\", and the boundary cannot be replaced.") =>
        Boundary = boundary;

    /// <summary>The boundary (without the leading dashes) that the content collides with.</summary>
    public string Boundary { get; }
}

public abstract partial class MimeEntity
{
    // RFC 2046 section 5.1.1: "the boundary delimiter must not appear inside any of the encapsulated parts". This runs before
    // writing, over the final state of the tree, because bodies and header fields can change after a part is added. Only bytes
    // the reader did not split with that same delimiter are looked at: parsed content is written back as it was.
    private void CheckBoundaries()
    {
        if (!_modified)
        {
            return;
        }

        var enclosing = new List<MimeMultipart>();
        var replace = new HashSet<MimeMultipart>();
        // A new boundary is random and avoids the ones around it, so one round of replacements settles a tree and a second is
        // rarely needed. The bound makes sure that writing ends whatever the boundaries are.
        for (int round = 0; ; round++)
        {
            CheckBoundaries(this, enclosing, replace);
            if (replace.Count == 0)
            {
                return;
            }

            foreach (MimeMultipart m in replace)
            {
                if (round == MaxReplacementRounds)
                {
                    throw new MimeBoundaryCollisionException(m.Boundary);
                }

                m.ReplaceBoundary();
            }

            replace.Clear();
        }
    }

    private const int MaxReplacementRounds = 4;

    private static void CheckBoundaries(MimeEntity entity, List<MimeMultipart> enclosing, HashSet<MimeMultipart> replace)
    {
        // An untouched entity that was read inside all of these multiparts has nothing new in it.
        if (!entity._modified && enclosing.TrueForAll(entity.WasReadInside))
        {
            return;
        }

        List<MimeMultipart> targets = [];
        foreach (MimeHeader h in entity.Headers)
        {
            entity.Targets(enclosing, h.SourceOffset >= 0, targets);
            foreach (MimeMultipart m in targets)
            {
                if (HasDelimiterLine(h.Raw.Span, m.DelimiterText, atStart: true))
                {
                    Collide(m, null, replace);
                }
            }
        }

        switch (entity)
        {
            case MimePart part:
                entity.CheckContent(part.Body, enclosing, replace);
                break;
            case MimeMessagePart { Message: { } message }:
                CheckBoundaries(message, enclosing, replace);
                break;
            case MimeMultipart multipart:
                // The delimiter lines of a nested multipart are content to the ones around it.
                byte[] lines = [.. multipart.DelimiterText, (byte)'-', (byte)'-'];
                entity.Targets(enclosing, !multipart.BoundaryReplaced, targets);
                foreach (MimeMultipart m in targets)
                {
                    if (lines.AsSpan().StartsWith(m.DelimiterText) && !multipart.IsChosenApartFrom(m))
                    {
                        Collide(m, multipart, replace);
                    }
                }

                enclosing.Add(multipart);
                entity.CheckContent(multipart.Preamble, enclosing, replace);
                foreach (MimeEntity child in multipart.Children)
                {
                    CheckBoundaries(child, enclosing, replace);
                }

                entity.CheckContent(multipart.Epilogue, enclosing, replace);
                enclosing.RemoveAt(enclosing.Count - 1);
                break;
        }
    }

    private bool WasReadInside(MimeMultipart multipart)
    {
        if (multipart.BoundaryReplaced)
        {
            return false;
        }

        for (MimeEntity? e = this; e is not null; e = e.ParsedParent)
        {
            if (e == multipart)
            {
                return true;
            }
        }

        return false;
    }

    // The multiparts whose delimiter a piece of this entity still has to be checked against.
    private void Targets(List<MimeMultipart> enclosing, bool parsed, List<MimeMultipart> targets)
    {
        targets.Clear();
        foreach (MimeMultipart m in enclosing)
        {
            if (!parsed || !WasReadInside(m))
            {
                targets.Add(m);
            }
        }
    }

    private static void Collide(MimeMultipart outer, MimeMultipart? inner, HashSet<MimeMultipart> replace)
    {
        // Of two colliding boundaries, change a new one in preference to one that came with the input.
        if (inner is { CanReplaceBoundary: true } && (!outer.CanReplaceBoundary || inner.Source is null))
        {
            replace.Add(inner);
        }
        else if (outer.CanReplaceBoundary)
        {
            replace.Add(outer);
        }
        else
        {
            throw new MimeBoundaryCollisionException(outer.Boundary);
        }
    }

    private void CheckContent(RawContent content, List<MimeMultipart> enclosing, HashSet<MimeMultipart> replace)
    {
        List<MimeMultipart> targets = [];
        Targets(enclosing, content.IsParsed, targets);
        if (targets.Count == 0 || content.Length == 0 || content.IsGeneratedBase64)
        {
            return;
        }

        if (content.TryGetMemory(out ReadOnlyMemory<byte> memory))
        {
            foreach (MimeMultipart m in targets)
            {
                if (HasDelimiterLine(memory.Span, m.DelimiterText, atStart: true))
                {
                    Collide(m, null, replace);
                }
            }

            return;
        }

        // Read in pieces, each starting with the end of the one before so that no line is cut apart. A match needs the byte
        // before it, so from the second piece on the first byte only serves as that.
        int keep = targets.Max(static m => m.DelimiterText.Length) + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(keep + (64 * 1024));
        try
        {
            using Stream s = content.Open();
            int held = 0;
            bool first = true;
            int read;
            while ((read = s.Read(buffer, held, buffer.Length - held)) > 0)
            {
                int length = held + read;
                foreach (MimeMultipart m in targets)
                {
                    if (HasDelimiterLine(buffer.AsSpan(0, length), m.DelimiterText, first))
                    {
                        Collide(m, null, replace);
                    }
                }

                held = Math.Min(keep, length);
                first &= held == length;
                buffer.AsSpan(length - held, held).CopyTo(buffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // A line starting with the delimiter, whatever follows: RFC 2046 section 5.1.1 lets readers match it as a prefix. A bare CR
    // ends a line for some readers, so it counts too.
    private static bool HasDelimiterLine(ReadOnlySpan<byte> data, ReadOnlySpan<byte> delimiter, bool atStart)
    {
        int from = 0;
        while (true)
        {
            int i = data[from..].IndexOf(delimiter);
            if (i < 0)
            {
                return false;
            }

            i += from;
            if (i == 0 ? atStart : data[i - 1] is (byte)'\n' or (byte)'\r')
            {
                return true;
            }

            from = i + 1;
        }
    }
}

public sealed partial class MimeMultipart
{
    private bool _fixedBoundary;
    private byte[]? _delimiterText;

    // A multipart that came with the input and is unchanged keeps its bytes: something may have signed them.
    internal bool CanReplaceBoundary => !_fixedBoundary && (Source is null || IsModified);

    internal bool BoundaryReplaced { get; private set; }

    // Two different boundaries the program chose for two multiparts it created may start alike ("part-1" and "part-10"):
    // delimiter lines are read innermost first, so they are written as given. This says nothing about content, which is still
    // checked against both, or about a boundary that came with a received message.
    internal bool IsChosenApartFrom(MimeMultipart outer) =>
        _fixedBoundary && outer._fixedBoundary && !DelimiterText.AsSpan().SequenceEqual(outer.DelimiterText);

    internal RawContent Preamble => _preamble;

    internal RawContent Epilogue => _epilogue;

    /// <summary><c>--boundary</c> as the reader matches it: without trailing white space, unless the boundary is nothing else.</summary>
    internal byte[] DelimiterText
    {
        get
        {
            if (_delimiterText is null)
            {
                ReadOnlySpan<byte> trimmed = _boundary.AsSpan().TrimEnd(" \t"u8);
                _delimiterText = [(byte)'-', (byte)'-', .. trimmed.IsEmpty ? _boundary : trimmed];
            }

            return _delimiterText;
        }
    }

    // A short received boundary such as "=" is a prefix of every boundary of the usual shape, so a replacement that would
    // start with the delimiter of an enclosing multipart is drawn again without the fixed prefix.
    private byte[] NewBoundaryInside()
    {
        byte[] candidate = NewBoundary();
        MimeMultipart? hit = null;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            byte[] line = [(byte)'-', (byte)'-', .. candidate];
            hit = null;
            for (MimeEntity? e = Parent; e is not null && hit is null; e = e.Parent)
            {
                if (e is MimeMultipart m && line.AsSpan().StartsWith(m.DelimiterText))
                {
                    hit = m;
                }
            }

            if (hit is null)
            {
                return candidate;
            }

            candidate = NewBoundary()[2..];
        }

        throw new MimeBoundaryCollisionException(hit!.Boundary);
    }

    internal void ReplaceBoundary()
    {
        byte[] old = DelimiterText;
        byte[] boundary = NewBoundaryInside();
        byte[] text = [(byte)'-', (byte)'-', .. boundary];
        for (int i = 0; i < _delimiters.Count; i++)
        {
            if (_delimiters[i] is { } d)
            {
                _delimiters[i] = Rename(d, old, text);
            }
        }

        if (_closeDelimiter is not null)
        {
            _closeDelimiter = Rename(_closeDelimiter, old, text);
        }

        string previous = Encoding.UTF8.GetString(old.AsSpan(2));
        _boundary = boundary;
        _delimiterText = text;
        BoundaryReplaced = true;
        WriteBoundaryParameter(previous, Encoding.ASCII.GetString(boundary));
        MarkModified();
    }

    private static byte[] Rename(byte[] delimiter, byte[] old, byte[] text)
    {
        var result = new List<byte>(delimiter.Length + text.Length);
        for (int i = 0; i < delimiter.Length;)
        {
            if ((i == 0 || delimiter[i - 1] == (byte)'\n') && delimiter.AsSpan(i).StartsWith(old))
            {
                result.AddRange(text);
                i += old.Length;

                // A closing delimiter of a boundary given with trailing blanks has them in front of its "--". The new
                // boundary has none.
                int blanks = i;
                while (blanks < delimiter.Length && delimiter[blanks] is (byte)' ' or (byte)'\t')
                {
                    blanks++;
                }

                if (delimiter.AsSpan(blanks).StartsWith("--"u8))
                {
                    i = blanks;
                }
            }
            else
            {
                result.Add(delimiter[i++]);
            }
        }

        return [.. result];
    }

    // Only the boundary's bytes change where they can be found as written; other spellings (RFC 2231, quoted pairs) rebuild the field.
    private void WriteBoundaryParameter(string previous, string boundary)
    {
        MimeHeader? header = Headers.GetFirst("Content-Type");
        if (header is null)
        {
            return;
        }

        ReadOnlySpan<byte> raw = header.Raw.Span;
        byte[] old = Encoding.UTF8.GetBytes(previous);
        for (int at = raw.Length - old.Length; at > 0 && old.Length > 0; at--)
        {
            if (raw[at..].StartsWith(old) && raw[at - 1] is (byte)'"' or (byte)'=')
            {
                string replacement = raw[at - 1] == (byte)'"' ? boundary : "\"" + boundary + "\"";
                header.Splice(at, old.Length, Encoding.ASCII.GetBytes(replacement));
                if (GetContentTypeParameter("boundary") == boundary)
                {
                    return;
                }

                break;
            }
        }

        var rebuilt = new StringBuilder(MediaType);
        foreach (Text.DecodedParameter p in GetContentTypeParameters())
        {
            // The names and values are the sender's: one that cannot be written is left out or cleaned, so that the edit can be written.
            if (!p.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase) && FieldSyntax.IsToken(p.Name) && !p.Name.Contains('*', StringComparison.Ordinal))
            {
                string value = p.Value.Replace('\r', ' ').Replace('\n', ' ').Replace("\0", string.Empty, StringComparison.Ordinal);
                rebuilt.Append(MimeHeaderValue.Parameter(p.Name, value));
            }
        }

        Headers.Set("Content-Type", rebuilt.Append("; boundary=\"").Append(boundary).Append('"').ToString());
    }
}
