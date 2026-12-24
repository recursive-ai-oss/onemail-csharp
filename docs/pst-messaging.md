# PST/OST messaging layer

What `RecursiveAI.OneMail.Pst.Messaging` reads, how it treats damage, and what was checked. The structures are MS-PST 2.4
(store, folders, messages, attachments, recipients, named properties) on the lists-tables-properties layer
(`docs/pst-ltp.md`). The same code reads ANSI, Unicode, 4 KiB and OST files; the differences live in the node database
(`docs/pst-ndb.md`). Every object it returns is a `RecursiveAI.OneMail.Mapi` property bag, so a PST message, a folder and an
MSG message are read with the same accessors (`docs/mapi.md`).

## Types

| Type | Spec | What it is |
|---|---|---|
| `PstStore` | MS-PST 2.4.3 | `TryOpen` over a path, stream, byte array or random-access source. `Root`, the store's `Properties`, `PasswordCrc`, `TryGetNamedProperty`, `EnumerateFolders`, `EnumerateMessages(PstMessageSet)` (and `Async` twins), `TryOpenMessage(nid)`, `ReadEverything()` (walks and reads every object, returns `PstWalkCounts`). |
| `PstFolder` | 2.4.4 | Properties, `Name`, `Path`, `Depth`, `ParentFolder`, `EnumerateSubfolders`, `EnumerateMessages(PstMessageSet)` and `EnumerateMessageIds`, `IsSearchFolder`. |
| `PstMessage` | 2.4.5 | A `MapiMessage` with `Recipients`, `Attachments`, defects, `IsEmbedded`, `IsAssociated`. |
| `PstRecipient`, `PstAttachment` | 2.4.5.3, 2.4.6 | Rows of the recipient and attachment tables with their properties; an attachment may carry an embedded `PstMessage`. |
| `PstReaderOptions` | | Limits (below) and the options of the layers underneath. |

`MapiMailItem` (root namespace) adapts any `MapiMessage` to the shared view (`docs/shared-view.md`); `Mail.Open` uses it for
PST, OST and MSG files.

## How things are loaded

- **Names.** The named-property map (NID 0x61, MS-PST 2.4.7) is read once at open; property IDs of 0x8000 and above are
  resolved to GUID plus numeric ID or string name through it. A missing or unreadable map leaves those properties unnamed and
  raises `NodeMissing` or `ContextUnreadable`; nothing is dropped.
- **Folders.** From the root folder's hierarchy table, depth first. A folder reached twice, or deeper than
  `MaxFolderDepth`, is not entered again (`FolderLoop`). Contents tables list the messages; a message listed in a table
  whose node is missing is reported (`NodeMissing`) and skipped, unless the folder has a node of that kind that no row
  lists, which is then read for it (`RowIdMismatch`, ambiguity P3). Hierarchy tables follow the same rule.
- **Search folders** (their contents are links to other folders' messages) and **associated (FAI) messages** (rules, views,
  settings) are not enumerated by default: `PstMessageSet.Normal` is the ordinary contents of ordinary folders; `Associated` and
  `All` add the hidden messages. Search folders are listed by `EnumerateFolders` (`IsSearchFolder`) but their contents are not
  enumerated, so no message appears twice. `Mail.Open` uses `Normal`.
- **Messages.** The property context is read when the message is opened. Values held in the heap are copied at that point;
  values held in subnodes (large bodies, attachment data, big tables) stay on disk and are read when asked, by range
  (`PstValueStream` for streams). Items therefore need no disposal and stay valid until the store is disposed.
- **Recipients and attachments.** Each table is a table context in a subnode of the message. A recipient is its row; the
  table's bookkeeping columns (0x67F2, 0x67F3) are not exposed as properties. An attachment is its own subnode: the table
  gives the order, and where a row and the subnodes disagree the subnodes decide (`RowIdMismatch`, ambiguity P3).
- **Embedded messages.** An attachment of method `ATTACH_EMBEDDED_MSG` holds its message as an object property: an 8-byte
  structure (subnode NID, size) in the heap (MS-PST 2.3.3.5). A bare subnode NID is accepted too (ambiguity P2). The embedded
  message is read the same way as a top-level one, to `MaxEmbeddingDepth`.
- **Large tables.** A recipient or attachment table whose row matrix is in a data tree is read through the node database's data
  tree, row by row.
- **Password and obfuscation.** `PasswordCrc` returns the stored CRC. It is not protection: the store reads whatever the
  value. Block obfuscation is decoded by the node database for every file.

## Limits

| Limit | Option | Default |
|---|---|---|
| Folder depth | `MaxFolderDepth` | 256 |
| Properties in one object | `MaxProperties` | 1,048,576 |
| Recipients of a message | `MaxRecipients` | 65,536 |
| Attachments of a message | `MaxAttachments` | 65,536 |
| Embedded-message depth | `MaxEmbeddingDepth` | 32 |
| Named properties | `MaxNamedProperties` | 32,768 |
| Bytes of values one message may load, embedded messages included, plus 512 bytes for each recipient, attachment and embedded message | `MaxExpandedBytes` | 64 MiB, 4 times the file, or a quarter more than its compressed blocks expand to (at most 40 times the file) |
| Bytes of values the messages of one enumeration or walk load together | `MaxExpandedBytes` (times 4) | 1 GiB, or 8 times the file or what its compressed blocks expand to |
| What the objects, block lists and heaps of those messages cost | `MaxExpandedBytes` (times 4), `MaxWalkObjects` (times 1,024) | 128 MiB, or 8 times the file or what its compressed blocks expand to |
| Embedded messages under one message, every level together | `MaxEmbeddedMessages` | 4,096, or one per 256 bytes the file holds (at most 16 times its length) |
| Recipients, attachments and embedded messages the messages of one enumeration or walk load together | `MaxWalkObjects` | 2,097,152, or one per 64 bytes the file holds (at most 32 times its length) |
| Defects kept (the rest are counted in `DroppedDefects`) | `MaxDefects` | 10,000 |

The format lets a small file name the same block, node, string or table any number of times, so it can describe far more than it holds.
Reading is bounded so that its cost follows the size of the file:

- **A data tree** may list a block again only while the stream stays within what the file holds (for compressed blocks, what they expand to,
  at most 32 times the length, or 64 MiB). Past that the repeat is left out (`DataTreeTooLarge`, and `LimitReached` on the object whose
  value it cut). A subnode tree reads an SLBLOCK listed again once.
- **A B-tree on a heap** is read only as far as its nodes add up to the size of the heap, and for a property context to 1 MiB, which no
  well-formed one reaches (`BthTooManyNodes`).
- **What was listed last** (data trees, subnode trees) is kept, so that many nodes naming one tree list it once. The length and block count of every data tree listed stay
  known for as long as the file is open, so that counting a value never lists its tree again.
- **Names** of the name-to-ID map are decoded once per string, up to 4,096 characters each and together no more than the string stream
  holds; an entry past that stays without a name.
- **A message** counts its values, objects (512 bytes each), properties beyond 32 per object (64 bytes each) and heaps beyond 16 KiB per object
  against `MaxExpandedBytes`. The cells of a wide table row are not charged as properties while each has a byte of the row to itself (up to
  2,097,152 cells beyond the first 32 of each row, or four for each byte of the file). A value held outside the message's heap is counted when
  it is first read or its length asked for, from the blocks its data tree lists, and one that does not fit reads as empty. A message is cut
  only when what it loads, these charges for objects, properties and heaps included, passes 64 MiB, 4 times the file and what its compressed
  blocks expand to.
- **A folder and the store** read up to 4,096 properties, and hold values no larger together than their heap, and no more than 1 MiB.
- **All folders together.** Folders may share one heap, so the heaps of the folders read in full add up to no more than twice the file's
  content or 32 MiB (each counted once, at most 2 MiB). A folder past that reads its name, container class and counts only (`LimitReached`).
- **A folder's text.** A folder name or container class over 64 KiB is left out. A name that would take a folder's path past 32,768
  characters or 512 folders is left out of the path (not of `Name`).
- **Lists.** A child listed by two rows of a table is returned once (`DuplicateListing`). Walks over every folder
  (`PstStore.EnumerateMessages`, `ReadEverything`, `MailContainer` and what is built on it) also return a message listed by several folders
  once, and read the tables of all folders only up to twice the file's content, 64 MiB or `MaxExpandedBytes`, whichever is most, which
  only folders whose tables share blocks exceed.
- **The messages of a walk** are bounded together, so that many messages naming the same blocks cannot each load as much as one message may.
  Copies of a message share their blocks, so a store can hold far more than its size: bytes of values, which are only read and copied, may
  come to 1 GiB or 8 times the file. Objects (512 bytes each, and `MaxWalkObjects`), block lists (64 bytes a block) and heaps are what takes
  time to work through, and may come to 128 MiB or 8 times the file. A message past a limit still loads 16 KiB, which usually holds its
  subject, sender and a short text; what is left out is reported (`LimitReached`).
- **Messages opened one by one,** by NID or through `PstFolder.EnumerateMessages`, count together in the same way for as long as the caller
  goes on to messages it has not opened. Opening one again, or listing a folder again, starts the count afresh, so an application that keeps a
  store open does not reach the limit by using it. Each walk of the store has its own count.
- **Defects** of one object are at most 1,000, and 16 once the store's list is full.

Converting a store is a walk, so what it writes follows the walk's limit: a small store whose messages share large values converts to little
more than 1 GiB of values (about 1.4 GiB in a text format). Recovery walks a store the same way, under the same limit, and also limits what a repair copies (`recovery.md`).

Reading never throws on malformed content. Beyond the limits, what is within them is kept, the rest is skipped and `LimitReached` is raised (`DefectLimitReached` when the defect list itself is full).
`TryOpen` returns false with defects only when no usable header or root exists.

## Defects

`MapiDefect` carries a kind, a message, the node where known, and an offset when the lower layer gave one. Added by this layer:
`NodeMissing`, `ContextUnreadable`, `ValueUnreadable`, `LowerLayerDefect` (a node database or LTP defect met while reading an
object), `FolderLoop`, `DuplicateListing`, `LimitReached`, `RowIdMismatch`, and the two ambiguities `AmbiguousAttachmentTableMissing` and
`AmbiguousObjectReference` (P1, P2 in `docs/ambiguities.md`). An object for which a block was read that fails its checks also gets a `LowerLayerDefect`
(`BlockChecksFailed`) when it is read, so it shows in the item's own defects. Store-wide node database defects are on `DatabaseDefects`.

A message does not pass for complete when its recipients or attachments cannot be had. Recipient rows that cannot be read give
`ContextUnreadable`, and a subnode tree that cannot be read gives `LowerLayerDefect` for both lists. A recipient table that is not there
(MS-PST 2.4.5.3 requires one) gives `RecipientCountMismatch` only when `PidTagDisplayTo`, `Cc` or `Bcc` names someone, since writers leave
the table out when there is nobody to list. An attachment table that is not there, with no attachment subnode either, gives
`AttachmentCountMismatch` only when `PidTagMessageFlags` has `mfHasAttach` or `PidTagHasAttachments` is true. A table that is there and
simply has fewer rows than the message's other properties suggest is not reported.

## How it is checked

x64 test machine, libpff `pffexport` 20180714 (black box), `tests/PstOracle`:

- Real files (testPST, testPST_variousBodyTypes, the CFReDS OST): folders, items, recipients, attachments (names, sizes,
  content), embedded messages, subject, sender, body text/HTML/RTF values and times, against `pffexport -f all -m all`:
  0 differences. Items libpff does not export (31 folder-associated messages of the OST) are counted separately.
- Property-exact: every property bag against the raw LTP entries (tag, type, value bytes): 0 differences on 27 objects /
  959 properties (testPST), 16 / 796 (variousBodyTypes), 109 / 3,763 (OST).
- Generated files from the test builder in ANSI, Unicode and 4 KiB layouts (up to 128 items, a 300-recipient message,
  110-row tables in data trees, 3-deep embedded messages, large attachments in subnodes): 0 differences from `pffexport`
  (except the 4 KiB case below) and 0 from the property-exact check.
- **libpff limitation (4 KiB files).** libpff 20180714 does not read a table whose row matrix lies in a data tree in a 4 KiB
  file: on the generated 4 KiB store of 215 items it reads 18 items, and the 300-recipient message gives 0 recipients (tried with
  data block sizes of 8,168 and 65,512 bytes). Our reader reads all of them, and the property-exact check agrees with the raw
  entries. The same libpff agrees with us on every small table of the real 4 KiB OST. So the 4 KiB large-table case has no
  differential until another oracle (Outlook) exists.
- Fuzzing: the `pst-messaging` target (bounded run recorded in the unit report).
- Memory: `PstOracle pstalloc <file> <passes>` prints bytes allocated per message and the working set after each pass.

## Writing

`PstBuilder` writes a new store from folders and MAPI items; see [`pst-writing.md`](pst-writing.md).
