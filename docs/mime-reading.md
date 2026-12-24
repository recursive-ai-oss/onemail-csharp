# Reading MIME

This is the behaviour of `MimeReader` (`RecursiveAI.OneMail.Mime.Reading`) and the entity tree built on it
(`RecursiveAI.OneMail.Mime`). It is written to be implemented the same way in another language.

## Events cover the input exactly

The reader turns a message into a flat sequence of events. Every input byte belongs to exactly one event, in order, so
concatenating the bytes of all events reproduces the input — including malformed input. The tree stores the same ranges,
so an unchanged tree writes back byte for byte.

| Event | Bytes it covers |
|---|---|
| `EntityStart`, `EntityEnd`, `Defect` | none (a position) |
| `EnvelopeLine` | an mbox `From ` line at the very start of the message, with its line end (not a header field) |
| `Header` | one header field: name, colon, value, folded lines, and the field's own line end |
| `HeadersEnd` | the empty separator line (`CRLF` or `LF`), or nothing if the input has none |
| `Preamble` / `Body` / `Epilogue` | a chunk of text; chunk sizes depend on buffering and carry no meaning |
| `Delimiter` | the line end that precedes the delimiter line, the delimiter line `--boundary[--]`, its transport padding, and its own line end |

A multipart body is: preamble, then for each part a `Delimiter`, the part, and finally the closing `Delimiter` and the epilogue.
The line end before a delimiter belongs to the delimiter (RFC 2046 §5.1.1), so a part's body does not include it.

## Structure

- A header block ends at the first empty line. A line with no colon also ends it: the line starts the body and
  `MissingHeaderBodySeparator` is reported. Any line with a colon is a header field, even when the name has spaces, control
  bytes or bytes above 0x7E (`InvalidHeaderName`; MimeKit and Go do the same). A folded line (starting with space or tab)
  continues the field before it (RFC 5322 §2.2.3); one with no field before it ends the header block. A first line that starts
  with `From ` is an mbox envelope line: the reader reports it as its own event and the header block starts after it.
- Two delimiter lines in a row (`--b` then `--b`) leave an empty part with no headers between them. The reader reports it; the
  entity tree folds it into the delimiters (Python and MimeKit produce no part there), so writing is unchanged.
- An entity is a **multipart** when `Content-Type` is `multipart/*` with a usable `boundary`, and the transfer encoding is
  7bit, 8bit or binary. It is a **message** when the type is `message/rfc822` or `message/global` (or it has no `Content-Type`
  inside `multipart/digest`, RFC 2046 §5.1.5), under the same encoding rule. Everything else is a **leaf**.
- A delimiter line is `--` + boundary, optionally followed by `--`, then optional spaces and tabs, then the line end or the end of
  the input. Active boundaries are tried innermost first. A delimiter of an enclosing multipart ends everything nested inside it
  (RFC 2046 §5.1.2); each multipart cut off this way reports `MissingFinalBoundary`.
- The first `Content-Type` and the first `Content-Transfer-Encoding` of an entity decide; later ones are reported and ignored.

## Defects

Defects are events, reported after the event that raised them, with the byte offset. They never stop reading.

| Kind | Meaning | Reading used |
|---|---|---|
| `MissingHeaderBodySeparator` | header block ended by end of input or a non-header line | the offending line starts the body |
| `HeaderContinuationWithoutHeader` | folded line with no field to continue | ends the header block; the line starts the body |
| `BareCarriageReturnInHeader` | CR not followed by LF inside a field | left in place |
| `NulInHeader` | NUL inside a field | left in place |
| `Utf8Header` | bytes above 0x7F that are valid UTF-8 (RFC 6532) | informational |
| `AmbiguousEightBitHeader` | bytes above 0x7F that are not UTF-8 | kept raw; the text layer picks a charset |
| `InvalidHeaderName` | a field name with a space, a control byte or a byte above 0x7E | still a header; `Name` is read as Latin-1, a leading UTF-8 BOM is ignored |
| `ControlCharacterInHeader` | a control character other than NUL, tab, CR, LF inside a field | left in place |
| `MixedLineEndings` | LF and CRLF both used in the headers and delimiters | each line ends either way; reported once per message |
| `MissingStartBoundary` | a multipart whose body has no delimiter line | no parts; the whole body is its preamble |
| `EpilogueHasDelimiter` | after the closing delimiter, a line that looks like a delimiter | stays epilogue text; reported once per entity |
| `BoundaryHasTrailingSpace` | a `boundary` parameter ending in blanks | delimiters are matched with the boundary trimmed (the blanks then read as padding) and as given (`--a b --` closes `"a b "`) |
| `InvalidParameter` | a `Content-Type` or `Content-Disposition` parameter without `=` | dropped |
| `WhitespaceBeforeHeaderColon` | `Name : value` (obsolete syntax, RFC 5322 §4.2) | name is trimmed |
| `AmbiguousDuplicateContentType` | more than one `Content-Type` | first wins |
| `AmbiguousDuplicateTransferEncoding` | more than one `Content-Transfer-Encoding` | first wins |
| `InvalidContentType` | not `type/subtype` | `text/plain` |
| `UnknownTransferEncoding` | not 7bit/8bit/binary/base64/quoted-printable | identity |
| `MultipartWithoutBoundary`, `EmptyBoundary`, `BoundaryTooLong` | unusable boundary | the entity is a leaf |
| `AmbiguousDuplicateBoundary` | a multipart reuses an enclosing multipart's boundary | innermost wins |
| `AmbiguousBoundaryLikeLine` | a line starts with `--boundary` but continues with other text | body text, not a delimiter |
| `AmbiguousEncodedComposite` | a multipart or message type declared base64 or quoted-printable | a multipart is still split into parts from the raw body; a message stays a leaf |
| `MissingFinalBoundary` | multipart without closing delimiter | the multipart ends at the enclosing delimiter or the end of input |

Header decoding reports the text layer's issues as defects too (`InvalidCharsetBytes`, `AmbiguousUnknownCharset`,
`MalformedEncodedWord`, `InvalidEncodedWordBase64`, `InvalidEncodedWordQuotedPrintable`, `EncodedWordTooLong`,
`AmbiguousEncodedWordInQuotedString`, `AmbiguousSplitMultibyte`, `InvalidParameterEscape`, `MalformedExtendedParameter`,
`AmbiguousParameterSegments`, `DuplicateParameterSegment`, `AmbiguousParameterForms`, `DuplicateParameter`,
`TextLimitExceeded`), and so do the structured-header parsers (addresses: `AmbiguousUnquotedCommaInPhrase`,
`MissingAngleBrackets`, `ObsoleteRoute`, `EmptyAddress`, `MissingDomain`, `UnclosedAngle`, `UnterminatedQuote`,
`AmbiguousAdjacentAngleAddrs`, `UnparsedAddressText`, `ObsoleteLocalPart`, `InvalidAddressSyntax`; dates: `WeekdayMismatch`,
`AmbiguousTwoDigitYear`, `ThreeDigitYear`, `UnknownTimeZone`, `InvalidTimeZone`, `LeapSecond`, `FractionalSeconds`,
`InvalidDate`; identifiers: `InvalidMessageId`). Their offsets are into the parsed input. The resolutions are in
[ambiguities.md](ambiguities.md).

`Ambiguous*` marks places where mail clients disagree. The reading above is the library's choice; it has not yet been confirmed
against how particular clients behave, and may change once it is.

Reports, MHTML and authentication results add the defects below (details in [reports-and-mhtml.md](reports-and-mhtml.md)):
`ReportMalformedLine`, `ReportMissingField`, `ReportInvalidFieldValue`, `AmbiguousReportDuplicateField`, `ReportMissingGroup`,
`AmbiguousReportExtraBlocks`, `AmbiguousReportBlankLines`, `ReportStructureInvalid`, `ReportLimitExceeded`,
`MhtmlStartNotFound`, `InvalidContentLocation`, `AmbiguousMhtmlDuplicateLocation`, `AmbiguousMhtmlDuplicateContentId`,
`AuthenticationResultsMissingId`, `AuthenticationResultsInvalidVersion`, `InvalidAuthenticationResults`,
`AmbiguousAuthenticationResultsNone`, `AmbiguousAuthenticationResultsProperty`, `InvalidReceivedSpf`.

## Resource limits (on by default)

Reaching a limit reports a defect and keeps the rest of the input as body text, so nothing is lost and nothing is allocated for it.

| Limit | Default | Defect | Effect |
|---|---|---|---|
| `MaxDepth` | 64 | `DepthLimitExceeded` | a deeper multipart/message is a leaf |
| `MaxEntityCount` | 10,000 | `EntityLimitExceeded` | no more delimiters are recognised; the rest of the input is body of the current entity |
| `MaxHeaderBlockBytes` | 1 MiB | `HeaderLimitExceeded` | the header block ends; the rest is body |
| `MaxHeaderFieldBytes` | 256 KiB | `HeaderFieldLimitExceeded` | the header block ends; the rest is body |
| `MaxHeadersPerEntity` | 10,000 | `HeaderLimitExceeded` | the header block ends; the rest is body |
| `MaxBoundaryLength` | 255 | `BoundaryTooLong` | the entity is a leaf |
| `MaxTotalBytes` | 2 GiB − 1 | `TotalSizeLimitExceeded` | reading stops; `IsTruncated` is set |

The read buffer is pooled and grows only to hold one header field, never past twice `MaxHeaderBlockBytes`.

## Transfer encodings

`Base64Decoder` and `QuotedPrintableDecoder` are lenient and report what they repaired as `TransferIssues`.

- base64: whitespace is ignored; characters outside the alphabet are skipped; padding ends a group and data after it starts a
  new one (concatenated base64 blocks decode); a final partial group yields its complete bytes.
- quoted-printable: `=XX` in either hex case; soft breaks (`=` + line end, also with blanks in between) vanish; blanks before a
  hard line end are kept (they are data; Python and MimeKit keep them); a malformed `=` stays literal, together with the blanks
  after it. Hard line ends are copied as they are.
- uuencode (`x-uuencode`, `uuencode`, `x-uue`, `uue`): text before the `begin` line is ignored and decoding stops at `end`.

## Reading and writing bodies without copying

`MimePart.GetDecodedContent()` returns a new array. For callers that want to avoid that copy there are borrowing forms, which give the
same bytes (checked against `GetDecodedContent()` by randomised tests and by the `mime-tree` fuzz target):

- `TryGetRawContentMemory(out ReadOnlyMemory<byte>)`: the body as transported, as a view. True only when the part lives in memory
  (a tree parsed from a `ReadOnlyMemory<byte>` or `MemorySource`, or a body the caller set); false for files, streams and ranged sources.
- `TryGetDecodedContentMemory(out ReadOnlyMemory<byte>)`: the decoded body as a view, when no decoding is needed (7bit, 8bit, binary
  or an unknown encoding) and the part lives in memory. The view is the caller's own buffer: it is valid while that buffer is alive and unchanged.
- `GetMaxDecodedContentLength()` and `CopyDecodedContentTo(Span<byte>)`: decode into a caller buffer. The query is an upper bound
  (exact for identity encodings, up to about a third more for base64); the copy returns the real count and throws `ArgumentException` for a shorter span.
- `CopyDecodedContentTo(IBufferWriter<byte>)`: decode into a writer; whole body at once for in-memory parts, in chunks otherwise.
  For a body that does not fit one span (over about 1 GiB) use this or `OpenDecodedContent()`.
- `SetDecodedContentBorrowed(ReadOnlyMemory<byte>, encoding)`: like `SetDecodedContent`, but keeps the caller's memory instead of a copy,
  for base64 (encoded as it is written) and the identity encodings. **Do not change the memory until the part has been written.**
  Quoted-printable encodes eagerly and so holds a new array.

Parsed headers of one entity share one array holding the entity's header block; this is invisible through `MimeHeader` (`Raw`,
`RawValue`, `Value`), and editing a field gives that field an array of its own.

## Writing

`MimeWriter` copies reader events byte for byte, and generates headers (folded at word boundaries at 78 columns) and delimiters. Non-ASCII text in free-text fields (`Subject`,
`Comments`, `Keywords`, `Content-Description` and unknown fields) is written as RFC 2047 encoded words; fields with their own
syntax (addresses, identifiers, dates, `Content-*`) keep it as UTF-8 (RFC 6532), and parameters are built with
`MimeHeaderValue.Parameter`, which writes RFC 2231 extended values. An ASCII free-text value that already holds an encoded word which can be decoded is written as given; other text holding `=?` is encoded (see `text-encodings.md`). A header name or value that could start a new header (a colon in the name, a line break in the value) is
refused. A modified tree re-serialises only the entities on the path to a change; untouched entities, bodies, preambles and
epilogues are copied from the source as ranges.

No generated header line is longer than 998 bytes, the line end not counted (RFC 5322 §2.1.1). A field that folding can bring under
the limit is only folded, if need be straight after the colon. Otherwise it is written in another form:
free text as RFC 2047 encoded words (also where UTF-8 headers were asked for), a long display name as encoded words, long
`Content-Type` and `Content-Disposition` parameters as RFC 2231 continuations, and `Content-Location` and `Thread-Index` split by
white space, which a reader has to take out again (RFC 2557 §4.4.1; base64); `MimeHeader.Value` keeps it. Anything else, such as an address, a message identifier or
a `List-*` URL of about 1,000 bytes, has no other form: `MimeWriter`, `MimeHeader` and so `OutgoingMessage` throw
`ArgumentException`. Replies and forwards leave such an identifier of the original out and report it
(`InvalidMessageIdDropped`; a carried attachment's `Content-ID` of that length is left out and reported, `AttachmentHeaderNotCarried`); conversions leave it out and report it (see [`conversion.md`](conversion.md#header-lines)). Header
fields copied as bytes from a message that was read are not changed.

### Delimiter lines in an edited tree

RFC 2046 section 5.1.1 gives the line end in front of a delimiter line to the delimiter. When parts are added, removed, moved or
replaced, the writer adds the line ends their new neighbours need; a parsed delimiter line otherwise keeps its bytes. A part with no
bytes at all is written as an empty line, so two delimiter lines never follow each other.

The same section says the delimiter must not appear inside the parts. Before a modified tree is written, everything that was not
split by a multipart's delimiter when it was read is checked against it: bodies, header lines, preambles, epilogues, embedded
messages and the delimiter lines of nested multiparts, at every depth. Any line that starts with `--` and the boundary counts,
because a reader may match the delimiter as a prefix; a bare CR counts as a line start. On a collision:

- a multipart whose boundary the library chose, or a parsed multipart that has been modified, gets a new random boundary, in its
  delimiter lines and its `Content-Type`;
- a boundary the caller chose, or that of an unchanged parsed multipart, is kept, and writing throws
  `MimeBoundaryCollisionException` before any byte is written.

The one exception: two multiparts the program created, each with a boundary it chose, may be nested when the boundaries differ
but one starts with the other (`part-1`, `part-10`). Delimiter lines are matched innermost first. Content inside them is still
checked against both.

A replacement boundary never starts with the delimiter of an enclosing multipart, and writing always ends: after a bounded
number of attempts it throws the same exception.

Content bytes are never changed. Parsed content written where it was read is not checked, so untouched input is written back as it
was. `MimeWriter`'s own methods write what they are told and check nothing.
