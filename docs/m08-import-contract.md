# M08 normalized import contract

[#87](https://github.com/Jamula/Travel/issues/87) defines a provider-neutral,
reviewable draft for TripIt calendar/API records and owner-provided booking
documents. It does not create an endpoint, fetch a provider, extract a document,
or write to a trip. The [M02 Singapore import](https://github.com/Jamula/Travel/issues/20)
remains separate. All examples here are synthetic; no live import or booking
confirmation is claimed.

## Draft, provenance and confidence

`ImportDraft` is always uncommitted. It contains a single `ImportSource`, a list
of `ImportItem` candidates and safe, reviewable `Warnings`. `Source.Type` is
`TripItCalendar`, `TripItApi`, `OwnerDocument`, `Pdf` or `Synthetic`; `Reference` is
the source-specific identifier (for example an event UID, API object ID or
owner-document ID), not a credential or URL with embedded credentials.
`CheckedAt` is the time the source was retrieved or checked, including an
explicit offset; serialize UTC when possible. It is not a provider-verification
timestamp, a booking guarantee or an expiry policy. Keep source and item
identifiers in owner-only review data; do not echo them in logs or telemetry.

`ImportField<T>(Value, Status, ConfidenceScore = null, Evidence = null)` gives confidence and evidence separately for
each field. `T?` is unconstrained so a value type can also be used (for a
nullable value type, supply `T = int?` etc.). Use these exact status names:
`Confidence` is a read-only alias of `Status`, so callers can distinguish
field confidence from an item's provider-reported reservation status without
inventing a numeric score. An optional `ConfidenceScore` may express a source
score from zero to one; `null` means unavailable, not zero. `Evidence` is an
optional list of owner-review-only references such as a page and a bounded
synthetic snippet; no raw evidence is logged or exposed to other members.

| Status | Meaning |
| --- | --- |
| `Unverified` | Missing, unsupported, ambiguous or not independently verified. An absent value is `null`, not a fabricated default. |
| `Suggested` | A bounded interpretation or candidate from the source; owner review is still required. |
| `Confirmed` | The source explicitly supports the field, or an owner explicitly confirmed it in a separate review step. It does not prove a live provider or booking was verified. |
| `Conflicted` | Contradictory evidence exists; preserve alternatives for review, never select silently. |
| `Cancelled` | The source explicitly reports cancellation for this field; it is not permission to delete committed data. |

Unknown or unsupported values never become `Confirmed`. A source's reported
reservation status is separate from field confidence and from an owner
decision. Warnings and conflicts must not be discarded; unknown field names
and, when available, their raw values are preserved separately for owner
review. Unknowns are never copied into recognized fields or logs. Use only
safe, bounded warning codes/text; never include raw provider text, tokens,
booking references, passenger details or private document content in warning
messages, exception messages, logs or telemetry.

## Field mapping

| Contract field | TripIt calendar/API or owner document interpretation |
| --- | --- |
| `Kind` | `Trip` for a trip/container, `Itinerary` for a non-reservation itinerary entry, `Flight` for air travel, `Lodging` for accommodation, `GroundTransport` for rail/road/transfer, `Unknown` when classification is unsupported. Do not guess a reservation kind. |
| `Title` | A source-supplied trip, itinerary or reservation label; absent or ambiguous stays `Unverified`. |
| `Time` | Provider-local date/time and known UTC instants; see timezone rules below. An absent `Time` means not supplied, not midnight. |
| `Status` | Provider/owner-reported reservation state, e.g. confirmed, suggested, cancelled or conflicted; use its separate `ImportFieldStatus` for evidence quality. Preserve unsupported provider status in `UnknownValues`/a safe warning rather than equating it to a known value. |
| `Location` | A supplied destination, venue, address or route label; do not infer a missing location or combine incompatible locations into one field. |
| `Description` | Source-provided descriptive text; retain only for authorized review and never in telemetry. |
| `Reference` | Item-level source/reference identifier when supplied; it can be sensitive, so it must never appear in logs or telemetry. It is distinct from `Source.Reference`. |
| `Key`, `RecurrenceId` | Stable item identity and, when present, its exact recurrence/instance identifier. A recurrence ID does not imply cancellation or a booking action. |
| `Cancelled` | Explicit item-level cancellation flag. A cancelled occurrence must retain its key and provenance; the existing trip is not automatically changed. |
| `UnknownFields`, `UnknownValues` | Names of unsupported source fields and optional raw values by field name (multiple values preserved as string arrays). Do not guess their meaning, expose them to unauthorized users or log their values. A missing dictionary is not proof that fields were absent. |
| `RecurrenceRule`, `RecurrenceDates`, `ExcludedDates` | Preserve supplied RRULE, RDATE and EXDATE data respectively without expanding or inventing occurrences. Optional `RecurrenceTimeZone` and `RecurrenceRange` preserve source recurrence parameters when supplied. |
| `RecurrenceDateDetails` | Optional field/value/parameters for every RDATE and EXDATE value, preserving separate TZIDs or value types on repeated properties. |
| `Sequence` | Optional source revision/sequence for duplicate ordering when available; a higher value is not an owner decision or authorization to overwrite. |

For `ImportDraft`, optional `Duplicates` reports duplicate observations as
`ImportDuplicate(Key, RecurrenceId)`; optional `KnownDuplicates` reports
already-known duplicate keys from the comparison set. `null` means not
supplied/checked, an empty list means explicitly none observed; neither
implies an overwrite. `CalendarTimeZone` preserves an explicitly supplied
calendar-level timezone; it is not evidence for every item. The caller must
not conflate `Source.Type` with `Kind`: a calendar event may map to any
item kind, including `Unknown`.

## Timezones, ambiguity and duplicates

`ImportTime` keeps `LocalDate` (`yyyy-MM-dd` when supplied), `LocalStart` and
`LocalEnd` (source wall-clock values), known `StartsAtUtc`/`EndsAtUtc` instants,
and separate `TimeZone`/`EndTimeZone` identifiers when supplied. Preserve an
explicit end timezone; do not assume it matches the start. Optional typed
`ImportFieldStatus` metadata is available independently for every temporal
field: `LocalDateConfidence`, `StartsAtUtcConfidence`, `EndsAtUtcConfidence`,
`TimeZoneConfidence`, `AllDayConfidence`, `FloatingConfidence`,
`LocalStartConfidence`, `LocalEndConfidence` and `EndTimeZoneConfidence`.
`null` means the producer supplied no confidence for that field; it must not
be assumed `Confirmed` or inherited from another field. For example, a
source-supported departure can be `Confirmed` while an inferred arrival is
`Suggested`. An absent or ambiguous value remains `Unverified` when assessed;
conflicting evidence is `Conflicted`, never silently resolved. The statuses
describe the corresponding raw values; a UTC instant and its wall-clock
equivalent can have different confidence when conversion is inferred.
`AllDay`/`Floating` remain booleans so legacy readers can still inspect them.
For all-day dates
`AllDay=true`: use a local date, preserve the source end if supplied, and do
not fabricate midnight UTC. A floating time (`Floating=true`) has no timezone;
keep wall-clock data without inventing an instant. A timed value with an
unknown/ambiguous timezone, ambiguous local instant (e.g. a DST fold), or
conflicting inputs must keep the source evidence and a safe warning; never
silently choose a UTC offset. Do not assume an all-day end is inclusive; honor
the source convention and preserve the raw value. Timezone abbreviations are
not a substitute for an IANA identifier when ambiguous.

`ImportContract.DuplicateKey(sourceType, sourceReference, recurrenceId)` hashes
three separately framed UTF-8 fields in this order. Each field has a 4-byte
unsigned big-endian byte length followed by that many UTF-8 bytes; the hash is
SHA-256, rendered as 64 uppercase hex characters. Null and empty recurrence IDs
are the same empty field; a whitespace or nonempty ID is distinct. The source
type and reference are exact, non-null values; a caller should reject missing
source identifiers before producing a reviewable item. No delimiter,
normalization, or raw input is exposed in the key. The same logical source
and recurrence produce the same key, independent of row order or timestamps;
different sources or recurrence IDs stay distinct. Source type should be a
stable, source-specific identifier, e.g. `tripit-calendar`, `tripit-api`,
`owner-document` or `synthetic`, consistently within that adapter. A hash is
not a credential or booking reference and is not a replacement for provenance.
No merge, overwrite or conflict selection occurs in the contract.

## Owner confirmation, access and rollback

1. Draft creation/normalization must not alter an existing trip. The owner
   reviews candidates, conflicts and unknowns before an explicit commit action.
2. Draft and source data are owner-only. A viewer/editor must not obtain
   drafts, raw documents, unknown values or private references by default.
   Trip membership and access revocation are checked by the separate boundary
   that exposes drafts; a draft DTO by itself grants no access.
3. Only the trip owner can confirm a candidate or resolve a conflict. The
   commit boundary must require an explicit selection such as keep-existing
   or accept-import, carry the reviewed revision/draft ID, and reject stale
   or conflicting revisions without overwriting data. Draft IDs, revision,
   selection and committed state belong to that separate review/commit boundary.
4. Use a single atomic commit for accepted items and their provenance. Any
   validation failure, failed write or conflict rolls back the whole operation,
   leaving prior trip data and source relationships intact. An owner-initiated
   rollback of an accepted import must retain an audit trail and restore prior
   values without discarding independent edits; this contract does not itself
   implement that workflow. Retrying the same committed revision must not
   duplicate data or silently replace an owner edit.
5. No provider tokens, booking references or private data belong in logs,
   exceptions, telemetry, Git, PRs or chat. OpenTelemetry, if added by an
   integration, may emit only allowlisted operation/outcome/coarse timing
   data, never raw fields, references, keys tied to a person or draft data.
   The key helper emits no telemetry.

## Synthetic example and M02 reuse

The following is a single uncommitted calendar draft; the key is the actual
hash of `tripit-calendar`, `fixture-1`, and an empty recurrence:

```json
{
  "source": {
    "type": "TripItCalendar",
    "reference": "fixture-1",
    "checkedAt": "2026-12-22T12:00:00Z"
  },
  "items": [{
    "key": "143E8CAB2709571E449D92319B0C3859F8912B168D228930C6ABD46B48C27ED2",
    "kind": "Flight",
    "title": { "value": "Synthetic flight", "status": "Suggested" },
    "time": {
      "localDate": "2027-04-02",
      "startsAtUtc": "2027-04-02T01:30:00Z",
      "endsAtUtc": null,
      "timeZone": "Asia/Singapore",
      "allDay": false,
      "floating": false,
      "localStart": "2027-04-02T09:30:00",
      "localEnd": null,
      "endTimeZone": null,
      "localDateConfidence": "Confirmed",
      "startsAtUtcConfidence": "Confirmed",
      "endsAtUtcConfidence": "Unverified",
      "timeZoneConfidence": "Confirmed",
      "allDayConfidence": "Confirmed",
      "floatingConfidence": "Confirmed",
      "localStartConfidence": "Confirmed",
      "localEndConfidence": null,
      "endTimeZoneConfidence": null
    },
    "status": { "value": "cancelled", "status": "Cancelled" },
    "location": { "value": null, "status": "Unverified" },
    "description": { "value": null, "status": "Unverified" },
    "reference": { "value": "fixture-item-1", "status": "Suggested" },
    "recurrenceId": null,
    "cancelled": true,
    "unknownFields": ["X-SYNTHETIC-NOTE"],
    "unknownValues": { "X-SYNTHETIC-NOTE": ["synthetic value"] }
  }],
  "warnings": ["unknown-fields"],
  "duplicates": [],
  "knownDuplicates": []
}
```

M02's `SG-TEST` path can reuse this contract as a separate adapter from its
existing synthetic fixture to `ImportDraft`, then translate only explicitly
accepted fields into its existing itinerary/reservation/source schema. It
must preserve the current owner-only import and synthetic fixture behavior,
its source relationships, existing stable retries and atomic rollback. No
M02 route, database migration, real Singapore import, API/provider access or
new fixture is changed here. The related boundaries are
[#16](https://github.com/Jamula/Travel/issues/16),
[#39](https://github.com/Jamula/Travel/issues/39) and
[#72](https://github.com/Jamula/Travel/issues/72).
