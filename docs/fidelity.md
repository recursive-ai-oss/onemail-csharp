# Fidelity: what carries over when an item changes format

`Mail.ConvertAsync` and `StoreConverter` read an item of any family and write it in another format. Every conversion returns a
loss report (`docs/conversion.md`); this page says, per source family and target, what to expect from it. The tables below are
generated from `FidelityMatrix` in the library, and a test converts items of every family into every target and fails when a report
holds a code its cell does not list, when a cell says "skipped" for something that converts (or the other way round), or when this
page differs from the matrix.

| Level | Meaning |
|---|---|
| Exact | the same bytes, or the same values |
| Derived | recomputed in the target's own form by a rule of the specification; reading it back gives the same meaning |
| Approximated | carried in a weaker form; every case is a loss-report entry |
| Lost | not carried; every case is a loss-report entry, or the item is skipped and counted with the reason shown |
| None | the source has nothing of this kind |

The columns: **Content** is headers, addresses, bodies and attachments (for calendar and contact items, their fields); **Properties**
is what the source holds that the target has no field for (MAPI properties without an Internet form, OLM elements nothing reads);
**Flags** is read, answered, flagged and draft state plus keywords or categories; **Folders** is the folder the item was in.

## Damaged and oversized sources

A conversion writes what its source can give. When that is less than the source held, the report says so, so that a report with no
content loss means nothing is missing from the item:

| Code | Meaning |
|---|---|
| `AttachmentIncomplete` | the attachment's data is not whole (missing or unreadable blocks, a cut stream or entry); what survives, if anything, is written |
| `AttachmentWithoutData` | there is no content to write: the data is kept outside the message (`.partial.emlx`) or cannot be read at all; no empty file is made in its place |
| `SourceDamaged` | the reader could not read a property, a list of recipients or attachments, or an embedded message; `Name` is the reader's defect |
| `SourceLimit` | a reader limit left part of the item out |
| `SourceTruncated` | the message ends early: a size limit cut it, or the store holds only part of it |

What a store loses outside any item (a folder or message that cannot be read at all, a record of a damaged archive) is in
`StoreConversionReport.Errors`, and so is a `FolderFilter` that names no folder of the source.

A file or folder that cannot be read (no permission, an I/O error, gone since it was listed) is named in `Errors`, and the rest is
converted; a message of such a file that was already listed also counts as skipped (`Failed`). A Maildir message that another client
renamed for its flags is found under its new name (a folder is listed again for this at most 64 times).

## Store to store

`StoreConverter` enumerates a source one item at a time and hands each converted item to an `IStoreSink`. Sinks exist for:

| Destination | Layout | Flags | Dates |
|---|---|---|---|
| `Eml` | `<folder>/<n>-<subject>.eml` | not kept (`FlagsNotCarried`) | file time = arrival date |
| `Mbox` | one `<folder>.mbox` per folder (root items in `_root.mbox`); a destination with an extension is one file | `Status`/`X-Status`/`X-Keywords` fields, added only to a message that has none | envelope date = arrival date, else sent date, else the Unix epoch (`EnvelopeDateUnknown`) |
| `Maildir` | Maildir++ (`.Parent.Child`); a dot inside a folder name becomes `_` | standard flags and up to 26 keywords per folder | file time = arrival date |
| `AppleMail` | `<folder>.mbox/Messages/<n>.emlx` | the `.emlx` flags word; keywords not kept | `date-received` and `date-sent` |
| `Msg` | one `.msg` file per message under the folder tree (the destination must be empty) | kept in the properties of an Outlook item; a MIME or OLM source's flags and keywords are reported (`FlagsNotCarried`, `KeywordsNotCarried`) | the item's own properties |
| `Pst` | a new Unicode PST, each item in the folder it came from under "Top of Personal Folders" (`StoreConversionOptions.AddToExistingPst` adds to an existing PST in place instead, which is preview quality: keep a copy) | kept in the properties of an Outlook item; a MIME or OLM source's are reported | the item's own properties |
| `Ics`, `JCal`, `XCal`, `VCard`, `JCard`, `XCard`, `Tnef` | one file per item under the folder tree | none | file time |

An MSG or PST destination holds only items that have a property bag: Outlook items as they are, MIME messages and OLM mail after the MS-OXCMAIL conversion. An OLM calendar or contact record, a calendar or card file and an OLM category or settings record are skipped and counted (`NotMapiConvertible`, `NotMail`). What the writers adjust is listed in the loss report as `Msg*` and `Pst*` codes (`docs/conversion.md`); the per-family cells are the tables below.

Calendar and contact items that reach a mail store are written as `.ics` and `.vcf` files in an `_items` directory beside it
(`OtherItemsMode.Route`, the default) or skipped (`OtherItemsMode.Skip`). An item the target cannot hold (a contact for an
iCalendar target, a message for a card target) is skipped, counted under its reason, and the totals always satisfy
items read = items written + items skipped.

Source folders: PST/OST folder paths below the root, OLM folder paths, Maildir++ levels, Apple Mail bundle nesting, and, for a
directory that is not a store, the directory names (a file holding many items adds its own name). `FolderFilter` restricts a run to one subtree.

A cancelled run finishes its destination, so what was written reads back whole; the report holds the counts so far. A failure of the
destination stops the run; an item that cannot be read or converted is skipped as `Failed` and listed in `Errors`.

## The matrix

<!-- matrix:start -->
### MIME message (EML, mbox, Maildir, EMLX, DBX, MHTML)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Exact | None | Lost | Derived | `AttachmentIncomplete`, `AttachmentWithoutData`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `SourceDamaged`, `SourceLimit`, `SourceTruncated` | One .eml file per message; folders become directories. A file has no flags, so they are reported. |
| Mbox | Exact | None | Derived | Derived | `AttachmentIncomplete`, `AttachmentWithoutData`, `EnvelopeDateUnknown`, `FinalLineEndingAdded`, `FlagsNotCarried`, `FlagsWrittenAsHeaders`, `FolderFlattened`, `FolderNameChanged`, `KeywordsNormalized`, `SourceDamaged`, `SourceLimit`, `SourceTruncated` | Flags that the message does not state itself are written as Status, X-Status and X-Keywords fields in front of it; the only other case in which bytes change is a message with no final line ending, which gains one. One file per folder; a single-file destination drops folders. |
| Maildir | Exact | None | Exact | Derived | `AttachmentIncomplete`, `AttachmentWithoutData`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `SourceDamaged`, `SourceLimit`, `SourceTruncated` | Flags and up to 26 keywords per folder go into the file name; Maildir++ folder names cannot hold a dot. |
| AppleMail | Exact | None | Derived | Derived | `AttachmentIncomplete`, `AttachmentWithoutData`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `SourceDamaged`, `SourceLimit`, `SourceTruncated` | Flags go into the .emlx property list; keywords have no place there. |
| Tnef | Approximated | None | Lost | Lost | `AttachmentIncomplete`, `AttachmentWithoutData`, `DateZoneNotStored`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExtraAuthorsNotMapped`, `FlagsNotCarried`, `GroupFlattened`, `InReplyToFirstOnly`, `InvalidMediaType`, `KeywordsNotCarried`, `NamedPropertyValueSetAside`, `PartHeaderNotMapped`, `PartsTooDeep`, `RepeatedHeaderNotMapped`, `SignatureNotVerifiable`, `SourceDamaged`, `SourceLimit`, `SourceTruncated`, `StoreBookkeeping`, `ThreadIndexNotBase64`, `TnefCodePageDiffers`, `TnefMessageClassUsed`, `TnefNotUsed`, `TnefPartUnpacked`, `TnefPropertyIgnored`, `TnefPropertyWithoutName`, `TnefRecipientIgnored`, `TnefTrailingCrLfIgnored`, `TnefWriterLimit`, `ValueOutOfRange` | The message is converted to an Outlook item (MS-OXCMAIL) and written as TNEF. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | A message is not a calendar item; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | A message is not a calendar item; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | A message is not a calendar item; it is skipped and counted. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | A message is not a contact; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | A message is not a contact; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | A message is not a contact; it is skipped and counted. |
| Msg | Approximated | None | Lost | Lost | `AttachmentIncomplete`, `AttachmentWithoutData`, `DateZoneNotStored`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExtraAuthorsNotMapped`, `FlagsNotCarried`, `FolderNameChanged`, `GroupFlattened`, `InReplyToFirstOnly`, `InvalidMediaType`, `KeywordsNotCarried`, `MsgDuplicatePropertyDropped`, `MsgEmptyStringDropped`, `MsgNamedPropertyUnmapped`, `MsgPropertyAdjusted`, `MsgStorageDropped`, `MsgStorageEntryDropped`, `MsgStringsConverted`, `MsgValueResized`, `NamedPropertyValueSetAside`, `PartHeaderNotMapped`, `PartsTooDeep`, `RepeatedHeaderNotMapped`, `SignatureNotVerifiable`, `SourceDamaged`, `SourceLimit`, `SourceTruncated`, `StoreBookkeeping`, `ThreadIndexNotBase64`, `TnefCodePageDiffers`, `TnefMessageClassUsed`, `TnefNotUsed`, `TnefPartUnpacked`, `TnefPropertyIgnored`, `TnefPropertyWithoutName`, `TnefRecipientIgnored`, `TnefTrailingCrLfIgnored`, `ValueOutOfRange` | The message is converted to an Outlook item (MS-OXCMAIL) and written as an MSG file. A file has no folder or store flags, so the flags and keywords are reported. |
| Pst | Approximated | None | Lost | Lost | `AttachmentIncomplete`, `AttachmentWithoutData`, `DateZoneNotStored`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExtraAuthorsNotMapped`, `FlagsNotCarried`, `GroupFlattened`, `InReplyToFirstOnly`, `InvalidMediaType`, `KeywordsNotCarried`, `NamedPropertyValueSetAside`, `PartHeaderNotMapped`, `PartsTooDeep`, `PstDuplicatePropertyDropped`, `PstEmbeddingTooDeep`, `PstNamedPropertyLimit`, `PstNamedPropertyUnmapped`, `PstObjectStorageDropped`, `PstPropertyAdded`, `PstPropertyAdjusted`, `PstTooManyChildren`, `PstUnsupportedType`, `RepeatedHeaderNotMapped`, `SignatureNotVerifiable`, `SourceDamaged`, `SourceLimit`, `SourceTruncated`, `StoreBookkeeping`, `ThreadIndexNotBase64`, `TnefCodePageDiffers`, `TnefMessageClassUsed`, `TnefNotUsed`, `TnefPartUnpacked`, `TnefPropertyIgnored`, `TnefPropertyWithoutName`, `TnefRecipientIgnored`, `TnefTrailingCrLfIgnored`, `ValueOutOfRange` | The message is converted to an Outlook item (MS-OXCMAIL) and written into the folder it came from. A PST holds flags as properties; a MIME message's flags and keywords are reported. |

### Outlook mail (MSG, OFT, PST, OST, TNEF)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Derived | Lost | Lost | Derived | `AddressSpellingFromTransportHeader`, `AddressUnresolved`, `AttachmentByReference`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `BodyLineBreaksNormalized`, `CompositeTypeOnFlatData`, `DateBeforeFileTimeEpoch`, `DateFromDeliveryTime`, `DateSubSecondDropped`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExchangeAddressWrittenAsSmtp`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `HtmlFromRtf`, `InvalidMediaType`, `KeywordsNormalized`, `KeywordsNotCarried`, `MessageClassNotCarried`, `NamedPropertyValueSetAside`, `NoInternetMapping`, `ReplyToUnresolved`, `RtfCarriedAsTextRtf`, `RtfRedundant`, `RtfUndecodable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `SubjectPrefixMarkerRemoved`, `SubjectWhitespaceTrimmed`, `TextFromRtf`, `TransportHeaderLineSkipped`, `TransportHeaderOverridden`, `TransportHeadersNotUsed`, `TransportHeadersRewritten`, `ValueOutOfRange` | MS-OXCMAIL 2.1 builds the message from the properties; properties with no Internet form are reported. Flags come from PidTagMessageFlags (read, unsent), PidTagFlagStatus and PidTagLastVerbExecuted. |
| Mbox | Derived | Lost | Derived | Derived | `AddressSpellingFromTransportHeader`, `AddressUnresolved`, `AttachmentByReference`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `BodyLineBreaksNormalized`, `CompositeTypeOnFlatData`, `DateBeforeFileTimeEpoch`, `DateFromDeliveryTime`, `DateSubSecondDropped`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `EnvelopeDateUnknown`, `ExchangeAddressWrittenAsSmtp`, `FinalLineEndingAdded`, `FlagsNotCarried`, `FlagsWrittenAsHeaders`, `FolderFlattened`, `FolderNameChanged`, `HeaderLineTooLong`, `HtmlFromRtf`, `InvalidMediaType`, `KeywordsNormalized`, `KeywordsNotCarried`, `MessageClassNotCarried`, `NamedPropertyValueSetAside`, `NoInternetMapping`, `ReplyToUnresolved`, `RtfCarriedAsTextRtf`, `RtfRedundant`, `RtfUndecodable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `SubjectPrefixMarkerRemoved`, `SubjectWhitespaceTrimmed`, `TextFromRtf`, `TransportHeaderLineSkipped`, `TransportHeaderOverridden`, `TransportHeadersNotUsed`, `TransportHeadersRewritten`, `ValueOutOfRange` | MS-OXCMAIL 2.1 builds the message from the properties; properties with no Internet form are reported. Flags come from PidTagMessageFlags (read, unsent), PidTagFlagStatus and PidTagLastVerbExecuted. |
| Maildir | Derived | Lost | Derived | Derived | `AddressSpellingFromTransportHeader`, `AddressUnresolved`, `AttachmentByReference`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `BodyLineBreaksNormalized`, `CompositeTypeOnFlatData`, `DateBeforeFileTimeEpoch`, `DateFromDeliveryTime`, `DateSubSecondDropped`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExchangeAddressWrittenAsSmtp`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `HtmlFromRtf`, `InvalidMediaType`, `KeywordsNormalized`, `KeywordsNotCarried`, `MessageClassNotCarried`, `NamedPropertyValueSetAside`, `NoInternetMapping`, `ReplyToUnresolved`, `RtfCarriedAsTextRtf`, `RtfRedundant`, `RtfUndecodable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `SubjectPrefixMarkerRemoved`, `SubjectWhitespaceTrimmed`, `TextFromRtf`, `TransportHeaderLineSkipped`, `TransportHeaderOverridden`, `TransportHeadersNotUsed`, `TransportHeadersRewritten`, `ValueOutOfRange` | MS-OXCMAIL 2.1 builds the message from the properties; properties with no Internet form are reported. Flags come from PidTagMessageFlags (read, unsent), PidTagFlagStatus and PidTagLastVerbExecuted. |
| AppleMail | Derived | Lost | Derived | Derived | `AddressSpellingFromTransportHeader`, `AddressUnresolved`, `AttachmentByReference`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `BodyLineBreaksNormalized`, `CompositeTypeOnFlatData`, `DateBeforeFileTimeEpoch`, `DateFromDeliveryTime`, `DateSubSecondDropped`, `DefaultValueNotWritten`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExchangeAddressWrittenAsSmtp`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `HtmlFromRtf`, `InvalidMediaType`, `KeywordsNormalized`, `KeywordsNotCarried`, `MessageClassNotCarried`, `NamedPropertyValueSetAside`, `NoInternetMapping`, `ReplyToUnresolved`, `RtfCarriedAsTextRtf`, `RtfRedundant`, `RtfUndecodable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `SubjectPrefixMarkerRemoved`, `SubjectWhitespaceTrimmed`, `TextFromRtf`, `TransportHeaderLineSkipped`, `TransportHeaderOverridden`, `TransportHeadersNotUsed`, `TransportHeadersRewritten`, `ValueOutOfRange` | MS-OXCMAIL 2.1 builds the message from the properties; properties with no Internet form are reported. Flags come from PidTagMessageFlags (read, unsent), PidTagFlagStatus and PidTagLastVerbExecuted. |
| Tnef | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `SourceDamaged`, `SourceLimit`, `TnefWriterLimit` | TNEF carries every property; a type or an OLE object it cannot hold is reported by name. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| Msg | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `FolderNameChanged`, `MsgDuplicatePropertyDropped`, `MsgEmptyStringDropped`, `MsgNamedPropertyUnmapped`, `MsgPropertyAdjusted`, `MsgStorageDropped`, `MsgStorageEntryDropped`, `MsgStringsConverted`, `MsgValueResized`, `SourceDamaged`, `SourceLimit` | Every property is written, with its named-property name, recipients, attachments and embedded messages. Strings are written as Unicode and the store support mask says so. |
| Pst | Exact | Exact | Exact | Exact | `AttachmentIncomplete`, `PstDuplicatePropertyDropped`, `PstEmbeddingTooDeep`, `PstNamedPropertyLimit`, `PstNamedPropertyUnmapped`, `PstObjectStorageDropped`, `PstPropertyAdded`, `PstPropertyAdjusted`, `PstTooManyChildren`, `PstUnsupportedType`, `SourceDamaged`, `SourceLimit` | Every property is written as it is, with its named-property name, recipients, attachments and embedded messages, into the same folder. Properties a PST item must have and the item lacks are added and listed (PstPropertyAdded), and a value stored in a form the repair tool of Outlook rejects is rewritten and listed (PstPropertyAdjusted). |

### Outlook appointment, meeting or task (MSG, PST, OST, TNEF)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Approximated | Lost | None | Derived | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FlagsNotCarried`, `FolderNameChanged`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | Routed to an .ics file in the side directory (or skipped with OtherItemsMode.Skip) by MS-OXCICAL. |
| Mbox | Approximated | Lost | None | Derived | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FlagsNotCarried`, `FolderNameChanged`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | Routed to an .ics file in the side directory (or skipped with OtherItemsMode.Skip) by MS-OXCICAL. |
| Maildir | Approximated | Lost | None | Derived | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FlagsNotCarried`, `FolderNameChanged`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | Routed to an .ics file in the side directory (or skipped with OtherItemsMode.Skip) by MS-OXCICAL. |
| AppleMail | Approximated | Lost | None | Derived | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FlagsNotCarried`, `FolderNameChanged`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | Routed to an .ics file in the side directory (or skipped with OtherItemsMode.Skip) by MS-OXCICAL. |
| Ics | Approximated | Lost | None | Lost | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | MS-OXCICAL: recurrence, exceptions, attendees and reminders carry; properties iCalendar has no field for are reported. |
| JCal | Approximated | Lost | None | Lost | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | MS-OXCICAL: recurrence, exceptions, attendees and reminders carry; properties iCalendar has no field for are reported. |
| XCal | Approximated | Lost | None | Lost | `AmbiguousFirstInstance`, `AmbiguousShortMonth`, `AttachmentIncomplete`, `AttachmentNotCarried`, `AttachmentWithoutException`, `CountOutOfRange`, `DerivedProperty`, `EndMismatch`, `ExceptionWithoutAttachment`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `ForwardNotificationHasNoMethod`, `InconsistentTimeZone`, `LineBreaksNormalized`, `MessageClassNotCarried`, `MissingTime`, `NoIcalMapping`, `OrganizerWithoutSmtpAddress`, `RecurrenceNotCarried`, `RtfBodyNotCarried`, `SenderNotCarried`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `TaskStatusWeakened`, `TrailingBytes`, `TrailingLineBreaksNotCarried`, `Truncated`, `UidSynthesized`, `UnexpectedVersion`, `UnsupportedCalendar`, `ValueOutOfRange` | MS-OXCICAL: recurrence, exceptions, attendees and reminders carry; properties iCalendar has no field for are reported. |
| Tnef | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `SourceDamaged`, `SourceLimit`, `TnefWriterLimit` | Every property travels in the TNEF. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| Msg | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `FolderNameChanged`, `MsgDuplicatePropertyDropped`, `MsgEmptyStringDropped`, `MsgNamedPropertyUnmapped`, `MsgPropertyAdjusted`, `MsgStorageDropped`, `MsgStorageEntryDropped`, `MsgStringsConverted`, `MsgValueResized`, `SourceDamaged`, `SourceLimit` | Every property is written, with its named-property name, recipients, attachments and embedded messages. Strings are written as Unicode and the store support mask says so. |
| Pst | Exact | Exact | Exact | Exact | `AttachmentIncomplete`, `PstDuplicatePropertyDropped`, `PstEmbeddingTooDeep`, `PstNamedPropertyLimit`, `PstNamedPropertyUnmapped`, `PstObjectStorageDropped`, `PstPropertyAdded`, `PstPropertyAdjusted`, `PstTooManyChildren`, `PstUnsupportedType`, `SourceDamaged`, `SourceLimit` | Every property is written as it is, with its named-property name, recipients, attachments and embedded messages, into the same folder. Properties a PST item must have and the item lacks are added and listed (PstPropertyAdded), and a value stored in a form the repair tool of Outlook rejects is rewritten and listed (PstPropertyAdjusted). |

### Outlook contact (MSG, PST, OST, TNEF)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Approximated | Lost | None | Derived | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | Routed to a .vcf file in the side directory (or skipped) by MS-OXVCARD. |
| Mbox | Approximated | Lost | None | Derived | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | Routed to a .vcf file in the side directory (or skipped) by MS-OXVCARD. |
| Maildir | Approximated | Lost | None | Derived | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | Routed to a .vcf file in the side directory (or skipped) by MS-OXVCARD. |
| AppleMail | Approximated | Lost | None | Derived | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | Routed to a .vcf file in the side directory (or skipped) by MS-OXVCARD. |
| VCard | Approximated | Lost | None | Lost | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | MS-OXVCARD: names, phones, e-mail slots, addresses, dates and photo carry; properties vCard has no field for are reported. |
| JCard | Approximated | Lost | None | Lost | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | MS-OXVCARD: names, phones, e-mail slots, addresses, dates and photo carry; properties vCard has no field for are reported. |
| XCard | Approximated | Lost | None | Lost | `AttachmentIncomplete`, `AttachmentNotCarried`, `DefaultValueNotWritten`, `DerivedValue`, `EmailSlotChanged`, `EmptyValueNotWritten`, `ExchangeAddressNotExported`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `LineBreaksNormalized`, `MemberNotCarried`, `NotAContact`, `PhoneSlotChanged`, `PhotoNotIncluded`, `PhotoNotReadable`, `SourceDamaged`, `SourceLimit`, `StoreBookkeeping`, `UnsupportedPhotoType` | MS-OXVCARD: names, phones, e-mail slots, addresses, dates and photo carry; properties vCard has no field for are reported. |
| Tnef | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `SourceDamaged`, `SourceLimit`, `TnefWriterLimit` | Every property travels in the TNEF. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| Msg | Exact | Exact | Exact | Lost | `AttachmentIncomplete`, `FolderNameChanged`, `MsgDuplicatePropertyDropped`, `MsgEmptyStringDropped`, `MsgNamedPropertyUnmapped`, `MsgPropertyAdjusted`, `MsgStorageDropped`, `MsgStorageEntryDropped`, `MsgStringsConverted`, `MsgValueResized`, `SourceDamaged`, `SourceLimit` | Every property is written, with its named-property name, recipients, attachments and embedded messages. Strings are written as Unicode and the store support mask says so. |
| Pst | Exact | Exact | Exact | Exact | `AttachmentIncomplete`, `PstDuplicatePropertyDropped`, `PstEmbeddingTooDeep`, `PstNamedPropertyLimit`, `PstNamedPropertyUnmapped`, `PstObjectStorageDropped`, `PstPropertyAdded`, `PstPropertyAdjusted`, `PstTooManyChildren`, `PstUnsupportedType`, `SourceDamaged`, `SourceLimit` | Every property is written as it is, with its named-property name, recipients, attachments and embedded messages, into the same folder. Properties a PST item must have and the item lacks are added and listed (PstPropertyAdded), and a value stored in a form the repair tool of Outlook rejects is rewritten and listed (PstPropertyAdjusted). |

### Outlook for Mac mail (OLM)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Approximated | Lost | Derived | Derived | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `EmbeddedMessageAsData`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `KeywordsNormalized`, `KeywordsNotCarried`, `OlmFieldDiffersFromSource`, `Unmapped` | The message is rebuilt from the fields the view reads (addresses, subject, dates, identifiers, bodies, attachments); other OLM elements are listed as Unmapped. The read flag becomes Seen, categories become keywords. |
| Mbox | Approximated | Lost | Derived | Derived | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `EmbeddedMessageAsData`, `EnvelopeDateUnknown`, `FinalLineEndingAdded`, `FlagsNotCarried`, `FlagsWrittenAsHeaders`, `FolderFlattened`, `FolderNameChanged`, `HeaderLineTooLong`, `KeywordsNormalized`, `KeywordsNotCarried`, `OlmFieldDiffersFromSource`, `Unmapped` | The message is rebuilt from the fields the view reads (addresses, subject, dates, identifiers, bodies, attachments); other OLM elements are listed as Unmapped. The read flag becomes Seen, categories become keywords. |
| Maildir | Approximated | Lost | Derived | Derived | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `EmbeddedMessageAsData`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `KeywordsNormalized`, `KeywordsNotCarried`, `OlmFieldDiffersFromSource`, `Unmapped` | The message is rebuilt from the fields the view reads (addresses, subject, dates, identifiers, bodies, attachments); other OLM elements are listed as Unmapped. The read flag becomes Seen, categories become keywords. |
| AppleMail | Approximated | Lost | Derived | Derived | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `EmbeddedMessageAsData`, `FlagsNotCarried`, `FolderNameChanged`, `HeaderLineTooLong`, `KeywordsNormalized`, `KeywordsNotCarried`, `OlmFieldDiffersFromSource`, `Unmapped` | The message is rebuilt from the fields the view reads (addresses, subject, dates, identifiers, bodies, attachments); other OLM elements are listed as Unmapped. The read flag becomes Seen, categories become keywords. |
| Tnef | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| Msg | Approximated | Lost | Lost | Lost | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `DateZoneNotStored`, `DefaultValueNotWritten`, `EmbeddedMessageAsData`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExtraAuthorsNotMapped`, `FlagsNotCarried`, `FolderNameChanged`, `GroupFlattened`, `HeaderLineTooLong`, `InReplyToFirstOnly`, `InvalidMediaType`, `KeywordsNotCarried`, `MsgDuplicatePropertyDropped`, `MsgEmptyStringDropped`, `MsgNamedPropertyUnmapped`, `MsgPropertyAdjusted`, `MsgStorageDropped`, `MsgStorageEntryDropped`, `MsgStringsConverted`, `MsgValueResized`, `NamedPropertyValueSetAside`, `OlmFieldDiffersFromSource`, `PartHeaderNotMapped`, `PartsTooDeep`, `RepeatedHeaderNotMapped`, `SignatureNotVerifiable`, `StoreBookkeeping`, `ThreadIndexNotBase64`, `TnefCodePageDiffers`, `TnefMessageClassUsed`, `TnefNotUsed`, `TnefPartUnpacked`, `TnefPropertyIgnored`, `TnefPropertyWithoutName`, `TnefRecipientIgnored`, `TnefTrailingCrLfIgnored`, `Unmapped`, `ValueOutOfRange` | The record becomes a MIME message (its own source when it kept one), then an Outlook item. |
| Pst | Approximated | Lost | Lost | Lost | `AddressUnresolved`, `AttachmentIncomplete`, `AttachmentWithoutData`, `BccNotWritten`, `ConversationTopicWhitespaceTrimmed`, `DateZoneNotStored`, `DateZoneNotStored`, `DefaultValueNotWritten`, `EmbeddedMessageAsData`, `EmbeddedMessageTooDeep`, `EmptyValueNotWritten`, `ExtraAuthorsNotMapped`, `FlagsNotCarried`, `GroupFlattened`, `HeaderLineTooLong`, `InReplyToFirstOnly`, `InvalidMediaType`, `KeywordsNotCarried`, `NamedPropertyValueSetAside`, `OlmFieldDiffersFromSource`, `PartHeaderNotMapped`, `PartsTooDeep`, `PstDuplicatePropertyDropped`, `PstEmbeddingTooDeep`, `PstNamedPropertyLimit`, `PstNamedPropertyUnmapped`, `PstObjectStorageDropped`, `PstPropertyAdded`, `PstPropertyAdjusted`, `PstTooManyChildren`, `PstUnsupportedType`, `RepeatedHeaderNotMapped`, `SignatureNotVerifiable`, `StoreBookkeeping`, `ThreadIndexNotBase64`, `TnefCodePageDiffers`, `TnefMessageClassUsed`, `TnefNotUsed`, `TnefPartUnpacked`, `TnefPropertyIgnored`, `TnefPropertyWithoutName`, `TnefRecipientIgnored`, `TnefTrailingCrLfIgnored`, `Unmapped`, `ValueOutOfRange` | The record becomes a MIME message (its own source when it kept one), then an Outlook item. |

### Outlook for Mac appointment, task or note (OLM)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Approximated | Lost | None | Derived | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FlagsNotCarried`, `FloatingTime`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Routed to an .ics file in the side directory (or skipped). |
| Mbox | Approximated | Lost | None | Derived | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FlagsNotCarried`, `FloatingTime`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Routed to an .ics file in the side directory (or skipped). |
| Maildir | Approximated | Lost | None | Derived | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FlagsNotCarried`, `FloatingTime`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Routed to an .ics file in the side directory (or skipped). |
| AppleMail | Approximated | Lost | None | Derived | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FlagsNotCarried`, `FloatingTime`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Routed to an .ics file in the side directory (or skipped). |
| Ics | Approximated | Lost | None | Lost | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FloatingTime`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Appointments, tasks and notes (VJOURNAL) carry their fields; the rest is listed as Unmapped. |
| JCal | Approximated | Lost | None | Lost | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FloatingTime`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Appointments, tasks and notes (VJOURNAL) carry their fields; the rest is listed as Unmapped. |
| XCal | Approximated | Lost | None | Lost | `AllDayEnd`, `AttendeeStatus`, `CalendarAttachments`, `DateOnlyZone`, `EndZoneIgnored`, `FloatingTime`, `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `NotACalendarItem`, `OrganizerNotAnAddress`, `RecurrenceEnd`, `RecurrenceKind`, `RelativeRecurrence`, `Unmapped` | Appointments, tasks and notes (VJOURNAL) carry their fields; the rest is listed as Unmapped. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| Tnef | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |
| Msg | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |
| Pst | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |

### Outlook for Mac contact or group (OLM)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Approximated | Lost | None | Derived | `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `MemberName`, `NotAContact`, `Unmapped` | Routed to a .vcf file in the side directory (or skipped). |
| Mbox | Approximated | Lost | None | Derived | `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `MemberName`, `NotAContact`, `Unmapped` | Routed to a .vcf file in the side directory (or skipped). |
| Maildir | Approximated | Lost | None | Derived | `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `MemberName`, `NotAContact`, `Unmapped` | Routed to a .vcf file in the side directory (or skipped). |
| AppleMail | Approximated | Lost | None | Derived | `FlagsNotCarried`, `FolderNameChanged`, `KeywordsNormalized`, `KeywordsNotCarried`, `MemberName`, `NotAContact`, `Unmapped` | Routed to a .vcf file in the side directory (or skipped). |
| VCard | Approximated | Lost | None | Lost | `MemberName`, `NotAContact`, `Unmapped` | Contacts and groups (KIND:group) carry their fields; the rest is listed as Unmapped. |
| JCard | Approximated | Lost | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `MemberName`, `NotAContact`, `Unmapped` | Contacts and groups (KIND:group) carry their fields; the rest is listed as Unmapped. |
| XCard | Approximated | Lost | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm`, `MemberName`, `NotAContact`, `Unmapped` | Contacts and groups (KIND:group) carry their fields; the rest is listed as Unmapped. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| Tnef | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |
| Msg | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |
| Pst | Lost | Lost | None | Lost | skipped: `NotMapiConvertible` | An OLM record has no property bag; it is skipped and counted. |

### Outlook for Mac categories and other records (OLM)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Lost | None | None | Lost | skipped: `NotMail` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Mbox | Lost | None | None | Lost | skipped: `NotMail` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Maildir | Lost | None | None | Lost | skipped: `NotMail` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| AppleMail | Lost | None | None | Lost | skipped: `NotMail` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Tnef | Lost | None | None | Lost | skipped: `NotMapiConvertible` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Msg | Lost | None | None | Lost | skipped: `NotMapiConvertible` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |
| Pst | Lost | None | None | Lost | skipped: `NotMapiConvertible` | A category or settings record is not mail, a calendar item or a contact; it is skipped and counted. |

### Calendar file (ICS, jCal, xCal)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| Mbox | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| Maildir | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| AppleMail | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| Ics | Exact | None | None | Lost | none | An iCalendar file converted to iCalendar is the same bytes; the forms of RFC 7265 and RFC 6321 carry the same components, and every difference is a Form code. |
| JCal | Derived | None | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm` | Between forms the data carries; folding and name case change the text and are reported as bookkeeping. |
| XCal | Derived | None | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm` | Between forms the data carries; folding and name case change the text and are reported as bookkeeping. |
| VCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| JCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| XCard | Lost | None | None | Lost | skipped: `NotContactItem` | Not an item of that family; it is skipped and counted. |
| Tnef | Lost | None | None | Lost | skipped: `NotMail` | A calendar file is not a message; it is skipped and counted. |
| Msg | Lost | None | None | Lost | skipped: `NotMail` | A calendar file is not a message; it is skipped and counted. |
| Pst | Lost | None | None | Lost | skipped: `NotMail` | A calendar file is not a message; it is skipped and counted. |

### Card file (vCard, jCard, xCard)

| To | Content | Properties | Flags | Folders | Codes it can report | Note |
|---|---|---|---|---|---|---|
| Eml | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| Mbox | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| Maildir | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| AppleMail | Exact | None | None | Lost | none | Kept as the file's own bytes in the side directory. |
| VCard | Exact | None | None | Lost | none | A vCard file converted to vCard is the same bytes. |
| JCard | Derived | None | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm` | Between forms the data carries; every difference is a Form code. |
| XCard | Derived | None | None | Lost | `FormAmbiguousValueType`, `FormBareParameterAsType`, `FormCharsetRemoved`, `FormComponentNotCarried`, `FormDuplicateParameterMerged`, `FormExtraComponentsDropped`, `FormFolding`, `FormGroupNotCarried`, `FormInlineBinaryAsDataUri`, `FormInvalidXmlCharacter`, `FormItemOrder`, `FormLineNotCarried`, `FormNameCase`, `FormParameterNotCarried`, `FormPropertyNotCarried`, `FormRedundantValueParameter`, `FormStructuredPadded`, `FormTransferEncodingRemoved`, `FormTypeNameNotCarried`, `FormValueNotRepresentable`, `FormVersionNotCarried`, `FormVersionSpecificForm` | Between forms the data carries; every difference is a Form code. |
| Ics | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| JCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| XCal | Lost | None | None | Lost | skipped: `NotCalendarItem` | Not an item of that family; it is skipped and counted. |
| Tnef | Lost | None | None | Lost | skipped: `NotMail` | A card file is not a message; it is skipped and counted. |
| Msg | Lost | None | None | Lost | skipped: `NotMail` | A card file is not a message; it is skipped and counted. |
| Pst | Lost | None | None | Lost | skipped: `NotMail` | A card file is not a message; it is skipped and counted. |

<!-- matrix:end -->

## Calendar items and iCalendar, both ways

The matrix above is the store conversions. The two item converters (`MapiToIcsConverter`, `IcsToMapiConverter`) have the loss codes of
[`conversion.md`](conversion.md); this is what a round trip through an Outlook item gives back, by field, from the sweep in
[`calendar-items.md`](calendar-items.md) ("How it is checked"). *Kept* means equal after the round trip for every event of the corpora.

| Field | Result | What does not come back (loss code) |
|---|---|---|
| Subject, location, description, categories, sequence, alarm, class, priority | Kept | a second alarm (`AdditionalAlarms`), a CLASS outside public, private, confidential (`ClassNotMapped`) |
| First start and length, all-day | Kept | a floating time reads as UTC (`FloatingTimeAssumedUtc`); seconds of a series (`SubMinuteTimeDropped`); a DTSTART the rule does not allow, or at another time than BYHOUR and BYMINUTE, starts the series at its first instance (`AmbiguousFirstInstance`) |
| Series: daily, weekly, monthly, monthly-nth, yearly, yearly-nth, ending never, by count or by date | Kept (every occurrence in the window equal) | a monthly or yearly day 29 or 30 (`AmbiguousShortMonth`) |
| Series: any other rule | One event; the series is not held | `RecurrenceNotMapped` with the cause, `MultipleRRules` |
| EXDATE, RECURRENCE-ID overrides, RDATE paired with an EXDATE | Kept | `ExdateNotOnPattern`, `OverrideNotOnPattern`, `RdateWithoutException`, `RdatePeriodNotCarried`, `RangeThisAndFutureNotCarried` |
| Time zone | Kept, one rule per change of the zone's rules over the series | `UnknownTimeZone` |
| METHOD | PUBLISH, REQUEST, CANCEL, REPLY, COUNTER | other methods are an appointment (`MethodNotMapped`) |
| Organizer, attendees, response status | Kept (a response is sent by the attendee to the organizer) | CHAIR and other roles, user types other than individual and resource, PARTSTAT beyond four values, RSVP per attendee (`AttendeeRoleNotCarried`, `AttendeeTypeApproximated`, `PartstatNotCarried`, `RsvpIsPerMessage`) |
| Free/busy | Kept | |
| STATUS | CANCELLED only | `StatusNotExported` |


## Codes added by the store layer

| Code | Kind | Meaning |
|---|---|---|
| `FolderNameChanged` | Approximated | a folder name was changed for the file system or Maildir++: a character it cannot hold was replaced, or a name too long (100 characters or 240 bytes a level, a whole Maildir++ name of 240 bytes, about 3,000 bytes of nesting, 768 on macOS) was shortened, the levels that do not fit becoming one |
| `FolderFlattened` | Dropped | a single mbox file has no folders |
| `FlagsNotCarried` | Dropped | the destination keeps no flags, or an mbox message's own Status fields were kept over the source's flags |
| `KeywordsNotCarried` | Dropped | the destination keeps no keywords (or a Maildir folder is past 26) |
| `KeywordsNormalized` | Approximated | white space in a keyword or category name became an underscore (Maildir and `X-Keywords` names cannot hold it) |
| `ConversationTopicWhitespaceTrimmed` | Approximated | OLM record rebuilt from the shared view: leading or trailing white space of the conversation topic cannot survive in a header value |
| `FlagsWrittenAsHeaders` | Internal | mbox: Status, X-Status and X-Keywords fields were added |
| `FinalLineEndingAdded` | Approximated | mbox: the message did not end in a line ending and gained one |
| `EnvelopeDateUnknown` | Approximated | mbox: the message has no date; the envelope line carries the Unix epoch so output is reproducible |
| `OlmFieldDiffersFromSource` | Overridden | an OLM record holds the original message as well; where a field of the record differs from it, the original is written and the field named |
| `BccNotWritten` | Dropped | a message rebuilt from the shared view has blind-copy recipients; they are not written |
| `DateZoneNotStored` | Approximated | a message rebuilt from the shared view is dated in UTC |
| `EmbeddedMessageAsData` | Approximated | a message rebuilt from the shared view writes an embedded message as an ordinary attachment |
| `FormFolding`, `FormNameCase`, `FormItemOrder`, `FormLineNotCarried`, `FormRedundantValueParameter`, `FormDuplicateParameterMerged`, `FormCharsetRemoved` | Internal or Approximated | what the JSON or XML form of a calendar or card could not carry exactly (the calendar library's form losses by kind); folding and name case are bookkeeping |

## Command line

```
onemail convert mail.olm out --to maildir          # a store to a Maildir++ tree, folders kept
onemail convert inbox.mbox out.mbox                # the format follows the extension (eml, maildir and emlx need --to)
onemail convert archive.pst out --to eml --folder "Top of Personal Folders/Inbox"
onemail export archive.pst calendar --format ics --json
```

`convert` and `export` print the totals (read, written, skipped by reason, per-folder counts, each loss code with its item count and an
example) and, with `--json`, JSON instead. `--no-other-items` skips calendar and contact items that would go to `_items`. The exit code
is 0 on success (skips and reported losses are not errors), 1 when an item errored or the run failed, 2 for a usage error, 130 when cancelled.

## What was checked

On the corpora (counts per run, all in `tools/convert/run.sh`):

- MIME to EML, mbox, Maildir and EMLX, read back byte-identical: probes 219/224 (5 have no header block and are skipped as `Unreadable`),
  Mime4j 78/80, dovecot mbox 3,237/3,237, dovecot messages 2,858/2,859, Enron sample 5,032/5,032, DBX store 2,053/2,053; none changed.
  An mbox message that lacks a final line ending gains one (`FinalLineEndingAdded`).
- MAPI to EML and back to MAPI: MSG 45 items, 8,743 properties and PST 25 items, 2,399 properties, 0 silent; OLM mail 530 items,
  10,070 fields, 0 silent (11 reported).
- Store to store, items read = written + skipped and folder trees equal on every store (CFReDS OST, Tika PSTs, OLM generated and samples,
  DBX store in 13 folders, dovecot mbox, a Maildir made from it, Enron sample); Python `mailbox` and `email` read every produced EML tree,
  mbox and Maildir with the same folders and counts (18 of 18 runs); MimeKit, Python and Go differential on the produced EMLs ran with
  no unexplained difference.
- Memory: the CMU Enron maildir (517,401 messages, 3,311 folders) to Maildir 48.7 s, peak working set 119 MB; to mbox 23.1 s, 129 MB.
  Every message is read back and counted in the destination.
