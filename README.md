# OneMail

[Website](https://recursiveai.org/onemail/) · [Docs](https://recursiveai.org/onemail/docs/) · [Cookbook](https://recursiveai.org/onemail/cookbook/)

**Email for .NET in pure C#: read and write every format mail lives in
(MIME, MSG, PST/OST, mbox, Maildir, ICS, vCard), losslessly, and send and
fetch over SMTP, IMAP and POP3.** One library in place of MimeKit, MailKit,
a PST reader, an MSG reader and a calendar library, and 12 to 15 times
faster than MimeKit at parsing MIME. No native code; NativeAOT, trimming
and browser WebAssembly supported.

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OneMail)](https://www.nuget.org/packages/RecursiveAI.OneMail)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#install)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

How many times faster OneMail is than the fastest .NET library for each
job (median time, geometric mean over each area's benchmark rows, x64 and
arm64):

| Job | Compared with | x64 | arm64 |
|---|---|---:|---:|
| Parse MIME: headers, bodies, attachments | MimeKit 4.18.2 | 15× | 12× |
| Write and build MIME | MimeKit 4.18.2 | 23× | 22× |
| Read MSG files | MsgReader 6.2.0 | 10× | 9.7× |
| Read PST and OST stores | XstReader.Api 1.0.6 | 5.1× | 3.1× |
| Parse ICS calendars | Ical.Net 5.2.3 | 11.5× | 9.6× |
| Expand recurring events | Ical.Net 5.2.3 | 3.6× | 3.0× |
| Read TNEF (winmail.dat) | MimeKit 4.18.2 | 2.8× | 3.5× |
| Parse vCards | FolkerKinzel.VCards 8.2.0 | 1.4× | 1.2× |
| IMAP fetch, SMTP send | MailKit 4.18.2 | 1.1× (level) | not measured |

IMAP and SMTP are level with MailKit: 1.1× faster on average, and 3%
slower on a small SMTP send. Building a MIME message is
faster but allocates more memory than MimeKit does. Every row, with allocations and peak memory:
[benchmarks](docs/benchmarks.md).

## Why OneMail

- **Every format, read and written.** Reads MIME/EML, MHTML (saved web
  pages), Outlook's MSG/OFT, PST and OST, TNEF (winmail.dat), mbox, Maildir, EMLX, OLM (Outlook for Mac), DBX
  (Outlook Express), ICS and vCard. Writes MIME, the mailbox stores, MSG/OFT,
  ICS/vCard and Unicode PST.
- **Lossless.** An untouched MIME, ICS or vCard file writes back byte for
  byte; Outlook data round-trips property for property. Converting between
  formats (PST to mbox, MSG to EML, mbox to PST) returns a report of
  anything that did not carry over.
- **Never throws on bad mail.** Malformed input is repaired and every repair
  is a typed defect with its byte offset. Damaged PST, OST, DBX and OLM
  files can be recovered into a new store.
- **Clients included.** SMTP, IMAP (with IDLE) and POP3, with SASL (SCRAM,
  OAuth, NTLM, GSSAPI and more) and a raw protocol layer for driving a
  server by hand.
- **HTML for display.** Message bodies are sanitised, and remote content is
  blocked unless you allow it. Still show the result in a sandboxed frame
  ([threat model](docs/display-html.md)). The `.Render` package turns a
  message into a tagged PDF or PNG pages without a browser.
- **Low-level access when you need it.** The one-line `Mail.*` calls sit
  on public, documented layers (the MIME reader and writer, the PST
  structures, the protocol layer) for repair, forensics and tools.

Writing to an existing PST in place is preview quality: keep a copy of
the file before you write to it ([PST writing](docs/pst-writing.md#in-place)).
A new PST from the builder is not affected. What is checked, against
which programs, and the known gaps: [compatibility](docs/compatibility.md).

## Install

```sh
dotnet add package RecursiveAI.OneMail
```

The namespace is `RecursiveAI.OneMail`. Target framework `net10.0`.

| Package | Adds |
|---|---|
| `RecursiveAI.OneMail` | The formats, the models, conversion and recovery, display HTML |
| `RecursiveAI.OneMail.Client` | SMTP, IMAP, POP3 and SASL |
| `RecursiveAI.OneMail.Render` | A message to PDF or PNG pages |
| `RecursiveAI.OneMail.Calendar` | ICS, vCard, recurrence and time zones on their own; depends on .NET only |
| `RecursiveAI.OneMail.Cli` | The `onemail` tool: inspect, convert, recover and export (`dotnet tool install -g RecursiveAI.OneMail.Cli`) |

## Quick start

```csharp
using RecursiveAI.OneMail;
using RecursiveAI.OneMail.Conversion.Stores;

// Read a message. Malformed input is repaired and reported in message.Defects, not thrown.
IMailItem message = Mail.Parse(File.ReadAllBytes("message.eml"));
Console.WriteLine($"{message.Subject} from {message.From[0]}: {message.BestBody?.ReadText()}");

// Open a mail store (PST, OST, mbox, Maildir, OLM, DBX; the content decides) and stream its items.
await using MailContainer store = Mail.Open("archive.pst");
await foreach (IMailItem item in store) Console.WriteLine($"{item.Provenance.Folder}: {item.Subject}");

// Convert a whole store, with a report of anything that did not carry over.
StoreConversionReport report = await Mail.ConvertAsync("archive.pst", ConvertFormat.Mbox, "archive.mbox");
Console.WriteLine($"{report.ItemsWritten} written, {report.ItemsWithContentLoss} with content loss");
```

Sending, with `RecursiveAI.OneMail.Client`:

```csharp
using RecursiveAI.OneMail;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp;
using RecursiveAI.OneMail.Composition;

// STARTTLS, the strongest login the server offers, send, QUIT.
SmtpSendResult sent = await Mail.SendAsync(
    new OutgoingMessage { From = "me@example.com", To = ["you@example.com"], Subject = "Hello", Text = "Hi." },
    new SmtpClientOptions { Host = "smtp.example.com", Credentials = new SaslCredentials { UserName = "me@example.com", Password = "secret" } });
Console.WriteLine(sent.Delivered ? "queued" : "not accepted");
```

Runnable versions of these and more (replying, IMAP, display HTML and PDF)
are in [`samples/`](samples). Coming from MimeKit or MailKit?
[The migration guide](docs/migrating-from-mimekit.md) maps the calls.

## Where to go

- **Messages:** [reading MIME](docs/mime-reading.md), [bodies](docs/bodies.md),
  [composing, replies and forwards](docs/composition.md),
  [display HTML](docs/display-html.md), [PDF and PNG](docs/render.md),
  [reports and MHTML](docs/reports-and-mhtml.md).
- **Outlook data:** [MSG](docs/msg.md), [TNEF](docs/tnef.md), [MAPI](docs/mapi.md),
  [PST messaging](docs/pst-messaging.md), [PST writing](docs/pst-writing.md),
  [OLM](docs/olm.md), [recovery](docs/recovery.md), [conversion](docs/conversion.md).
- **Mailboxes:** [mbox, Maildir, EMLX and DBX](docs/mailboxes.md).
- **Calendars and contacts:** [ICS](docs/calendar.md), [recurrence](docs/recurrence.md),
  [Outlook calendar items](docs/calendar-items.md), [vCard](docs/contacts.md),
  [jCal and xCal](docs/jcal-xcal.md).
- **Protocols:** [SMTP](docs/smtp.md), [IMAP](docs/imap.md), [POP3](docs/pop3.md),
  [SASL](docs/sasl.md), [the protocol layer](docs/client-protocol.md),
  [tested providers](docs/providers.md).
- **Evidence:** [compatibility and known gaps](docs/compatibility.md),
  [fidelity](docs/fidelity.md), [benchmarks](docs/benchmarks.md),
  [how ambiguous input is resolved](docs/ambiguities.md).
- **Building from source:** [CONTRIBUTING.md](CONTRIBUTING.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE)
at your option. Copyright (c) Recursive AI, LLC.

OneMail is written from public specifications (RFCs, Microsoft's Open
Specifications, WHATWG) and from observing released programs as black boxes;
the source of other mail libraries is not read. It is unaffiliated with
other products named OneMail.
