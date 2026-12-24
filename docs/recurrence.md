# Recurrence expansion and time zones

Normative notes for `RecursiveAI.OneMail.Calendar.Recurrence` and `.TimeZones`. The entry points are
`CalendarRecurrence.Expand(calendar, window, options, report)` (a VCALENDAR with its events, VTIMEZONEs and overrides) and
`RecurrenceSet` (one master component plus its overrides). Expansion reads the component trees and never changes them, so
untouched ICS still writes back byte-identical. It never throws on content: every repair, guess or cut-off is a typed
`RecurrenceDefect` collected in an `ExpansionReport`.

Sources: RFC 5545 §3.3.5, §3.3.10, §3.8.5.1–3.8.5.3, §3.6.5 (VTIMEZONE); RFC 7808 (`TZID-ALIAS-OF`); RFC 7529 (RSCALE, refused).
Windows zone names come from the Unicode CLDR `windowsZones.xml` (see THIRD-PARTY-NOTICES).

## What an occurrence is

An `Occurrence` has the start and end as the component writes them (DATE, floating, UTC, or local time in its zone), the UTC
instants where there is one (`StartUtc`/`EndUtc` are null for dates, floating times and unresolved zones), the origin (`Start`,
`Rule`, `Date`, `Period`, `Override`, `FutureOverride`) and the component it came from. Occurrences come in start order.

## The rule engine

The engine follows the expansion table of RFC 5545 §3.3.10 period by period (year, month, week, day, hour, minute, second, in
steps of `INTERVAL`): a BYxxx part expands where the table says *Expand* and filters where it says *Limit*. BYSETPOS selects
within the instants of one period after the other parts. `WKST` fixes the week for `WEEKLY` and `BYWEEKNO`. Negative BYxxx
values count from the end. `COUNT` counts rule instants before EXDATE/EXRULE removal, so `COUNT=4` with one EXDATE gives three
occurrences. `UNTIL` is inclusive: a UTC UNTIL is an instant; a DATE UNTIL covers its whole day; a local UNTIL is a wall-clock
value (so a UTC UNTIL on a floating series is compared as if the wall clock were UTC).

Defaults and choices (each is provisional until a client is observed; the ones where real implementations disagree
have an entry in `ambiguities.md`, section "Recurrence and time zones"):

- **DTSTART is always the first instance**, even when it does not match its rule (RFC 5545 §3.8.5.3 leaves that undefined).
  Defect `AmbiguousUnsynchronizedStart` (R3). It does not count toward `COUNT`, which counts what the rule produces: such a rule with `COUNT=3` yields DTSTART and three more.
- **Parts that the table marks N/A** for the frequency (for example `BYWEEKNO` with `MONTHLY`) filter, not expand (R2).
- **A BYDAY ordinal where it is not allowed** (not MONTHLY/YEARLY, or with BYWEEKNO) is ignored: `OrdinalIgnored`.
- **`BYWEEKNO` with no day part** takes the weekday of DTSTART (R1).
- **Weekly `BYSETPOS`** counts in the whole week, including the part before DTSTART in the first week (R7).
- **`EXDATE` as a DATE on a date-time series** removes every occurrence on that day (R6, `AmbiguousExdateType`).
- **`UNTIL` of another value type than DTSTART** is compared as described above (R4, `AmbiguousUntilType`).
- **Sub-day frequencies** (`HOURLY`, `MINUTELY`, `SECONDLY`) step in wall-clock time of the series' zone. Two wall times that
  land on one instant (the repeated hour) stay two occurrences.
- **A rule with a time-of-day frequency, or BYHOUR/BYMINUTE/BYSECOND, on a DATE start** keeps dates and collapses repeats:
  `TimeRuleOnDate`.
- **`RSCALE` other than GREGORIAN** is not expanded: `UnsupportedRScale`. An unparseable rule or an out-of-range part
  (`BYMONTHDAY=0`) ignores that rule: `InvalidRule`.
- **EXRULE** (obsolete, RFC 2445) is honoured, with RDATE and EXDATE, in the order RFC 5545 §3.8.5.3 gives.
- **Overrides** (`RECURRENCE-ID`) replace the occurrence they name; `RANGE=THISANDFUTURE` moves the later ones by the same
  shift (`FutureOverride`). An override whose master is missing is yielded alone (`OrphanOverride`); two overrides for one
  instance: the later in the file wins (`DuplicateOverride`).
- **Durations** follow §3.8.5.3: an exact length from DTEND/DUE; nominal days plus an exact time part from DURATION, so a
  one-day event across a clock change ends at the same wall time.

## Daylight-saving transitions

For a zoned series (`DTSTART;TZID=…`) the local time of each instance is converted to an instant through the zone:

| Local time | Policy |
|---|---|
| Exists once | converted as is |
| Skipped (the hour clocks jump over) | **Shift** (default): read with the offset before the gap, so 02:30 becomes 03:30 (RFC 5545 §3.3.5). `SkippedTimePolicy.Skip` drops it without counting it against COUNT (the strict reading of §3.3.10). Defect `AmbiguousSkippedLocalTime` per occurrence (R5) |
| Happens twice | the first one is used (RFC 5545 §3.3.5). Defect `AmbiguousRepeatedLocalTime` per occurrence (R5) |

Inside a skipped hour, occurrences generated from different wall times may map out of instant order; the output is ordered
by the instant it computes, ties by generation order.

## Windows

`OccurrenceWindow` is half-open `[Start, End)` in UTC. `WindowMode.Overlapping` (default) returns occurrences that start before
the end and finish after the start (a zero-length one must start inside); `StartingIn` returns those that start inside.
Floating times and DATE values have no instant, so they are compared by their wall-clock value as if it were UTC.
Rules without `COUNT` jump to the window instead of walking from DTSTART (the result is the same); rules with `COUNT` must
generate the instances before the window.

## Limits (on by default, in `ExpansionOptions`)

| Limit | Default | When exceeded |
|---|---|---|
| `MaxOccurrences` | 100,000 | enumeration ends, `OccurrenceLimit` |
| `MaxIterationsWithoutHit` | 1,000,000 | that rule ends, `IterationLimit` (rules that never match, like `BYMONTH=2;BYMONTHDAY=30`, end here or at year 9999) |
| `MaxInstancesScanned` | 5,000,000 | enumeration ends, `ScanLimit` (instances looked at without yielding one: before the window, which only rules with COUNT must generate, excluded, replaced by an override, or outside the window because the occurrence ends before it starts). Instants an EXRULE passes over, and repeats of one instant from several rules or RDATEs, are counted together and held to the same number |

**Shared limits.** The limits above bound one rule or one series; these bound a whole call. A unit of work is a day examined,
a period shorter than a day, a further instant of a period, or a position of a BYSETPOS list of more than 8.

- The rules of one `Expand` call, and of all the calendar cards built by one call, spend in this order (a caller expanding several
  `RecurrenceSet`s of one input gives each `ExpandWith` call the same `ExpansionBudget` to have them share it too):
  1. 1,000 units that are each rule's own;
  2. a reserve of 10,000 units for each event (each series of a `UID`), which its rules share and no other event can spend;
     it covers a daily or weekly series of some 27 years walked from its start, as a `COUNT` rule must be;
  3. a shared part of ten times `MaxIterationsWithoutHit` (never less than 10,000,000 units), of which one event may take
     at most four fifths.
- What is handed to the caller is paid back.
- When a rule can get no more it ends with `IterationLimit`, whose detail is the event's `UID` (its first 1,000
  characters; the rule text if it has none).
  A rule that reaches its own `MaxIterationsWithoutHit` is named by its text. Start dates, RDATEs, overrides and rules
  within what is left to them still come out. A series whose EXRULE ran out ends there.
- `ExpansionOptions.MaxIterationsWithoutHit` raises the shared part for `CalendarRecurrence.Expand` and `RecurrenceSet.Expand`;
  with `ExpandWith` it is the number the `ExpansionBudget` was made with. The other numbers here, and everything about the
  cards' limits, are fixed.
- Time zones are paid for in the same way, each zone of a `TimeZoneResolver` with a reserve of its own.
- A zone holds 2,048 transitions of its own (two changes a year from 1601 to 2100 are about 1,000). The zones that need more
  share 250,000 beyond that in one call. The zones of one resolver (one calendar object) together hold at most 500,000
  beyond the first 64 of each; this is not shared between calendar objects, so a file of many calendar objects gives the last
  the same zones as the first.
- A zone that cannot be expanded to 2100 within these is reported (`IterationLimit`, `InvalidTimeZone`) and treated like a
  VTIMEZONE without usable observances: another source of the same name may stand in. A calendar card then carries
  `UnresolvedZone` with that name (at most ten such names). A zone that runs out later keeps its last offset, with
  `IterationLimit`.

The cost of an input grows in proportion to its size. It is highest for a file made of many small events whose rules each need
their whole reserve: every 100 bytes can then cost 10,000 units.

**Over many calendar objects.** These limits are per call: each `CalendarRecurrence.Expand` call gets a whole budget of its own.
To bound many calendar objects together, make one `ExpansionBudget`, give it to each object's `TimeZoneResolver` (`Budget`), and
expand each series with `RecurrenceSet.ExpandWith`:

```csharp
ExpansionBudget budget = new();
foreach (IcsComponent calendar in calendars)
{
    TimeZoneResolver zones = new(calendar, null, report) { Budget = budget };
    foreach (IcsComponent e in calendar.Events) // group by UID and pass the overrides when there are any
    {
        foreach (Occurrence o in new RecurrenceSet(e, null, zones).ExpandWith(window, budget)) { /* ... */ }
    }
}
```

**Cancellation.** Expansion takes no `CancellationToken`. It is lazy, so a caller can stop between occurrences; there is no
cancellation inside one step of the enumeration.

A rule that can never produce an instance is recognised after a short walk and ended there, with the outcome walking it to the
end would have had (`IterationLimit`, or nothing when the calendar ends first): day parts that fit no date, BYSETPOS positions
past what a period can hold, and days or times of day that INTERVAL never lands on. Looking is charged like walking, and costs
at most one 400-year cycle of days.

A rule written more than once is expanded once. A rule that can never match still yields DTSTART (R3) and then ends at a limit.

## Time zones

`TimeZoneResolver.Resolve(tzid)` takes the first hit of this list, and records `UnknownTimeZone` once per TZID if there is none:

1. **A VTIMEZONE in the file** with that `TZID` (`ZoneSource.VTimeZone`). Its STANDARD/DAYLIGHT observances (with their own
   RRULE/RDATE) are expanded, as are fixed ones. A VTIMEZONE without usable observances is `InvalidTimeZone`; then
   `TZID-ALIAS-OF` (RFC 7808) is tried.
   An observance or onset that cannot be read is left out and reported (`InvalidTimeZone`, `InvalidRule`, `UnsupportedRScale`).
   A zone lists at most 100,000 transitions, 20,000 per observance rule, which no zone with a few changes a year reaches. A rule
   with more (several changes a week over centuries) is listed as far as that; for later times its onsets are worked out around
   the time asked about, from the same budget, so the offset is still right. Where that cannot be done the zone is reported
   (`IterationLimit`, with the TZID) and the offsets it has listed are used: a rule with `COUNT` (it can only be walked from the
   start), more than 50,000 onsets to walk for one time, or no work left. Dates written out one by one (`RDATE`) past 100,000 are
   left out, with `IterationLimit`. So is a choice among more than 64 distinct offsets where changes are dense. The zones of one
   resolver also share limits (below).
2. **UTC names** (`UTC`, `Etc/UTC`, `GMT`, `Z`, …).
3. **The runtime's IANA database** (`ZoneSource.Iana`), when `UseRuntimeDatabase` is true (default).
4. **A vendor-prefixed id** (`/softwarestudio.org/Olson_20011030_5/America/New_York`): the longest tail of up to three segments
   found in the runtime database. Defect `AmbiguousZoneName`.
5. **A Windows zone name** (`Eastern Standard Time`), through the committed CLDR table to the default-territory IANA zone
   (`ZoneSource.WindowsName`). Defect `AmbiguousWindowsZone`: the same name can mean different IANA zones by region, and the
   table keeps one. Off with `UseWindowsNames = false`. This step runs *before* step 3 for any name in the table, so the result
   is the same whether the runtime knows Windows ids (Windows) or not (Linux, macOS).

Every runtime lookup (steps 3 to 5) asks `TimeZoneInfo` for the name first. If the runtime does not know an IANA name, as on
Windows without ICU (and `InvariantGlobalization` removes ICU), it asks again under the Windows zone id CLDR assigns that IANA name
(the default-territory row first, then a territory row; 444 IANA names). The zone keeps its IANA `Id` and `ZoneSource.Iana`, with no
defect. A name known to neither side is `UnknownTimeZone` (Z4), never an exception. Names that are IANA aliases CLDR does not list
(`US/Eastern`) resolve on Windows only if the runtime itself knows them.

**Windows zone data is thinner than IANA's.** The Windows registry carries the current rules and a few years of history, not IANA's
full past: US dates before 2007 use today's rules (1997's changes fall on the wrong days), and zones that changed rules long ago
differ similarly. Expansion of a recurring event over such dates on Windows can therefore differ in UTC instants (never in wall-clock
values) from the same file on Linux or macOS. A VTIMEZONE in the file always wins and gives the file's own history; use it, or run
without the runtime database (`UseRuntimeDatabase = false`), where results must not depend on the host.

An unresolvable TZID leaves the series floating (no instants are claimed). Names that would reach the machine's own settings
(`localtime`, `posixrules`, `posix/…`, `right/…`), paths and names with other characters than real zone names use are refused
before any lookup.

A VTIMEZONE in the file beats the database: the file says what its author meant, and a Windows-style custom zone may differ
from IANA. If the file has none, expansion falls back to the database and says so with the defects above.

**Browser (WASM).** The runtime's database may be absent in the browser. Lookups are guarded by try/catch and return "unknown",
never an exception. Set `TimeZones = new TimeZoneResolverOptions { UseRuntimeDatabase = false }` there and rely on the file's
VTIMEZONEs; the AOT smoke app exercises that configuration. The browser smoke app also expands a rule through the runtime's database (`America/New_York` across the spring-forward day)
and through a VTIMEZONE; both give the same instants in headless Chromium, so the database is present in the browser runtime as built.

The limits are counts of work, not times, and the browser runtime interprets. Limit the size of the calendars an untrusted sender can have you expand in a browser. Calendar cards
stay far below that: one call builds a limited number of cards, each with smaller limits.

## Method of the differential check

`tools/calendar/run_expand_diff.sh` expands every recurring component of the calendar corpus (see `tools/calendar/README.md`) and of
the committed generated fixtures in a fixed window, with ours (`RecurrenceDump expand`) and three oracles run as black-box
processes, and compares the sorted start lists (`compare_expand.py`):

- Python `recurring-ical-events` (on `icalendar`; the one that applies RECURRENCE-ID and EXDATE/RDATE like a calendar client),
- Python `python-dateutil` `rrule` driven by our glue (`py_expand.py du`: a rule engine with no overrides or EXRULE),
- Ical.Net, from its NuGet package (`tools/calendar/oracles/OracleExpand`), public API only.

Versions and licences are in THIRD-PARTY-NOTICES. Components an oracle cannot expand (errors, timeouts) are counted and never
compared. Every remaining difference must get an id from `compare_expand.py`, defined in the section "Recurrence and time zones"
of `ambiguities.md` (R1–R7 resolve a documented ambiguity; `L-*` are limits of one oracle). Anything left unexplained is a bug.
The generated grid (`tools/calendar/make_recurrence_fixtures.py`, fixed seed) holds every subset of BYxxx parts per frequency,
DST edges, window and override cases; RFC 5545 §3.8.5.3's examples run as unit tests (`RecurrenceRfcTests`).

`RecurrenceDump rate` and `RecurrenceDump ratepure` measure throughput and allocations per occurrence; `fuzz/run.sh recurrence`
fuzzes rule parsing and expansion with small limits.
