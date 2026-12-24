# Fidelity and compatibility

What OneMail reads and writes today, how each format is checked, and the known gaps. The tables are updated with every release; a gap is listed here, never hidden.

**Oracles** (run as released programs, black-box): MimeKit 4.18.2 (NuGet), Python 3.13.17 `email` and `mailbox`, Go 1.26.8
`net/mail` and `mime/multipart`, Python `icalendar` 7.3.0 and `vobject` 0.9.9, libpff tools 20180714. Differences between
OneMail and an oracle are each mapped to an entry in [`ambiguities.md`](ambiguities.md), a documented oracle limit or a
normalisation of the comparison; "unexplained" counts the rest.

**Corpora:** the CMU Enron maildir (May 2015 version, 517,401 messages), Dovecot's `dovecot-crlf` mbox (2,859 messages by
the oracles' split), Apache James Mime4j test messages (80), our generated probes, and the calendar data files listed in
[`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md). None of these is committed; `tools/corpus/` fetches them by pinned URL and hash.

## Known gaps and cautions

- **Writing to an existing PST in place is preview quality: keep a copy of the file before you write to it** ([pst-writing.md](pst-writing.md#in-place)). It commits by MS-PST's two-root protocol; its commit path was reviewed by an engineer who did not write it, and Outlook and its repair tool checked the output. A new PST from the builder is not covered by this caveat.
- **`RecursiveAI.OneMail.Cryptography` is not published on nuget.org.** S/MIME, OpenPGP, DKIM and ARC are built and tested in this repository on OneCrypto, which is a preview, and a stable package cannot depend on a prerelease. The package publishes at the first 1.x release after OneCrypto 1.0, with prerelease versions on the way.
- **Outlook.com provider rows have not been run.** Gmail passed over SMTP, IMAP and POP3 (27 pass, 0 fail); Outlook.com needs an OAuth client that is not set up. Yahoo and iCloud have not been run either. The Dovecot, Postfix, Stalwart and Cyrus containers pass.
- **Outlook's verdict on a signature cannot be read unattended**, so S/MIME signature validity in Outlook's reading window is not checked (the window says "problems with the signature" for valid and tampered messages alike).
- **The repair tool's 65,535-row limit.** `scanpst.exe` miscounts a table of more than 65,535 rows, on stores Outlook wrote as well as OneMail's, so a folder of 66,000 or more items could not be checked with it. Outlook itself opens those stores.
- **The protocol rows are x64 only.** The container protocol suites have not been run on arm64.
- **`LastVerbExecuted` after a real send** (the reply and forward marks Outlook keeps on the original) needs a message that was actually sent, and has not been checked against Outlook.

## Correctness sweep, 2026-11-04

One pass of every correctness check (`Checked` build, x64, AMD Ryzen 9 7950X3D, 32 cores, shared with other jobs; the same oracle versions as above).
The sweep changed no code: it found no crash, no unexplained difference and no non-identical round trip. It ran first on the tree before the OpenPGP
follow-ups, the lazy vCard typed lists and the PST checker's table-NID rule; everything those touch was run again on the tree that includes them (the
suite, the AOT smoke app, the ICS and vCard round trip, the PST write check, and the fuzz targets `pgp-mime`, `vcard-view`, `calcard`, `jcal-jcard`,
`sanitizer-display`, `htmltext`, `mail-open`, whose rows below are the later run). The MIME, differential, MSG, TNEF and source-store libpff rows ran on
the earlier tree; none of the later changes is in code they reach. The Outlook and `scanpst.exe` rows are in the next section; the provider smoke rows are not part of these numbers.

**Fuzzing, 1.0 pass (2026-11-05, commit be1a504 plus the fuzz-harness commits):** all 53 targets of `fuzz/OneMail.Fuzz` (the 2026-11-04 pass said 52; its table
already listed these 53 names and no target has been added since) ran 600 s under libFuzzer (SharpFuzz-instrumented, `Checked`), nine side by side per
run (`tools/fuzz/campaign.sh`; six batches of 8-9 targets on a shared x64 machine). 556.9 M executions in all. Executions in millions, then the `ft` feature
count libFuzzer reported at the end (the host reports a constant `cov: 3` for .NET targets, so only features are comparable):

| Target | Exec (M) | ft | Target | Exec (M) | ft | Target | Exec (M) | ft |
|---|---|---|---|---|---|---|---|---|
| authres | 11.5 | 3,661 | mhtml-uri | 21.2 | 1,269 | reports | 4.3 | 2,803 |
| calcard | 7.9 | 11,014 | mime-reader | 16.1 | 1,498 | rtf-decompress | 21.2 | 104 |
| calendar | 8.3 | 4,051 | mime-tree | 10.0 | 11,473 | rtf-deencap | 20.4 | 1,401 |
| composition | 2.5 | 24,184 | msg | 6.3 | 4,056 | rtf-html | 8.2 | 5,623 |
| contentlines | 16.3 | 2,617 | msg-write | 1.5 | 8,378 | sanitizer | 3.7 | 2,832 |
| dbx | 6.3 | 3,256 | ndb | 3.2 | 5,512 | sanitizer-display | 3.4 | 9,390 |
| dbx-recovery | 2.6 | 2,520 | olm | 12.0 | 357 | sanitizer-reparse | 2.9 | 2,868 |
| dkim-key | 24.9 | 765 | olm-recovery | 5.2 | 2,658 | sasl-challenge | 23.0 | 358 |
| dkim-tags | 19.1 | 994 | oxcmail | 2.2 | 35,654 | smime-structure | 2.8 | 11,672 |
| dns-reply | 28.3 | 246 | oxocal | 1.1 | 17,319 | smtp-reply | 9.6 | 2,307 |
| emlx | 17.4 | 589 | pgp-mime | 3.8 | 16,877 | span-cfb | 31.2 | 70 |
| htmltext | 9.4 | 9,718 | pop3-listings | 10.4 | 4,656 | span-mime | 14.4 | 2,133 |
| imap-fetch | 5.8 | 6,969 | pop3-response | 15.4 | 1,258 | span-ndb | 25.9 | 356 |
| imap-response | 8.4 | 4,138 | pst-messaging | 1.1 | 17,685 | text | 13.8 | 11,103 |
| jcal-jcard | 9.7 | 9,291 | pst-recovery | 0.3 | 19,795 | tnef | 6.3 | 8,163 |
| ltp | 3.8 | 7,684 | recurrence | 1.7 | 5,409 | vcard-view | 9.4 | 6,889 |
| mail-open | 5.9 | 10,851 | render | 0.1 | 2,223 | xcal-xcard | 16.1 | 230 |
| mbox | 13.3 | 980 | render-datauri | 32.4 | 7 |  | |  |

**Findings: 2, both closed.**

* `msg-write` (first run: crash after 13 executions): the target compared the written file with the model and the writer now adds the properties Outlook needs
  on recipients and attachments (`PidTagRowid`, `PidTagRecipientType`, `PidTagAttachNumber`), reporting each as a `PropertyAdjusted` defect. The checker flagged
  that as a difference. A stale checker, not a library fault: the target now ignores those three tags (repro `testdata/fuzz/msg-write-required-defaults.bin`),
  and the rerun passed 600 s, 1.5 M executions, 0 findings.
* `calcard` (timeout, 46-byte input, `testdata/fuzz/calcard-recurrence-numeric-freq-slow.bin`): two faults met in one input. `RecurrenceRule.TryParse` took `FREQ=2` as
  MINUTELY because it parsed the value as an enum (digits included); it now accepts only the seven RFC 5545 names, in any case, and rejects the rest like any invalid rule.
  And the scan limit (`ExpansionOptions.MaxInstancesScanned`) counted only instances that fell before the window, so an event whose DTEND is a thousand years before its DTSTART
  (no instance ever overlaps any window) walked to year 9999 at 26 s on the card path, and over two minutes for SECONDLY. Every instance the expansion looks at and does not yield
  (before the window, excluded, replaced by an override, outside the window) now counts, so each expansion stops at the same limit and reports `ScanLimit` (the card: `ExpansionLimited`).
  Re-run after the fix: `calcard` 7.9 M executions in 600 s, 0 findings; with it `calendar` 13.3 M, `recurrence` 2.1 M, `oxocal` 1.4 M, `oxcmail` 2.6 M, `jcal-jcard` 12.4 M and
  `composition` 3.0 M (the targets that reach recurrence parsing or expansion), all 600 s, 0 findings.

`rtf-decompress`, `render-datauri`, `xcal-xcard` and `span-cfb` saturate early (a handful of new features after the first seconds); `render` is slow
because each input renders to PDF.

**MIME differential**, OneMail against each oracle (MimeKit 4.18.2, Python 3.13.17 `email`, Go 1.26.8), per corpus: messages identical / differing.
Every difference maps to an entry in [`ambiguities.md`](ambiguities.md) or to a documented oracle limit (`LIMIT-*`); unexplained is 0 in all 12 runs.

| Corpus | Messages | Go | MimeKit | Python | Unexplained |
|---|---|---|---|---|---|
| CMU Enron maildir | 517,401 | 467,377 / 50,024 | 469,819 / 47,582 | 517,075 / 326 | 0 |
| Dovecot `dovecot-crlf` | 2,859 | 2,692 / 167 | 2,847 / 12 | 2,821 / 38 | 0 |
| Mime4j test messages | 80 | 36 / 44 | 65 / 15 | 59 / 21 | 0 |
| `testdata/differential` probes | 224 | 151 / 73 | 183 / 41 | 174 / 50 | 0 |

The counts equal the 0.1.0-preview.1 full run cell for cell. What the differences are, for Enron: against Go, 47,198 address lists Go's `net/mail` rejects
(`LIMIT-go-address-list`) plus H10 (1,693), E7 (971), D10 (271), address quoting (72) and H5 (29); against MimeKit A15 (47,171), N15 (409), H5 (82), A16 (3),
E2 (2); against Python A10 (221), A16 (66), A12 (27), H10 (9), H4 (3), E1 and N11 (1 each). The other corpora spread over the same entries.

**Round trips** (untouched input written back):

| Format | Input | Result |
|---|---|---|
| MIME, entity tree parsed and written; reader events cover the input | Enron 517,401 (1.42 GB), dovecot messages 2,859, the dovecot mbox split into 2,859, Mime4j 80, probes 225 | byte-identical 523,424 / 523,424 |
| ICS, vCard (content-line tree) | `testdata/calendar` 586 files and the fetched calendar corpora 813 files (libical 640, Thunderbird 86, ical.js 51, ez-vcard 18, biweekly 15, sabre 3) | byte-identical 1,399 / 1,399 |
| MSG property and value streams re-encoded | 53 corpus + 7 generated | identical 60 / 60; the 2 fuzz-minimised corpus files are refused in strict mode by design (typed defect; they open with `Recovery`) |
| TNEF attribute layer and MAPI properties | 7 files (Tika, POI) | identical and property-exact 7 / 7 |
| PST written by `PstBuilder` from each source, then compared property by property | 8,922 messages from the Tika PSTs, the CFReDS OST, 53 MSG, 7 TNEF, 78 Mime4j, 5,032 Enron and 3,237 dovecot messages (the 490 OLM items are checked by `propexact` and libpff only) | 0 unmatched, 0 property differences, 0 defects; `pffinfo` opens every file |

**libpff agreement** (`pffexport` 20180714, distribution package) on the source stores, Tika `testPST.pst`, `testPST_variousBodyTypes.pst` and the CFReDS OST:
folders, items, recipients and attachments, 548 compared fields, 0 differences; lists-tables-properties layer 0 defects; no unreadable block, no invalid
allocation map. On the PSTs we write, `pffexport` finds every item (5,032 of 5,032 Enron; 3,241 against 3,237 dovecot messages, the extra four being embedded
messages it counts) and shows only its known reading limits ([`pst-writing.md`](pst-writing.md)): the narrow-string code page (it ignores
`PidTagMessageCodepage`), `Attachment.txt` for an unnamed attachment (48 cases), a `_` in front of a numeric attachment name (11), and one POI MSG whose
subject it reads as `Importance:` plus tabs (explained: `blank.msg` has an empty subject, and pffexport then writes `Subject:` with no line end, so the next label lands on the same line of `OutlookHeaders.txt`; ours is right).

**Working set**, indicative runs on a loaded machine (release build). The largest real store in the corpora is a 16 MiB OST, so the large stores are generated.

| Workload | Size | Peak working set |
|---|---|---|
| Enumerate an mbox (`OneMailRanges scan`) | 1, 4, 16 GiB (15,741 / 63,114 / 252,421 messages) | 46.7, 46.2, 46.6 MiB; 40 bytes allocated in total |
| Build a PST (`PstBuilder`) | 100,000 and 1,000,000 messages (370 MiB and 3.7 GiB file) | 112 and 115 MiB |
| Read every message of a generated PST, write an mbox (`onemail convert`) | 100,000 and 1,000,000 messages | 109 and 114 MiB |
| CMU Enron maildir to mbox (`onemail convert`) | 517,401 messages, 1.45 GB | 133 MiB |

All four are flat from 1x to 10x or 16x the size.

The suite on the merged tree: 3,606 tests, 0 failed, 63 skipped; the AOT smoke app publishes with 0 warnings and every check in it passes.

Gap found and left: one POI MSG (`0x2001a4` in the written PST) whose subject `pffexport` reads from the header-like line after it while ours reads an empty
subject; not yet checked against the file's own properties.

## Calendar card

`CalendarCard` ([`calendar-card.md`](calendar-card.md)), checked on the calendar corpora (libical, ical.js, biweekly, sabre/vobject, Thunderbird holidays, the
RFC examples) and the generated fixtures `testdata/calendar/card`, the MSG, OLM, TNEF and PST/OST corpora, and Outlook items generated from the
iCalendar files by the MS-OXCICAL import. Cards: 3,524 from the fetched corpora (ics 3,502, msg 2, olm 8 appointments; Add 96, Cancel 161, Counter 65,
DeclineCounter 32, Publish 171, Refresh 64, Reply 309, Request 790, none 1,816, other 10), 0 exceptions, 0 OneHtml parse errors over 7,048 documents.
Recurrence sentences: 336 of 337 real rules described, the other "Repeats (custom rule)"; every described rule of the corpora (1,070) and of 2,700
generated shapes parses back to the same frequency, interval, weekdays, days, month, count and until date. Occurrence lists (50 per series) against the
expansion they are built on and against `recurring-ical-events` 3.8.2 over 2,384 recurring components: 2,357 equal, 14 stopped early by the card's own scan
limit with a typed defect, 13 outside the naive case window, 0 unexplained; against the oracle 2,248 equal, 98 where the expansion itself differs
from the oracle (explained in `recurrence.md`), 0 unexplained. XSS: the 233 sanitiser vectors in every text field (summary, location, description,
URL, conference, attachment and its name, organizer and attendee names and addresses, role, status), rendered in headless Chromium without a sanitiser:
0 scripts run, 0 requests (the raw vectors as control: 42 scripts, 58 requests). The Outlook meeting items in the corpora are few (two appointments in
MSG); the Outlook-item path is checked on generated items only, and Outlook-produced meeting items have not been compared.

## Outlook's repair tool on files written by 1.0.4, 2026-12-24

`scanpst.exe` 16.0.20625.20254 (Microsoft 365, Windows 11), check only, never repair. What Outlook itself shows of files written by 1.0.4 is in the next section. All files are generated or made from the open-source test files.

| Files | Checked | `scanpst.exe` |
|---|---|---|
| PST builder: `onemail convert` of messages, MSG files, two PSTs and three calendar and contact test sets (two of the three give an empty store); 3,000 generated items | 8 | 8 minor only |
| In-place edits of three base stores, row by row / tables whole | 21 + 21 | 42 minor only |
| Compaction through the builder | 3 | 3 minor only |
| Messages read from `PstWritableStore.View` and written back after commits (`ReplaceMessage`, `AddMessage`), moved then replaced, and the store they came from; both table modes | 5 | 5 minor only |
| Items copied from a damaged store with `SourceIncomplete` reported, through the writable store and the builder | 3 | 3 minor only |
| Adding by conversion to a copy of a PST that Outlook wrote | 2 | 2 minor only |
| Edits of folders whose names are 8-bit strings, both table modes | 2 | 2 with errors (below) |
| Controls: the base stores and test PSTs before any change | 5 | 5 minor only |

"Minor only" is what the tool also says about the controls.

**8-bit folder names.** In a Unicode PST whose folder names are stored as 8-bit strings (made here by altering a store of ours; OneMail does not write
such names itself), the tool reports each such folder as `Missing PR_DISPLAY_NAME`, before any edit and after one: 1.0.4 leaves the name as it is.
Version 1.0.3 relabelled the name as UTF-16 without converting it when it edited the folder; the tool accepts that, but the name is unreadable.
How Outlook shows either has not been checked.

## Outlook on files written by 1.0.4 and by the source after it, 2026-12-24

Outlook 16.0.20625.20254 (Microsoft 365, Windows 11), through its object model (`tools/outlook`), and `scanpst.exe` of the same build, check only. Two
sets of the same shape: one written by 1.0.4, one by the source at commit 8b9aa5a (1.0.5 in development). In every PST the folders and item counts are
compared in full, and up to 25 items per folder (subject, class, bodies, recipients, attachments): 2,074 and 2,068 items.

| Files | 1.0.4 | 8b9aa5a |
|---|---|---|
| PSTs opened with no dialog | 72 / 72 | 71 / 71 |
| PSTs that agree with OneMail's reader | 49 | 48 |
| Messages added to a copy of a store Outlook made (opened; `scanpst.exe` minor only) | 1 | 1 |
| MSG and OFT files written by the library, opened | 33 / 33 | 33 / 33 |
| of these, agreeing with OneMail's reader | 27 | 27 |
| `scanpst.exe` on the PSTs | see above | 68 minor only, 3 with errors (below) |

What differs in the PSTs: for messages with an HTML body Outlook derives the plain body from the HTML (most of the files); attachments whose data was
already missing in a damaged source cannot be saved, as reported when they were written; and one unedited control with hand-altered 8-bit folder names
(Outlook shows the old names). The three `scanpst.exe` errors are the stores with those hand-altered names (`Missing PR_DISPLAY_NAME`). Additions to the
Outlook-made store differ only where the untouched store does, or in a derived plain body.

**What Outlook showed differently in MSG and OFT files written by 1.0.4 and by 8b9aa5a (both sets):**

- **An attached message without `PidTagMessageFlags` cannot be opened or saved** ("Cannot save the attachment"). This includes mail with an attached
  message converted to MSG. Adding the property to the attached message cures it.
- **A message with neither `PidTagMessageFlags` nor `PidTagHasAttachments` shows no attachments**, although they are in the file. Either property cures
  it. Messages converted from mail or copied from a store have one of them; a message built by hand may not.
- **A template (OFT) with only a plain text body, opened as a template, shows characters outside the Windows code page as `?`.** A template Outlook saved kept them,
  and lost them once its compressed RTF body was removed; with that body put into one of ours, ours showed them.
- A message written with 8-bit strings (`Strings = Ansi`) and an HTML body was shown as plain text.

Smaller: the plain body of one template with an HTML body read as empty at first, and messages with an HTML body have their plain body derived from it.
Of the seven test files in `testdata/msg/generated`, which a test-side builder writes, Outlook refuses four; rewritten by the library all seven open.
Not checked here: the appearance on screen, and calendar and contact fields beyond those named above.

### After the attachment fixes (1.0.5 in development)

The same Outlook opened a smaller set written by the fixed writer on 2026-12-24: 4 mails from the Mime4j test messages and 1 made-up mail, each with
attached mails, converted to MSG; 3 MSG and 1 OFT built by hand with no `PidTagMessageFlags`; the 7 rewritten test files; 4 files that had agreed
before; and one PST converted from the mail with an attached mail. All opened with no dialog. Every attached message opened and saved, down to three
levels, and the built files showed their attachments. The 4 Mime4j files as the writer made them before the fix (8b9aa5a), opened in the same run, failed with "Cannot save the
attachment". The PST agreed with OneMail's reader and `scanpst.exe` found minor inconsistencies only.

- Fixed: the attached message without `PidTagMessageFlags`, and the built or converted message with attachments and neither flag.
- Kept on purpose: an MSG file that is read and written back keeps its own flags (adding an attachment to it sets the attachment flag). Two of the seven test files have neither property; Outlook refuses
  the originals, and opens the rewritten ones showing no attachments.
- Not fixed: the template with only a plain text body, and the HTML body of a message written with 8-bit strings.

The full sets have not been run again with the fixed writer.

## Outlook and its repair tool, 2026-11-04

Outlook 16.0.20527 (Microsoft 365, Windows 11) and its repair tool `scanpst.exe` 16.0.20527.20088, driven by `tools/outlook` through the object model and a signed-in desktop session; the stores are the ones the checks above wrote. Method and the list of rules this found: [`pst-writing.md`](pst-writing.md), *What Outlook requires beyond MS-PST*.

| Check | Files | Outlook opens, no dialog; items, folders, counts agree with our reader | `scanpst.exe` (no repair) |
|---|---|---|---|
| PST builder output (mail, items, MSG, Tika conversions, 3,000 generated, 5,032 Enron) | 8 | 8 / 8 open; 7 agree, 1 pairing difference (below) | 7 minor only, 1 with 2 findings (`from-msg.pst`, fixed: now minor only, Outlook shows all 7 items and their attachments) |
| Outlook-written stores and the durability bases | 5 | 5 / 5 | 5 / 5 minor only |
| In-place edits, row by row / tables whole | 21 + 21 | 42 / 42 | 42 / 42 minor only |
| Compaction through the builder | 3 | 3 / 3 | 3 / 3 minor only |
| One folder of 100,000 items, before and after 200 added / deleted / moved / rewritten | 5 | 5 / 5 (100,010 items and the edited counts) | not completed: the tool miscounts a table over 65,535 rows (60,000: clean; 66,000: errors; an Outlook-written 70,000-item folder: the same errors) |
| Repair into a new PST from Outlook-made damaged stores (mixed, 770-item), 11 damages each | 22 | 22 / 22 | 22 / 22 minor only |
| Same from an Outlook-made ANSI store | 11 | not recorded | 11 / 11 minor only |
| MSG / OFT written from fixtures, mixed-store items and Tika mail (29 messages, each as .msg and as .oft; after the Outlook-required repairs of `msg.md`) | 58 | 58 / 58 open (OFT through `CreateItemFromTemplate`) and save a copy | n/a |
| The same messages written in 8-bit string mode and as given | 28 | 28 / 28 open and save a copy | n/a |
| One folder of 70,000 items **written by Outlook** (copied inside Outlook from a store of ours) | 1 | opens | the same miscount as ours: `bad row count (cRow=70000, cRowBTH=4464)`; the 65,535-row limit is the tool's |
| MSG files Outlook wrote (controls) | 24 | 24 open and save | n/a |

"Minor only" is what the tool also says about the stores Outlook wrote (Tika `testPST` files and the two bases made from them). Forensic recovery on an Outlook-made store with 6 items deleted for good: `Live` 23, `Orphaned` 6, the 6 subjects exactly, 0 false `Live` ([`recovery.md`](recovery.md)). The repair tool's own repair recovers fewer items than ours in all 12 damaged stores compared. Open failures and findings are listed in [`pst-writing.md`](pst-writing.md) and [`msg.md`](msg.md); not checked: S/MIME signature validity in Outlook (the reading window says "problems with the signature" for valid and tampered messages alike), our appointments and contacts against Outlook's own, the conversation index and forward threading.

## 0.4.0-preview.1

Bodies, display and conversion are complete for this stage; the sections below hold each format's numbers. The display sanitiser
passed its review by an engineer who did not write it (see [`display-html.md`](display-html.md), *Review*). Fuzzing, 600 s per target with 0 findings:
`sanitizer` 3.9M executions, `sanitizer-reparse` 2.5M, `sanitizer-display` 3.4M, `htmltext` 10.0M, `composition` 2.7M, `calcard` 5.4M,
`render` 0.05M, `render-datauri` 32.5M, `msg-write` 1.5M, `msg` (recovery on) 8.0M, `dkim-key` 30.9M, `dns-reply` 34.0M, `dkim-tags` clean.
Also in this preview: MSG and OFT writing and the PST write primitives (Outlook opening the written files is not yet verified),
opt-in MSG recovery, and DKIM and ARC (the cryptography code had not yet been reviewed by an engineer who did not write it). Known gaps: no Outlook-produced
calendar, contact or distribution-list fixtures yet, and no Outlook check of written files (both need Outlook).

## 0.3.0-preview.1

Calendar and contacts, the other stores and the Outlook item semantics on read are complete for this stage; the sections below
hold each format's numbers. Fuzzing, 600 s per target with 0 findings: `dbx` 8.1M executions, `olm` 17.5M, `oxocal` 0.3M,
`rtf-html` 5.0M, `jcal-jcard` 12.8M, `xcal-xcard` 19.7M, `contentlines` 20.4M, `calendar` 11.2M, `vcard-view` 11.7M,
`recurrence` 2.1M, plus the display, bodies and composition targets in their sections. Known gaps: no Outlook-produced
calendar, contact or distribution-list fixtures yet (needs Outlook).

## 0.2.0-preview.1

Added since 0.1; the 0.1 section further down lists what that first release read and wrote, and each row there is still current except where a later section says otherwise. Further oracles for these rows, all run as released programs: Python `extract-msg` 0.55.0,
`compressed-rtf` 1.0.7, `RTFDE` 0.1.2.2 and `tnefparse` 1.4.0; `tnef` 1.4.18 and `ytnef` 2.1.2 (distribution packages); `recurring-ical-events`
3.8.2 and `python-dateutil` 2.9.0; Ical.Net 5.2.3 (NuGet, public API). Further corpora, fetched and never committed: the NIST CFReDS Data
Leakage case OST, and MSG, PST and TNEF test files from Apache Tika and Apache POI ([`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md)).
Outlook 16.0.20527 has since opened written MSG, OFT and PST files: see *Outlook and its repair tool* above.

| Format | Read | Write | Differential (unexplained / compared) | Round-trip | Fuzzed | Known gaps |
|---|---|---|---|---|---|---|
| MSG / OFT (MS-OXMSG) | yes | yes | 0 against extract-msg on 58 files, 15,609 properties; view fields 0 on 53 files, 690 fields | property streams re-encode identical 60 / 60 | yes | two fuzz-minimised files from the corpus are refused by default (typed defect) and open with `MsgReaderOptions.Recovery`, which turns the compound file reader's damage list into defects ([`msg.md`](msg.md)); writing: property-exact read-back (see below); **Outlook open: 58 / 58 written MSG and OFT files open and save a copy in Outlook 16.0.20527** (*Outlook and its repair tool*, above) |
| PST Unicode, OST (MS-PST: NDB, LTP, messaging) | yes | no | libpff `pffexport` agrees on folders, items, recipients and attachments: 0 differences on the CFReDS OST, Tika `testPST` and `testPST_variousBodyTypes`, and generated ANSI and Unicode stores (128 items); property contexts and tables read with 0 defects (3,771 + 998 + 733 properties) | n/a | node database, tables, messaging | Apache Tika's `testPST.pst` and `testPST_variousBodyTypes.pst` are real Unicode PSTs with 512-byte pages (wVer 23, checked on the header); no 4 KiB multi-map store from Outlook is public, so those are checked only on files we generate; the one ANSI store is one Outlook made for us. libpff cannot read 4 KiB tables whose rows sit in a data tree, so those have no differential yet. Associated (hidden) items are read but libpff does not export them |
| PST Unicode write: new files (`PstBuilder`, `onemail convert --to pst`) | no | yes (Outlook opens the stores: see the Outlook section above) | every source message against every message written, property by property (`pstcheck`): 0 unmatched in 8,432 messages from the Tika PSTs, CFReDS OST, 53 MSG, TNEF, mime4j, Enron sample and dovecot mbox (the OLM store's 490 items are checked by round-trip and libpff only); the properties MS-PST requires of an item are added when missing and reported; `pffinfo` opens all 10 files, `pffexport` finds all 8,922 items and agrees with our reader on folders, recipients and attachment bytes except for the libpff behaviours in the last column; node database 0 defects, AMaps and density list clean | property bags equal the raw tables: 0 differences in 8,922 messages; kill test (50 runs): 8 whole files, 42 refused, 0 in between | n/a (writer) | libpff behaviour, not file defects: it decodes narrow strings with its own `-c` code page and ignores `PidTagMessageCodepage` (Chinese and Cyrillic MSG subjects and HTML), it drops the first letter of two OLM subjects (both end in byte 0xD1), it names an unnamed attachment `Attachment.txt`, and `pffexport` leaves `IPM.Post` items out. Outlook opens the written files and `scanpst.exe` reports only minor findings on all but two cases (stores over 65,535 rows in a folder, and MSG-built stores with 8-bit strings), see `pst-writing.md` |
| PST ANSI | yes | no | one store Outlook wrote (`testdata/pst/outlook-ansi.pst`, 36 messages): 0 differences against `pffexport` 20180714, property bags equal the raw tables (1,826 properties); a larger Outlook-made ANSI store opens in Outlook (folders with 20, 40 and 10 items); generated stores | n/a | yes | one small real sample: ANSI allocation page CRC variants and big ANSI stores are seen on generated files only; ANSI is never written |
| TNEF / winmail.dat (MS-OXTNEF) | yes | yes | 0 against tnefparse, tnef and ytnef: 563 checks, 125 explained | attributes identical 17 / 17; MAPI property-exact 17 / 17 | yes | no TNEF-in-MIME message in the public corpora; checked on generated wrappers (64 messages) |
| Compressed RTF (MS-OXRTFCP) | yes | yes | decompression identical to compressed-rtf on 45 / 45 bodies, CRC 45 / 45; our output read back by both readers 45 / 45 | 97 exact + 1 line-ending | yes | `\objattph` positions become placeholders |
| HTML and text from RTF (MS-OXRTFEX); native RTF to HTML | yes | encapsulation only | against RTFDE on 35 bodies: only line-ending and no-break-space differences (documented); native RTF to HTML on 123 documents: 0 unexplained against LibreOffice 24.2.7, pandoc 3.13 and unrtf 0.21.10 (pandoc/unrtf rules are class-level) | n/a | yes | |
| MAPI and MIME conversion (MS-OXCMAIL) | yes | yes | see the conversion table below | 0 silent losses both ways | yes | |
| ICS recurrence and time zones (RFC 5545 3.8.5, VTIMEZONE, IANA, Windows names) | yes | n/a | 2,384 recurring components against recurring-ical-events (2,372 compared), python-dateutil (2,378) and Ical.Net (2,189): every difference is explained except two generated rules that repeat by the second, which stop after 188 of 240 dates with an `IterationLimit` defect; every RFC 5545 example passes; DST transitions 108 / 108 in four zones | n/a | yes | rules that rarely match can stop early at the iteration limit, always reported |
| jCal, jCard, xCal, xCard (RFC 7265, 7095, 6321, 6351) | yes | yes, with a loss report | against ical.js, Python icalendar, biweekly and ez-vcard in three directions, every difference mapped to a rule ([`jcal-xcal.md`](jcal-xcal.md)); xCal and xCard have one oracle each | form to tree to form per [`jcal-xcal.md`](jcal-xcal.md) | yes | |

Speed: PST/OST against XstReader.Api, MSG against MsgReader and TNEF against MimeKit all meet the bar on x64 and arm64 (geometric means
0.197 / 0.320, 0.096 / 0.101, 0.312 / 0.287; worst row 0.569). Working set stays near 100 MB (x64) from 1,000 to 50,000 messages (826 MB
store). Details in [`benchmarks.md`](benchmarks.md).

## Windows

The suite also runs on win-x64. Two things behave differently there, both documented: IANA time zone names resolve through the Windows
zone each maps to (CLDR), so instants before the last rule change (US dates before 2007) follow today's rules rather than IANA's
([`recurrence.md`](recurrence.md), Z5); and Maildir files are written with `;` before the info section instead of `:`, which
Windows file names cannot hold, while both are read everywhere ([`mailboxes.md`](mailboxes.md), S19).

## 0.1.0-preview.1

| Format | Read | Write | Differential (unexplained / compared) | Round-trip of untouched input | Fuzzed | Known gaps |
|---|---|---|---|---|---|---|
| MIME / EML (RFC 5322, 2045-2049, 2047, 2231, 6532) | yes | yes | 0 against each of MimeKit, Python, Go on 517,401 + 2,859 + 80 + 224 messages | byte-identical: 517,401 / 517,401; 2,859 / 2,859; 80 / 80 | reader, tree | ambiguity resolutions are provisional until mail clients are observed |
| Charsets and encoded words (WHATWG encodings, UTF-7, IMAP UTF-7, ISO-2022-JP, RFC 2047/2231) | yes | yes | 0 against MimeKit (22,000 cases), Python (23,973), Go (21,412) | n/a | yes | |
| Structured headers (addresses, dates, message ids, parameters) | yes | yes | included in the MIME row | n/a | via tree | |
| multipart/report: DSN (RFC 3464), MDN (RFC 8098), ARF (RFC 5965) | yes | yes | 0 against MimeKit and Python on 125 messages | 125 / 125 | yes | no real-world reports in the corpora; checked on generated and RFC-derived fixtures |
| MHTML (RFC 2557) | yes | yes | 0 (same run); URL resolution 0 against Python `urljoin` on 218 pairs | yes | yes | |
| `Authentication-Results` (RFC 8601), `Received-SPF` (RFC 7208) | yes | no | 0 against MimeKit (34 fields); Python has no parser | n/a | yes | `Received-SPF` has no oracle |
| mbox: mboxo, mboxrd, mboxcl, mboxcl2, Gmail Takeout labels (RFC 4155) | yes | yes | message boundaries: 0 against Python and MimeKit on 17 files, 3,798 messages | record copy 16 / 16 | yes | MMDF not supported |
| Maildir (Courier and Dovecot flags and keywords) | yes | yes | 0 against Python `mailbox` | 48 / 48 | via store tests | Courier keyword file line format unverified against a real store; one directory listing held in memory |
| Outlook Express DBX (5/6) | yes | no | 0 against undbx 0.21: 2,053 real records (34 with text) in 13 folders, 3,512 generated messages in 12 folders | n/a | dbx | one real store (a Windows XP laptop image, 28 files); OE4 files are not read; deleted and orphaned messages are read only on request (next row) |
| Outlook Express DBX deleted and orphaned messages (opt-in) | yes (`DbxReader.RecoverDeleted`) | no | generated stores with deleted and unlinked messages (Inbox, Sent Items, Drafts, Projects 200, Everything, Untouched): 162 of 162 found, tags FreeSpace 131 and Orphaned 31, 0 Live, 0 live duplicates; counts equal `undbx -r` (live + recovered) on all six; the one freed message in the CFReDS Hacking Case (`Inbox.dbx`, 20 freed segments) equals undbx's output but for the four bytes per segment undbx fills with `-` and we leave out | n/a | dbx | the free-list link overwrites four bytes of every freed segment and the last segment's length; see [`recovery.md`](recovery.md) |
| PST/OST damaged stores and deleted items (opt-in forensic) | yes (`PstRecovery`) | yes: a new Unicode PST of what was found, with provenance properties and a JSON report | see [`recovery.md`](recovery.md): generated 3,000-message store, Tika `testPST` files and the CFReDS OST, each damaged 11 ways: 0 exceptions, every repaired store opens with no defect; header or root pages destroyed: 100 % property-exact; allocation maps or density list destroyed: nothing lost | n/a | pst | one Outlook-made ANSI store (11 damages, repaired stores scan clean); a deleted node whose page survives is not told from a live one once the node tree is lost; recipients and attachments of a message found by block only are lost |
| OLM damaged archives (opt-in) | yes (`OlmReaderOptions.Recovery`) | no | bill_rapp (484 items) and outlook_example (28): 9 damaged variants each (truncated at 25/50/90%, garbage between entries, no or wrong central directory, corrupt entries, corrupt late in a calendar, zero block): 0 exceptions, 100% for directory damage and garbage, every other loss has a damage record | n/a | olm | whole-record granularity: the record being read when data ends is dropped; see [`recovery.md`](recovery.md) |
| EMLX and Apple Mail `.mbox` bundles | yes | yes | ground truth 14 / 14 | 14 / 14 | yes | flag bits unverified against a real Apple Mail store |
| ICS (RFC 5545, 5546, 7986), vCard 2.1 / 3.0 / 4.0 | yes (content lines, component trees, typed views; contacts below) | yes | see [`calendar.md`](calendar.md) | 1,372 / 1,372 | yes | recurrence expansion, time zones and the JSON and XML forms are in their own sections below |
| The shared read view, `Mail.Open`, `Mail.Parse`, format sniffing | yes | n/a | agrees with the tree on 8,566 messages; attachment lists agree with Python except documented choices (V1-V8) | n/a | yes | |
| PST / OST node database (MS-PST NDB) | yes (lower layer only) | no | NIST CFReDS OST: every node and block enumerates, header agrees with libpff | n/a | yes | messages from PST and OST are in the view (rows above); one small Outlook-made ANSI store reads (see the PST ANSI row); 4 KiB multi-map stores untested on real files (no public sample) |


## Contacts (vCard typed view, Outlook contacts, MS-OXVCARD)

Method and rules: [`contacts.md`](contacts.md). Outlook 16 has opened written files (*Outlook and its repair tool*, above) but no contact has been compared with Outlook's own. The corpus has two contact items (Tika and POI MSG, the same contact) and no
Outlook contact PST, so the MS-OXOCNTC properties are covered by 56 generated contacts and 8 lists (`ContactTool gen`, seed 20261031). Oracles run black-box:
vobject 0.9.9, FolkerKinzel.VCards 8.2.0 (public API), extract-msg 0.55.0.

| Check | Against | Result |
|---|---|---|
| vCard typed view, fetched corpus (28 .vcf) | vobject / FolkerKinzel.VCards | vobject: 25 compared (3 it cannot parse), 365 agree, 17 explained, **0 unexplained**; FolkerKinzel: 28 compared, 417 agree, 37 explained, **0 unexplained** |
| vCard typed view, generated 2.1/3.0/4.0 (60) + RFC examples + hand fixtures (86 files) | vobject / FolkerKinzel.VCards | vobject: 83 compared, 998 agree, 31 explained, **0**; FolkerKinzel: 86, 909 agree, 81 explained, **0** |
| vCards we produce (132 files from the 2 real and 64 generated items, 3.0 and 4.0) | vobject / FolkerKinzel.VCards | both parse **all 132**; vobject 2,393 agree, 17 explained, **0 unexplained**; FolkerKinzel 2,204 agree, 254 explained, **0** |
| Contact fields (2 real + 56 generated MSG) | extract-msg | 58 contacts, 4,408 field checks, **0 differences** |
| Contact to vCard to contact (3.0 / 4.0) | every property exact, derived or in the loss report | real (2): 44 / 42 exact, 168 / 170 reported, 16 derived, **0 mismatch, 0 silent**; generated (56): 2,016 / 2,002 exact, 713 / 717 reported, 103 / 113 derived, **0 mismatch, 0 silent** |
| vCard to contact to vCard (138 cards) | every card property carried or reported; contact stable on a second round | 1,311 carried, **0 not carried and not reported**; 137 / 138 stable (the one: a card without `FN` gets one composed from `N`) |
| Byte-identical round trip of untouched vCards | the content-line tree | 28 + 86 corpus and generated files and 132 produced cards: all byte-identical |
| Fuzz `vcard-view` | 600 s, `Checked` build | 5,049,889 executions, 0 findings |

Gaps: no Outlook-produced contact PST or MSG with the full property set, and no Outlook import/export of vCards to compare against (Outlook 16 has opened the written files only).
The slot order of telephone numbers and email addresses is approximated by a vCard and reported (`PhoneSlotChanged`, `EmailSlotChanged`).

## MS-OXCMAIL conversions (MAPI to MIME and back)

Checked on the 45 Tika and POI MSG files and the 25 Tika and CFReDS PST/OST items that are mail, and on message files for the other
direction. Method and rules: [`conversion.md`](conversion.md). Outlook 16 has not been used to compare conversions (it opened written files only); the oracles are MimeKit 4.18.2 and Python 3.13.17
`email`, black-box.

| Direction | Checked against | Result | Known gaps |
|---|---|---|---|
| MAPI to MIME (EML) | OneMail, MimeKit and Python read each exported EML; subject, From, To, Cc, Date, Message-ID, text and HTML body hashes, attachment names, sizes and SHA-256 compared with the source item's | 70 / 70 items parse with no defect the received headers did not already have; 0 unexplained differences in 630 fields per oracle (MSG 405 + PST 225); one field in MimeKit differs for a received Subject that uses the charset label `Cp1251` (listed in `tools/oxcmail/explained.tsv`; Python and OneMail agree with the source) | EX addresses with no SMTP form in the item are left out and reported (30 `AddressUnresolved` entries over the 70 items); Bcc is not written by default |
| MAPI to MIME to MAPI | every property of the source: exact, same text under another string type, or in the loss report | 11,142 properties: 6,406 exact, 446 same text, 4,290 reported, **0 silent** | `PidTagTransportMessageHeaders` is rewritten (reported) |
| MIME to MAPI to MIME | ten fields before and after (subject, From, To, Cc, Date, ids, bodies, attachments) on Mime4j 80, Dovecot 1,430, Enron sample 5,032 messages | 65,420 fields: 65,392 equal, 28 differ and each has a loss entry, **0 silent** | Bcc dropped on the way out (reported); display-name spelling of a kept received header |
| The view | `MapiMailItem` senders and recipients | all 50 EX recipients and 16 of 28 EX senders resolve to SMTP with the X.500 address kept; the other 12 senders (all in the MSG set) have no SMTP form; a further 9 PST senders have no address at all | no directory lookup |

## Outlook calendar and task items (MS-OXOCAL, MS-OXOTASK, MS-OXCICAL)

| Area | Checked against | Result | Known gaps |
|---|---|---|---|
| Typed views: appointments, meetings, tasks | extract-msg 0.55.0 on the corpus items (subject, location, attendees, task status and dates) | 14 of 14 comparable fields agree, 4 not exposed by the oracle (start, end), 0 unexplained | the corpus holds 2 distinct appointment and 2 task items and no meeting or recurring item: those are covered by generated items following the MS-OXOCAL examples |
| Recurrence blob and time zone structures | MS-OXOCAL 4.1.1 weekly and daily examples | byte for byte; TZ offsets for Pacific, Sydney, no DST | no Outlook-written recurring item yet |
| Item to ICS, expansion | 18 recurrences in 3 zones (54 series) against dateutil 2.9.0.post0, recurring-ical-events 3.8.2, Ical.Net 5.2.3 | dateutil 54/54, recurring-ical-events 54/54, Ical.Net 38/54 (16 explained: window wall clock 5, outvoted by the other two 11), 0 unexplained | |
| ICS we write | Python icalendar 7.3.0, Ical.Net 5.2.3 parse | 58 of 58 files parse in both; icalendar facts identical 58/58; Ical.Net facts identical 54/58 (the rest are typed properties its public API does not list) | |
| Item to ICS to item, ICS to item to ICS | `OxcIcalRoundTripTests`, `OxocalTool` | 13 generated items property-exact, corpus items 4 of 4 stable, generated ICS 54 of 54 stable on the second pass, 0 silent | Outlook-written meetings and exceptions unseen |

## OLM (Outlook for Mac) read

Added after 0.2.0-preview.1. Oracles, run as released programs and never linked: the olmreader 1.9.0 jar (Maven Central, BSD-2-Clause) and
the olm-reader 1.0.0 npm package (Apache-2.0). Corpus, fetched and never committed: the two sample archives of the OLMReader project
(BSD-2-Clause; [`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md)). No Outlook for Mac has been run.

| Format | Read | Write | Differential (unexplained / compared) | Round-trip | Fuzzed | Known gaps |
|---|---|---|---|---|---|---|
| OLM (Outlook for Mac archive) | yes: mail, appointments, contacts, groups, tasks, notes, categories; attachments as lazy streams | no, by design | jar: 0 on both samples and on two generated archives (outlook_example 38 records, bill_rapp 492, generated 54); npm package: 0 on 485 messages, 12 documented tool differences | records keep every element (`OlmElement` tree); raw MIME source kept as text | yes | no Outlook 2011 layout sample; no archive with a raw MIME source, attendees or exceptions seen; a damaged zip is refused unless `OlmReaderOptions.Recovery` is on (see the damaged-archives row above); the working set is not constant in the entry count: OneArchive holds the zip directory (about 1 KB per entry; 123 MiB at 26,678 entries, 309 MiB at 213,345; see [`olm.md`](olm.md)) |

## Conversions and store to store

See [`fidelity.md`](fidelity.md) for the matrix (generated from the code; a test fails when a reported loss is not in its cell) and the
command line. Checked on the x64 test machine with `tools/convert/run.sh`:

| Check | Result |
|---|---|
| MIME to EML / mbox / Maildir / EMLX, read back byte-identical | probes 219/224, Mime4j 78/80, dovecot mbox 3,237/3,237, dovecot messages 2,858/2,859, Enron sample 5,032/5,032, DBX store 2,053/2,053; 0 changed (the skipped have no header block) |
| MAPI to EML to MAPI | MSG 45 items / 8,743 properties and PST 25 items / 2,399 properties: 0 silent; OLM mail 530 items / 10,070 fields: 0 silent |
| Store to store (OST, Tika PSTs, OLM, DBX, dovecot mbox, Maildir, Enron sample) | read = written + skipped everywhere; folder trees equal; Python `mailbox`/`email` agree on folders and counts in 18 of 18 runs |
| Memory | CMU Enron (517,401 messages, 3,311 folders) to Maildir: 119 MB peak; to mbox: 129 MB peak |

MSG and PST are destinations (`ConvertFormat.Msg`, `ConvertFormat.Pst`, `onemail convert --to msg|pst`); their cells are in [`fidelity.md`](fidelity.md). Gaps: flags and keywords from Outlook items (`PidTagFlagStatus`, last verb) are mapped by rule and not yet observed in Outlook; `LastVerbExecuted` after a real send is unchecked.

## Replies and forwards ([`composition.md`](composition.md))

`CreateReply`, `CreateReplyAll` and `CreateForward` (inline and as an attachment) on any item. Each message is made, written, and parsed back by OneMail, MimeKit 4.18.2,
Python 3.13.17 `email` and Go 1.26.8 `net/mail`; subject, From, To, Cc, In-Reply-To and References are compared with what the composer says it wrote
(`tools/composition`). A reply, a reply-all and the two forwards are made of every item.

| Source | Items | Messages made | In-process checks failing | Oracle fields compared (MimeKit / Python / Go), differing | Notes |
|---|---|---|---|---|---|
| Enron maildir sample | 5,032 | 20,128 | 0 | 120,537 / 120,537 / 120,251, 0 / 0 / 0 | 1,839 parents already had a prefix; none stacked; 5,032 embedded originals byte-identical |
| Dovecot mbox | 2,858 | 11,432 | 0 | 68,592 each, 0 | 1,524 prefixed parents; 2,858 embedded originals byte-identical |
| Mime4j test messages (80 files, 4 mbox items) | 78 | 312 | 0 | 1,872 each, 0 | 78 embedded originals byte-identical |
| MSG (Tika, POI) | 45 | 180 | 0 | 1,080 each, 0 | MAPI threading properties unchanged through MAPI to MIME to MAPI on 180 / 180 |
| PST, OST | 25 | 100 | 0 | 600 each, 0 | same, 100 / 100 |
| TNEF | 7 | 28 | 0 | 168 each, 0 | same, 28 / 28 |
| OLM | 490 | 1,960 | 0 | 11,760 each, 0 | records have no MIME source: the embedded original is rebuilt from the view (`ParentSynthesized`, 490) |
| DBX | 2,053 | 8,212 | 0 | 49,272 each, 0 | most records of the corpus have no text (no sender, no ID: `NoReplyTarget` 4,038); 34 non-empty originals byte-identical |

Known gaps: addresses with a doubled or edge dot in the local part (`k..allen@x`) are written as they were; the three oracles drop or cut them (ambiguity A15, A16),
so they are left out of that comparison. Display text that the user would see in other languages (attribution, forward banner) is English unless replaced. The
subject prefix list is a provisional default. No Thunderbird run was possible. The forward-threading and conversation-index choices were checked against Outlook 16.0.20527 (ten replies and forwards; see `composition.md`). Real Outlook conversation indexes carry the FILETIME from their first byte, which differs from the layout MS-OXOMSG draws (see `composition.md`).

## Display HTML (sanitiser, remote-content policy)

Added after 0.2.0-preview.2. Vectors are our own, written from the categories of public evasion lists (no text copied). DOMPurify 3.4.17 (npm) is run as a released program
only. What the code does is in [`display-html.md`](display-html.md); the sanitiser's review by an engineer who did not write it passed (see its *Review* section).

| Area | Checked against | Result | Known gaps |
|---|---|---|---|
| Vectors in headless Chrome (per-vector iframes) | 233 vectors: raw page, sanitised with the block policy, sanitised with the allow policy | raw: 42 script executions and 58 requests; block policy: 0 executions, 0 requests; allow policy: 0 executions, 29 paths fetched, none from a removed element | one browser engine |
| DOMPurify 3.4.17, default configuration, same scorer in the same page | the same 233 vectors | ours 0 findings, DOMPurify 89, raw 194; ours looser in 0 categories | |
| Real mail HTML kept | HTML bodies of 45 MSG, 18 PST, 6 TNEF, 5 Mime4j messages, plus 123 RTF-to-HTML outputs | text preserved in every body (0 differ), output unchanged by a second pass (0 unstable); 22 remote references and 4 tracking indications reported in the mail bodies | the CMU Enron maildir has no HTML parts |
| Fuzzing | `sanitizer` (checks the output for banned elements, attributes and URL schemes) and `sanitizer-reparse` (output is a fixed point of parse and sanitise), 600 s each | `sanitizer` 6,533,781 executions, `sanitizer-reparse` 6,917,798, 0 findings (libFuzzer, Checked build). Earlier runs found a `pre` newline that did not survive a re-parse, a deeply nested misnested anchor that never settled (now unwrapped), and two checker false positives | |

## DKIM and ARC (`RecursiveAI.OneMail.Cryptography`)

Not part of 1.0: this package publishes stable at the first 1.x release after OneCrypto 1.0, with prerelease versions on the way (the rows below describe the code in this repository).

OneCrypto 0.1.0-preview.1 for Ed25519; dkimpy 1.1.8 and mailauth 8.0.4 (with Node 22.22.1) as black-box oracles, run only. Rules, choices and method: [`dkim-arc.md`](dkim-arc.md); the checks are `tools/dkim/`.

| Check | Input | Result | Known gaps |
|---|---|---|---|
| RFC 8463 Appendix A | Ed25519 and RSA signatures | both verify | the RFC 6376 Appendix A.2 example does not verify as printed (its `bh=` is the relaxed-body hash under `c=simple/simple`); reported as a body hash mismatch |
| DKIM interop, both directions | 320 messages (10 bodies, RSA/Ed25519, 4 canonicalisations, `l=`, over-signing; LF and 8-bit included) | dkimpy 320/320 and 320/320; mailauth 320/320 and 320/320; 24/24 tampered copies rejected by all three | internationalised `d=`/`s=` (RFC 8616) are not supported |
| ARC test suite | 171 validation scenarios | 171/171 agree (dkimpy 168, mailauth 166) | the 17 signing scenarios do not verify as assembled messages with any implementation, so are not counted |
| ARC interop | chains of 1 to 3 hops, RSA and Ed25519, a body edit between hops | mailauth verifies ours 6/6 and we verify mailauth's 7/7; dkimpy verifies the RSA chain | dkimpy cannot verify Ed25519 ARC |
| DNS client | stub server (UDP, TCP fallback, CNAME, NXDOMAIN, hostile replies, silence) and the system resolver | see `dkim-arc.md` | no DNSSEC |
| Fuzzed | tag lists with the signature and ARC parsers, key records, DNS replies | yes | |
| AOT, trim | `smoke/Aot` NativeAOT publish with warnings as errors | `cryptography: ok` | not in the browser smoke (native only) |

## OpenPGP mail (`RecursiveAI.OneMail.Cryptography.OpenPgp`)

See the note under DKIM and ARC: `.Cryptography` is not part of 1.0.

PGP/MIME (RFC 3156), inline OpenPGP and Autocrypt headers on OneCrypto 0.4.0-preview.2 (the committed vectors are also read with 1.1.1). Oracles, run as released programs: GnuPG 2.4.4 (Ubuntu package), GnuPG 2.5.24 (a release build pinned by OneCrypto; informational only, see the known issue in `openpgp.md`), Sequoia `sqop` 0.38.0. Rules and method: [`openpgp.md`](openpgp.md), ambiguities PG1-PG13; the checks are `tools/openpgp/` and the committed vectors in `testdata/openpgp/vectors`. The package has not had an independent security review.

| Area | Cases | Result | Gap |
|---|---|---|---|
| Ours to other programs | per key: signed, encrypted, signed+encrypted (combined), sign-then-encrypt | GnuPG 2.4.4: 8/8 (v4 EdDSA/Cv25519 4, RSA-3072 4). GnuPG 2.5.24: 5/8 (RSA-3072 4/4, EdDSA/Cv25519 signed 1/1; the 3 decryptions fail because of a known external GnuPG 2.5.24 import bug: it stores the Cv25519 secret key under a key grip that disagrees with the public subkey, so the subkey is not available; across 20 freshly generated keys GnuPG 2.4.4 imports 20, Sequoia 20, 2.5.24 none, so our keys are valid and the cells are informational). Sequoia sqop 0.38.0: 16/16 (v4 EdDSA/Cv25519, native v4 Ed25519/X25519, RSA-3072, v6 Ed25519/X25519) | GnuPG does not read native or v6 keys, so those cells run on Sequoia only |
| Other programs to ours | the same four shapes over keys the program generated | GnuPG 2.4.4 8/8, GnuPG 2.5.24 8/8 (EdDSA/Cv25519 and RSA-3072), Sequoia sqop 0.38.0 8/8 (v6 Ed25519/X25519 and v4 EdDSA/Cv25519): 24/24 open, authenticated where signed | |
| Protected headers (write) | per key, signed / combined / sign-then-encrypt with the headers inside and the outer Subject obscured when encrypting | GnuPG 2.4.4: 6/6 (v4 EdDSA/Cv25519, RSA-3072; the three shapes each). Sequoia sqop 0.38.0: 12/12 (the four key types). Our reader: all three shapes `HeadersProtected` with the real subject (committed vectors) | GnuPG 2.5.24 not run for these |
| Tampering | changed byte, swapped signature part, stripped signature, empty signature part, wrong `micalg`, missing `micalg`, LF copy, unknown signer, weak hash on sign | each fails with its status and reason (PG1-PG4), or is accepted with the typed issue | |
| Hostile input | 12 nested signed layers, 5 MB of armor, truncated cleartext signature, 3,000-part `multipart/signed`, 3,000 nested multiparts, decrypted size over the limit | typed statuses, no exceptions | |
| Fuzz `pgp-mime` | `multipart/signed`, `multipart/encrypted` (encrypt-only and combined), cleartext-signed and armored bodies, raw and edited from valid ones; 600 s, `Checked` build | 9,952,860 executions, 0 findings, peak RSS 29 MB. After protected headers, attachments, HTML parts and the status block were added (14 start messages): 3,410,153 executions in 601 s, 0 findings, peak RSS 28 MB | OpenPGP packet parsing is fuzzed in OneCrypto |
| AOT, trim | `smoke/Aot` NativeAOT publish with warnings as errors | 0 warnings; `pgp: ok` | native only |
| Thunderbird 159.0 (release tarball, headless; its built-in OpenPGP) | **Ours opened by Thunderbird:** per key, signed, encrypted, signed+encrypted, sign-then-encrypt, in a local Inbox. **Thunderbird to ours:** it composes signed, encrypted and signed+encrypted mail with the key, sent to a local SMTP sink | Ours to Thunderbird 8/8 (v4 EdDSA/Cv25519 and RSA-3072 x 4 shapes): signature valid and body right where signed, decrypted where encrypted. Thunderbird to ours 6/6 (the same two keys x 3 modes): all verify and decrypt in `PgpInteropVectors`, with Thunderbird's protected Subject. A correspondent's key: "not accepted" until accepted, then "unverified" (4/4). GnuPG 2.4.4 and 2.5.24 vectors in Thunderbird: encrypted and combined 8/8 | Thunderbird 159 refuses the native-Ed25519 v4 key and the version 6 keys (key import fails; 12 messages not opened), so those are not run. After the vector script wrote CRLF soft line breaks (the earlier 9 invalid signatures were a bare LF in the vectors) 28 messages are read with 25 ok, 0 failures and 3 explained: Sequoia messages with RFC 9580 version 6 session-key and version 2 data packets that Thunderbird cannot decrypt (GnuPG 2.4.4 8/8, GnuPG 2.5.24 8/8, ours 8/8, Sequoia 1/4 readable). Thunderbird's S/MIME has its own row in the S/MIME section. `tools/thunderbird/`; see `openpgp.md` |
| Outlook 16.0.20527 and Windows' CMS API (`EnvelopedCms`, `CryptMsgOpenToEncode`) on the Windows 11 laptop, throw-away P-256 / P-384 keys as PKCS #12, `tools/outlook` (`Probe-Smime.ps1`, `Make-EcdhWindows.ps1`, `Probe-SigUi.ps1`) | **ECDH recipients:** our messages, OpenSSL 3.6.2's (every KDF hash and wrap size it offers), messages built by hand with the originator-key and key-wrap identifiers varied, and Windows' own encoder's, each decrypted by `EnvelopedCms` and opened in Outlook; the RSA messages as a control | The cause of "Your Digital ID name cannot be found" is the key-wrap `AlgorithmIdentifier`: Windows decrypts an EC key-agreement message only when `id-aes*-wrap` carries NULL parameters (RFC 3565 §2.3.2 leaves them out, as we and OpenSSL do): 6 of 6 hand-built messages with the NULL decrypt, 0 of 6 without, whatever the originator key's parameters, the KDF hash, the key usage bits or the key import. With the NULL (and the same encoding in the KDF's SharedInfo) Outlook opens ECDH items (3 of 3: P-256 key agreement only, P-384, P-256 signature + key agreement). Reading: Windows writes NULL parameters on the originator key too, which OneCrypto 0.4.0-preview.1 rejected (0 of 4 Windows-written messages decrypted). Both fixes are OneCrypto's (`docs/smime.md`) and are in OneCrypto 0.4.0-preview.2: ECDH messages now cross between this library and Outlook in both directions | Re-run on the published OneCrypto 0.4.0-preview.2: Outlook 16.0.20527 opens our ECDH items 3 of 3 (P-256 key agreement only, P-384 key agreement only, P-256 signature + key agreement; body shown), the 4 Windows-written messages decrypt here 4 of 4 (`WindowsEcdhTests`), OpenSSL 3.6.2 both directions 16/16 including the ECDH P-256 cells, MimeKit 4.18.2 8/8 + 11/11. Outlook signature validity could not be read (`smime.md`).

## S/MIME (`RecursiveAI.OneMail.Cryptography.Smime`)

See the note under DKIM and ARC: `.Cryptography` is not part of 1.0.

RFC 8551 on OneCrypto 0.1.0-preview.1's CMS. Oracles, run as released programs: OpenSSL `cms` 3.0.13 (the x64 test machine's distribution package) and 3.6.2 (a second build), MimeKit 4.18.2 (public S/MIME API, in `tools/smime`). Rules and method: [`smime.md`](smime.md), ambiguities SM1-SM8; the checks are `tools/smime/`. Reviewed as a crypto path (see the *Review* section of `smime.md`); the counts below are from the runs after the review fixes.

| Check | Input | Result | Known gaps |
|---|---|---|---|
| Ours to OpenSSL, OpenSSL to ours | sign (detached, opaque) x RSA PKCS#1 v1.5, RSA-PSS, ECDSA P-256, Ed25519; encrypt (EnvelopedData CBC, AuthEnvelopedData GCM) x RSA-OAEP, RSA PKCS#1 v1.5, ECDH; sign-then-encrypt | 3.0.13 (the pinned distribution build): ours to OpenSSL 14/16 and OpenSSL to ours 14/16; the misses are the Ed25519 cells, which 3.0 cannot sign or verify in CMS (`eddsa_digest_signverify_init: invalid digest`), so they are oracle limits. 3.6.2 (a local second build): 16/16 each way | Ed25519 S/MIME is checked only against the local OpenSSL 3.6.2 build until 3.6 is pinned on the x64 test machine |
| Ours to MimeKit, MimeKit to ours | the same cells MimeKit supports (no Ed25519, no GCM sign) | 8/8 and 11/11. MimeKit's default content cipher is 3DES: we refuse it unless `AllowLegacyCiphers` is set, and read it with the flag | |
| RFC 9216 example keys and certificates (sha256 06fbf1ed...2b71) | Alice, Bob (RSA), Carlos, Dana (Ed25519 with X25519 keys): sign detached and opaque, encrypt Enveloped and AuthEnveloped | 16/16; chains validate to the published roots | the RFC's own messages are not used (its signed examples are not published as MIME) |
| Tamper classes | body byte, signed header, boundary games, signature swapped, wrong recipient, truncated CMS (unit tests) | each gives its typed status (`ContentModified`, `SignatureInvalid`, `NoMatchingRecipient`, `StructureInvalid`, `Malformed` ...), never an exception | |
| Outlook S/MIME items (MS-OXOSMIME) | generated `IPM.Note.SMIME` and `IPM.Note.SMIME.MultipartSigned` items in MSG and PST; the corpora | generated items verify and decrypt through the same path; the corpora hold 3,014 items, 78 from Outlook, with 1 S/MIME-class item (`IPM.Note.SMIME.MultipartSigned`, Valid) and 412 MIME messages with S/MIME parts; no Outlook-produced encrypted item | not yet checked against Outlook-written S/MIME items beyond that one |
| Thunderbird 159.0 (release tarball, headless Marionette; its NSS-based S/MIME), `tools/thunderbird/smime.py` | **Ours opened by Thunderbird:** per key type (RSA-2048, RSA-3072, ECDSA P-256), detached signed, opaque signed, encrypted, signed+encrypted (sign then encrypt), and a signed part beside an unsigned one; the test CA and the user's PKCS #12 file imported through `nsIX509CertDB` (CA trusted for email). **Thunderbird to ours:** it signs, encrypts and signs+encrypts to the key's own address with its own certificate and the mail goes to a local SMTP sink | Ours to Thunderbird 15/15: "Good signature" with the signer's address and the right body where signed (RSA-2048, RSA-3072, ECDSA P-256 x detached and opaque), "Decryption successful" where encrypted (RSA key transport and ECDH), both for signed+encrypted; the signed part beside an unsigned one shows no signature (and Thunderbird shows both parts). Control with the CA imported but not trusted for email: no "Good signature" on any of the 3 keys (3/3). Thunderbird to ours 9/9 (3 key types x signed, encrypted, signed+encrypted; micalg sha-256, enveloped-data, sign-then-encrypt for the combined mode): each verifies against the test CA with the sender matching and decrypts in `SmimeInteropVectors`, together with our 12 messages (21/21 read back with no Thunderbird). 0 unexplained | The harness did not make Thunderbird write opaque signatures, and AuthEnveloped, RSA-PSS and Ed25519 messages were not opened in it; revocation not checked. `smime.md` Re-run on OneCrypto 0.4.0-preview.2 with freshly generated vectors: ours opened 15/15 (the ECDH P-256 encrypted message "Decryption successful"), untrusted-root control 3/3, Thunderbird to ours 9/9. |
| Structure fuzz `smime-structure` | multipart/signed, pkcs7-mime and triple-wrapped messages, raw and edited from valid ones; 600 s, `Checked` build | 7.7 M executions, 0 findings (peak RSS 33 MB). An earlier run found a certificate with a damaged extended-key-usage extension throwing out of the verifier (now reported as `eku:malformed`; repro `testdata/fuzz/smime-structure-malformed-eku-in-signer-cert.bin`) | CMS parsing is fuzzed in OneCrypto |
| AOT, trim | `smoke/Aot` NativeAOT publish with warnings as errors | 0 warnings; `smime: ok` | native only |
| Suite | `Checked` configuration | 3,552 pass, 63 skipped, 0 fail (with the Thunderbird vector and display tests); AOT `smime: ok` including the status block | |

## Rendering to PDF and PNG

`RecursiveAI.OneMail.Render` on OneRender 1.3.2 (OneHtml 1.5.1, the same as ours); poppler `pdftotext` and Google Chrome (headless) from the distribution packages, run only. Method and options: [`render.md`](render.md); the checks are `tools/render/run.sh`.

| Check | Input | Result | Known gaps |
|---|---|---|---|
| Every item rendered to PDF and to PNG pages | 8,757 items: MSG/OFT, PST/OST, TNEF, OLM, DBX, Mime4j, dovecot and Enron-sample files (every HTML, text and RTF-derived body), plus 16 generated cases (long and wide tables, 6,000 px image, RTL, CJK, emoji, 10,000 images, 3,000-deep nesting, 100,000-row table, 5,000 columns, 200,000-character word, 30,000-line text) | 8,757 and 16 rendered, **0 exceptions**; 8 files in the corpus folders are not mail (7z parts, three header-less messages, two fuzz-minimised MSGs OneArchive refuses) and are skipped | PNG pages are strips of one layout and can cut a line |
| PDF text against the display HTML's text (`pdftotext -raw`, white space and bidi controls removed, compatibility forms folded) | the same 8,757 | 8,754 equal, 2 with more text (the descriptions of images, which the PDF now carries), 1 Hebrew message whose letters `pdftotext` gives in reverse and in part: the page is right, and the PDF holds the text in reading order as `ActualText` | | the text check cannot see a glyph the fonts lack: OneRender draws nothing for it and keeps the text extractable |
| Same with the CJK, emoji, Arabic and Hebrew font packages referenced | the same | identical counts (8,751 / 6); the generated CJK, emoji and RTL cases show their glyphs | without the packages those scripts render blank, silently |
| Generated cases | 16 | 13 equal, 1 reordered (RTL), 2 missing: a 60-column and a 5,000-column table are clipped at the right margin, as print layout does | no scale-to-fit |
| Nothing fetched | remote content allowed by policy, no `Resources` callback; 8,420 items | 10 items ask for 33 remote addresses (images, a background, a style sheet); all are listed in `UnservedRequests`, none is fetched (the loader decodes `data:` and otherwise asks only the caller). With the default policy no item asks for any | |
| Page count against headless Chrome printing the same HTML (A4, 48 px margins) | 75 documents (the first 60 corpus items, 15 generated) | 70 equal, 5 differ: three copies of one Outlook newsletter template with `height:100%` tables (ours 3 pages, Chrome 1), one other mail (3 against 2), the 200,000-character word (39 against 42) | the 100,000-row table could not be printed by Chrome within its limit |
| Page 1 pixels against Chrome (mean absolute grey difference at 48 dpi, 0 identical, 255 opposite) | the same 75 | median 1.6, p90 22.1, max 25.5 | different fonts and line breaking |
| Time and memory (indicative, one process on the x64 test machine, not a benchmark row) | the 8,757 items | PDF median 2 ms, p90 7 ms, max 276 ms; PNG median 14 ms, p90 39 ms, max 191 ms; process peak 697 MB resident over the whole sweep | the 3,000-row to 100,000-row hostile cases take 0.3 to 6.3 s and 1,662 pages (PDF) |
| Hostile bodies | 3,000-deep blockquotes, 150 nested tables, 100,000-row table, 10,000 images | the sanitiser's limits cut the deep-nesting, nested-table and 100,000-row cases (`DisplayTruncated`); the 10,000 images render in 0.26 s; `MaxPdfPages`, `MaxPngPages`, `MaxDuration` and a 40-million-pixel page cap bound the rest | |
| PDF structure | the 76 kept PDFs | poppler `pdfinfo` reads all 76 without a message, every one tagged, title = subject | `qpdf --check` and veraPDF were not run (no prebuilt copy on the test machine) |
| AOT, trim | `smoke/Aot` NativeAOT publish with warnings as errors | 0 warnings; renders one message to PDF and to PNG (`render: ok`); `.Render` is not referenced by the browser smoke | |

## Browser (WebAssembly)

The format core (`RecursiveAI.OneMail` and `.Calendar`) runs in the browser's .NET runtime (`browser-wasm`, the interpreter, no threads). Two checks:

- `smoke/Wasm/run-headless.sh` publishes a small app with fixed checks (MIME, stores, calendar, the Outlook formats, conversions) and runs it in headless Chromium.
- `tests/Wasm/run.sh` compiles the format-core test sources of `tests/OneMail.Tests` into a `browser-wasm` app with a small runner (xUnit's own runner needs threads), serves it on localhost and runs it in headless Chrome. The data files the tests read are copied into the runtime's file system at the paths the tests expect. Protocols, cryptography, rendering and the command-line tool are not in the browser build, so their tests are not compiled in.

| Check | Result | Exclusions |
|---|---|---|
| Format-core suite in headless Chrome (Chrome from the distribution package, .NET 10.0.14 runtime, interpreter) | 1,658 tests: 1,648 passed, 0 failed, 8 skipped (corpora not fetched, as natively), 2 excluded | `Platform=native`: 1 needs file locking (`NdbEditorTests.AnOpenEditorHoldsTheFileExclusively`, the browser file system has none), 1 counts allocations per message against the optimising JIT (`SharedViewTests.EnumeratingAnMboxAllocatesLittlePerMessage`). Not compiled: `PackageLayoutTests` (looks at all five packages). |

Browser limits that touch the library: no threads (an API must not block on a task another thread would run), no file locking, no memory-mapped files (file sources use ordinary reads), and the interpreter makes the heaviest tests slow (the whole run is about 4 minutes). The `wasm` job in CI builds the smoke app and runs this suite.

## Android and iOS

The mobile smoke apps (`smoke/Android`, `smoke/iOS`) reference the core, Calendar, Client, Cryptography and Render projects, build in Release
with trimming (`TrimMode=full`), warnings as errors and no suppressions, and run the same checks as the NativeAOT smoke app on the
device: the format core and Outlook formats (the browser smoke's checks), then the protocol layer against scripted streams and a loopback
SMTP server, DKIM/ARC with generated keys, S/MIME with a test anchor, sanitiser and PDF/PNG rendering. They print one line,
`mobile smoke: ok`, which `smoke/Android/run-emulator.sh` and `smoke/iOS/run-simulator.sh` wait for (logcat, the simulator console).

| Platform | Run | Result | Notes |
|---|---|---|---|
| Android (`net10.0-android`, API 36, `android-x64`, workload 36.1.118) | headless emulator, x86_64 Google APIs image, Android 16, KVM | re-run 2026-11-05 on SDK 10.0.403: 40 checks `ok` (including `pgp` and `smime`), `mobile smoke: ok`; 0 build warnings; the trimmer cut `RecursiveAI.OneMail.dll` from 1,798,144 to 1,451,008 bytes; APK 15.6 MB (15,559,835 bytes) | the app needs the `INTERNET` permission for the loopback SMTP check. NativeAOT is not used on Android: this is the trimmed Mono runtime. A device (`android-arm64`) build compiles the same way; it was not run on hardware |
| iOS (`net10.0-ios`, `iossimulator-arm64`, workload 27.1 with Xcode 27.1) | iPhone simulator, iOS 27.1, Apple silicon | re-run 2026-11-05 on SDK 10.0.403 and macOS 27.0.1: 40 checks `ok` (including `pgp` and `smime`), `mobile smoke: ok`; 0 build warnings; the trimmer cut `RecursiveAI.OneMail.dll` from 1,798,144 to 1,442,816 bytes; app 29.2 MB (29,896 KiB) | the runtime is Mono with `UseInterpreter`: with ahead-of-time compilation only, the first file open failed ("Attempting to JIT compile ... aot-only mode", the file handle marshaller), which is the runtime's, not ours. The app adopts the scene lifecycle that iOS 27 requires. The simulator build only: no device or signing. The `ios` workload must match the installed Xcode (`dotnet workload update`); with workload 26.0 and Xcode 27 the build runs but the app does not load |

The `android` job in CI builds the Android app on every push (build only).

## Provider smoke (`tools/providers`, `providers.md`)

Gmail, run 2026-11-04 over XOAUTH2 and OAUTHBEARER against the live service; all mail to the account itself, cleaned up afterwards. 27 pass, 1 not-offered (QRESYNC is not advertised), 0 FAIL (POP3 rerun after POP was enabled in the account). Outlook.com: not run (no OAuth client). Yahoo, iCloud: not run (no accounts).

| Protocol | Feature | Result | Detail |
|---|---|---|---|
| smtp | attachment+non-ASCII subject (encoded-word) | pass | 55447 bytes |
| smtp | SMTPUTF8 raw UTF-8 subject | pass | 432 bytes |
| smtp | 5 MB message | pass | 5337486 bytes |
| smtp | 587 starttls XOAUTH2 auth+send | pass | extensions: SIZE 8BITMIME ENHANCEDSTATUSCODES PIPELINING CHUNKING SMTPUTF8 LIMITS |
| smtp | 587 starttls OAUTHBEARER auth+send | pass | extensions: SIZE 8BITMIME ENHANCEDSTATUSCODES PIPELINING CHUNKING SMTPUTF8 LIMITS |
| smtp | 465 implicit XOAUTH2 auth+send | pass | extensions: SIZE 8BITMIME ENHANCEDSTATUSCODES PIPELINING CHUNKING SMTPUTF8 LIMITS |
| smtp | 465 implicit OAUTHBEARER auth+send | pass | extensions: SIZE 8BITMIME ENHANCEDSTATUSCODES PIPELINING CHUNKING SMTPUTF8 LIMITS |
| imap | XOAUTH2 login | pass | capabilities: IMAP4rev1 UNSELECT IDLE NAMESPACE QUOTA ID XLIST CHILDREN X-GM-EXT-1 UIDPLUS COMPRESS=DEFLATE ENABLE MOVE CONDSTORE ESEARCH UTF8=ACCEPT LIST-EXTENDED LIST-STATUS LITERAL- SPECIAL-USE APPENDLIMIT=35651584 |
| imap | OAUTHBEARER login | pass | capabilities: IMAP4rev1 UNSELECT IDLE NAMESPACE QUOTA ID XLIST CHILDREN X-GM-EXT-1 UIDPLUS COMPRESS=DEFLATE ENABLE MOVE CONDSTORE ESEARCH UTF8=ACCEPT LIST-EXTENDED LIST-STATUS LITERAL- SPECIAL-USE APPENDLIMIT=35651584 |
| imap | list + SPECIAL-USE | pass | 9 folders; special-use: All,Drafts,Important,Sent,Junk,Flagged,Trash |
| imap | select INBOX | pass | 13 messages |
| imap | fetch+compare XOAUTH2s | pass | BODY[] body equal (70 bytes), 9 sent headers intact, 2 added; size 763, sent 408 |
| imap | fetch+compare unicode-attach | pass | BODY[] body equal (55070 bytes), 8 sent headers intact, 2 added; size 55802, sent 55447 |
| imap | fetch+compare utf8-subject | pass | BODY[] body equal (78 bytes), 9 sent headers intact, 2 added; size 790, sent 432 |
| imap | fetch+compare big | pass | BODY[] body equal (5337163 bytes), 8 sent headers intact, 2 added; size 5337841, sent 5337486 |
| imap | fetch+compare OAUTHBEARERs | pass | BODY[] body equal (78 bytes), 9 sent headers intact, 2 added; size 779, sent 424 |
| imap | fetch+compare XOAUTH2i | pass | BODY[] body equal (70 bytes), 9 sent headers intact, 2 added; size 764, sent 408 |
| imap | fetch+compare OAUTHBEARERi | pass | BODY[] body equal (78 bytes), 9 sent headers intact, 2 added; size 780, sent 424 |
| imap | search | pass | 7 hits for run header (sent 7) |
| imap | flags store | pass | flags: $OneMailSmoke \Flagged |
| imap | CONDSTORE select+modseq | pass | HIGHESTMODSEQ 3304 |
| imap | QRESYNC reselect | not-offered | not-offered |
| imap | APPEND + fetch | pass | APPENDUID; BODY[] body equal (70 bytes), 9 sent headers intact, 0 added |
| imap | MOVE to Trash/All | pass | moved to uid 12 |
| imap | IDLE sees new message | pass | EXISTS pushed |
| imap | COMPRESS=DEFLATE | pass | compressed session, INBOX 14 |
| pop3 | XOAUTH2 + UIDL + RETR | pass | 7 messages, UIDL present; test message retrieved |
| imap | cleanup | pass | 17 moved/removed |

## Speed

The 1.0 rows (OneMail time divided by the comparator's; lower is faster). Method, machines and every row: [`benchmarks.md`](benchmarks.md).

| Area | Comparator | x64 geomean / worst | arm64 geomean / worst | Date, commit | Status |
|---|---|---|---|---|---|
| MIME parse, headers, bodies (12 rows) | MimeKit 4.18.2 | 0.067 / 0.148 | 0.085 / 0.117 | 2026-11-05, be1a504 | pass |
| MIME write, build, mbox (6 rows) | MimeKit 4.18.2 | 0.044 / 0.149 | 0.046 / 0.183 | 2026-11-05, be1a504 | pass |
| MIME, all 18 rows | MimeKit 4.18.2 | 0.058 / 0.149 | 0.069 / 0.183 | 2026-11-05, be1a504 | pass |
| PST / OST enumerate + extract | XstReader.Api 1.0.6 | 0.198 / 0.453 (6 rows) | 0.320 / 0.475 (5 rows) | 2026-11-05, be1a504 | pass |
| MSG read | MsgReader 6.2.0 | 0.098 / 0.465 | 0.103 / 0.581 | 2026-11-05, be1a504 | pass |
| TNEF read | MimeKit 4.18.2 | 0.353 / 0.553 | 0.284 / 0.372 | 2026-11-05, be1a504 | pass |
| vCard parse | FolkerKinzel.VCards 8.2.0 | 0.707 / 0.732 | 0.846 / 0.864 | **reused** 2026-11-04, 3b51281 | pass |
| vCard build-write | FolkerKinzel.VCards 8.2.0 | 0.486 / 0.598 | 0.530 / 0.608 | **reused** 2026-11-04, 3b51281 | pass |
| vCard edit-write | FolkerKinzel.VCards 8.2.0 | 0.104 / 0.143 | 0.111 / 0.146 | **reused** 2026-11-01, 9ec14a0 | pass |
| ICS parse | Ical.Net 5.2.3 | 0.087 / 0.101 | 0.104 / 0.151 | **reused** 2026-11-01, 9ec14a0 | pass |
| ICS build-write | Ical.Net 5.2.3 | 0.123 / 0.163 | 0.153 / 0.248 | **reused** 2026-11-01, 9ec14a0 | pass |
| ICS edit-write | Ical.Net 5.2.3 | 0.040 / 0.058 | 0.040 / 0.074 | **reused** 2026-11-01, 9ec14a0 | pass |
| Recurrence expansion | Ical.Net 5.2.3 | 0.274 / 0.470 | 0.334 / 0.589 | **reused** 2026-11-01, 9ec14a0 | pass |
| IMAP fetch, SMTP send | MailKit 4.18.2 | 0.92 / 1.03 (smtp-small) | not gated (the test servers run on the x64 machine only) | **reused** 2026-11-04, 3b51281; `git log 6ebb90f..be1a504 -- src/OneMail.Client` is empty | pass |
| PST builder, in-place writing | none | reported only | reported only | 2026-11-05, be1a504 | n/a |

No re-run row is over 1.25 and no geomean is over 1.0. Two non-gating notes: the PST row `PstRow cfreds-ost` has no arm64 value (the Mac has no copy of that

## Bodies

HTML to text, text to HTML, `format=flowed` (RFC 3676) and best-body selection (`RecursiveAI.OneMail.Bodies`, [`bodies.md`](bodies.md)). Oracles, run as released
programs: `w3m` 0.5.3, `lynx` 2.9.0 (distribution packages) and Python `html2text` 2025.4.15.

| Format | Read | Write | Differential (unexplained / compared) | Round-trip | Fuzzed | Known gaps |
|---|---|---|---|---|---|---|
| HTML to text | yes | n/a | 0 / 461 against each of w3m, lynx and html2text (118 corpus bodies, 43 constructs, 300 generated); every difference classed | n/a | yes (`htmltext`) | rules from linked style sheets are not applied; no column alignment in tables |
| Text to HTML | n/a | yes | output of 1,715 inputs parses with 0 errors in OneHtml | quote levels kept | yes | link detection is conservative by design |
| `format=flowed` | yes | yes | no oracle (Python `email` has none); RFC 3676 cases | encode then decode returns the paragraphs, 600 generated cases | yes | trailing spaces of a paragraph are dropped on encode |
| Best body (MIME, MAPI, TNEF, OLM, DBX items) | yes | n/a | n/a | n/a | yes | no mail client observed for the selection rules (BD1 to BD5) |
