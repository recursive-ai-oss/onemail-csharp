# Replies and forwards

`RecursiveAI.OneMail.Composition` makes the replies and forwards a mail client would, from any item in the shared view (MIME, MSG,
PST/OST, TNEF, OLM, DBX). `item.CreateReply()`, `item.CreateReplyAll()` and `item.CreateForward()` are one call each over
`MessageComposer`. The result (`ComposedMessage`) holds the new message as a MIME entity tree, and, for Outlook originals, the same
message in the MAPI property model. Nothing is sent, and the original is not changed. The same inputs and options always give the same bytes
when the clock (`TimeProvider`) and the random source (`RandomBytes`) are fixed.

## Subject

One prefix, never stacked. Every leading prefix of the original is removed (`Re: RE: Fwd: AW: topic` becomes `topic`), then the new
prefix is put on: `Re: ` for replies, `Fwd: ` for forwards (both can be replaced in the options). A prefix is a label from
`SubjectPrefixes.Labels`, ignoring case, an optional counter in square brackets or parentheses (`Re[2]:`, `Re(3):`), optional blanks, and
a colon (ASCII or full-width). A word that is not in the list (`Status: x`) is part of the subject. A subject that is only prefixes
becomes empty. Control characters and line separators in the original's subject become spaces, and trailing white space is dropped, so a
decoded subject can never start a new header.

The labels are the ones language packs of common clients write; they are a provisional default and not a specification: Re, Fw, Fwd (English); AW, WG
(German); SV, Svar, VS, VB, ATB (Scandinavian); Antw, Doorst (Dutch); TR, Ré, Réf, Rép (French); RV, PD, Reenv (Spanish); ENC, RES, Resp
(Portuguese); R, RIF, Inoltro (Italian); Odp (Polish); VL (Finnish); YNT, ILT (Turkish). Labels in non-Latin scripts are not recognised.

MAPI: the MS-OXCMAIL import splits the subject (MS-OXCMAIL 2.2.3.2.6.1), so `PidTagSubjectPrefix` is `Re: ` or `Fwd: ` and
`PidTagNormalizedSubject` is the rest.

## Threading headers (RFC 5322 §3.6.4)

Replies, and forwards of Outlook originals. A forward of a message from another client starts no reply thread: it has no `In-Reply-To` or `References`
(provisional default; clients differ), but keeps the conversation topic and gets an index level. A forward of an Outlook item (or of a message with a conversation index) has them as a reply does,
because Outlook 16 writes them (see *Conversation topic and index*).

- `In-Reply-To`: the original's `Message-ID`.
- `References`: the original's `References`, or its `In-Reply-To` when it has none, then its `Message-ID` (not repeated when it is already
  last). Identifiers that cannot be written (white space, angle brackets, control characters, longer than 512 characters) are dropped with
  `InvalidMessageIdDropped`.
- Too long a chain is cut to `MaxReferences` (default 20, at least 2) by keeping the first identifier and the most recent ones, and raises
  `ReferencesTruncated`.
- An original without a `Message-ID` gets no `In-Reply-To` (`ParentHasNoMessageId`); `References` holds what it had.
- The new `Message-ID` comes from `MessageIdFactory`, or `random@MessageIdDomain`; with neither, none is written and the sending server adds one. An identifier that could not stand between angle brackets is not written.

## Conversation topic and index (MS-OXOMSG 2.2.1.3)

`Thread-Topic` and `Thread-Index` (MAPI `PidTagConversationTopic`, `PidTagConversationIndex`) are written when the original is an Outlook item
or already has an index, or when `ConversationIndexMode.Always` is set; MIME messages from other clients get none by default.

- The topic is the original's topic, else its normalised subject.
- A valid index (six bytes of FILETIME, a 16-byte GUID, then five-byte levels) gets one more level: a delta code bit and 31 bits of time
  delta from the header's time, then a random byte. The delta is `TimeDiff >> 18` when the high 32 bits of the difference AND
  `0x00FE0000` are zero (under about 1.7 years), else `TimeDiff >> 23` with the delta code set. A clock before the header's time gives
  delta 0 (`ConversationIndexTimeClamped`).
- No index, or one that is not in the form (`ConversationIndexInvalid`), starts a new thread: the header alone, stamped with the time now, and a
  new GUID: 22 bytes, no level. This is what Outlook 16 writes for a reply, reply-all or forward of a message with no index.
- An index that has reached 255 bytes is kept as it is (`ConversationIndexFull`).

`ConversationIndex.TryParse`, `CreateHeader` and `AppendLevel` are public and decode and extend indexes by themselves.

**A forward has the threading of a reply, for an Outlook original.** Outlook 16 gives a forward the original's Message-ID as `In-Reply-To` and the same `References`
as a reply, and a conversation-index level of its own. So a forward of an Outlook item, or of a message that has a conversation index (the cases where `Thread-Index` is written at all),
gets `In-Reply-To` and `References` like a reply; a forward of a message from another client gets neither, as before.

**Checked against Outlook 16.0.20527** (`tools/outlook/Probe-Items.ps1`: Reply, ReplyAll and Forward of 10 received messages, 7 of them with an index, saved as .msg and read with our reader).
With an index: the new index is the original's plus one five-byte level in all three (time delta in the top 31 bits with the delta-code bit set, since the originals were years old, then one byte
that differs between calls); the topic is the original's; `In-Reply-To` is the original's Message-ID, `References` its `References` plus that ID, for forward as well as reply. Without an index
(three messages with theirs removed): 22 bytes, the first six the current FILETIME from byte 0, then a new GUID, for all three verbs; this settles the layout question above for current Outlook
(older Exchange-made items in the corpora have a reserved 0x01 first, as MS-OXOMSG draws it).

**Observed against the spec.** MS-OXOMSG draws the header as a reserved byte 0x01 followed by a 40-bit time (the high 32 bits of the FILETIME and
the top 8 bits of its low half). Indexes in real Outlook items (45 MSG files and the CFReDS OST) carry the time from the first byte on: `01 CD 50
A5 70 16` is the FILETIME's top six bytes, whose first byte is 0x01 for every date between 1829 and 2057. OneMail reads and writes that form, so the
header time has 2^16 FILETIME ticks (6.5 ms) of resolution. The spec's delta rules are followed as written.

## Recipients

- **Reply**: `Mail-Reply-To` if present (MIME items), else `Reply-To`, else `From` (RFC 5322 §3.6.2). Replying to a message the user sent
  (every address is one of `OwnAddresses`) goes to that message's `To` instead.
- **Reply all**: the reply target plus the original's `To`, then `Cc`; the user's own addresses are removed; each address appears once, `To`
  taking precedence over `Cc`. A `Mail-Followup-To` header (MIME items) replaces the whole list. If only `Cc` is left it becomes `To`. If
  nobody is left, the people the user wrote to are used.
- Addresses are compared ignoring case (the local part is technically case-sensitive; no real server treats it so).
- Recipients without an SMTP form (an Exchange distinguished name only) are never written and never lost silently: they are in
  `ComposedMessage.Unaddressable` with `UnaddressableRecipient`. An address that is not usable (no single `@`, white space, specials, longer
  than 320 characters) is dropped with `InvalidAddressDropped`. More than `MaxRecipients` (default 500) stops the list with `TooManyRecipients`.
  No recipient at all raises `NoReplyTarget`; the message is still made so the caller can address it.
- Display names are written as atoms, quoted strings or RFC 2047 encoded words as needed; control characters become spaces.

## Non-ASCII text

`OutgoingMessage` and the reply and forward builders write display names, the subject, the conversation topic and file names the same way:

- **Default (`Utf8Headers` false): nothing outside ASCII reaches the header block.** A display name with any non-ASCII character is written as
  RFC 2047 B encoded-words of UTF-8 *as a whole* (RFC 2047 §5(3): in a phrase every word is an atom or an encoded-word, so a comma, quote or
  `@` in the name cannot reach the address list). A plain name is an atom or a quoted string. The subject and other free text use encoded-words
  only where a word needs them. File names use RFC 2231 extended parameters (`filename*=utf-8''...`, with continuations that never cut a character).
- **`Utf8Headers` true (RFC 6532, for an SMTPUTF8 transport, RFC 6531):** names, subject and file names stay raw UTF-8: a name is an atom or a
  quoted string, a file name a quoted string. Addresses are never converted either way; a non-ASCII local part or domain is written as given.

Python `email` reads raw UTF-8 in headers from bytes as U+FFFD, one per byte (ambiguity L6); MimeKit and Go read it. The check below treats exactly
that as explained.

## Quoting

Top posting: the author's `Text`/`Html` (if given), then the quote.

- **Text**: the attribution line (`On Mon, 4 Mar 2024 09:00:00 +0100, Ann <a@x.example> wrote:` by default; `Attribution` replaces it), then
  every line of the original's text body prefixed with `> ` (`>` alone for an empty line). A `format=flowed` original gives a `format=flowed`
  reply (RFC 3676 §4.5): quoted lines get `>` with no space, soft line breaks (trailing space) survive, our own lines are space-stuffed, and
  `delsp` is kept.
- **HTML**: `<div>attribution</div><blockquote type="cite">…</blockquote>`, the original's content between `<body>` and `</body>` (all of it when
  there is no body element). The quoted HTML is not sanitised: it is as hostile as the original, and anything that shows it goes through the display sanitiser.
- A body larger than `MaxQuoteCharacters` (default 1,048,576) is cut at a line end (`QuoteTruncated`).
- Both representations are quoted when the original has both (`multipart/alternative`); one when it has one. `QuoteBodyFormat.TextOnly` or
  `HtmlOnly` quotes only that one; if it does not exist, nothing is quoted (`BodyNotAvailable`): HTML is not turned into text here.
- Inline images (`cid:`) that the quoted HTML refers to are carried in a `multipart/related`. A reply carries other attachments only with
  `IncludeAttachments`.
- **Inline forward**: the banner `---------- Forwarded message ----------` and the header block (From, Date, Subject, To, Cc), then the
  original's body unquoted, with all attachments carried. Embedded messages (`message/rfc822`) are carried as messages.
- **Attachment forward**: a `message/rfc822` part with `Content-Disposition: attachment; filename="<subject>.eml"`. MIME originals are
  embedded as their own bytes (a fresh parse of the item's message gives back exactly the source bytes, malformed input included). Outlook
  items are exported by the MS-OXCMAIL mapping. An original that is neither (an OLM record) is rebuilt from the shared view with
  `ParentSynthesized`, its attachments in a `multipart/mixed` around the text.
- At most `MaxCarriedBytes` (default 64 MiB) of attachments and embedded originals are carried; the rest is skipped with `AttachmentSkipped`.
- An attachment is carried whole or not at all, and one left out is reported with `AttachmentSkipped` and its file name. That is so when
  there is no content to read: an OLM record whose attachment entry is missing or cannot be read, an Outlook attachment without data (a
  reference to a file or web page, an OLE object, a value that is damaged, cut short or over what one message may load), and a part of a
  `.partial.emlx` message whose content Mail keeps in a separate file (`X-Apple-Content-Length` with an empty body). An empty file is
  carried as an empty file. A MIME original forwarded as an attachment goes as its own bytes, and such a part is reported the same way.
  "Damaged" means the value cannot be read whole (a PST value that has lost some of its data blocks included); bytes that are all
  there but wrong (a failed checksum) are carried, and the original's `Defects` shows them.
- A carried attachment whose `Content-ID` cannot be written as a message identifier of at most 512 characters goes without it, and one whose
  media type is not a type and subtype of at most 255 ASCII characters goes as `application/octet-stream`. Each is reported with
  `AttachmentHeaderNotCarried` and the file name.
- What else of an original did not read whole is named by what it is. A body, or on a forward a value of a message inside the original, is
  `BodyNotAvailable` (`incomplete`). An attachment left out is `AttachmentSkipped`. Anything else is `OriginalIncomplete`: on a forward a recipient, a property,
  an attachment that is not listed at all, or a cut with nothing visibly missing; on a reply to all, recipients. A TNEF stream cut before any attachment is read
  may have lost the body, so it says `BodyNotAvailable`, unless the message's property list was read whole and holds the body, or the body is a
  whole `attBody` attribute and no property list was reached. A TNEF
  recipient table without every row it promises, or a stream cut before the table and the attachments, has lost recipients, also when the cut falls inside an attribute's 9-byte header. A MIME original cut by the reader's size limit lacks a body when the cut is in the body.
- A body the source cannot give whole is quoted as far as it goes, with `BodyNotAvailable` (`incomplete`). A MIME original cut by
  the reader's size limit is not attached to an attachment forward (`AttachmentSkipped`, `original`), and the part the limit cut
  is not carried.
- An Outlook item's embedded message is carried as its MS-OXCMAIL export, and the same rules hold for the attachments inside it. One
  whose attachments alone are past the room left is skipped before it is encoded.

## MAPI result

When the original is an Outlook item (or `CreateMapi` is true) the finished MIME message is imported by `MimeToMapiConverter`, so the
MAPI message is exactly what the MS-OXCMAIL mapping makes of the MIME one, and `ComposedMessage.Report` is that import's loss report.
`PidTagInReplyToId` holds the one identifier, `PidTagInternetReferences` the chain, `PidTagConversationTopic` and `PidTagConversationIndex` the topic and
the index. An attachment forward carries the original as an embedded message.

## Not covered

Sending, signing, sanitising the quote, HTML to text, meeting responses (accept/decline), drafts' `X-Unsent`, `Disposition-Notification-To`, and
translated attribution or banner text (pass your own).

## How it is checked

`tools/composition/run.sh`: replies, reply-alls and both forwards of every sampled item, parsed back by OneMail, MimeKit, Python `email` and Go
`net/mail`, with subject, From, To, Cc, In-Reply-To and References compared to what the composer says it wrote. See `docs/compatibility.md` for the
latest numbers. `fuzz/` has the `composition` target.

`tools/composition/names.sh`: 200 seeded messages with non-ASCII names, subjects and file names (half ASCII headers, half raw UTF-8) are read back
by OneMail (exact strings) and by MimeKit, Python `email` and Go `net/mail` (decoded display names, addresses, subject and file names,
white space normalised).
