# M08: TripIt iCalendar snapshots

This is the #88 source adapter for an owner-provided TripIt calendar export.
It does not need a TripIt account, API key, token, network call or provider
credential. The provider-neutral records and boundaries are documented in the
[M08 import contract](m08-import-contract.md). The owner-confirmation UI and
commit path are separate (#81/#82); this adapter does not commit anything.

## Public parser and owner-only preview

`TripItCalendarParser.Parse(string content, DateTimeOffset checkedAt,
IReadOnlySet<string>? knownKeys = null)` returns `ImportDraft` and throws
`TripItCalendarParseException` for malformed input. The exception has a stable
`Code` and a redacted `Message`; it never includes input data. The caller
supplies the actual time the source was checked. The parser supports UTF-8
calendar snapshots up to 1 MiB and 1,000 events.

`POST /api/v1/trips/{tripId}/imports/icalendar/preview` accepts raw UTF-8
`text/calendar` (also `text/plain` or `application/octet-stream`) and optional
repeated `?knownKey=<stable-key>` query parameters for small comparisons. For
large comparisons send `application/json` with `{content:"...",knownKeys:[...]}`
instead; up to 1,000 distinct 64-character uppercase hexadecimal keys are
accepted within the 1 MiB request limit. It uses the authenticated
trip owner's membership, enforces the normal origin/CSRF boundary and never
writes trip/import data. Other members receive `403`; inaccessible trips return
`404`. Malformed input returns `400`, an unsupported media type `415` and an
oversize input `413`. The preview returns the same `ImportDraft` shape as the
pure parser.

The result contains `source` (`type:"TripItCalendar"`,
`reference:"tripit-calendar"`, `checkedAt`), `items`, `warnings`, `duplicates`,
`knownDuplicates` and `calendarTimeZone`. An item exposes `key`, `kind`,
`title`, `time`, `status`, `location`, `description`, `reference` (the source
UID), `recurrenceId`, `cancelled`, `unknownFields`/`unknownValues`,
`recurrenceRule`, `recurrenceDates`, `excludedDates`, `sequence`,
`recurrenceTimeZone`, `recurrenceRange` and `recurrenceDateDetails` (field,
value and parameters per RDATE/EXDATE value). An item key is SHA-256 of source
type, UID and optional recurrence ID; duplicate UIDs with distinct recurrence
IDs are distinct candidates. The key is 64 uppercase hex characters from
UTF-8 fields separately framed with a 4-byte big-endian length, in source type
`tripit-calendar`, UID, recurrence ID order; null recurrence is an empty field.
`duplicates` contains `{key,recurrenceId}` for
each key repeated in one snapshot; `knownDuplicates` lists input item keys
matched against caller-provided known keys; `null` means the comparison was
not requested and `[]` means it was requested but no matches were found.
Nothing is silently overwritten.
Cross-request persistence/idempotency belongs to #82; this stateless route
cannot infer historical imports without caller-provided known keys.

## Calendar semantics and limitations

- `DTSTART`/`DTEND` are supported. `DURATION` is supported when no `DTEND`
  is present. End dates and date-time ends are exclusive. All-day entries
  preserve `localDate`, `localStart` and `localEnd` and never gain a UTC
  timestamp. An all-day entry with neither `DTEND` nor `DURATION` defaults to
  one day; the next exclusive date is supplied as `localEnd` with `Suggested`
  confidence, not as an explicit source value. An absent timed end stays
  absent. Timed values preserve wall time separately from UTC.
- `TZID` is retained; known IANA/Windows zones are resolved, including DST.
  For ambiguous fall-back times, the first occurrence is used; for nonexistent
  spring-forward times, the offset before the gap is used; explicit warnings
  identify both cases. A custom
  `VTIMEZONE` is supported for fixed offsets and yearly `BYMONTH`/`BYDAY`
  transitions; embedded definitions take precedence over system definitions.
  Unsupported timezone recurrence clauses are explicitly warned and retain wall
  time and zone without inventing UTC. Floating date-times have no timezone
  or UTC conversion. `X-WR-TIMEZONE` is informational and does not change
  floating event semantics.
- `RRULE`, `RDATE`, `EXDATE`, `RECURRENCE-ID` (including zone/range
  parameters) and `SEQUENCE` are retained; recurrence is not expanded.
  Exception events remain separate candidates; cancellation is retained
  (`STATUS:CANCELLED` or calendar `METHOD:CANCEL`), never silently deleted.
  Cancellations may omit `DTSTART`.
- `STATUS:CONFIRMED` or `TENTATIVE` is calendar evidence only. It is marked
  `Suggested`, not a confirmed reservation; absent status is `Unverified`.
  A missing booking number, provider confirmation or passenger/document detail
  is not invented. The calendar is a one-time snapshot and may omit booking
  details. The parser never polls or retrieves a provider resource.
- Folded content lines and escaped text are decoded. Unknown event property
  names and decoded values (including unsupported event types and statuses)
  are preserved without interpreting them; their values are returned only to
  the authorized owner and never logged. Calendar
  component names other than event/timezone are explicitly warned and ignored.
- Malformed nesting, missing UID, missing start on non-cancelled events,
  conflicting end/duration, invalid dates, ranges, recurrence or sequences
  produce explicit redacted errors. A valid empty calendar is returned with a
  `no-events` warning. Unmapped properties such as `DTSTAMP`, `CREATED`,
  `LAST-MODIFIED`, `TRANSP` and `CLASS` are retained as unknown fields/values.

## Synthetic verification

Run `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter
"FullyQualifiedName~TripItCalendarParserTests|FullyQualifiedName~TripItCalendarFixtureTests|FullyQualifiedName~Calendar_preview"`.
The tests use synthetic events only, including Singapore offset conversion,
New York DST, all-day/duration, floating/unknown timezone, recurrence and
exceptions, cancellation, duplicate UIDs, explicit unknowns, bounded input,
owner/editor/viewer isolation and no persistence. The standalone
[synthetic TripIt-style fixtures](../tests/Travel.Api.Tests/Fixtures/TripIt/README.md)
also run through the parser to check field availability and cross-snapshot
recurrence/cancellation matching. Real TripIt export shape verification is
separate (#89); no live compatibility is claimed here.

The published `Fixtures/TripIt/tripit-style-*.ics` snapshots are exercised
by the parser and by an owner-confirmed import/rollback path, not only checked
as text. Run `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter
"FullyQualifiedName~Published_fixtures_parse|FullyQualifiedName~Checked_in_mixed_calendar"`.
`Published_fixtures_parse_into_explicit_temporal_recurrence_and_cancellation_evidence`
checks the published fixture files directly; `Checked_in_mixed_calendar_blocks_unsupported_candidates_and_commits_its_supported_subset_without_duplicates`
checks that the mixed fixture reports unsupported candidates as review-only
and blocks the full commit, then imports only its unchanged supported event
components, identifies duplicates and rolls back its own commit. These are
synthetic compatibility and E2E evidence for [#89](https://github.com/Jamula/Travel/issues/89),
[#86](https://github.com/Jamula/Travel/issues/86) and
[#111](https://github.com/Jamula/Travel/issues/111), not actual TripIt export
verification or evidence of live provider access.

`Calendar_and_pdf_defaults_and_unapproved_opt_in_make_no_provider_calls`
in `PdfImportTests` separately spies on the Azure PDF and TripIt HTTP handlers
during synthetic calendar/PDF requests and explicit disabled-provider attempts.
Run it with `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter
"FullyQualifiedName=Travel.Api.Tests.PdfImportTests.Calendar_and_pdf_defaults_and_unapproved_opt_in_make_no_provider_calls"`. A zero-call fixture
does not certify configured-resource $0 eligibility; that is the separate
owner/configuration gate in [#111](https://github.com/Jamula/Travel/issues/111)
and [PR #158](https://github.com/Jamula/Travel/pull/158).
