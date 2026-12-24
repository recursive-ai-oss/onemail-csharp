# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.0.5] - 2026-12-25

### Security

- OLM reading: a small archive whose entries are compressed with PPMd could keep the reader busy for minutes and make it allocate gigabytes, because each entry, however small, can ask the decoder for up to 256 MiB. Measured on 1.0.4: a 247 KB archive with 1,000 such entries took 34 seconds (38 with `Recovery`), allocated 256 GB in total and peaked at 2 GB. One with 5,000 entries (1.2 MB) had not finished after 2 minutes. 1.0.0 to 1.0.3 read OLM archives the same way (not measured). A PPMd entry that asks for more than 1 MiB is now left unread, with an `ArchiveLimitExceeded` defect, and the entries beside it are still read. Outlook does not write PPMd.
- IMAP client: a server that never stopped sending untagged responses filled the memory and never let the command end, since data kept arriving inside the read time-out. On 1.0.4, 256 MB of them took `Fetch` to 2.4 GB of memory, `ListAsync` to 3.4 GB and, with long flag lists, to 4.4 GB. One command now keeps at most `ProtocolLimits.MaxUntaggedSize` of them (2 GiB as counted: each response its length plus 256, and 32 for each value in it; raise it to fetch more into one list). Past it the command fails with `MailProtocolLimitException` and the connection is closed. Messages that `FetchAsync` hands out one by one are not counted; cancel the token to end an enumeration that does not stop. An `IdleAsync` that was told to stop now fails with `TimeoutException`, closing the connection, if the server does not end IDLE within `ReadTimeout`.
- IMAP client: a short server reply could keep a search busy for a long time and make it allocate gigabytes, because every `ESEARCH` set was expanded though only the last one is returned, and every `VANISHED` set was expanded to count it. Measured on 1.0.4: an 18 KB reply took 12 seconds and allocated 8 GB. Only the returned set is expanded now.
- Signing in (IMAP, SMTP, POP3): a server that kept sending challenges held `AuthenticateAsync` for as long as it liked with most mechanisms, keeping the processor busy (measured on 1.0.4: 4 MB of challenges took 1 to 5 seconds, and it went on as long as the server did). Each mechanism now takes only a few challenges, after which the sign-in fails with `SaslException` (`SmtpAuthenticationException` from `SmtpClient`). A cancelled or timed-out sign-in now closes the connection, because it is left half signed in.
- OLM reading: a 1 MB archive of highly compressed entries could produce over 1 GB, which took 27 seconds to read with 29 GB allocated in total (measured on 1.0.4). All entries of an archive together now produce at most 64 MiB plus 100 times the file's length (a tenth of `OlmReaderOptions.MaxExpansionRatio`); past that, an `ArchiveLimitExceeded` defect is recorded and entries not yet read are not opened.
- OLM recovery (`OlmReaderOptions.Recovery`): a file of under 1 MB, made of false zip headers in front of highly compressed data, could keep the reader busy for minutes, because what lay behind the headers was decoded again for each of them. Measured on 1.0.4: a 626 KB file took 100 seconds and allocated 15 GB in total, and another of 564 KB had not finished after 100 seconds. The total above now holds under `Recovery` too, and both are read in a few seconds. Damaged copies of real and generated archives recover the same items as before.
- MSG and OFT reading: a file under 1 MB could keep the reader busy for more than 100 seconds or end the process by running out of memory, by entering one property tag thousands of times (each read its whole value again) or by giving thousands of named properties one long name. A repeated tag whose value is in a stream is now read only as far as the file's own size allows, and names are limited as for PST files (4,096 characters each, and all together no more than the file holds); past that a property is read without its name, with a defect. Measured on 1.0.4: an 890 KB file was still not open after 100 seconds, and a 990 KB file ran out of a 6 GB memory limit after 9 seconds.
- PDF and PNG: a 1 MB message of short lines was laid out whole before the page limit refused it (PDF: 10 seconds and 860 MB on 1.0.4) or painted page by page (PNG: 69 seconds, 1.6 GB). A message of 200,000 lines or more is now refused with `PageLimit` before layout, for PDF and PNG. The limit is 100 lines for each page of `RenderOptions.MaxPdfPages`, never below 20,000; lines are table rows (each counted as its tallest cell), blocks, list items and line breaks. Above 80,000 lines a PNG call writes fewer pages in proportion, reported as `PagesLimited`.
- Plain text to HTML (`TextToHtml`, `BodySelector.GetHtml`): a text body of 1 MB repeating the start of an address (`http://a.b/(`) kept the call busy for 87 seconds or more on 1.0.4, because the rest of the line was read again from every such place. A line is now read once. The links made are the same.
- OLM reading: a damaged attachment compressed with PPMd could crash the process when a program, after a read of its stream had thrown, read the same stream again. Seen on 1.0.4; 1.0.0 to 1.0.3 use an affected OneArchive version too (not tried). Without the second read there was no crash in our tests, and OneMail's own conversions do not make one. `Recovery` streams were not affected. Every later read now throws again (fixed in OneArchive). Outlook does not write PPMd.

### Changed

- Now built on OneArchive 1.3.2, OneHtml 1.14.0 and OneRender 1.12.1.
- MSG and OFT writing: a binary, GUID or string value that is copied from a stream holding more bytes than the property declares (possible with `MapiProperty.CreateLazy`) is refused with `ArgumentException`. Before, the file was written with the value cut off and nothing was reported. The same holds for a number or time that gives more or fewer bytes than declared. Strings that the writer converts (multi-valued ones, and 8-bit ones written as Unicode) are written whole, as before. Apart from this, the message flags and added recipients and attachments (see Fixed), MSG and OFT files are written byte for byte as before.
- PDF and PNG output can differ from 1.0.4, because the newer renderer follows browsers more closely. Examples: a `line-height` given in pixels, fixed-layout tables that mix percentage and pixel column widths, rounded dashed borders, a table header or footer that repeats on each page, and clipped content that runs over a page break. See the OneRender 1.12.0 and OneHtml 1.13.0 and 1.14.0 changes. None of the pages in our rendering sample changed.

### Fixed

- MSG and OFT writing: in files written by 1.0.4, Outlook could not save an attached message ("Cannot save the attachment"), most often a mail attached to a mail that was converted to MSG. Messages that are built or converted now carry `PidTagMessageFlags`, and the write result lists the flags as added. A file that 1.0.4 wrote keeps the fault when it is read and written again; write it again from its source.
- MSG and OFT writing: in files written by 1.0.4 from a message built by hand with neither `PidTagMessageFlags` nor `PidTagHasAttachments`, Outlook showed no attachments although they were in the file. Built and converted messages with attachments now have the attachment flag set. A message read from an MSG file is still written back with its own flags, unless you added an attachment to it.
- `MapiMessage.AddAttachment` and `AddRecipient` on a message read from an MSG, OFT or PST file did nothing you could see in 1.0.4 (and reported nothing): the addition was not in `Attachments` or `Recipients`, nor in any file, reply or forward made from the message. It is now listed after the file's own and written and converted with them. Adding an attachment also sets the attachment flag, and adding a recipient also adds its name to the message's To, Cc or Bcc display list, when the message has that list.
- OLM reading: an archive whose end record counted fewer entries than its directory holds was read without the others and without a defect, also with `Recovery`. It is now refused: `OlmArchive.Open` throws `InvalidDataException`, and `Mail.Open`, `Mail.Convert` and `onemail convert` call it an unrecognised format and say that it looks like an OLM archive that recovery may help with. `OlmArchive.Open` with `OlmReaderOptions.Recovery`, or `onemail recover`, reads all of its entries.
- OLM reading: an archive of more than 65,535 entries without zip64 records, whose 16-bit entry count wrapped, is now read in full. Before, only the remainder after dividing by 65,536 was read (4 entries of 65,540), without a defect.
- Writing and composing: a very long word in a subject, display name, file name or other field could give a header line over the 998 bytes RFC 5322 allows. Free text, display names and parameters such as file names are now encoded or split. What has no encoded form, such as an address, a message identifier, a URL or a media type, is refused with `ArgumentException`, or left out and reported in replies and conversions. A forwarded attachment with such a `Content-ID` loses it, and one with a media type over 255 characters becomes `application/octet-stream`; both are reported (`AttachmentHeaderNotCarried`).
- Replying and forwarding: an HTML message with thousands of attachments was searched once for each of them. It is now searched once.
- Calendar card: `ToText()` showed link URLs with characters that can reorder the rest of the line.
- Calendar to Outlook items (`IcsToMapiConverter`): 1.0.4 lost these without a report. The reminder of a task. The reminder of a changed occurrence that differed from its series', or that it lacked (other values are now kept; an alarm where the series has none is reported). Other categories or contacts of a changed occurrence are now reported. An event alarm at a fixed time became a 15-minute reminder; it now keeps its distance from the start, or is reported if its time is not known. An `ACTION:NONE` alarm no longer becomes a reminder. In the other direction (`MapiToIcsConverter`), a task reminder was reported as lost and is now written, and a changed occurrence now carries the reminder and categories it takes from its series.
- Calendar: someone acting for the organizer or for an answering attendee, named only by the standard `SENT-BY`, was lost and the calendar user became the sender. `SENT-BY` is now read and written for events; one that can't be kept is reported.
- Calendar to Outlook items (`IcsToMapiConverter`): a changed occurrence with another organizer, attendee list or delegate than its series lost that without a report, and so did a journal, free/busy or other component beside an event or task. Both are reported now. For a calendar with no event or task, `ConvertAll` still returns nothing and no report; `Convert` says `NoEventOrTask`.
- vCard to contact: of two home, work or postal addresses the first took the contact's fields even when the other was marked preferred. The preferred one takes them now.
- Replying to all or forwarding a TNEF message whose recipient table is cut off now says the original is incomplete (`OriginalIncomplete`; a forward that also lost the body says `BodyNotAvailable`). A cut stream no longer counts as a lost body when the message's property list was read whole and holds the body. A stream that ends inside the recipient table's attribute header is noticed too, and a body held only in the old `attBody` attribute and read whole is not reported as incomplete.
- PST: a message whose recipient rows could not be read, whose subnode tree (which holds the recipients and attachments) could not be read, or whose recipient or attachment table is missing although the message says it has them, looked complete. It now has a defect. Conversions, MSG and PST writing and forwards report the loss, and for recipients so does a reply to all. `PstWritableStore.ReplaceMessage` now refuses (`Damaged`) such a store item.
- Replying and forwarding: when the HTML parser refused an HTML-only message, the plain-text quote made from it held only its beginning and nothing said so. `QuoteTruncated` is reported now.

## [1.0.4] - 2026-12-24

### Security

- PST editing: a message read from `PstWritableStore.View` whose recipients or attachments had not been looked at lost all of them, without an error, when it was written back with `ReplaceMessage` or `AddMessage` after a commit (`DeleteFolder` of an empty folder had the same effect). Messages and folders from `View` now stay usable after a commit. Content that a commit removed throws `InvalidOperationException` instead of reading as empty. In 1.0.0 to 1.0.2 an attachment could also be written back empty. Affects 1.0.0 to 1.0.3.
- PST writing: a message, body or attachment copied from a damaged PST into another one (`AddMessage`, `ReplaceMessage`, `PstBuilder`) could be written short or empty without a word. The call now reports `SourceIncomplete` and leaves a cut value out, and `ReplaceMessage` refuses an item that would lose content. MSG and TNEF files written from such an item, and forwards of it, had the same fault and report it now. Affects 1.0.0 to 1.0.3.
- `.Client`: SCRAM sign-in counted as successful when the server reported success without proving that it knows the password, and a mechanism object used twice repeated its nonce, so an earlier exchange could be replayed to it. GSSAPI sign-in could succeed without the requested identity being sent. GSS-SPNEGO sign-in could succeed before its security context was complete, and any mechanism before the client had sent its credentials. Sign-in now succeeds only when the exchange is complete, and a failed exchange closes the connection. Affects 1.0.0 to 1.0.3.
- PST and OST: some small crafted stores could still take minutes to read, convert or recover. Messages and folders that share data are now limited together. Affects versions up to 1.0.3.
- Calendar: recurrence rules that can never match end at once, and a long time zone name is no longer hashed again for each date. A program that expands many calendar objects from an untrusted file should still share one `ExpansionBudget` between them, see `docs/recurrence.md`.
- Display HTML, PDF and PNG: the sender's text can no longer reorder or hide what stands around it in the header block, attachment list and calendar card. A grey line beside the message body shows where the sender's own text starts; a sender can still draw something that looks like a header inside that part. The domain of a long address and the extension of a long file name are always shown.

### Changed

- **Every rendered message looks slightly different.** A thin grey line now runs beside the message body wherever a header block, card or attachment list is shown, in HTML, PDF and PNG. Table borders are drawn in grey, as browsers draw them. If you compare rendered pages with ones from an earlier version, they will differ.
- Display HTML: the message body is wrapped in a new element, `div.omx-body`. `DisplayResult.BodyRange` and the sanitised body are unchanged.
- PST and OST: a store whose messages share more than 1 GiB of data, or about 200,000 recipients and attachments, and more than 8 times the size of the file, is cut in one walk, and the cut is reported.
- PST and OST: an item read from blocks that fail their checks shows it in its `Defects`.
- PST and OST recovery: an item is `Live` only when everything in it was read. An item cut by a limit, a missing block or a broken structure is `Partial`, and bytes from a damaged block are no longer given as a body or attachment.
- PST editing: the Deleted Items folder can't be deleted.
- `onemail recover` writes only into an empty directory, and fails on a file that is not a store. `onemail convert` fails when the store can't be read whole or the folder asked for does not exist.
- IMAP: calls that need an extension the server has not announced throw `NotSupportedException` before anything is sent. POP3 `ListAsync` and `UidlAsync` throw on a line they can't read, instead of leaving it out.
- SMTP: a message given as bytes or as a stream with binary parts is sent with BINARYMIME when the server has it. Otherwise it is re-encoded or refused, and its line ends are no longer rewritten.
- Composing: a recipient that is not an address ("not an address", `user@`) throws `ArgumentException` instead of being written as a different one.
- Updated OneRender to 1.11.0, OneHtml to 1.12.0 and OneArchive to 1.2.2.

### Added

- `PstWriteDefectKind.SourceIncomplete` and `MsgWriteDefectKind.SourceIncomplete`: the source of an item written to a PST or MSG file could not be read whole.
- `CompositionDefectKind.OriginalIncomplete`: something of the original did not read whole, and no other entry names it.
- `PstEditFailure.Damaged`: an edit was refused because the folder it touches can't be read whole.

### Fixed

- PST editing: editing a damaged store could remove or alter messages other than the one edited, leave a file that could not be opened for editing again, or never return. An edit that touches a folder whose properties or tables can't be read whole is now refused, and the file stays as it was. Opening for writing refuses a store in which blocks share space, or in which blocks are counted as used by fewer items than use them (`NdbOpenRisks.Damage` allows that one and corrects the counts). A cancelled compaction leaves no partial file. Affects 1.0.0 to 1.0.3.
- PST editing: an edit that fails part-way, because its source or the disk fails, no longer leaves a message missing from its folder or pointing at freed space. After a failed write the store can only be disposed, and the file holds the last commit. An unread item that is moved and then replaced is counted once.
- PST editing: a folder name stored as an 8-bit string stays as it is when the folder is edited. `PstWritableStore.Database` refuses `Commit` and `Rollback` while the store has changes waiting.
- Adding to an existing PST by conversion: the documentation says what a cancelled or failed run leaves in the file, and a write error reaches the caller as it is.
- PST editing: replacing messages and committing while enumerating `View` stopped after the first message without an error.
- Conversions report attachments, bodies and messages that a damaged or oversized source could not give whole (`AttachmentIncomplete`, `SourceDamaged`, `SourceLimit`, `SourceTruncated`). Files and folders that can't be read are named in the report, and the rest is converted.
- A Maildir message that another program renames for its flags is found under its new name.
- Converting a store no longer stops at folder names that are too long for the file system. They are shortened, and the report says so.
- Recovery finds the last blocks of a truncated PST, reads Outlook for Mac entries with a wrong checksum, and gives the surviving bytes of cut attachments. It takes time in proportion to the file.
- Calendar: a time zone with very frequent changes gives the right offset at any date (one gave a time four hours off), and time zone rules that can't be read are reported.
- Calendar: rules and time zones work up to the last day of year 9999 and from the first of year 1, and a very large `INTERVAL` on a daily rule no longer throws.
- Converting a partial Apple Mail message to Outlook formats no longer creates empty attachments.
- Output, value and header limits hold exactly and report what they leave out (`MaxOutputChars`, `MaxMultiValueCount`, `MaxHeaderBytes`). RTF no longer drops the whole paragraph in which a limit stops.
- UTF-16 HTML bodies of Outlook items keep their last character, and a damaged fixed value in a MSG file is read from its own entry.
- Outlook for Mac archives: one entry over a limit no longer loses the entries after it.
- Compacting a PST, or adding to one, keeps folders where they were, whatever its top folder is called.
- Replies and forwards of an original that is not whole name what is missing, and a whole body is no longer reported as not available. One case is not covered yet: a reply to all of a TNEF message whose recipient table is cut short.
- Flowed text: signature separators and quoted replies keep their lines.
- Text can be written in iso-8859-10, -14 and -16. Delivery reports and encoded header lines follow RFC 3464 and RFC 2047 exactly.
- Conversion to TNEF reports lost flags only where flags are lost.
- vCard: values in ISO-2022-JP are decoded, and a home address marked as preferred becomes the mailing address of an Outlook contact. Of several home addresses, the first one listed still fills the home address fields. iCalendar written from Outlook items and Outlook for Mac archives has no trailing NUL in `UID` and correct line ends in time zones.
- SMTP and POP3 authentication keeps to the line limits, raw POP3 commands send UTF-8, and SCRAM with channel binding works with RSASSA-PSS certificates that use SHA-384 or SHA-512.
- IMAP: a message that holds NUL bytes is appended unchanged where the server has BINARY, and refused where it does not.
- Conversions between Outlook items and iCalendar carry a sender who is not the organizer in Outlook's own `X-MS-OLK-SENDER` property, and bodies come back with CRLF line breaks. The standard `SENT-BY` parameter is not used yet, so a delegate named only there is not carried over. Properties of a task that iCalendar has no place for, and a contact photo that is left out, are reported. A Maildir target keeps the first 26 keywords, and a store conversion gives a result for a file it can't read.
- IMAP: line and response limits are exact, invalid sequence sets are refused, skipped literals are reported, and the single part of an embedded message has the right number.

## [1.0.3] - 2026-12-23

### Security

- Rendering to PDF and PNG: a crafted message body could paint a subject, sender and date of its author's choosing over the header OneMail writes, or cover or move the calendar card and attachment list. The header, card and list are now laid out apart from the body, which can't reach them. Affects `RecursiveAI.OneMail.Render` 1.0.0 to 1.0.2.
- `.Client`: when `SaslCredentials.AuthorizationId` names an identity other than the user, only mechanisms that can send it are used, and authentication fails if the server offers none. Before, the connection could be signed in as the user instead, without an error. OAUTHBEARER now sends the identity. Affects 1.0.0 to 1.0.2.
- PST and OST: a small crafted store could take minutes, exhaust memory or fill the disk when it was opened, read, converted or repaired, by listing the same blocks, folders, messages, objects or names many times over. The cost now stays in proportion to the file. What a limit cuts is reported as a defect, and the main limits can be raised in `PstReaderOptions` and `PstRecoveryOptions`. Converting a store in which many messages share the same data can still write many times its size, so give untrusted stores a disk and time budget. Affects 0.2.0-preview.2 to 1.0.2.
- Calendar: a small crafted file with costly recurrence rules or time zone definitions could take gigabytes of memory or run for minutes. Limits now cover each expansion, conversion and card-building call as a whole. Converting a calendar to Outlook items also takes time in proportion to its size. Affects `.Calendar` up to 1.0.2, and conversion and calendar cards from 0.3.0-preview.2 to 1.0.2.
- Display HTML: a crafted message could restyle the text of the page around it through `@font-face`, or put content outside its box when the page placed it inside a `ruby` element. `@font-face` is now removed, and `rp` and `rt` outside `ruby` are unwrapped. An attachment referenced thousands of times is read once. Affects 0.3.0-preview.2 to 1.0.2.

### Fixed

- Forwarding and replying: an attachment that can't be read in full (missing from an Outlook for Mac archive or a partial Apple Mail message, or damaged or cut short in a PST, TNEF or MSG file) is left out and reported as `AttachmentSkipped`, instead of being sent empty or cut. One case is not seen yet, see `docs/composition.md`.
- Forwarding an Outlook message carries its embedded messages, which were sent empty, and forwarding an Outlook for Mac item as an attachment keeps its attachments.
- Converting an Outlook for Mac item whose attachment file is missing from the archive reports `AttachmentWithoutData` and writes no attachment, instead of an empty file.
- Calendar to Outlook: a series with an `UNTIL` date at the end of year 9999, or in a time zone with two one-way changes in a year (for example America/Indiana/Winamac), no longer throws.
- Messages built in memory that attach themselves, or attach one message object very many times, are converted, written and forwarded in bounded time and memory, and what is left out is reported. `MapiMailItem.Defects` no longer overflows the stack on such a message, and putting a MIME entity inside itself throws `ArgumentException` instead of never returning.

### Added

- PST and OST: `PstReaderOptions.MaxExpandedBytes`, `MaxEmbeddedMessages` and `MaxWalkObjects`, `PstRecoveryOptions.MaxRepairBytes`, `MapiDefectKind.DuplicateListing` and `PstRecoveryDefectKind.LimitReached`.
- Calendar: `ExpansionBudget`, `RecurrenceSet.ExpandWith`, `TimeZoneResolver.Budget` and the loss code `TimeZoneRulesNotFollowed`.
- Display HTML: `DisplayResult.BodyRange`, the part of the document that holds the message body.

### Changed

- Display HTML: a sender's web fonts are no longer loaded, even with remote content allowed.
- Rendering: the attachment list may start on a new page, and body content pulled above the start of the body is not shown.
- Forwarding: attached Outlook messages count against `MaxCarriedBytes`, so in a very large forward a later attachment that was sent before can be left out (it is reported).
- Recurrence: a calendar with a great many costly rules can end some series with `IterationLimit`, whose detail is then the event's `UID`. Each event keeps a share of the work that others can't use, and `ExpansionOptions.MaxIterationsWithoutHit` raises the shared part.
- A calendar card, and a conversion to Outlook items, says when a file's own time zone definition was too large to use.

## [1.0.2] - 2026-12-22

### Security

- IMAP with STARTTLS required fails on a `PREAUTH` greeting instead of continuing unencrypted, including over a plain stream the caller secured itself. In the raw IMAP, POP3 and SMTP classes, a refused or failed switch to TLS closes the connection. Affects 1.0.0 and 1.0.1.
- MIME: content added to or changed in a message could contain the delimiter of an enclosing multipart and was written as is, so a receiver could see parts the program never built. When converting an Outlook for Mac archive to EML, the sender of a message could predict the boundary. The writer now gives such a multipart a new boundary, or throws `MimeBoundaryCollisionException` when the caller chose it. Content is never altered. Affects 0.2.0-preview.2 to 1.0.1.
- RTF to HTML: links with a `javascript:`, `vbscript:` or `data:` address, or a path to another host, are no longer written as links. Affects 0.3.0-preview.2 to 1.0.1.
- Structured fields: a crafted jCal object could replace an attendee's address in the iCalendar written from it, and a crafted Outlook item could add recipients to the MIME message written from it. Text placed in such fields is now checked. Affects 0.2.0-preview.2 to 1.0.1.
- Display HTML: a crafted message could make `HtmlSanitizer.Sanitize` and `ToDisplayHtml` put part of its content outside the box meant to hold it, and so cover the page around it. Scripts could not run this way. Affects 0.3.0-preview.2 to 1.0.1.
- Calendar and contacts: a crafted recurrence rule of about 2 KB could take about 1 GB of memory and minutes of processor time, and crafted vCard, jCard or jCal files could take seconds to minutes. These cases are fixed. Affects 0.2.0-preview.2 to 1.0.1.
- PST and OST: a crafted store that lists folders under more than one parent could keep a program walking its folders without end (0.2.0-preview.2 to 1.0.1), and so could repairing a store with deeply nested folders (1.0.0 and 1.0.1). These cases are fixed.

### Fixed

- iCalendar to Outlook: a weekly rule without `WKST` was stored with weeks starting on Sunday instead of Monday (RFC 5545 3.3.10). With `INTERVAL` of 2 or more, events and tasks got instances on other dates when `BYDAY` named Sunday and `DTSTART` was another day, or `DTSTART` was a Sunday and `BYDAY` named other days. Items already converted keep the wrong dates until they are converted again.
- One-off entry IDs (MS-OXCDATA 2.2.5.1): the two option flag bytes were taken in the reverse order. Distribution list members and reply-to addresses written by Outlook and other software were garbled or lost on reading, and the ones OneMail wrote read as 8-bit text elsewhere. Files written by 1.0.1 and earlier still read correctly, and are reported as `MapiDefectKind.OneOffFlagsSwapped`. The other way round, 1.0.1 and earlier misread the entry IDs that this version writes: distribution list members come back garbled there.
- A NUL character in a new header value is refused with an `ArgumentException`, like a line break, on every API that sets or adds a header or parameter value. NUL in parsed input is still read and written back as it was.
- An encoded word whose base64 cannot be decoded without losing something (no base64 character at all, data after the padding, a single left-over character, padding alone) now stays in the text as written, with `InvalidEncodedWordBase64`; before, the undecodable part disappeared. A value that ends inside an encoded word is flagged `MalformedEncodedWord`.
- Text given for a free-text header (`Subject`, `Comments`, `X-` fields and the like) or for a display name that holds `=?` but no encoded word that can be decoded is written as an encoded word, so it reads back as given. A value that holds such a word is taken as already encoded and written as before.
- With a `boundary` parameter ending in a space, a closing delimiter written with the boundary as given (`--a b --`) is recognised.
- An `.emlx` byte count padded with spaces, as Apple Mail writes it, is read. Rewriting writes the count without padding.
- PST in-place editing: a file whose node or block B-tree has keys out of order, repeated or outside the range of the page above is refused as `Damage` instead of being opened and edited. `NdbOpenRisks.Damage` opens it anyway.
- XML documentation of `PstWritableStore` and `NdbEditor` now says what was checked in Outlook.
- PST/OST: an attachment whose attachment table row names another identifier than its subnode is no longer dropped, and attachment subnodes without a row are read; a folder or message whose table row names no node is read from the folder's unlisted node when there is no doubt which. Both report `RowIdMismatch` (`docs/ambiguities.md` P3).
- MSG: a property stream with more entries than `MaxProperties` keeps the first ones instead of none; a multi-valued property over `MaxMultiValueCount` and an oversized named property map keep what is within the limit.
- MSG: a file with 32 levels of embedded messages, which `MsgWriter` writes by default, is opened instead of refused as `CompoundFileInvalid`, as are files with up to 262,144 directory entries. `MsgWriter` refuses (`EmbeddingTooDeep`) a file nested deeper than the 256 storage levels that are read.
- TNEF: properties past `MaxProperties` no longer put the rows that follow out of step, and a property over `MaxMultiValueCount` keeps its first values instead of ending the list.
- PST/OST: reaching the named property or multi-value limit now reports `LimitReached`.
- Outlook to MIME: with `UseTransportHeaders` false, the stored transport headers and the fields only they hold are listed in the loss report (`TransportHeadersNotUsed`) instead of disappearing silently; a TNEF export now lists recipient properties that have no header form.
- MIME: editing a parsed tree could write a delimiter line onto the last line of the content before it. Replacing an attached message dropped the line end before the enclosing boundary, which left the multipart broken; the same could happen when parts were added, removed, moved or replaced around nested multiparts, header-only parts, a preamble or an epilogue, or input cut off without a final line end. Line ends are now added where the new neighbours need them, and unchanged parts are still copied byte for byte.
- IMAP: body section data sent as a quoted string (`BODY[] "tiny"`, RFC 9051 §4.3) is downloaded; `DownloadAsync`, `DownloadBinaryAsync` and `GetMessageAsync` wrote nothing for it. `NIL` is reported as no such section, and `GetSection` returns empty for it.
- IMAP: a `FETCH` response that cannot be read as the requested section (another section, a value that is not a string, literal or `NIL`, an unterminated string) raises `MailProtocolViolationException` instead of yielding nothing or the wrong bytes.
- Display HTML: inline images that together made the output large left the body empty, with `Truncated` false. The message is now shown with every image that fits `MaxInlineImageBytes` and `MaxInlineTotalBytes`, and the others are listed in `UnresolvedReferences`. An image over about 6 MB, allowed by a raised `MaxInlineImageBytes`, is inlined instead of dropped, and a large style sheet is no longer cut when the sanitised output is checked. `Truncated` is set when that check or the text-only fallback cuts content.
- Display HTML: with `PreferText`, a message with no plain-text body showed no body at all. The HTML body is now shown, sanitised as usual.
- SMTP: with `BODY=BINARYMIME`, bare CR and LF inside `Content-Transfer-Encoding: binary` content were turned into CRLF, so the recipient got different bytes. Binary content is now sent as it is (RFC 3030 section 3).

### Added

- `MapiDistributionList.Defects` and `MapiDefectKind.OneOffFlagsSwapped`.

### Changed

- Corrected on 2026-12-05: entries for earlier versions in this file called reviews of OneMail's own code independent. They were done by the project itself, by an engineer who had not written the code, and not by an outside auditor.

## [1.0.1] - 2026-11-05

Documentation only; the code is the same as 1.0.0.

### Changed

- Docs: rulings the specifications leave open are called provisional defaults.
- The README and the package readme now say that writing to an existing PST in place is preview quality and to keep a copy of the file first; a new PST from the builder is not covered by that caveat (`docs/pst-writing.md`, *In place*). The same caveat is on the `AddToExistingPst` row of `docs/fidelity.md`.
- `docs/compatibility.md`: MSG and PST are conversion destinations (they were listed as not yet); Outlook 16.0.20527 opened 58 of 58 written MSG and OFT files (the MSG row said not yet verified); the DBX row says deleted and orphaned messages are read on request; the contacts, conversions and composition notes no longer say that no Outlook has been run; the speed section shows the 1.0 rows; the `.Cryptography` sections say the package is not part of 1.0.
- `docs/fidelity.md`: the store-to-store destination table lists `Msg` and `Pst`, with their flags and dates behaviour and what is skipped.
- `docs/olm.md`: damaged-zip recovery (`OlmReaderOptions.Recovery`) is no longer listed under *Not done*.
- `docs/migrating-from-mimekit.md`: says `RecursiveAI.OneMail.Cryptography` is not part of 1.0.
- Reviews are described as done by an engineer who did not write the code, not as independent (README, package readme, `docs/`).
- The README links its display HTML review relatively instead of to `main`; package readmes already point at the tag of their own version.

## [1.0.0] - 2026-11-05

The first stable release: `RecursiveAI.OneMail`, `.Calendar`, `.Client`, `.Render` and the `onemail` tool (`RecursiveAI.OneMail.Cli`). Everything below accumulated through the previews and is part of it.

`RecursiveAI.OneMail.Cryptography` (S/MIME, OpenPGP, DKIM, ARC) is not in 1.0.0: it depends on OneCrypto, which is still a preview, and a stable package cannot depend on a prerelease. It publishes at the first 1.x release after OneCrypto 1.0. A prerelease version still packs it, and the project stays in the solution, built and tested.

Known gaps, in full in `docs/compatibility.md`: Outlook.com provider rows not yet run; Outlook's signature-validity verdict can't be read unattended; Outlook's repair tool miscounts tables over 65,535 rows; protocol rows are x64 only; `LastVerbExecuted` after a real send is unchecked.

Package validation against 0.3.0-preview.2 reports no breaking change, so no suppressions are needed; the next release validates against 1.0.0.

### Added

- `PgpMimeEncryptOptions.HiddenRecipients` writes the encrypted session key packets without naming their recipients (all-zero key ID), for blind copies.
- `tools/outlook/Make-EcdhWindows.ps1` (Windows' own CMS encoder writing ECDH messages), `Probe-SigUi.ps1` (the signature line of Outlook's reading window through UI Automation), `tools/smime/SmimeInterop` `encrypt-to` and `decrypt-ec`, sender properties on the S/MIME items `outlook-items` writes, and `testdata/smime/outlook-ecdh` with `WindowsEcdhTests` (skipped until the CMS reader accepts NULL parameters on an EC originator key).
- `docs/smime.md`, `docs/compatibility.md`: why Outlook rejected our ECDH messages: Windows decrypts an EC key-agreement message only when the key-wrap algorithm identifier carries NULL parameters, and it writes NULL parameters on the originator key, which the CMS reader did not accept. Both fixes were OneCrypto's and are in 0.4.0-preview.2.
- Borrowing body APIs on `MimePart`: `TryGetRawContentMemory`, `TryGetDecodedContentMemory` (a view of the caller's buffer when no decoding is needed), `GetMaxDecodedContentLength` with `CopyDecodedContentTo(Span<byte>)` and `CopyDecodedContentTo(IBufferWriter<byte>)` (decode into caller memory), and `SetDecodedContentBorrowed` (keeps the caller's memory until the part is written). The existing copying APIs are unchanged. Benchmark rows `BodiesBorrowedRow` and `BuildBorrowedRow` measure them separately.
- `tools/outlook`: `Probe-Items.ps1` (reply/forward threading, flags and vCard import as Outlook does them), `Probe-Smime.ps1` (S/MIME items opened in Outlook with throw-away keys imported and removed), `Copy-Folder.ps1` (a large folder copied inside Outlook, the
  control for the repair tool's 65,535-row limit), `Save-Templates.ps1`; `tools/msg/MsgTool` variant generators (`props`, `prune`, `embedded`, `required`, `mixed`, `modes`, `noindex`, `vcards`); `SmimeInterop outlook-items`.
- `docs/smime.md`, `docs/composition.md`, `docs/pst-writing.md`, `docs/compatibility.md`: what Outlook 16.0.20527 does (S/MIME decryption of RSA recipients; ECDH recipients fail; the repair tool's row limit holds for an Outlook-written 70,000-item folder; conversation indexes).

### Changed

- `.Cryptography` is built on OneCrypto 0.4.0-preview.2. ECDH S/MIME now interoperates with Windows and Outlook in both directions: messages we write carry the NULL key-wrap parameters Windows requires (Outlook 16.0.20527 opens P-256, P-384 and signature + key agreement items), and Windows-written messages, whose originator key has NULL parameters, decrypt (4 of 4, `WindowsEcdhTests` is no longer skipped).
- `docs/openpgp.md`, `docs/compatibility.md`: GnuPG 2.5.24 failing to use an imported Cv25519 secret key is a known external GnuPG issue (keygrip mismatch on import; 2.4.4 20/20, Sequoia 20/20, 2.5.24 0/20), not a defect here; 2.5.24 stays informational.

- Parsed headers of an entity share one array instead of one array each, and the general address parser reuses its token lists across the elements of a list; parse results, defects and written bytes are unchanged.
- MSG writing (`MsgWriterOptions.AddRequiredProperties`, on by default) repairs what Outlook 16 refuses or cannot save a copy of, each reported as `PropertyAdjusted`: a missing message class (`IPM.Note`), a missing store
  support mask on a top-level or embedded message, error-typed properties (left out), a recipient with no type (To), and a model that mixes Unicode and 8-bit strings written as given (the 8-bit strings become Unicode). Details and the evidence in `docs/msg.md`.
- `MsgWriterOptions.Template` gives the root storage the class ID Outlook gives templates (`0006F046-...`).
- PST builder: 8-bit values of columns the template tables declare as Unicode (subject, recipient names) are written as Unicode, `PidTagDisplayTo/Cc/Bcc` are derived from the recipients when absent, and an OLE or raw attachment storage is kept
  as a compound file in a file attachment instead of being dropped (`ObjectStorageDropped` is no longer raised). The store converted from message files scans clean in Outlook's repair tool. The conversion report lists the adjustments as `PstPropertyAdjusted` (they were reported as dropped children before).
- Replies and forwards: a forward of an Outlook item (or of a message with a conversation index) carries `In-Reply-To` and `References` like a reply, and a thread with no index starts with the 22-byte header alone, stamped with the current time (what Outlook 16 does).
- vCard import to a contact follows Outlook 16: an `ADR` fills one slot (a named, free slot first, then Business, Home, Other in order), the mailing address defaults to Business, then Home, then Other, and a `TEL` with no known type is dropped (`NoContactMapping`).


## [0.8.0-preview.1]

### Added

- `MsgWriterOptions.AddRequiredProperties` (above).
- `tools/outlook`: scripts that run Outlook and its repair tool over written stores and message files on a Windows machine with a signed-in desktop session (object-model open and item comparison, repair-tool scans, Outlook-made fixtures including damaged and deleted-from stores), with the comparison against our reader's view; `testdata/pst/outlook-ansi.pst`, a small store Outlook wrote in the ANSI format.
- `tools/providers`: OAuth token minting (Google loopback with PKCE, Microsoft device code) and a provider smoke runner for Gmail and Outlook.com over SMTP, IMAP and POP3; setup and endpoints in `docs/providers.md`.

### Changed

- MIME hot paths, tuned against the native reference (details and numbers in `docs/benchmarks.md`). Base64 bodies decode in bulk: lines of one width are cut out at their stride and handed to the BCL's vectorised decoder, `GetDecodedContent()` sizes its result from the body's layout, and decoding streams borrow their buffers from the pool (the 6 MB message's bodies: 8.1 ms and 16.8 MB allocated before, about 0.8 ms and 4.5 MB after; byte-identical to the byte-at-a-time decoder on randomised and fuzzed inputs, damaged ones included). `SetDecodedContent` with base64 keeps the attachment once and encodes it as the part is written or read (a message with a 1 MB attachment: 397 us and 2.7 MB before, 141 us and 1.0 MB after). Plain address lists and dates in the usual form are read straight from the bytes, header look-ups no longer build a string for every header, and parsing allocates less (parse plus five decoded headers of a typical message: 2.9 to 3.5 us before, 1.4 to 1.6 us after). Everything else goes through the same general parsers; parse results, defects and written bytes are unchanged (517,401 of 517,401 Enron dumps byte-identical).
- PST writing is now checked against Outlook and its repair tool, and the writer follows what they require beyond MS-PST (the list is in `docs/pst-writing.md`): the header's NID counters reach the highest index in use and embedded messages take message NIDs, the receive-folder, outgoing-queue, template and search tables and nodes Outlook looks for exist, table columns sort as unsigned tags, hierarchy rows carry cells only for properties the folder has, `PidTagMessageSize` and `PidTagAttachSize` are the sizes Outlook computes (and are recomputed on every write), `PidTagMessageClass` is always a Unicode string, `MSGFLAG_HASATTACH` follows the attachments in both directions, heap blocks are full except the last and a row matrix's last block is never padded, and a recipient with no `PidTagRecipientType` is written as To. The builder set, the in-place and compacted stores and a 100,000-row folder (before and after row-by-row edits) open in Outlook with the folders and items our reader shows, and the repair tool reports only the minor findings it also reports on stores Outlook wrote.
- The in-place editor refuses to move or delete the top-level folders of a store (the top of the store, the search root, the spam search folder) and to move anything into the root (`PstEditFailure.InvalidFolderOperation`): Outlook's repair tool rejects a store where they have another parent.
- PST and OST reading: the row index of an ANSI table has 2-byte values (MS-PST 2.3.4.3), and a `PtypString8` value ends at its first NUL (Outlook's ANSI stores keep stale bytes after it). Both were found on a store Outlook wrote in the ANSI format, which is now in `testdata/pst`.
- MSG writing adds `PidTagRowid` to recipients and `PidTagAttachNumber` to attachments that lack them (Outlook cannot save the first or open the second) and splits a PST item's U+0001 subject prefix into `PidTagSubject`, `PidTagSubjectPrefix` and `PidTagNormalizedSubject`; each is reported as `PropertyAdjusted`. `MsgWriterOptions.AddRequiredProperties` (default true) turns it off.
- `TransferEncoder.Base64` encodes once and spreads the 76-character lines in place instead of calling the encoder per line and copying the result: building a message with a 1 MB attachment, 750 us to 445 us and 4.1 MB to 2.7 MB allocated (x64, indicative).
- The test servers script turns off podman's per-container session keyring and stops podman's pause helper after each run, so repeated runs can no longer use up the user's kernel key quota.
- `VCardView.Emails`, `Phones`, `Urls`, `Addresses` and the other typed lists count their properties when asked and build an item the first time it is read, so counting costs a scan of the card: vCard parse with a typed pass over 10,000 cards, 79.7 ms to 55.8 ms (comparator 67.2 ms), 5,500 to 4,000 bytes per card (Apple M2, indicative).
- In-place PST writing changes a big folder's contents, associated-contents and hierarchy tables row by row at commit instead of writing them whole: with 100,000 rows a one-item add commits in about 0.15 s instead of 2.5 s and writes 0.2 MiB instead of 33 MiB; with 600,000 rows 0.45 s instead of 10.7 s (`docs/benchmarks.md`, `docs/pst-writing.md`). `DeleteMessage` and `MoveMessage` no longer read the folder's table again for every call. Small tables, tables of other layouts and large change sets are still written whole, with the same results.
- `RecursiveAI.OneCrypto` 0.4.0-preview.1 (was 0.1.0-preview.1), plus `RecursiveAI.OneCrypto.OpenPgp`, for `.Cryptography`.
- Protocol clients allocate far less: IMAP `FetchAsync` decodes plain FETCH lines in place (about 1 KB per message for UID, FLAGS, INTERNALDATE and ENVELOPE against about 7 KB), downloads allocate a constant amount whatever the number of reads, SMTP sending and POP3 listings drop their per-message temporaries (about 10 KB per 4 KB message sent, from about 30 KB). Read and write time limits are checked by one coarse timer per direction, so a stall fails after 1 to 1.25 times the limit.

### Added

- `tests/Wasm`: the format-core tests (core and Calendar: everything under `tests/OneMail.Tests` except protocols, cryptography, rendering and the command-line tool) run in headless Chromium on `browser-wasm` through a small runner (`tests/Wasm/run.sh`). A test that needs something the browser lacks carries `[Trait("Platform", "native")]` with a `Reason` and is counted as an exclusion.
- Samples for every happy-path task (`samples/ParseMessage`, `OpenStore`, `Convert`, `Sending`, `Imap`, `Display`, `ReplyAndSend`, plus `Reading`), `docs/migrating-from-mimekit.md` (a map from MimeKit and MailKit calls to OneMail's, and the behavioural differences) and a README quick start.
- `DisplayOptions.WithStatusBanner(...)`: a copy of the options with the status banner replaced; `PgpDisplay` and `SmimeDisplay` use it instead of copying every field.
- S/MIME in Thunderbird: `tools/thunderbird/smime.py` imports the test CA and the user's PKCS #12 file into the headless Thunderbird 159.0's certificate store and opens our signed, encrypted and signed+encrypted messages (RSA-2048, RSA-3072, ECDSA P-256; 15/15, and an untrusted-CA control 3/3), and has Thunderbird write signed, encrypted and combined messages that OneMail verifies and decrypts (9/9). `SmimeInterop thunderbird` writes the vectors; both sets are committed in `testdata/smime/vectors` and read back by `SmimeInteropVectors`.
- `SmimeDisplay.ToDisplayHtml(SmimeResult)` and `SmimeDisplay.StatusHtml`: a display with a status block (signer, chain, sender match, encryption, parts outside the signature, weak algorithms) through `DisplayOptions.StatusBanner`, never showing unsigned wrapper parts as signed.
- Thunderbird interoperability for OpenPGP mail: `tools/thunderbird` runs the pinned Thunderbird 159.0 release headless, opens our PGP/MIME messages (signed, encrypted, combined, sign-then-encrypt) and has it write signed, encrypted and combined messages that `PgpInteropVectors` reads back from `testdata/openpgp/vectors/thunderbird`.
- OpenPGP follow-ups (`docs/openpgp.md`): protected headers on write (`PgpProtectedHeaders`, `PgpMimeSignOptions.ProtectedHeaders`, `PgpMimeEncryptOptions.ProtectedHeaders`, optional obscured outer `Subject`); `PgpIssue.ProtectedRecipientMismatch` and `ProtectedRecipientsMissing` for surreptitious forwarding (`PgpOpenOptions.RecipientAddresses`); attached public keys (`PgpResult.AttachedKeys`) and encrypted attachments (`OpenPgpAttachments`, `PgpMimeProcessor.OpenAttachment`); inline OpenPGP in HTML parts; `PgpDisplay.ToDisplayHtml` with `DisplayOptions.StatusBanner` for the security status; `PgpWkdKeySource` over OneCrypto's Web Key Directory client (`RecursiveAI.OneCrypto.Online` 0.4.0-preview.1 is now a dependency of `.Cryptography`). Public enums gained members at the end.
- The calendar card now covers Outlook for Mac tasks (`CalendarCard.FromItem`).
- `DkimSignatureResult.CheckAlignment` (signing domain against the From domain: `DkimAlignment.Exact`, `ParentOrChild`, `None`; no policy), `CachingTxtResolver` with `TxtLookupResult.Ttl` (filled by `DnsTxtClient` from the answer's TTLs) for DKIM key lookups, and `DbxRecoveryDefect.NotOnDeletedList` (freed DBX segments the deleted-message list does not reach are now found by the scan and tagged `FreeSpace`). `ArcSealer.SealAsync` refuses a passed chain status that cannot fit the message (`none` over a chain, or a verdict with no chain); a passed status is otherwise the caller's assertion and is documented as trusted.
- `tools/fuzz/fetch.sh` fetches libfuzzer-dotnet and SharpFuzz.CommandLine by pinned version and hash; `tools/oracles/light.sh` builds the oracle drivers on a fresh workspace; the libpff comparison pairs items with equal times, size and flags by subject too.
- `TableContextEditor` and `TableEditUnsupportedException` (`RecursiveAI.OneMail.Pst.Ltp`): add, replace and remove rows of an existing table context node inside an `NdbEditor` transaction without writing the rest of the table (`docs/pst-ltp.md`).
- OpenPGP mail in `RecursiveAI.OneMail.Cryptography.OpenPgp` (`docs/openpgp.md`): PGP/MIME signing, encrypting (encrypt-only, combined, sign-then-encrypt) and opening (`PgpMimeSigner`, `PgpMimeEncryptor`, `PgpMimeProcessor`, structured `PgpResult`), inline cleartext-signed and armored bodies with typed repair issues, protected headers, `PgpAutocrypt`, `IPgpKeySource`; built on OneCrypto 0.4.0-preview.1. Interop vectors with GnuPG and Sequoia in `testdata/openpgp` (`tools/openpgp`), fuzz target `pgp-mime`, AOT smoke check.
- `bench/ProtocolRows` and `bench/run-protocol-rows.sh`: the IMAP fetch and SMTP send rows against MailKit 4.18.2 on local Dovecot and Postfix (`docs/benchmarks.md`, Protocol rows); fuzz target `imap-fetch`.
- Android and iOS smoke apps (`smoke/Android`, `smoke/iOS`; `smoke/Mobile.props` is what they share) with `run-emulator.sh` and `run-simulator.sh`: build trimmed in Release with warnings as errors, run the NativeAOT smoke app's checks on an emulator or simulator and exit 0 only on `mobile smoke: ok`. CI builds the Android app. `smoke/Aot` gained `Program.Run()` so the three apps share one set of checks.
- `OutgoingMessage.Utf8Headers` and `CompositionOptions.Utf8Headers`: write display names, the subject and file names as raw UTF-8 (RFC 6532) for an SMTPUTF8 transport; the default stays ASCII. `PstEditException` with `PstEditFailure` (`FolderNotFound`, `ItemNotFound`, `InvalidFolderOperation`, `NidSpaceExhausted`): the typed refusal of an edit to an open PST, thrown before anything is written.
- PST and OST recovery (`RecursiveAI.OneMail.Pst.Recovery.PstRecovery`, `docs/recovery.md`): recovers what a damaged store still holds without its header, B-trees, allocation maps or density list, from a scan of its pages and blocks (generation and encoding inferred when the header is destroyed; the newest leaf page of the node tree wins; entries of damaged pages kept only when the blocks they name are whole), returns each message with a `RecoveryProvenance` (`Live` only when the store's own node tree reaches it; `Orphaned` for entries rebuilt from the scan), and with `PstRecoveryOptions.Forensic` also `SoftDeleted` messages, stale and superseded nodes and `FreeSpace` blocks. `RepairTo` writes a new Unicode PST through `PstBuilder` (items in their folders, deleted ones under `Recovered/<tag>`, provenance as named properties, a JSON report; values that cannot be read in full are dropped and listed). `onemail recover` takes `.pst` and `.ost` (`--forensic`, `--pst` for a destroyed header). `MapiMailItem.Recovery` carries the provenance. `NdbFile.Scan` now also finds a live block written over a stale page (a page trailer with a failing checksum no longer hides the blocks in its unit). Ambiguities PR1 to PR8, fuzz target `pst-recovery`, `tools/recovery/check-pst.sh` and `memory-pst.sh`, `PstOracle pstdamage|pstrecover|pstcampaign`.
- Forensic recovery, opt-in, never writing to its input (`docs/recovery.md`). `RecursiveAI.OneMail.Recovery`: `RecoveryProvenance` (tag `Live`, `SoftDeleted`, `Orphaned`, `FreeSpace`, `Partial`; source byte ranges, lost ranges, qualifying defects, PST `Nid`/`Bid` locators) reached through the new default member `IMailItem.Recovery`.
- `DbxReader.RecoverDeleted`: messages freed by Outlook Express (rebuilt from the deleted-message list and the old next pointers that survive in freed segments) and chains no index entry reaches; nothing a live read lists is returned. `OlmReaderOptions.Recovery` and `OlmArchive.Damage`: damaged OLM archives open through OneArchive's zip recovery mode, damage records become defects and items from damaged entries are tagged `Partial`.
- Span-level `TryParse` for tools that find pieces elsewhere than a file's own structure puts them: `MimeHeaderBlock.TryParse`, `MimeEntity.TryParse`, `NdbSpan.TryParsePage` and `TryParseBlock`, `DbxSpan.TryParseSegment` and `TryParseRecord`, `CfbSpan.TryParseHeader` and `TryParseDirectoryEntry`.
- `onemail recover`: DBX and OLM recovery with a JSON provenance report; `tools/recovery` (damaged OLM variants, DBX recovery checks against `undbx -r`), `DbxBuild.Deleted`/`Unlinked` in the test builder, fuzz targets `span-ndb`, `span-mime`, `span-cfb`, `dbx-recovery`, `olm-recovery`.

- In-place writing of existing Unicode PSTs (preview; the commit path has had the project's own review (not an external audit), see `docs/pst-writing.md`, *Review*): `PstStore.OpenForWriting` returns a `PstWritableStore` with `AddMessage`, `ReplaceMessage`, `MoveMessage`, `DeleteMessage`, `CreateFolder`, `RenameFolder`, `MoveFolder`, `DeleteFolder`, `Commit` and `Rollback`; `NdbEditor` (`.Pst.Ndb`) is the node-database layer under it: exclusive open, header CRC, allocation-map and density-list checks with typed refusals (`NdbEditRefusedException`, `NdbOpenRisks`), allocation from the maps with growth by range, copy-on-write B-trees with splits and merges, block reference counts, zeroing of freed space (opt out with `ZeroFreedSpace`), and a commit that switches the header once so a stop leaves the old or the new state. `docs/pst-writing.md` has the sequence.
- `PstCompaction.CompactAsync` streams a PST into a new, smaller file; `StoreConversionOptions.AddToExistingPst` makes `Mail.ConvertAsync(..., ConvertFormat.Pst, existingPst)` add the converted items to that PST in place and commit when the conversion completes.
- `tests/Durability` and `tools/pst/inplace-check.sh`: power-cut replays of every write and barrier of a scenario, process kills, and a random-operation soak.
- `INdbNodeSink`: where the PST object writers put nodes (a new file's writer or an editor).

- `OutlookNames.RecurrenceType` (`PidLidRecurrenceType`) and `OutlookNames.CounterProposal` (`PidLidAppointmentCounterProposal`).
- iCalendar to Outlook item: `METHOD:COUNTER` becomes a tentative response with the counter-proposal flag (and back); an RDATE paired with an EXDATE becomes a moved instance; a daily rule on weekdays, a yearly `BYMONTHDAY` with no month and one day, and a task's weekly, monthly and yearly rules are now carried; new loss entries say what an Outlook item cannot hold of attendees (`AttendeeRoleNotCarried`, `AttendeeTypeApproximated`, `PartstatNotCarried`, `RsvpIsPerMessage`), of STATUS (`StatusNotExported`), of a series (`SubMinuteTimeDropped`, `RangeThisAndFutureNotCarried`, `RdatePeriodNotCarried`) and of duplicate UIDs (`DuplicateUidNotConverted`); a rule Outlook cannot express reports which part (`RecurrenceNotMapped`), listed in `docs/conversion.md`.
- `tools/oxocal`: `OxocalTool icsdiff` and `itemdiff` compare an iCalendar or an Outlook item with its round trip field by field and classify every difference as reported or unreported; `ics-roundtrip-checks.sh` adds the expansion oracles on the exported iCalendar.
- `PstBuilder` (`RecursiveAI.OneMail.Pst.Messaging`) and `PstFileWriter` (`.Pst.Ndb`): write a new Unicode PST from folders and MAPI items handed over one at a time, in constant memory. The file writer places blocks as they are made, builds the block and node B-trees bottom-up (the node tree from sorted runs), and writes the allocation, page, free and free-page maps, the density list and the header last, so a stopped build leaves a file every reader refuses. The builder writes the mandatory nodes, folders with their hierarchy, contents and associated tables, messages with recipient and attachment tables, embedded messages, large values in subnodes, and the name-to-ID map with its hash buckets; every property is written as it is, and what it adds, renumbers or leaves out is listed in `PstBuilder.Defects`. `ConvertFormat.Pst`, `onemail convert --to pst` and `StoreEntry.Message` carry the same through `Mail.ConvertAsync`. `HeapNodeBuilder` and `TableContextBuilder` can write a heap's blocks as they fill, and `NdbBlockBuilder.DataTreeWriter` reserves a leaf's BID before its bytes. Outlook opening the files is not yet verified. See `docs/pst-writing.md`.
- S/MIME in `RecursiveAI.OneMail.Cryptography` (`Smime` namespace, preview): `SmimeSigner` (multipart/signed with a detached signature and opaque signed-data; RSA PKCS #1, RSA-PSS, ECDSA, Ed25519; SMIMECapabilities and encryption-key-preference attributes; weak algorithms refused), `SmimeEncryptor` (enveloped-data and authEnveloped-data; RSA-OAEP key transport, ECDH/X25519 key agreement), and `SmimeProcessor.Open`, which verifies and decrypts nested layers (signed, encrypted, compressed, triple-wrapped) into a structured `SmimeResult`: per-signer status with OneCrypto's rule checks, the exact covered bytes and their place in the source, what lies outside the signature, certificate-versus-sender match, optional chain validation (nothing trusted implicitly), weak-algorithm flags and the inner message in the shared view. `SmimeOutlook` opens `IPM.Note.SMIME` and `IPM.Note.SMIME.MultipartSigned` items (MS-OXOSMIME). CMS work is OneCrypto's. Ambiguities SM1 to SM8, `docs/smime.md`, the `smime-structure` fuzz target and `tools/smime` (OpenSSL and MimeKit interop, RFC 9216 example keys, corpus scan).
- `RecursiveAI.OneMail.Client` (new package, preview): the raw protocol layer under IMAP, SMTP and POP3: connections with implicit TLS, STARTTLS/STLS (refused when the server sent data after the acknowledgement), certificate hooks, ALPN/SNI, timeouts and `COMPRESS=DEFLATE`; IMAP command builder and a response reader that parses every line into a typed tree with FETCH literals streamed (`MimeReader` over a `BODY[]` literal); SMTP reply reader, pipelining, dot-stuffing and BDAT; POP3 responses and dot-unstuffed bodies; SASL framework with PLAIN; a trace with credentials redacted; limits on by default. See `docs/client-protocol.md`.
- `SmtpClient` (`RecursiveAI.OneMail.Client.Smtp`, preview): SMTP submission with STARTTLS (required by default) or implicit TLS, EHLO/HELO fallback, authentication, PIPELINING, CHUNKING/BDAT, SIZE checked before sending, 8BITMIME with a downgrade to quoted-printable/base64 that refuses signed messages, SMTPUTF8, DSN, REQUIRETLS, a structured `SmtpSendResult` with a reply and enhanced status code for every recipient, a streamed message source (MIME tree, bytes or stream), `Bcc` kept out of the transmitted headers, and session reuse with RSET. `docs/smtp.md`.
- SASL mechanisms (`Client.Sasl`): LOGIN, CRAM-MD5, SCRAM-SHA-1/256 and `-PLUS` (tls-server-end-point), XOAUTH2, OAUTHBEARER, NTLMv2 on our own `Md4`, GSSAPI and GSS-SPNEGO through `NegotiateAuthentication`, and `SaslMechanisms.Select` (strongest offered that the credentials allow; PLAIN/LOGIN never without TLS unless allowed). `SaslMechanism.IsLegacy`. `docs/sasl.md` with per-provider token notes.
- `Mail.SendAsync` (extension on `Mail` in `RecursiveAI.OneMail.Client`): connect, send, QUIT in one call, and `OutgoingMessage` (`RecursiveAI.OneMail.Composition`): a new message from addresses, subject, text, HTML and attachments, with RFC 2047/2231 encoding of non-ASCII names.
- The test server scripts: the SMTP sink keeps what it receives, the Postfix guest relays to it and has a legacy listener without 8BITMIME, PIPELINING and CHUNKING, and Dovecot and the guest offer CRAM-MD5 and SCRAM.
- `ImapClient` and `Pop3Client` (`RecursiveAI.OneMail.Client`, preview), the typed clients on the raw protocol layer. IMAP: login by SASL PLAIN or LOGIN, `ENABLE`, `ID`, `NAMESPACE`, `LIST`/`LSUB`/`LIST-EXTENDED` with `SPECIAL-USE` and `LIST-STATUS`, `STATUS`, `SELECT`/`EXAMINE` with `CONDSTORE` and `QRESYNC` into a selected-mailbox model kept current by every unsolicited response (`EXISTS`, `EXPUNGE`, `VANISHED`, flag `FETCH`) and an `EventReceived` event, `FETCH` as an `IAsyncEnumerable` (envelope, flags, `BODYSTRUCTURE`, buffered sections, `BINARY`, `CHANGEDSINCE`), `DownloadAsync` and `GetMessageAsync` that stream a literal from the socket to a stream or into the MIME model, `SEARCH` with `ESEARCH`, `SORT`, `THREAD`, `STORE` (with `UNCHANGEDSINCE`), `COPY`/`MOVE` with the `COPYUID` mapping, `EXPUNGE`/`UID EXPUNGE`, `APPEND` with `APPENDLIMIT`, `MULTIAPPEND` and stream bodies, `IDLE` as an async stream of events that ends with `DONE` instead of a cancelled read, `COMPRESS=DEFLATE`, `UTF8=ACCEPT`. POP3: `STLS`, `USER`/`PASS`, SASL, `APOP`, `STAT`, `LIST`, `UIDL`, `RETR` and `TOP` into the MIME model, pipelined `RETR` and `DELE`, `RSET`, `QUIT`. Async-first with synchronous twins; `docs/imap.md`, `docs/pop3.md` (with the MailKit call tables).
- `Pop3RawConnection.SendAsync`, `FlushAsync` and `ReadMultilineAsync`: write several commands, then read their replies (PIPELINING).
- `tools/oracles/imap-compare`: times this library's IMAP fetches against MailKit on one server (indicative).
- Container test servers: Dovecot polls for other sessions' changes every second and Cyrus keeps 8-bit header bytes, so IDLE and byte-identical round trips can be tested against them.

### Fixed

- `OutgoingMessage` wrote a display name that mixed non-ASCII and ASCII words with only the non-ASCII words encoded, so a comma, quote or `@` in the plain part could corrupt the address list. It now encodes a non-ASCII name as a whole, as the reply and forward builders already did (both now share one formatter). 200 composed messages read back identically through OneMail, MimeKit and Go and, apart from Python's known reading of raw UTF-8, Python (`docs/composition.md`).
- `PstBuilder` wrote the header's per-type NID counters as the next index to hand out; MS-PST 2.2.2.6 defines them as the last one allocated, which is what Outlook-written files hold.
- `PstWritableStore` refused edits (missing folder or item, moving the root or a folder into itself, no NID left) with `ArgumentException` or `InvalidOperationException`; they are `PstEditException` now. `ReplaceMessage` writes the new item before it touches the folder's row.
- The calendar card and `MimeMailItem.CalendarParts` missed an .ics attachment typed `application/ics`.
- OLM recovery decompressed each record entry twice (once to judge damage, once to read the records); it decompresses once.
- `docs/ambiguities.md`: the PST/LTP rows are LT1 to LT4; they shared L1 to L4 with the MIME line-end rows. `docs/pst-writing.md` says why the exclusive open is advisory on Linux and macOS. `docs/compatibility.md` S/MIME results refreshed.
- In-place writing, found by the project's own review of the commit path (`docs/pst-writing.md`, *Review*):
  - A header with valid checksums and a lowered `ibFileEof` made `NdbEditor.Open` cut the file at that size without any opt-in, destroying everything after it. Both B-trees are now walked when the file is opened, and a file whose pages or blocks lie outside the recorded size, or whose size is not a size, is refused (`NdbRefusalReason.Damage`, never allowable); the file is cut only after that proof.
  - Allocation maps that add up but call space free that a tree reaches are refused (`AllocationMaps`; with the flag the maps are rebuilt) instead of being allocated from over live data.
  - A damaged `ibAMapLast` or `ibFileEof` could make a rebuild loop over a made-up number of ranges, or the next commit grow the file to it; sizes are now clamped to the file's length.
  - Index pages naming themselves or an ancestor, or at the wrong level, looped forever; levels are enforced on every step and a page reached twice stops the walk. A damaged page is found when the file is opened, not half-way through an edit (typed refusal, not `InvalidDataException` or `ArgumentOutOfRangeException`).
  - A header whose `bidNextB`/`bidNextP` lagged the trees (for example after a torn header write) made new blocks reuse BIDs in use; both are raised above what the trees use.
  - A block-tree entry whose size disagreed with the block's own trailer made freeing zero the neighbouring blocks; such a block is now left allocated.
  - `DeleteFolder` followed a hierarchy row naming any folder, so a damaged table could delete an unrelated folder or recurse forever; only folders whose node says they are children are followed, each once.
  - New NIDs started at the header's counter instead of after it. MS-PST 2.2.2.6 makes `rgnid` the last index allocated, and a file Outlook wrote uses the counter's own value for the embedded message of an attachment (a subnode), so the first item added to such a file took that embedded message's NID and the libpff tools exported the new item in its place (9 of 40 sampled leftovers of the Outlook-written test file differed; 0 of 87 after the fix).
  - A rolled-back transaction that had grown the file left its writes past the recorded end; they are cut off.
- `tests/OneMail.Tests` `NdbChecker`: an independent recomputation of references, space in use, free counts, density list and BID counters from the two trees, used by the durability runner and the soak.

- Moving a folder twice in one in-place commit (or away and back) left a stale row in the intermediate parent's hierarchy table and a wrong subfolder flag; found by the 1,000-operation soak.
- PST allocation map bits count from the **high** bit of each byte, as in files Outlook wrote; the builder wrote them from the low bit, so a program that trusted the maps of a builder-written file saw the wrong slots as used. `NdbFile.IsAllocated` has the same fix.
- iCalendar to Outlook item: a series that ends by `UNTIL` no longer counts a last day whose start is after `UNTIL`; a yearly rule whose `BYMONTH` is not the month of DTSTART keeps its month; a yearly rule with `BYMONTHDAY` and no `BYMONTH` is every month, as RFC 5545 says, instead of the month of DTSTART; `BYHOUR` and `BYMINUTE` set the series' time; a first instance moved to the first allowed day keeps its length; the sender of a REPLY is the attendee and the recipient the organizer.
- A series across a change of its zone's daylight saving rules (New York in 2007, Sydney in 2008) was an hour out in the affected weeks after conversion: the item now carries one time zone rule per change and the export writes them back.
- An Outlook item whose PidLidTimeZoneStruct holds a rule no VTIMEZONE can state (found by the fuzzer) made the export throw `InvalidOperationException`; the item now reads as having no zone, with a `ValueOutOfRange` defect.
- Outlook item to iCalendar: PidLidRecurrenceType, the end-display time zone, PidLidResponseStatus and PidLidIsException are reported as derived, not as properties iCalendar cannot hold.

### Security

- DKIM: a signature no longer passes while the message holds a `From` field it does not cover (`DkimReason.UnsignedFromHeader`; `DkimVerifierOptions.AllowUnsignedFromInstances` restores the old result), or while `l=` leaves content after the signed part of the body (`DkimReason.BodyLengthLimited`; `AllowBodyLengthLimit` restores it). `DkimSignatureResult.UnsignedHeaderInstances` and the `UnsignedHeaderInstances` warning name any header in `h=` that the message holds more often than the signature covers.
- DKIM and ARC: a message with more than `DkimVerifierOptions.MaxHeaderFields` (10,000) header fields is not verified (`DkimReason.TooManyHeaders`, a failed ARC chain); header selection no longer scans every field once per name in `h=`.
- `DkimSigner` refuses header names that could add tags to the signature.
- S/MIME: a signed layer succeeds only when every signer's chain was built to a caller-supplied anchor; with none it ends as `UntrustedChain` and `SmimeResult.Succeeded` is false, because anyone can sign with a certificate they made themselves. `SmimeOpenOptions.AllowUntrustedSigner` opts out. `SmimeSignerResult.IsTrusted`, `SmimeSignedLayer.IsTrusted` and `SmimeResult.IsTrusted` say whether a chain to a caller-supplied anchor was built (false under the opt-out). `SmimeResult.Succeeded` is false for a signed part inside an unsigned wrapper. The sender check compares the signed entity's own `From` when it has one, and a `From` naming a mailbox the certificate does not cover is a mismatch. Platform decryption errors after a recipient matched report as `DecryptionFailed` like every other failure. The default CMS content and decompression limits are 256 MiB.
- OpenPGP mail: headers repeated inside an encrypted message with no signature are no longer treated as protected or shown as the message's headers (`InnerItem` keeps the outer ones); they count only when `PgpResult.IsAuthenticated`. `PgpSignerResult.UserIdMatchesSender` and `PgpKeySource.ResolveRecipientsAsync` count only User IDs that the certificate's own key certified and had not revoked, and the sender match needs every `From` address named. New `PgpResult.IsSenderAuthenticated`. `micalg` is quoted when several hashes are listed. `PgpMimeEncryptor.Encrypt` rejects a `Boundary` that occurs in the ciphertext.

## [0.4.0-preview.1]

On the local feed. Bodies, display and conversion close with this preview: RTF to HTML, HTML and text, best body, display HTML with the project's own security review passed, the calendar card, the Render package, conversions with loss reports, replies and forwards. It also carries the first Outlook writing (MSG and OFT, PST write primitives), opt-in recovery of damaged MSG files, and DKIM and ARC in the Cryptography package. What is checked, and the known gaps, are in [docs/compatibility.md](docs/compatibility.md).

### Added

- `MsgWriter` (`RecursiveAI.OneMail.Msg`): writes MSG and OFT files from the MAPI model (named properties, recipients, attachments, embedded messages, OLE storages), Unicode or code page strings, limits checked before the first byte, large attachment data copied from the caller's stream (`MapiStreamValue`). Outlook opening the files is not yet verified.
- `ConvertFormat.Msg`, `StoreConverter` and `onemail convert --to msg`: any readable store to MSG files with loss reports.
- `MapiDistributionList.Create` and `Notes.MapiNote`: builders for distribution list and sticky note items.

- PST write primitives, the layer under the Unicode PST builder (Unicode, 512-byte pages; nothing is placed in a file yet). `RecursiveAI.OneMail.Pst.Ndb`: `NdbBlockBuilder` makes data blocks with their trailers and CRCs (none, permute and cyclic encodings), data trees (XBLOCK and XXBLOCK, from a span, a stream or blocks the caller sizes) and subnode trees (SLBLOCK and SIBLOCK), handing each `NdbBlock` to an `INdbBlockSink` with a BID from an `IBidAllocator` (`SequentialBidAllocator`); the signature is filled in for the offset the caller chooses. `RecursiveAI.OneMail.Pst.Ltp`: `HeapNodeBuilder` (HIDs, page maps, fill levels, multi-block heaps), `BthTreeBuilder` (any key and entry size, index levels), `PropertyContextBuilder` (inline, heap or subnode values by size, streaming for large ones) and `TableContextBuilder` (columns, row matrix in the heap or a subnode, row index, rows streamed block by block), each result an `LtpNodeResult`. Every property and table context of the Tika PSTs and the CFReDS OST rebuilds and reads back identical. See `docs/pst-ndb.md` and `docs/pst-ltp.md`.

- `RecursiveAI.OneMail.Cryptography` (new package, preview): DKIM signing and verification (RFC 6376, RFC 8301, RSA-SHA256 and Ed25519-SHA256 per RFC 8463) with structured per-signature results, ARC chain validation and sealing (RFC 8617), a pluggable `ITxtResolver`, and `DnsTxtClient` (DNS TXT over UDP with TCP fallback, no DNSSEC). RSA runs on the base class library, Ed25519 on `RecursiveAI.OneCrypto` 0.1.0-preview.1. New signatures refuse RSA under 2048 bits and rsa-sha1. See `docs/dkim-arc.md`.

- `MsgReaderOptions.Recovery` (and `MaxRecoveryBytes`) opens a damaged MSG or OFT through OneArchive's compound file recovery; `MsgFile.IsRecovered`; new defect kinds `CompoundFileRecovered`, `CompoundFileDamage` (file offset, damage kind, entry, length) and `StreamDamaged` (kept against declared bytes). Strict stays the default and reads exactly as before
- `RecursiveAI.OneMail.Render`: `ToPdfAsync` and `ToPngAsync` on any item render the display HTML to a tagged PDF or PNG pages through OneRender, with page size and margins, header and attachment-list switches, fonts, PNG scale and page range, limits on pages and time, and a loader that decodes `data:` URIs and fetches nothing else. See `docs/render.md`.
- `onemail inspect` reads ICS, vCard, jCal, jCard, xCal and xCard files: the number of calendars or cards, the kinds of components in them and the reader's defects (`--json` and `--defects` supported).
- Bodies (`RecursiveAI.OneMail.Bodies`): HTML to text on OneHtml's DOM (blocks, lists, tables, quotes, links, images, `pre`, hidden content, optional wrapping, limits), text to HTML with quote levels and conservative links, `format=flowed` decode and encode (RFC 3676, DelSp), and best-body selection across MIME, Outlook, TNEF, OLM and DBX items (`BodySelector`, `IMailItem.BestBody`). Every body carries one `MailBody.Origin` (stored, RTF-encapsulated, RTF-converted, HTML-to-text, text-to-HTML, flowed-decoded); a reply to an HTML-only message now carries a text alternative made from its HTML.

### Security

- Display HTML had the project's own security review (not an external audit) (see `docs/display-html.md`, *Review*): no script execution, no fetch under the Block policy and no escape from the scope box in Chrome or Firefox. Fixed on the way: quadratic link-bracket trimming in plain-text display and per-reference part scans in `cid:`/location resolution (both denial of service on crafted input); control characters are no longer written; `format=flowed` quote depth is capped at 32; verify passes keep only URLs the first pass wrote; a parenthesis glued to a CSS value token is refused.

### Changed

- OLM archives open OneArchive's zip reader with `LazyDirectory`, so the zip reader no longer holds the central directory: peak working set 185 MiB instead of 234 MiB over 133,345 entries; items are unchanged

## [0.3.0-preview.2]

A fix release for 0.2.0-preview.2, on top of 0.3.0-preview.1.

### Added

- `RecursiveAI.OneMail.Display.CalendarCard`: the compact card mail clients show for a calendar object, as an HTML fragment and as plain text. It covers iMIP/iTIP methods (invitation, update, cancellation, reply, counter-proposal, ...), the time in a caller-chosen zone with the organizer's time kept, a plain-English recurrence sentence ("Every 2 weeks on Monday and Wednesday, until 30 Nov 2026", or "Repeats (custom rule)" when it cannot be said exactly) with the next occurrences, location and conference URLs, organizer, attendees and a truncated description, from `.ics` files, `text/calendar` parts and Outlook appointment and meeting items (`FromIcs`, `FromMime`, `FromMapi`, `FromItem`). The HTML is built from escaped text and passes the display sanitiser unchanged. See `docs/calendar-card.md`.
- `OutlookNames.NetShowUrl` (`PidLidNetShowUrl`).
- `IMailAttachment.ContentTypeInferred` (a default interface member): true when `ContentType` was guessed from the file name's extension because the item stored no specific type.

### Fixed

- `RecursiveAI.OneMail` now depends on `RecursiveAI.OneArchive` 1.1.0 (it was 0.7.0-preview.1), so an app that also uses OneArchive 1.x no longer hits a version conflict. The compound-file and zip readers are no longer preview APIs, so the build opt-outs are gone.
- Attachments with no stored content type, or the generic `application/octet-stream` (Outlook, TNEF, OLM, and MIME parts), report a type from a built-in table when the file name's extension is known (`.pdf` is `application/pdf`); a stored specific type always wins. See `docs/shared-view.md`.
- The package page (`PACKAGE.md`) links to the files of the release tag instead of `main`; the link is stamped from the package version when packing.
- The README lists only the packages that are on nuget.org.

## [0.3.0-preview.1]

On the local feed. Calendar and contacts close with this preview (speed rows in docs/benchmarks.md); it also carries the bodies, display and conversion work done so far. What is checked, and the known gaps, are in [docs/compatibility.md](docs/compatibility.md).

### Added

- `RecursiveAI.OneMail.Composition`: `CreateReply`, `CreateReplyAll` and `CreateForward` (inline or as a `message/rfc822` attachment) on any item. They make the threading headers, recipients, subject prefix (never stacked), quoted text or HTML, inline images, and for Outlook items the MS-OXOMSG conversation index level, as MIME and, for Outlook originals, as a MAPI message; hostile originals are bounded and reported as typed defects. `ConversationIndex` and `SubjectPrefixes` are public. See `docs/composition.md`.
- `StoreConverter` and `Mail.ConvertAsync`/`Mail.Convert`: any readable store or directory to EML, mbox, Maildir++, Apple Mail bundles, ICS, vCard, the j/x forms or TNEF, keeping folders, flags and keywords where the target has them, with progress, cancellation, an aggregate loss report and an `IStoreSink` extension point; the fidelity matrix is in `docs/fidelity.md`.
- `onemail convert` and `onemail export`, with `--json`.
- `MaildirStore.DeliverPath`: delivers and returns the path (`Deliver` re-listed the directory per message).
- Outlook calendar and task items (MS-OXOCAL, MS-OXOTASK): appointments, recurrence blobs with exceptions, time zones, meeting requests, responses and cancellations, and tasks in the shared view, with conversion to and from iCalendar per MS-OXCICAL and loss reports.
- Outlook for Mac OLM reading (`RecursiveAI.OneMail.Stores.Olm`): archives over the zip reader, every item kind with a lossless element tree, calendar and contact mapping with loss reports, and `Mail.Open` on `.olm`.
- Display HTML (`RecursiveAI.OneMail.Display`): an allowlist sanitiser on the HTML DOM, a remote-content policy (block, allow or a rewrite callback), `cid:` and attachment resolution, and optional header and attachment blocks. It has not had the project's own security review (not an external audit) yet.
- Calendar and contact benchmark rows against Ical.Net and FolkerKinzel.VCards, with a libical reference, in `docs/benchmarks.md`.
- `RtfHtmlConverter`: RTF written as RTF (no encapsulated HTML or text) becomes HTML and plain text with typed defects and limits; the Outlook item view uses it when no other body exists (`MailBody.Origin`).

### Changed

- Content lines: a run of carriage returns before a line feed is one line end (most readers join a fold written that way), reported as `AmbiguousDoubleCarriageReturn`; the bytes are kept. Parsing allocates less.
- `MimeWriter` keeps the white space inside a header value when it writes one (runs of spaces and tabs were collapsed); untouched messages still write from their raw bytes.

## [0.2.0-preview.2]

The first preview on nuget.org. It has everything in 0.2.0-preview.1 plus the changes below. What is checked, and the known gaps, are in [docs/compatibility.md](docs/compatibility.md).

### Added

- jCal, jCard, xCal and xCard (`RecursiveAI.OneMail.Calendar.Forms`): read and write both directions from ICS and vCard trees with a loss report, typed defects and resource limits; `MailFormatSniffer` names the four forms.
- Outlook Express 5/6 DBX reading (`RecursiveAI.OneMail.Stores.Dbx`): message databases, the folder tree from `Folders.dbx`, lazy message streams in constant memory, content sniffing, and `Mail.Open` on a `.dbx` file or a store folder.
- `MaildirStoreOptions.InfoSeparator`: Maildir file names use `;` before the info section on Windows (where `:` is not allowed in file names) and `:` elsewhere; both are read on every platform.

### Fixed

- IANA time-zone names now resolve on Windows when the runtime knows only Windows zone ids (for example with invariant globalization), through the CLDR Windows-zone map; Windows names resolve through the same map on every platform.
- Maildir delivery no longer fails on Windows.

## [0.2.0-preview.1]

Outlook formats on read: MSG and OFT, PST and OST, TNEF and compressed RTF, the MAPI property model, and conversion between MAPI and MIME. Calendar recurrence and time zones. What is checked, and the known gaps, are in [docs/compatibility.md](docs/compatibility.md).

### Fixed

- Encoding to ISO-8859-1 and US-ASCII code pages (the runtime's own, not in the code page provider) no longer throws in `MailEncoding.GetBytes`.

### Added

- The MAPI property model (`RecursiveAI.OneMail.Mapi`): typed property bags with named properties, code-page handling and the MS-OXPROPS tag tables.
- MSG and OFT reading (MS-OXMSG) over the compound file reader of OneArchive, with embedded messages and attachments.
- The PST/OST lists, tables and properties layer (`RecursiveAI.OneMail.Pst.Ltp`: heap-on-node, BTH, property and table contexts) over the node database, reading through the random-access sources.
- TNEF reading and writing (MS-OXTNEF): the attribute layer, MAPI messages and embedded messages.
- Compressed RTF (MS-OXRTFCP) both ways and HTML and text de-encapsulation from RTF (MS-OXRTFEX), in a namespace with no dependencies on the rest of the library.
- Conversion between MAPI messages and MIME per MS-OXCMAIL in both directions, with a loss report listing every value that did not carry over (`RecursiveAI.OneMail.Conversion`).
- Calendar recurrence expansion (RRULE, RDATE, EXDATE, overrides) and time-zone resolution through VTIMEZONE, the IANA database and Windows zone names.
- Benchmark rows for PST and OST enumeration and extraction, MSG read and TNEF read ([docs/benchmarks.md](docs/benchmarks.md)).
- Contacts: `VCardView` covers the rest of RFC 6350 (`Gender`, `Geos`, `Impps`, `Related`, `Keys`, `Sounds`, repeated properties, lazy `VCardMedia`); `MapiContact` and `MapiDistributionList` read Outlook contacts and lists (also as `MapiMailItem.Contact` / `.DistributionList`); `ContactToVCardConverter` and `VCardToContactConverter` convert both ways by MS-OXVCARD with loss reports ([docs/contacts.md](docs/contacts.md)).

- The PST/OST messaging layer (`RecursiveAI.OneMail.Pst.Messaging`): store, named properties, folders, messages, recipients, attachments and embedded messages as MAPI property bags, in ANSI, Unicode and 4 KiB files.
- MAPI items (MSG, PST, OST) in the shared view; `Mail.Open` reads them and `onemail inspect` lists them.
- TNEF parts inside MIME messages: `MimeToMapiConverter` merges them into the MAPI message by the rules of MS-OXCMAIL 2.2.3.8 (headers win, richer bodies kept, loss-report entries for every property set aside), the shared view shows their attachments and bodies in place of winmail.dat (`MimeMailItem.TnefParts`), and `OxcMailExportOptions.Tnef` writes a TNEF message.
- The browser smoke app covers MSG, PST, TNEF, compressed RTF and de-encapsulation with legacy code pages, recurrence through a VTIMEZONE and the IANA database, and the MS-OXCMAIL conversions.

## [0.1.0-preview.1]

First preview: the MIME core, mailbox stores and the one-line reading path. What is checked, and the known gaps, are in [docs/compatibility.md](docs/compatibility.md).

### Added

- Random-access sources (memory, stream, file, ranged reads) under every file format.
- `MimeReader` and `MimeWriter` (forward-only events with byte offsets, streaming writes) and the lossless entity tree: untouched messages write back byte for byte, every repair is a typed defect, and resource limits are on by default.
- Charsets: the WHATWG encodings plus UTF-7, IMAP modified UTF-7 and the ISO-2022-JP variants; RFC 2047 encoded words and RFC 2231 parameters.
- Structured headers: addresses and groups, dates, message identifiers, content type and disposition parameters.
- multipart/report views (delivery status, disposition notification, feedback reports) with builders; MHTML resolution; `Authentication-Results` and `Received-SPF` parsing.
- Mailbox stores: mbox (mboxo, mboxrd, mboxcl, mboxcl2, Gmail Takeout labels), Maildir with Courier and Dovecot keywords, EMLX and Apple Mail bundles, read and written; content-based store sniffing.
- The shared read view (`IMailItem`), `Mail.Open` and `Mail.Parse`, and content-based format sniffing.
- `RecursiveAI.OneMail.Calendar`: ICS and vCard content lines and lossless component trees with typed views.
- The PST/OST node database layer (header, pages, B-trees, data and subnode trees, allocation maps, scan mode).
- The `onemail inspect` command.
- The ambiguity table (`docs/ambiguities.md`), the differential and round-trip tools, fuzz targets and the MIME benchmark rows.
- Package skeleton: the `RecursiveAI.OneMail`, `.Calendar`, `.Client`, `.Cryptography` and `.Render` packages and the `onemail` tool as buildable placeholders, with tests, a benchmark shell, a fuzz shell and NativeAOT and browser WebAssembly smoke apps.

[Unreleased]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.5...HEAD
[1.0.5]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.4...v1.0.5
[1.0.4]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.3...v1.0.4
[1.0.3]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.2...v1.0.3
[1.0.2]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v0.3.0-preview.2...v1.0.0
[0.3.0-preview.2]: https://github.com/recursive-ai-oss/onemail-csharp/compare/v0.2.0-preview.2...v0.3.0-preview.2
[0.2.0-preview.2]: https://github.com/recursive-ai-oss/onemail-csharp/releases/tag/v0.2.0-preview.2
