# OneMail

**Email for .NET in pure C#: read and write every format mail lives in (MIME, MSG, PST/OST, mbox, Maildir, ICS, vCard), losslessly, and send and fetch over SMTP, IMAP and POP3.** One library in place of MimeKit, MailKit, a PST reader, an MSG reader and a calendar library, and 12 to 15 times faster than MimeKit at parsing MIME. No native code; NativeAOT, trimming and browser WebAssembly supported. Targets .NET 10.

```sh
dotnet add package RecursiveAI.OneMail
```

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
```

Also in the family: `RecursiveAI.OneMail.Client` (SMTP, IMAP, POP3, SASL), `RecursiveAI.OneMail.Render` (PDF and PNG), `RecursiveAI.OneMail.Calendar` (ICS and vCard on their own) and the `onemail` tool (`RecursiveAI.OneMail.Cli`). Writing to an existing PST in place is preview quality: keep a copy of the file first.

- README, with benchmarks (MSG reading 10× faster than MsgReader, PST 3–5× faster than XstReader, ICS 10× faster than Ical.Net; IMAP and SMTP level with MailKit): <https://github.com/recursive-ai-oss/onemail-csharp#readme>
- Compatibility and known gaps: <https://github.com/recursive-ai-oss/onemail-csharp/blob/main/docs/compatibility.md>
- Migrating from MimeKit and MailKit: <https://github.com/recursive-ai-oss/onemail-csharp/blob/main/docs/migrating-from-mimekit.md>
- Changes: <https://github.com/recursive-ai-oss/onemail-csharp/blob/main/CHANGELOG.md>

Licensed under MIT OR Apache-2.0. Copyright (c) Recursive AI, LLC. This project is unaffiliated with other products named OneMail.
