# Rendering a message to PDF and PNG

`RecursiveAI.OneMail.Render` (package `RecursiveAI.OneMail.Render`) turns any item of the shared view into a tagged PDF or into PNG pages with
[OneRender](https://github.com/recursive-ai-oss/onerender-csharp): no browser, no network, no native code. It is native-platform only (not browser WebAssembly).

```csharp
IMailItem message = Mail.Parse(File.ReadAllBytes("message.eml"));
await message.ToPdfAsync(File.Create("message.pdf"));                       // one tagged PDF
await message.ToPngAsync(page => File.Create($"message-{page}.png"));       // one PNG per page
```

Both are extension methods over `MessageRenderer`; they add nothing of their own. Streams are written sequentially and left open.

## What is laid out

The input is `item.ToDisplayHtml(...)` (see [`display-html.md`](display-html.md)): the optional status banner and header block, the calendar card hook, the
sanitised HTML body or the plain-text body, and the optional attachment list, with `cid:` and `Content-Location` images already turned into `data:` URIs from the
message's own parts.

That output is laid out as up to three separate documents: what comes before the message body, the body, and the attachment list after it
(`DisplayResult.BodyRange` marks the boundary). Each has the same base font (`sans-serif`, 14 px), its `<title>` is the subject and its `lang` is
`RenderOptions.Language`.

- Each document starts where the one before it ended: on the same page at that height (PDF: an `@page :first` top margin; PNG: top padding), or on a new page
  when less than 60 px are left. Margins collapse across the boundaries as they would in one document.
- Each is drawn clipped to its own band of the page. Nothing in the body's markup or style sheets (negative margins and offsets, shadows, outlines, huge type,
  floats, style rules) can paint over, move or cover the header, the card or the list, or draw beside them. A link's clickable area is clipped with it.
- Content of the body that is pulled above the start of its band (more than the usual margin below the header) is not shown.
- In the body's document `.omx-box{position:static; overflow:visible; contain:none; isolation:auto}`: the display layer's clip is not
  needed here, and a clipped block is cut at the first page break.
- **The rule beside the message.** When anything of OneMail's own stands around the body, a grey rule 3 px wide is drawn in the left margin, 8 px
  from the text, on every page the message is on, as far down as the message goes. It is drawn outside the message's band, so the message cannot
  cover it, paint the gap beside it or put anything left of it. The message's layout is the same as without it; only a left margin under 11 px moves the
  message over to make room.

What the body can still do is what any message can do inside its own area: it can draw something that looks like a header or an attachment list, though
always beside the rule, and a very long
body (or a very large margin) puts the attachment list on a later page, which `MaxPngPages` may leave out (`PagesLimited`) and which counts against
`MaxPdfPages`. The real header is always first, above a line, on page 1, with no rule beside it.

`MessageRenderer.BuildDocument` returns the display HTML as **one** document, for hosts that want the string. On screen the message stays clipped to
its box by paint containment. For print the document's style sheet swaps that for `display:flow-root` and `overflow:clip`, which clip the same way
and still break across pages, so printed it keeps the rule and nothing of the message gets over the header or left of the rule. An engine without
`overflow:clip` loses the clip in print (not the pages): there a message can cover the header, the rule and the list. The same is true of a host
that changes the style sheet or takes the markup into a page of its own with rules for these classes.

Because the display layer already enforces the remote-content policy, the sanitiser's limits (input size, depth, node count) apply here too; a body cut at a limit
is reported as `RenderDefectKind.DisplayTruncated`.

## Nothing is fetched

OneRender asks its host for every resource (images, fonts, style sheets) and never opens a connection itself. This package gives it one loader:

| Address | Result |
|---|---|
| `data:` URI (RFC 2397, base64 or percent-encoded, at most 64 MB decoded) | decoded here |
| anything else | `RenderOptions.Resources` if set, else nothing; the address goes in `RenderResult.UnservedRequests` and as a `ResourceNotServed` defect |

With the default policy (remote content blocked) the display HTML names no remote resource at all, so the list is empty. If the caller's policy allows remote
images, the layout asks for them, still gets nothing unless the caller's `Resources` callback supplies bytes, and the result lists what was asked for. The
callback is the only place a caller can bring remote content in, and then it is the caller's fetch.

## Options (`RenderOptions`)

| Option | Default | |
|---|---|---|
| `Display` | `DisplayOptions.Default` | everything the display layer takes: sanitiser and policy, `PreferText`, `CalendarCard`, inline-image limits |
| `IncludeHeader`, `IncludeAttachmentList` | true | replace the same two settings of `Display` |
| `Page` | `RenderPage.A4` (793.7 x 1122.5 CSS px, 48 px margins) | also `RenderPage.Letter` or any size, 1 to 14,400 px |
| `Fonts` | null | null = the fonts packaged with OneRender |
| `Language` | `en` | `lang` of the document and the PDF's language |
| `Resources` | null | see above |
| `Tagged`, `Profile` | true, plain | PDF only; `Profile` is OneRender's `PdfProfile` |
| `Scale`, `FirstPage`, `LastPage` | 1, 1, 0 (to the end) | PNG only; `Scale` is device pixels per CSS px (2 = 192 dpi), at most 40 million pixels a page |
| `MaxPdfPages`, `MaxPngPages` | 2,000, 100 | more PDF pages throw `MailRenderException` (`PageLimit`); more PNG pages are left out and reported (`PagesLimited`). A message with 100 or more lines (table rows, blocks, list items, breaks, preformatted lines; a table row counts as many as its tallest cell) for each of the `MaxPdfPages`, and at least 20,000 in all, is refused before layout, for PDF and PNG (200,000 by default). Above 80,000 lines a PNG call writes fewer pages in proportion (`MaxPngPages` × 80,000 / lines), each being painted from the whole layout |
| `MaxDuration` | 2 minutes | a longer render is cancelled and throws `MailRenderException` (`TimeLimit`) |

## Pages

- **PDF** is paginated by OneRender as print media: lines are not cut, tables repeat header rows that are at most a quarter of the page high, links to `#id` become page links, and the page count is
  `RenderResult.PageCount`.
- **PNG** is not paginated: the message is laid out at the page width and cut into page-high strips, so a strip boundary can cut through a line. The first
  strip starts at the top margin and the last ends with the bottom margin. `FirstPage`/`LastPage` choose strips; `PageCount` is always the total.
- Content wider than the page (a 60-column table, a 6,000 px image) is clipped at the page's right margin edge as print layout does; nothing is scaled to fit.

## Fonts

The default fonts cover Latin, Greek, Cyrillic and common symbols. A character no font has is drawn as nothing and the text stays extractable; it
is not reported. For CJK, emoji and other scripts reference the matching `RecursiveAI.OneRender.Fonts.*` package in the application: it registers itself and the
default provider then falls back to it. `RenderOptions.Fonts` takes an `IFontProvider` for anything else. The engine keeps one font provider per thread, so the first
render on each pool thread loads the faces.

## Text copied from a PDF

Right-to-left text draws correctly, but what a PDF reader copies or extracts from it can be wrong (seen with OneRender 1.12.1 and `pdftotext` 26.01). Hebrew comes
out with its letters reversed, with the default fonts and with the Hebrew font package. Arabic can come out reversed, and letters can be missing: in one measured
sentence 7 were missing with the Arabic font package, and 1 with the default fonts, which also put a space between all letters. Search or index the message
itself, not the PDF.

## Defects and limits

| `RenderDefectKind` | Meaning |
|---|---|
| `DisplayTruncated` | the sanitiser stopped at a limit |
| `UnresolvedReference` | a `cid:` or attachment reference matched no part (or was over the inline limits) |
| `ResourceNotServed` | the layout asked for a non-`data:` address and got nothing |
| `PagesLimited`, `PageRangeClamped` | PNG pages left out because of `MaxPngPages`, or a range partly past the end |

`RenderResult.Diagnostics` carries OneRender's own list (unsupported CSS and so on) unchanged.

## How it was checked

Method and numbers are in [`compatibility.md`](compatibility.md). `tools/render/run.sh` runs the checks: every item of the MSG, PST/OST, TNEF, OLM, DBX, Mime4j, dovecot
and Enron-sample corpora and the generated cases go to PDF and PNG; each PDF's text, extracted by poppler's `pdftotext -raw`, is compared with the text of the
display HTML (white space, soft hyphens, zero-width and bidi control characters removed, compatibility forms folded); headless Chrome prints the same HTML for a
page-count and page-1 pixel comparison (reported, not gating: the engines use different fonts).
