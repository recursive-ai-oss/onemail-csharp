using System.Text;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Transfer;

namespace RecursiveAI.OneMail.Fuzz;

/// <summary>
/// Builds and edits trees as the input directs; every written message must read back as the tree that was written, unless the
/// writer refuses it because a boundary the target chose collides with the content.
/// </summary>
internal ref struct MimeEditTarget
{
    private static readonly string[] Boundaries = ["b", "bb", "b--", "c d"];

    private static readonly string[] Pieces = ["x", "\r\n", "\n", "\r", "--", "--b", "--bb", "--b--", "--c d", " ", "\t", "A: b", "--=_", "="];

    private ReadOnlySpan<byte> _script;
    private int _entities;

    public static void Run(ReadOnlySpan<byte> data)
    {
        // Re-serialising every entity of any input, however malformed, from its pieces changes nothing.
        MimeEntity whole = MimeEntity.Parse(data.ToArray());
        foreach (MimeEntity e in All(whole).ToList())
        {
            e.MarkModified();
        }

        if (!whole.ToArray().AsSpan().SequenceEqual(data))
        {
            throw new InvalidOperationException("a tree marked modified but not edited wrote different bytes");
        }

        var t = new MimeEditTarget { _script = data };
        MimeEntity root = t.Next(2) == 0 ? t.Build(0) : Clean(data);
        for (int round = 0; round < 3; round++)
        {
            for (int edits = t.Next(5); edits > 0; edits--)
            {
                t.Edit(root);
            }

            byte[] written;
            try
            {
                written = root.ToArray();
            }
            catch (MimeBoundaryCollisionException)
            {
                return;
            }

            MimeEntity back = MimeEntity.Parse(written);
            string expected = Shape(root);
            string actual = Shape(back);
            if (expected != actual)
            {
                throw new InvalidOperationException("written tree reads back differently: " + expected + " != " + actual + " from " + Convert.ToHexString(written));
            }

            root = back;
        }
    }

    // A tree parsed from the input itself, when it reads without any defect; otherwise a built one.
    private static MimeEntity Clean(ReadOnlySpan<byte> data)
    {
        MimeEntity parsed = MimeEntity.Parse(data.ToArray());
        if (!parsed.EnumerateDefects().Any() && All(parsed).All(static e => e.Headers.Count < 20))
        {
            return parsed;
        }

        var t = new MimeEditTarget { _script = data };
        return t.Build(0);
    }

    private int Next(int below)
    {
        if (_script.IsEmpty)
        {
            return 0;
        }

        int v = _script[0];
        _script = _script[1..];
        return v % below;
    }

    private byte[] Content()
    {
        var s = new StringBuilder();
        for (int n = Next(8); n > 0; n--)
        {
            s.Append(Pieces[Next(Pieces.Length)]);
        }

        return Encoding.Latin1.GetBytes(s.ToString());
    }

    private MimeEntity Build(int depth)
    {
        _entities++;
        switch (depth >= 4 || _entities > 24 ? 0 : Next(4))
        {
            case 1:
            {
                var m = new MimeMultipart("mixed", Next(2) == 0 ? null : Boundaries[Next(Boundaries.Length)]);
                for (int n = Next(4); n > 0; n--)
                {
                    m.Add(Build(depth + 1));
                }

                return m;
            }

            case 2:
                return new MimeMessagePart { Message = Build(depth + 1) };
            default:
            {
                var p = new MimePart(Next(3) == 0 ? null : "text/plain");
                SetBody(p);
                return p;
            }
        }
    }

    private void SetBody(MimePart p)
    {
        switch (Next(3))
        {
            case 0:
                p.SetRawContent(Content());
                break;
            case 1:
                p.SetDecodedContent(Content(), (ContentTransferEncoding)Next(5));
                break;
            default:
                p.SetDecodedContentBorrowed(Content(), (ContentTransferEncoding)Next(5));
                break;
        }
    }

    private void Edit(MimeEntity root)
    {
        List<MimeEntity> all = [.. All(root)];
        MimeEntity target = all[Next(all.Count)];
        if (all.Count > 40)
        {
            return;
        }

        switch (target)
        {
            case MimeMultipart m:
                switch (Next(5))
                {
                    case 0:
                        m.Insert(Next(m.Children.Count + 1), Build(2));
                        break;
                    case 1 when m.Children.Count > 0:
                        m.RemoveAt(Next(m.Children.Count));
                        break;
                    case 2 when m.Children.Count > 0:
                    {
                        int from = Next(m.Children.Count);
                        MimeEntity moved = m.Children[from];
                        m.RemoveAt(from);
                        m.Insert(Next(m.Children.Count + 1), moved);
                        break;
                    }

                    case 3:
                        m.SetPreamble(Content());
                        break;
                    default:
                        m.SetEpilogue(Content());
                        break;
                }

                break;
            case MimeMessagePart mp:
                mp.Message = Build(2);
                break;
            case MimePart p:
                if (Next(4) == 0)
                {
                    p.Headers.Add(Next(2) == 0 ? "--b" : "X-Added", "v");
                }
                else
                {
                    SetBody(p);
                }

                break;
        }
    }

    private static IEnumerable<MimeEntity> All(MimeEntity e)
    {
        yield return e;
        foreach (MimeEntity c in e.ChildEntities())
        {
            foreach (MimeEntity d in All(c))
            {
                yield return d;
            }
        }
    }

    private static string Shape(MimeEntity? e)
    {
        if (e is null)
        {
            return "leaf{}";
        }

        string headers = string.Concat(e.Headers.Select(h => h.Name + "=" + h.Value + ";"));
        return e switch
        {
            MimePart p => "leaf{" + headers + Convert.ToHexString(p.GetDecodedContent()) + "}",
            MimeMessagePart m => "message{" + headers + Shape(m.Message) + "}",
            MimeMultipart m => "multi{" + headers + Convert.ToHexString(m.GetPreamble()) + "|" + string.Concat(m.Children.Select(Shape))
                + "|" + Convert.ToHexString(m.GetEpilogue()) + "}",
            _ => throw new InvalidOperationException(),
        };
    }
}
