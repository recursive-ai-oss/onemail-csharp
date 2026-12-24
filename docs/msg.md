# MSG and OFT reading

`RecursiveAI.OneMail.Msg` reads Outlook message files (`.msg`) and templates (`.oft`) into the MAPI model (`docs/mapi.md`).
The container is MS-CFB, read through OneArchive's compound file reader; the content is MS-OXMSG. An OFT is an MSG whose
message class is a template; the same reader opens it.

## Using it

`MsgFile.TryOpen(path | memory | stream | source, ...)` returns false with typed defects when nothing can be read, otherwise a
`MsgFile` with `Message`. `ReadEverything()` loads every recipient, attachment and embedded message and returns the defects
found, so a caller can validate a file in one call. `MsgFile.IsMsg(source)` is the content sniff used by `MailFormatSniffer`:
a compound file whose root has a `__properties_version1.0` stream. The file extension is never consulted.

Opening reads the directory and the top-level property stream only. Value streams, attachment data and children are read on
demand: opening a 2 MB file with 1,321 recipients allocates 4.7 MB; a 3.5 KB file about 21 KB.

## Layout read (MS-OXMSG 2.1-2.4)

- Root: `__properties_version1.0`, `__substg1.0_<tag>` value streams, `__recip_version1.0_#XXXXXXXX` and
  `__attach_version1.0_#XXXXXXXX` storages, `__nameid_version1.0`.
- Property stream headers: 32 bytes for the top-level message, **24 for an embedded message** (2.4.1.2), 8 for recipients and
  attachments. Entries are 16 bytes: tag, flags, then 8 bytes of value (fixed types) or size and reserved (variable types).
- Embedded messages and object attachments are in `__substg1.0_3701000D`; as a storage it is read as a message (or raw
  storage for other objects), as a stream its bytes are the value.
- Named properties: the GUID, entry and string streams of `__nameid_version1.0` map IDs from 0x8000 to names (2.2.3). The
  entry's own index is ignored in favour of its position (`NamedPropertyIndexMismatch`). Embedded messages use the top-level
  map; their own is ignored (`NestedNamedPropertyMap`).
- Multi-valued properties: fixed-length elements in one stream; variable-length ones as a length stream plus one value stream
  per element (2.1.3). The length stream is read at open.

## Code page for 8-bit strings

Resolution order, first hit wins: the object's own `PidTagMessageCodepage`, the ANSI page of `PidTagMessageLocaleId`,
`PidTagInternetCodepage` (unless the strings are Unicode), the enclosing message's answer, then 1252. Reported as
`AmbiguousCodePage` when there is no `PidTagMessageCodepage` and 8-bit strings exist. The order was fixed by the Apache POI
and Tika files that carry only a locale or an Internet code page (a Big5 file, a Cyrillic file, a German file in UTF-8 form).
`MapiObject.String8EncodingSource` says which rule applied. An unknown page falls back to 1252 (`UnsupportedCodePage`).

## Size field of strings

MS-OXMSG says a string's size is the stream length plus the terminator for Unicode (2.4.2.2). ANSI files written by some
producers store the terminating NUL inside the stream. Either is accepted; any other mismatch is `ValueSizeMismatch`, and the
stream's bytes are the value.

## Damage policy

| Situation | Result |
|---|---|
| Not a compound file / damaged container | Open fails: `NotACompoundFile`, `CompoundFileInvalid` (OneArchive's reader is strict, see below) |
| No `__properties_version1.0` | `NotAMessage` |
| Entry without its value stream | property kept, empty: `ValueStreamMissing` |
| Value stream without an entry | read as a property: `AmbiguousOrphanValueStream` |
| Property stream truncated | whole entries kept: `PropertyStreamTruncated` |
| Same tag twice | both kept, last wins: `AmbiguousDuplicateProperty` |
| Recipient/attachment counts differ from header | storages found win: `RecipientCountMismatch`, `AttachmentCountMismatch` |
| Strings of the other kind than the store mask says | read by their own type: `AmbiguousStringType` |
| Unknown streams | ignored: `UnreferencedStream` |
| A value stream for a fixed-type property that has an entry | the entry holds the value; the stream is not read: `UnreferencedStream` |

The full list is `MapiDefectKind`. By default a compound file that breaks the format is refused (`CompoundFileInvalid`); two
minimised fuzzer files in the Apache POI set are in that class. `MsgReaderOptions.Recovery` opens them (next section).

## Recovery (`MsgReaderOptions.Recovery`, `MaxRecoveryBytes`)

Off by default. When on, a file that passes the strict checks is read exactly as before (`MsgFile.IsRecovered` is false, no extra
defects). Otherwise OneArchive's compound file recovery opens what it can (a file cut short, FAT, DIFAT or mini FAT entries that point
outside the file or at another chain's sectors, chains that loop or end early, a lost directory chain, invalid directory entries or
links) and the message is read from what survives:

| Defect | Meaning |
|---|---|
| `CompoundFileRecovered` | once per file: recovery ran; the offset is 0 |
| `CompoundFileDamage` | one per repair the compound file reader made. The offset is a **file offset**, the location is empty, the detail names the damage kind (`HeaderInconsistent`, `Truncated`, `AllocationTableUnusable`, `MiniStreamUnusable`, `DirectoryUnusable`, `BadEntry`, `BadLink`, `OrphanedEntry`, `DamagedStream`), the directory entry, the length and the reason |
| `StreamDamaged` | a stream whose sector chain ends before the size its directory entry declares. The location is the stream's path, the offset the length kept, the detail the declared size. Reported once per stream, on the object that owns it |

A stream cut short gives the bytes before the break, so a property stream yields the entries it holds (`PropertyStreamTruncated` for
a partial one) and a value stream gives a shorter value (`ValueSizeMismatch`). Nothing throws. Damage inside a stream's bytes is not
detected. A file with no usable header, FAT or directory is still refused, as is one whose tables sit in a lost tail; the limits
(`MaxRecoveryBytes` and the compound file entry limits) are never recovered from. `MsgFile.IsMsg` and format sniffing stay strict, so
`Mail.Open` does not open a damaged file; use `MsgFile.TryOpen(..., new MsgReaderOptions { Recovery = true })`.
`MsgTool damage` and `tools/msg/regress.sh` damage messages in memory in about 30 ways and report what recovery returns against the
intact original.

## Limits (`MsgReaderOptions`)

Properties per object 1,048,576; recipients and attachments 65,536 each (the specification says 2,048; real files exceed it);
embedding depth 32; values per multi-valued property 1,048,576; bytes per value 256 MiB; kept defects 10,000. Sizes are checked
before anything is allocated. The compound-file reader has its own total-size limit (1 GiB by default).

A limit on a count keeps the first entries, properties or values and raises `LimitReached`; a single value larger than the
byte limit is not read into memory (it can still be streamed). Value streams without a property entry count toward the
property limit.

Depth. An embedded message past the embedding depth is kept as a raw storage (`EmbeddingTooDeep`). Each level takes two
storage levels of the compound file, which is opened to 256 storage levels (streams included) and at most 262,144 directory
entries, the most the compound file writer makes. A file nested deeper is refused as `CompoundFileInvalid`; raising
`MaxEmbeddingDepth` past 96 raises the bound with it, to at most 1,024. `MsgWriter` refuses to write past 256 levels
(`EmbeddingTooDeep`), whatever its own depth option says.

Whatever the limits, a tag entered more than once whose value is in a stream or storage (it has one) is not read over and over: a multiple value is read for the first entry only, a single one for as many entries as add no more bytes than the object's streams hold, and an embedded object for the first only; the other entries are left out. A named property's name over 4,096 characters, or names that overlap and hold more than the string stream, are not kept (`LimitReached`), as for a PST.

## Property-exact re-encoding

`MsgStreams.Encode` re-encodes an object's property stream and value streams from the model. For all 53 openable corpus files
and 7 generated fixtures, every object's property stream and every value stream re-encode byte for byte (see below), so a
writer can be built on the model without loss.

## How it is checked

- `tests/OneMail.Tests/Msg`: generated fixtures (test-side builder, `testdata/msg/generated`, regenerate with
  `tools/msg/MsgTool gen`) and the public corpus when fetched (`tools/corpus/fetch-msg.sh`).
- `tools/msg/MsgTool streams <file>` compares the re-encoded streams with the file's.
- `tools/msg/compare_extract_msg.py` compares, per object, property tags, flags, entry bytes, value stream bytes, decoded
  strings and named-property names against the Python package extract-msg, run as a released package (version in
  `tools/msg/README.md`). Differences are either listed with a reason in the script or reported as unexplained.
- Fuzz target `msg` (`fuzz/run.sh msg <seconds>`): patches a valid fixture and opens it, enumerating everything.

Results (62 files: 55 corpus + 7 generated): 60 open, 60 re-encode identically; 58 compared, 1,516 objects, 15,609
properties, 9,822 value streams, 6,131 decoded strings, 955 named properties, **0 unexplained**. Explained: 36 strings in files
with no message code page (the oracle uses a fixed default; ours follows the rule above), one orphan stream, one signed
attachment the oracle exposes no properties for. Not compared: the two refused files, a generated empty file and a generated
file with an OLE attachment (the oracle cannot open them).

# MSG and OFT writing

`MsgWriter` (`RecursiveAI.OneMail.Msg`) writes a `MapiMessage` as a compound file with OneArchive's writer: `Write(model, stream | path)`,
`WriteAsync`, `ToArray`, and `Check`, which plans the file without writing and returns the findings. Everything the reader exposes the writer
accepts: properties, named properties, recipients, attachments, embedded messages and raw object storages (OLE). `MapiStreamValue` lets a
property take its bytes lazily from a caller's stream, so a large attachment is copied to the file without being held in memory.

## Layout written (MS-OXMSG 2.1-2.4)

- Root: the message class ID `00020D0B-0000-0000-C000-000000000046`, the property stream `__properties_version1.0` (32-byte header for the top
  level, 24 for recipients and attachments, 16-byte entries sorted by tag; fixed values inline, variable values as `__substg1.0_<tag>`
  streams with the size in the entry), `__recip_version1.0_#nnnnnnnn` and `__attach_version1.0_#nnnnnnnn` storages numbered from zero, and
  `__nameid_version1.0` for named properties.
- The next-recipient and next-attachment counts and the named-property count in the header are the real counts.
- Named properties get IDs from 0x8000 in order of first use, one ID per distinct name; GUID, entry and string streams are the MS-OXMSG 2.2.3
  layout. An entry's stream key is the CRC-32 of the name (see W1 in `ambiguities.md`).
- An embedded message is a storage named `__substg1.0_3701000D` holding a full message; its attachment gets `PidTagAttachMethod` 5.
- Strings are Unicode (`PtypString`) by default, with `PidTagStoreSupportMask` having the Unicode bit set; `Strings = Ansi` writes `PtypString8`
  in `AnsiCodePage` and sets `PidTagMessageCodepage`, replacing what the page cannot hold with `?` (reported); `AsGiven` writes each string
  in the type it already has and changes nothing, for exact write-back of what was read.
- Multi-valued strings and binaries are one stream per element with a length table, as MS-OXMSG 2.4.2.1 describes.
- `Template = true` writes an OFT: the same file with `MSGFLAG_UNSENT`, so Outlook opens it as a new item to fill in, and the root storage's class ID
  `0006F046-0000-0000-C000-000000000046` that Outlook gives every template (mail, appointment, contact, task and note alike; a message file has
  `00020D0B-...`). Outlook 16 does not set `MSGFLAG_UNSENT` itself when it saves an item as a template; both ways open through `CreateItemFromTemplate`.

## Options and limits (`MsgWriterOptions`)

Every limit is checked while planning, before the first byte is written; a model over a limit throws `MsgWriteException` with all findings
and the output stays empty (a path is not created). Defaults: 2,048 recipients and 2,048 attachments (the format's own limit), 32 levels of
embedding (a message that contains itself is caught the same way), 1,048,576 properties per object, 1 GiB per value and 1 GiB in total, 0x7FFF
named properties. `KeepEmptyStrings` writes an empty string as a zero-length stream; by default it is left out (MS-OXMSG 2.4.2.2).

`AddRequiredProperties` (default true) repairs what Outlook refuses or cannot save, found by opening written files in Outlook 16.0.20527. Each is reported
as `PropertyAdjusted` with the property named in the detail; with the option off the model is written as it is (the property-exact checks run that way).

| Outlook says | Repair |
|---|---|
| "Cannot read the item" for a message with no `PidTagMessageClass` | the class `IPM.Note` is added (top-level and embedded messages) |
| "Cannot read the item" for a top-level message with no `PidTagStoreSupportMask` | added: the Unicode bit, or 0 when a string is 8-bit or `Strings = Ansi` (also written as given) |
| saving a copy of a message fails ("messaging interfaces ... unknown error") when an **embedded** message has no `PidTagStoreSupportMask` | the same property is added to embedded messages |
| "Cannot read the item" for any `PtypErrorCode` property | the property is left out |
| saving a copy fails ("Value does not fall within the expected range") for a recipient with no `PidTagRecipientType` | added as To (1), as the PST writer does |
| "Cannot read the item" for a message that mixes Unicode and 8-bit strings (written as given) | the 8-bit strings are written as Unicode; a model with only 8-bit strings stays as it is, with the store support mask 0 |
| a recipient without `PidTagRowid` cannot be saved | `PidTagRowid` = the recipient's number |
| an attachment without `PidTagAttachNumber` cannot be opened | `PidTagAttachNumber` = the attachment's number |
| an attached message with no `PidTagMessageFlags` cannot be saved ("Cannot save the attachment") | the property is added: `mfHasAttach` (0x10) when the message has attachments, else 0 (top-level and embedded messages) |
| no attachments on a message with neither `mfHasAttach` in `PidTagMessageFlags` nor `PidTagHasAttachments` | `mfHasAttach` is set on a message that has attachments |
| a PST item's U+0001 subject marker shows as two stray characters | the subject is split into `PidTagSubject`, `PidTagSubjectPrefix` and `PidTagNormalizedSubject` |

The last two rows apply to messages that are built or converted. A message read from an MSG or OFT file (a `MsgMessage`) is written back with its
flags as they are, or without them.

Not repaired: a template with only a plain text body shows characters outside the Windows code page as `?` when Outlook opens it as a template. A
template that also has a compressed RTF body (`PidTagRtfCompressed`) or an HTML body keeps them.

Found by bisecting variants (`MsgTool props|prune|embedded|required`): a single property per file for the error type, groups of properties of an Outlook-made embedded
message for the store support mask. Not needed, tried: attachment rendering position, access, object type and the `7FFx` properties; the code page and locale of an embedded message.

## Findings that do not stop the write (`MsgWriteDefectKind`)

`SourceIncomplete`: the source of the item did not read whole, or read from blocks that fail their checks. A value of a PST or OST item that is known to be cut is
left out, never written short; anything else is written as read. `Check` reports what is known without reading the values.

`NamedPropertyUnmapped` (a named property with no name is left out), `DuplicateProperty` (the later value is kept), `EmptyStringDropped`,
`FixedValueResized`, `StringConverted`, `UnencodableCharacter`, `OddUnicodeLength`, `EmbeddedAndStorage`, `AttachMethodWithoutObject`,
`PropertyAdjusted` (store support mask, message code page, message flags, attach method), `RawStorageEntryDropped`. The conversion layer maps
them to the `Msg*` loss codes in `conversion.md`.

A value read from a stream that does not give the number of bytes its property declares is refused with `ArgumentException`, numbers and times
included.

## How it is checked

- Every readable corpus MSG, PST/OST item and TNEF message written and read back by our reader is property-exact (counts in
  `docs/compatibility.md`); extract-msg 0.55.0 reads every written file with no unexplained difference (`tools/msg/check-write.sh`).
- Fuzz target `msg-write`: a random model (every fixed and multi-valued type, named properties, recipients, attachments, embedded messages) is written
  and read back and must be exact; refusals must be typed.
- Outlook 16.0.20527 (`tools/outlook/Check-Msgs.ps1`: open each file the way a double-click does, an OFT through `CreateItemFromTemplate`, then save a copy). On the 29 message files
  made by reading the generated fixtures, the mixed store's Outlook items and the Tika PST's mail and writing them again (and the same 29 as templates): **58 of 58 open and save a copy**; the same
  check on 24 message files Outlook wrote itself opens and saves all 24. The earlier failures (`all-types`, `empty`, `recipients-*`, the embedded-message and 8-bit ones) were the repairs in the table above:
  the fixtures are hand-built and lack what Outlook needs, so they are checked after a read and write, not as they are. The same 14 files written in `Strings = Ansi` and `AsGiven` (28 files, read from the generated fixtures and from the 7 hand-built ones) also open and save: **28 of 28**. Outlook accepts the entry flags and the Unicode-only store support mask written here (no dialog on any file).