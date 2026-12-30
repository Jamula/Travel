# M08 TripIt calendar compatibility fixtures

These are deliberately synthetic, hand-authored iCalendar assets for
[#89: Verify TripIt calendar export compatibility](https://github.com/Jamula/Travel/issues/89).
They are **not** copies of real TripIt exports and do not establish live
compatibility. The [TripIt export instructions](https://help.tripit.com/en/support/solutions/articles/103000063293)
confirm that an individual trip is exported from the TripIt website, is a
one-time export, and that later TripIt itinerary changes are not reflected in
the calendar. The instructions do not establish the actual event fields, event
types, or timezone representation of an export.

| Fixture | Synthetic fields and boundaries |
| --- | --- |
| `tripit-style-mixed.ics` | Flight-like, lodging-like, all-day, and minimal events; UTC, named-zone and floating date-times; folded and escaped text; an opaque extension field; no booking details. |
| `tripit-style-date-boundaries.ics` | Embedded `America/New_York` standard/daylight rules, spring and fall transitions, a `Asia/Singapore` local-midnight boundary, and a floating event. |
| `tripit-style-recurrence.ics` | Daily recurrence, an exclusion, an explicit extra date, and a moved occurrence linked by UID and `RECURRENCE-ID`. |
| `tripit-style-cancellation.ics` | Calendar `METHOD:CANCEL`, a cancellation matching the mixed fixture's flight UID, and an occurrence cancellation matching the recurrence fixture. No start/end is asserted for cancellation. |

Flight/lodging/activity descriptions are fixture labels, not claims about TripIt's
actual event taxonomy. The mixed asset has `UID`, `DTSTAMP`, `DTSTART`,
`DTEND`, `SUMMARY`, optional `LOCATION`/`DESCRIPTION`/`STATUS`/`SEQUENCE`,
and an intentionally unknown `X-TRAVEL-SYNTHETIC-EXTRA` property. The
recurrence and cancellation assets demonstrate `RRULE`, `EXDATE`, `RDATE`,
`RECURRENCE-ID`, `SEQUENCE`, `METHOD` and `STATUS`. The field-presence tests
assert these shapes independently of production parser code; separate tests
parse the same four files through `TripItCalendarParser` to check field
classification, UTC conversion, floating/all-day behavior, recurrence identity,
cancellation and known-key comparison. This verifies local integration only,
not actual TripIt export behavior. The `DTSTAMP` is a synthetic property, not
an import checked time.

The all-day event starts `20270403` and has exclusive end `20270404`. The mixed
UTC event is `2027-04-02T09:30:00Z` to `2027-04-02T12:30:00Z`. The Singapore
midnight event starts `2027-04-03T00:15:00` locally (`2027-04-02T16:15:00Z`);
the floating event has no timezone and must not be silently assigned one. The
New York embedded rules change from `-0500` to `-0400` in March and back to
`-0500` in November. The fall transition example deliberately uses an
ambiguous start (`01:30`) and an unambiguous end (`02:30`); it does not claim
a particular UTC start without an explicit offset or a stated disambiguation
policy. The `Asia/Singapore` definition is fixed at `+0800`; assets that use a
named zone define it locally instead of relying on another fixture.

The fixtures do not include booking/confirmation references, passenger details,
ticket/fare data, or attachments. The calendar's fields and this synthetic
evidence cannot establish whether a particular real export supplies those
details. Treat missing booking data as unavailable from the supplied snapshot,
not as evidence that a booking is confirmed or that a real TripIt export never
has it. The opaque extension is fixture-defined and must not be presented as a
TripIt vendor property.

The parser exposes UID, summary, time, location, description and calendar
status when present; `CONFIRMED` is suggested evidence, not a confirmed
booking. It retains unrecognized fields without interpreting them, and reports
unknown event types and missing booking details explicitly. These fixtures
contain no booking/confirmation number, ticket/fare, passenger or document
fields; their absence here does **not** establish which of those fields a
real TripIt export supplies.

**External gate remains open:** An owner-provided, sanitized `.ics` is required
to inspect actual TripIt export shape, event types, timezone behavior, and
missing booking fields. No real trip data is requested in chat or stored here.
After the owner provides an approved sanitized sample through a protected path,
compare those properties to the implementation and record supported versus
unavailable fields and the exact verification evidence. An owner decision on
how to provide the sanitized sample (or approval of a protected path) is still
required; no TripIt credentials or live API access are needed for this lane.
Do not claim live compatibility from these synthetic fixtures or from parser
tests alone.

Focused verification (from the repository root):

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~TripItCalendarFixtureTests
```
