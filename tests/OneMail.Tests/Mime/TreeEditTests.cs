using System.Text;
using RecursiveAI.OneMail.Mime;
using static RecursiveAI.OneMail.Tests.Mime.T;

namespace RecursiveAI.OneMail.Tests.Mime;

/// <summary>
/// Every way of changing a parsed tree, at every position: the written message must read back as the tree that was written,
/// and everything that was not touched must keep its bytes. RFC 2046 section 5.1.1 gives the line end in front of a delimiter
/// line to the delimiter, so what an edit puts next to a delimiter decides which line ends have to be added.
/// </summary>
public class TreeEditTests
{
    private static readonly string[] Base =
    [
        "Subject: Outer", "Content-Type: multipart/mixed; boundary=o", "", "preamble",
        "--o", "Content-Type: text/plain", "", "first",
        "--o", "Content-Type: multipart/alternative; boundary=a", "",
        "--a", "Content-Type: text/plain", "", "plain",
        "--a", "Content-Type: multipart/related; boundary=r", "",
        "--r", "Content-Type: text/html", "", "<p>x</p>",
        "--r--",
        "--a--",
        "--o", "Content-Type: message/rfc822", "",
        "Subject: Inner", "Content-Type: multipart/mixed; boundary=i", "",
        "--i", "Content-Type: text/plain", "", "inner one",
        "--i", "", "inner two",
        "--i--",
        "--o", "Content-Type: message/rfc822", "",
        "Subject: Small", "", "small body",
        "--o", "Content-Type: text/plain", "", "last",
        "--o--", "epilogue",
    ];

    public static TheoryData<string> LineEnds => ["crlf", "lf", "mixed", "crlf-cut", "lf-cut"];

    private static byte[] Document(string style)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Base.Length; i++)
        {
            sb.Append(Base[i]).Append(style.StartsWith("crlf", StringComparison.Ordinal) || (style == "mixed" && i % 3 != 0) ? "\r\n" : "\n");
        }

        string text = sb.ToString();

        // Cut off after the last part's body: no close delimiter and no final line end.
        return B(style.EndsWith("-cut", StringComparison.Ordinal) ? text[..(text.LastIndexOf("last", StringComparison.Ordinal) + 4)] : text);
    }

    // What a reader of the tree sees: fields, structure and body bytes.
    internal static string Shape(MimeEntity? e)
    {
        if (e is null)
        {
            return "none";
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

    internal static IEnumerable<MimeEntity> All(MimeEntity e)
    {
        yield return e;
        IEnumerable<MimeEntity> children = e switch
        {
            MimeMultipart m => m.Children,
            MimeMessagePart { Message: { } inner } => [inner],
            _ => [],
        };
        foreach (MimeEntity c in children)
        {
            foreach (MimeEntity d in All(c))
            {
                yield return d;
            }
        }
    }

    private static MimePart Leaf(string content)
    {
        var p = new MimePart("text/x-new");
        p.SetRawContent(B(content));
        return p;
    }

    private static readonly Func<MimeEntity>[] NewEntities =
    [
        () => Leaf("new"),
        () => Leaf("ends with a line end\r\n"),
        () => Leaf("ends with a bare LF\n"),
        () => Leaf("ends with a CR\r"),
        () => Leaf(""),
        () => new MimePart(),
        () =>
        {
            var m = new MimeMultipart("parallel", "n");
            m.Add(Leaf("nested new"));
            return m;
        },
        () => new MimeMultipart("parallel", "n"),
        () => new MimeMessagePart { Message = Leaf("new message") },
        () => new MimeMessagePart(),
        () => MimeEntity.Parse(B("Content-Type: text/x-parsed\r\n\r\nparsed elsewhere")),
        () => MimeEntity.Parse(B("Content-Type: text/x-header-only")),
        () => MimeEntity.Parse(B("Content-Type: multipart/mixed; boundary=p\n\n--p\n\nunclosed")),
    ];

    // Each edit is a name and an action on a freshly parsed tree; entities are addressed by their position in document order.
    private static IEnumerable<(string Name, Action<MimeEntity> Apply)> Edits(MimeEntity probe)
    {
        List<MimeEntity> all = [.. All(probe)];
        for (int i = 0; i < all.Count; i++)
        {
            int at = i;
            T At<T>(MimeEntity root) where T : MimeEntity => (T)All(root).ElementAt(at);
            switch (all[i])
            {
                case MimeMultipart m:
                    for (int c = 0; c <= m.Children.Count; c++)
                    {
                        int child = c;
                        for (int n = 0; n < NewEntities.Length; n++)
                        {
                            int kind = n;
                            yield return ($"insert {at}/{child} kind {kind}", r => At<MimeMultipart>(r).Insert(child, NewEntities[kind]()));
                            if (child < m.Children.Count)
                            {
                                yield return ($"replace {at}/{child} kind {kind}", r =>
                                {
                                    At<MimeMultipart>(r).RemoveAt(child);
                                    At<MimeMultipart>(r).Insert(child, NewEntities[kind]());
                                });
                            }
                        }

                        if (child < m.Children.Count)
                        {
                            yield return ($"remove {at}/{child}", r => At<MimeMultipart>(r).RemoveAt(child));
                            for (int to = 0; to < m.Children.Count; to++)
                            {
                                int target = to;
                                yield return ($"move {at}/{child} to {target}", r =>
                                {
                                    var multipart = At<MimeMultipart>(r);
                                    MimeEntity moved = multipart.Children[child];
                                    multipart.RemoveAt(child);
                                    multipart.Insert(target, moved);
                                });
                            }
                        }
                    }

                    yield return ($"remove all {at}", r =>
                    {
                        var multipart = At<MimeMultipart>(r);
                        while (multipart.Children.Count > 0)
                        {
                            multipart.RemoveAt(multipart.Children.Count - 1);
                        }
                    });
                    foreach (string text in new[] { "", "set", "set\r\n", "set\r" })
                    {
                        yield return ($"preamble {at} {text.Length}", r => At<MimeMultipart>(r).SetPreamble(B(text)));
                        yield return ($"epilogue {at} {text.Length}", r => At<MimeMultipart>(r).SetEpilogue(B(text)));
                    }

                    break;
                case MimeMessagePart:
                    for (int n = 0; n < NewEntities.Length; n++)
                    {
                        int kind = n;
                        yield return ($"set message {at} kind {kind}", r => At<MimeMessagePart>(r).Message = NewEntities[kind]());
                    }

                    yield return ($"clear message {at}", r => At<MimeMessagePart>(r).Message = null);
                    break;
                case MimePart:
                    foreach (string text in new[] { "", "body", "body\r\n", "body\n", "body\r" })
                    {
                        yield return ($"body {at} {Convert.ToHexString(B(text))}", r => At<MimePart>(r).SetRawContent(B(text)));
                    }

                    break;
            }

            yield return ($"header {at}", r => All(r).ElementAt(at).Headers.Add("X-Added", "yes"));
        }
    }

    [Theory]
    [MemberData(nameof(MimeReaderTests.Samples), MemberType = typeof(MimeReaderTests))]
    public void ReassemblingEveryEntityChangesNothing(string text)
    {
        MimeEntity root = MimeEntity.Parse(B(text));
        foreach (MimeEntity e in All(root).ToList())
        {
            e.MarkModified();
        }

        Assert.Equal(B(text), root.ToArray());
    }

    [Theory]
    [MemberData(nameof(LineEnds))]
    public void EveryEditReadsBackAsWritten(string style)
    {
        byte[] data = Document(style);
        var failures = new List<string>();
        int count = 0;
        foreach ((string name, Action<MimeEntity> apply) in Edits(MimeEntity.Parse(data)))
        {
            MimeEntity root = MimeEntity.Parse(data);
            List<MimeEntity> before = [.. All(root)];
            apply(root);
            count++;
            byte[] written = root.ToArray();
            string expected = Shape(root);
            string actual = Shape(MimeEntity.Parse(written));

            // An empty message/rfc822 part has no message to read back; a reader sees an empty one.
            expected = expected.Replace("Content-Type=message/rfc822;none}", "Content-Type=message/rfc822;leaf{}}", StringComparison.Ordinal);
            if (expected != actual)
            {
                failures.Add(name + ": " + expected + " != " + actual);
            }

            string output = Encoding.Latin1.GetString(written);
            foreach (MimeEntity untouched in All(root).Where(e => !e.IsModified && before.Contains(e)))
            {
                if (!output.Contains(Encoding.Latin1.GetString(untouched.ToArray()), StringComparison.Ordinal))
                {
                    failures.Add(name + ": lost bytes of an untouched entity");
                }
            }
        }

        Assert.True(count > 400, "edits: " + count);
        Assert.True(failures.Count == 0, failures.Count + " of " + count + " failed:\n" + string.Join('\n', failures.Take(12)));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void ReplacingAnAttachedMessageChangesOnlyIt(string nl)
    {
        string Lines(params string[] lines) => string.Join(nl, lines);
        var root = (MimeMultipart)MimeEntity.Parse(B(Lines("Content-Type: multipart/mixed; boundary=o", "", "--o", "Content-Type: message/rfc822", "",
            "Content-Type: multipart/mixed; boundary=i", "", "--i", "", "old", "--i--", "--o--", "")));
        var replacement = new MimePart("text/plain");
        replacement.SetRawContent(B("new inner"));
        ((MimeMessagePart)root.Children[0]).Message = replacement;
        Assert.Equal(
            Lines("Content-Type: multipart/mixed; boundary=o", "", "--o", "Content-Type: message/rfc822", "", "Content-Type: text/plain") + "\r\n\r\nnew inner" + nl + "--o--" + nl,
            Encoding.Latin1.GetString(root.ToArray()));
    }

    [Theory]
    [InlineData("Content-Type: text/plain")]
    [InlineData("Content-Type: text/plain\r\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=b")]
    [InlineData("Content-Type: message/rfc822")]
    public void ContentAddedToAMessageCutOffInItsHeadersStaysABody(string input)
    {
        MimeEntity root = MimeEntity.Parse(B(input));
        switch (root)
        {
            case MimePart p:
                p.SetRawContent(B(" indented: not a field"));
                break;
            case MimeMultipart m:
                m.Add(Leaf("x"));
                break;
            case MimeMessagePart m:
                m.Message = Leaf("x");
                break;
        }

        Assert.Equal(Shape(root), Shape(MimeEntity.Parse(root.ToArray())));
    }
}
