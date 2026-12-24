# Outlook calendar and task items, and their iCalendar conversion

Normative notes for `RecursiveAI.OneMail.Calendaring` (the typed views over a `MapiMessage`) and
`RecursiveAI.OneMail.Conversion.OxcIcal` (MS-OXCICAL). Specs: MS-OXOCAL, MS-OXOTASK, MS-OXCICAL, MS-OXPROPS. Losses are reported as in
[`conversion.md`](conversion.md); choices on ambiguous input are rows OC1-OC17 in [`ambiguities.md`](ambiguities.md).

## Typed views (read)

- `OutlookAppointment.TryCreate(message)` returns a view for the calendar message classes, or null: `IPM.Appointment`, the meeting classes
  (`IPM.Schedule.Meeting.Request`, `.Resp.Pos`, `.Resp.Tent`, `.Resp.Neg`, `.Canceled`, `.Notification.Forward`) and the exception-object class.
  `Kind` says which. The view reads the named properties on demand; nothing is copied, and the property bag stays the truth.
- Fields: subject, location, start and end (UTC instants) with `StartLocal`/`EndLocal` in the item's own zone, all-day, busy status, sensitivity,
  importance, response status, sequence, meeting type, reminder, global object ID and clean global object ID, organizer, attendees (recipient
  table rows with role and response), the recurrence (`AppointmentRecurrencePattern`), the time zone (`OutlookTimeZone`: TZDEFINITION when
  present, else the TIME_ZONE_STRUCT, and a `VTIMEZONE` component built from it), modified instances (the exception attachments joined
  with the `ExceptionInfo` records) and deleted instance dates.
- `OutlookTask.TryCreate(message)` reads `IPM.Task`: status, percent complete, start and due date, owner, assigner state, completion, task
  recurrence (the same `RecurrencePattern`).
- `MapiMailItem.Appointment` and `MapiMailItem.TaskItem` open the views from the shared view; `Kind` stays `Appointment`, `Task` or `Message`.
- Blob readers (`AppointmentRecurrencePattern.TryParse`, `TimeZoneDefinition.TryParse`, `TimeZoneStruct.TryParse`) are lenient: they never
  throw, return `CalendaringDefect`s with the byte offset, and are bounded by `CalendaringLimits` (exceptions, deleted/modified instances,
  rules, string lengths). Writing a parsed blob back gives the same bytes for well-formed input.
- A text/calendar part inside MIME (RFC 6047 iMIP) is a `MimePart`: `MimeMailItem.CalendarParts` lists every one, attachments and
  alternatives of the body alike (a text alternative is not in `Attachments`, RFC 2046 5.1.4). `IcsToMapiConverter` turns its content into the item.

## Recurrence

An Outlook recurrence (`RecurrencePattern`: frequency, pattern type, period, first date/day-of-week, end) maps to one RRULE by the templates of
MS-OXCICAL 2.1.3.2.2; `OutlookRecurrence.ToRRule` writes it and `OutlookRecurrence.Days` walks the valid days exactly as MS-OXOCAL 2.2.1.44.1
describes (used as the independent check in the tests). A series' last day and count are worked out from its period, so converting a
calendar costs the same however far its series run. Expansion goes through `RecursiveAI.OneMail.Calendar.Recurrence`; there is no
second engine. Moved/changed instances become `RECURRENCE-ID` overrides, deleted ones `EXDATE`. Going the other way, a rule becomes a pattern
only if it fits a template or means exactly what one means; the rest is a `RecurrenceNotMapped` loss with its reason
(`conversion.md`, "Recurrence rules Outlook cannot hold"). BYHOUR and BYMINUTE are the series' time of day (OC8), `UNTIL` bounds the start of
the last instance (OC9), an RDATE is carried as the new place of an EXDATEd instance (OC10), and a series that runs past a change of its zone's
rules carries one rule per change in `PidLidAppointmentTimeZoneDefinitionRecur` (OC6). A rule holds two offsets: in a year with two changes
that are not one there and one back, it keeps the offset between them and that of the longer outer part of the year. The pattern's start offset and the series zone
give `DTSTART;TZID=`. `WKST` is always written (OC4) and `INTERVAL` is omitted when 1.

## Item to iCalendar (`MapiToIcsConverter`)

`Convert(MapiMessage)` returns the VCALENDAR bytes as a `ContentDocument` and a `LossReport`. Appointments and meeting objects give a VEVENT
(`METHOD` from the meeting type: REQUEST, REPLY, CANCEL; PUBLISH for a plain appointment; none for a forward notification), tasks a VTODO.
Mapped: UID (from the global object ID, OC5), DTSTAMP, DTSTART/DTEND with TZID or UTC or DATE (all-day), SUMMARY, LOCATION, DESCRIPTION,
CLASS, PRIORITY, TRANSP and `X-MICROSOFT-CDO-BUSYSTATUS`, SEQUENCE, CREATED, LAST-MODIFIED, ORGANIZER, ATTENDEE (CN, ROLE, PARTSTAT, RSVP),
VALARM from the reminder, RRULE/EXDATE/RDATE, exceptions, VTIMEZONE from the item's definition. Everything else is in the report
(`NoIcalMapping`, store bookkeeping as `Internal`). An exception's VEVENT carries the reminder and categories it has in Outlook, including those it
takes from the series (MS-OXOCAL 2.2.10.2; values its ExceptionInfo block does not override), since a VEVENT with a RECURRENCE-ID stands on its own. A task reminder is a VALARM with a date-time
TRIGGER (`PidLidReminderTime`, MS-OXORMDR 3.1.4.1.1).

A sender who is not the organizer (a delegate) is written as `SENT-BY` on `ORGANIZER`, or on the answering `ATTENDEE` of a reply (RFC 5545
3.2.18), and on meetings also as `X-MS-OLK-SENDER` (MS-OXCICAL 2.1.3.1.1.20.61), unless the Microsoft extensions are off. `SENT-BY` has no name, so
without `X-MS-OLK-SENDER` the sender's name is lost (`SenderNotCarried`). The import reads both; where they name different senders
`X-MS-OLK-SENDER` wins (ambiguity OC18). With neither, the organizer is the sender too. Line breaks of DESCRIPTION and NOTE are read into the body as CRLF, the form Outlook holds.

## iCalendar to item (`IcsToMapiConverter`)

`Convert(IcsComponent)` converts the first component; `ConvertAll` gives one result per VEVENT series (overrides with the same UID become exception
attachments of their series) and VTODO. Zones: a TZID with a `VTIMEZONE` gives a TZDEFINITION by sampling the zone through the item's year
(two changes = a DST rule) and, for a series, through its last year (OC6); a known Windows or IANA name is resolved through the `.Calendar` zone layer;
otherwise UTC with `UnknownTimeZone`. METHOD gives the message class (MS-OXCICAL 2.1.3.1.1.1: PUBLISH and none `IPM.Appointment`, REQUEST, CANCEL,
REPLY by PARTSTAT, COUNTER a tentative response with `PidLidAppointmentCounterProposal`); in a REPLY or COUNTER the sender is the attendee and the
organizer the recipient (OC11). Attendees are recipients (type from ROLE and CUTYPE, track status from PARTSTAT); what a recipient cannot say is
reported (OC12). A VTODO's series uses the same templates, without a zone.
A floating time or a date takes UTC (`FloatingTimeAssumedUtc`, OC3). A task's UID must fit the 16-byte `PidLidTaskGlobalId`: a UID of ours
(32 hex digits, `@onemail`) comes back unchanged, any other is replaced by a derived GUID and reported (`UidReplacedByGuid`).

### Reminders, categories and contacts

An alarm with `ACTION:NONE` means no reminder and is skipped.

- **Events.** A duration TRIGGER is the reminder's minutes; a date-time TRIGGER is its distance from DTSTART (MS-OXCICAL 2.1.3.1.1.20.62). On a
  series a date-time TRIGGER is reported as approximated, because the interval applies before every occurrence.
- **Tasks.** The reminder is the instant the alarm fires (`PidLidReminderSet`, `PidLidReminderTime`, `PidLidReminderSignalTime`): the TRIGGER date-time,
  or the duration counted from DTSTART, or from DUE with `RELATED=END`. A date, a floating time or an unknown zone names no instant; such an alarm,
  and one on a completed or cancelled task, is reported and not written.
- **Changed occurrences.** An override's alarms are its own (RFC 5545 3.6.1): a reminder that differs from the series', or none, is written to the
  exception block and its embedded message; an override that repeats the series' alarms inherits them. Outlook keeps no reminder on one occurrence
  of a series that has none (MS-OXORMDR 2.2.1.1), and an exception has its series' categories and contacts (MS-OXOCAL 2.2.10.2), so those are
  reported. An override whose alarms cannot be read keeps the series' reminder, and the alarm is reported.

## How it is checked

- Spec blobs: the weekly and daily examples of MS-OXOCAL 4.1.1 read and write back byte for byte; TIME_ZONE_STRUCT offsets for Pacific, Sydney
  (southern hemisphere) and a zone without DST.
- 18 generated recurrences (daily, weekly, monthly, monthly-nth, yearly, yearly-nth; ending never, by count, by date) in three zones (UTC,
  Pacific, Sydney): the expansion of the RRULE we write equals the spec's day walk, 54 of 54.
- The same 54 ICS files (`testdata/calendar/oxocal/generated`, written by `ONEMAIL_OXOCAL_OUT=<dir>` on the tests) through
  `tools/oxocal/oracle-checks.sh`: dateutil 2.9.0.post0, recurring-ical-events 3.8.2 and Ical.Net 5.2.3 expand them; Python icalendar 7.3.0 and
  Ical.Net parse every file we produce.
- Every event of the calendar corpora through ICS, item and ICS again, field by field (`tools/oxocal/OxocalTool icsdiff`, run by
  `tools/oxocal/ics-roundtrip-checks.sh`): subject, location, description, status, free/busy, class, priority, organizer, attendees (address,
  name, role, user type, response, RSVP), alarm, categories, sequence, UID, the first start and length, and the series as every occurrence start and
  length in 2000-2030 from the same expansion engine on both sides; the item's own recurrence as the days of the MS-OXOCAL day walk. A difference
  is *reported* when a loss entry of either conversion names the field and *unreported* otherwise; unreported differences are bugs or artefacts of
  the comparison and are zero. The exported iCalendar of every recurring event is then expanded by dateutil, recurring-ical-events and Ical.Net as
  well (the same expansion differential as the originals).
- The other direction, over a grid of every pattern type, end kind, interval, weekday set, three zones and four start days (1,440 series,
  `OxcIcalGridTests`): the days of the exported RRULE are the days of the pattern's walk, and importing the iCalendar gives the same pattern
  again; the 108 monthly or yearly cases on day 29 or 30 differ by OC1 and say so.
- Item to ICS to item and ICS to item to ICS (`tools/oxocal/OxocalTool roundtrip|ics`, and the `OxcIcalRoundTripTests`): mapped properties equal,
  the rest in the report, nothing silent.
- `tools/oxocal/compare_extract_msg.py`: subject, location, attendees, task status and dates against extract-msg 0.55.0.
- Fuzz target `oxocal`: recurrence blobs, TZ structures, and conversion over patched iCalendar and damaged items.
