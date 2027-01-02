# M02: Singapore itinerary and reservation reconciliation

This is the reconciliation procedure for [#39](https://github.com/Jamula/Travel/issues/39); it does not record owner approval or evidence that a real trip has been reconciled or imported. It uses synthetic data only; no real source, booking reference, passenger detail, document or recovery material belongs in Git, logs, PRs or chat. The owner must supply and approve real sources outside Git. The current API accepts only the named `SG-TEST` fixture; this document does not authorize arbitrary imports or a real-data transfer.

## Dependencies and decision boundaries

| Issue | Boundary |
| --- | --- |
| [#55: Inventory and approve Singapore source data](https://github.com/Jamula/Travel/issues/55) | Blocks #39. The owner supplies the protected inventory, approves source types/expected counts/document inclusion/conflict policy, and approves a protected import and recovery procedure before data transfer. Record only redacted decisions and approval evidence in GitHub. |
| [#39: Reconcile the approved Singapore itinerary and reservations](https://github.com/Jamula/Travel/issues/39) | Consumes #55; reconciles itinerary, reservations, transportation and document metadata with provenance, counts and explicit conflicts. The owner must approve resolutions or exclusions before handoff. |
| [#72: Run and verify the approved Singapore import](https://github.com/Jamula/Travel/issues/72) | Blocked by #39 and #55; GitHub also lists [#50: Provision dedicated release accounts and protected credentials](https://github.com/Jamula/Travel/issues/50) as a blocker. #72 owns the protected import and repeatability verification; #39 does not execute it. |

No owner decision for any of these issues is recorded here. Inventory approval (#55) is distinct from reconciliation approval (#39), which is distinct from owner authorization for the protected import and repeatability check (#72). Do not treat a synthetic run, a merged documentation PR or an issue link as evidence of any of those approvals. The owner can revise or withdraw scope; stop and reconcile again if inputs change after approval.

## Reconciliation procedure

1. Start from the #55 inventory and protected storage location only after the owner has approved them. Confirm the recorded approval reference and version, scope (included/excluded source types and documents), conflict policy and protected import/recovery procedure. If any are missing or unapproved, stop and return to #55; do not request real sources in Git or chat.
2. In protected storage, assign each source included in that inventory a stable opaque key and retain a safe reference and source type, revision/version, timestamp with explicit offset and verification/checked timestamp. Record where it was obtained, which item it supports and whether it is a provider confirmation, current itinerary, transportation source, document metadata or research. The source location, raw content and identifiers stay outside Git; a GitHub reference can be a sanitized issue/decision reference, not a private URL.
3. Compare each logical item across sources, not filenames or email order. Keep a stable item key, item type, primary source key/reference and secondary source keys/references; preserve relevant trip/reservation relationships and a separate provenance record for each conflicting claim. Apply explicit time-zone rules below. Do not deduplicate distinct legs or reservations merely because dates, destinations or providers match.
4. Build the counts and conflict register below before a decision. Review itinerary entries (including optional/date-only items), reservations (including current status and cancellations), transportation legs (including transfers and buffers), and document metadata (including inclusion and access scope). Compare inventory expectations with reconciled, excluded and unresolved counts; explain every discrepancy without private values.
5. Ask the owner to approve each material resolution or exclusion, plus the final inventory/version and counts. Record the owner, decision reference and timestamp outside Git; GitHub may contain only a redacted decision reference and sanitized outcome/counts. Preserve superseded sources and resolutions in the protected register; never overwrite them silently.
6. Before #72, produce the sanitized handoff and protected manifest described below. Revalidate after changed sources, a revised conflict decision or a changed scope; the previous approval does not carry forward automatically.

### Provenance and status

| Field or state | Rule |
| --- | --- |
| Source key/reference, type and version | Keep stable, trip-scoped identifiers and a safe reference to the source; use the same key/reference on the records that cite it. Keep raw paths, booking references and document keys out of GitHub. A source ID is not proof of approval or freshness. |
| Item key/type and relationship | Keep a stable logical key and type; link itinerary and transport legs to their reservation when applicable. A document metadata record links to its source and separately records whether its bytes are included; it is not a raw document. |
| `confirmed`, `optional`, `unverified`, `conflicted` | These are distinct item states. `confirmed` requires a verified source, an explicit evidence check and no unresolved material conflict; `optional` is a suggestion, `unverified` is unsupported, and `conflicted` remains explicit until the owner records a resolution. Never promote an optional or unverified item to confirmed. |
| Source status and freshness | Sources use `confirmed`, `suggested`, `unverified` or `conflicted`; the effective freshness label can also be `stale`. `confirmed` requires a source marked confirmed with a nonfuture verification timestamp and no stale flag/age expiry. Preserve `lastVerifiedAt` when stale; an owner verification can clear staleness without making an unverified or conflicted source confirmed. An official link alone does not prove entry eligibility. |
| Resolution and evidence | Keep both sides of a conflict, the selected outcome and owner decision reference. Keep a conflict open if a decision is pending; the owner may explicitly exclude an affected item instead of selecting a value. A later source or decision must not silently erase earlier provenance. |

For timed records, require an explicit offset (or `Z`), normalize to UTC and retain the IANA time zone used for display; group events by their explicit local date. Do not infer a zone from a place name. Keep date-only items as local dates with no invented time or conversion. For transportation, record the linked reservation, origin/destination, start/end, available and required buffer in minutes; an available buffer below the required value is `insufficient`, not confirmed readiness. For document metadata, record type, media type, status and source; inclusion, access scope and byte availability are separate decisions. The current API's metadata endpoint does not expose an object key; do not attach private bytes to public evidence.

### Expected counts and conflict policy

Record an inventory baseline and a reconciled result separately. Every count is scoped to a named trip and the inventory version identified in the owner's approval; count unique logical item keys once, and count source records separately (several records can cite the same source). Count excluded items explicitly rather than silently dropping them. Conflicts are distinct from affected items; a single item can have multiple conflicts. For unresolved decisions, report both `affected items` and `conflicts`; do not imply zero conflicts because a resolved conflict was removed from a list.

| Count | How to record it |
| --- | --- |
| Trips | One target trip for this reconciliation; do not silently switch trips. |
| Sources | Distinct source keys; separately count the sources cited by items and any excluded sources. |
| Reservations | Unique logical reservations by category and item state; separately count exclusions and unresolved affected items. |
| Itinerary entries | Unique entries (including date-only and optional); separately count exclusions and unresolved affected items. |
| Transportation legs | Unique legs, including unverified/insufficient-buffer legs; separately count exclusions and unresolved affected items. |
| Document metadata / bytes | Count metadata records separately from included document bytes; an excluded document is not an absent source. Bytes, if approved, stay in protected storage. |
| Conflicts | Count distinct conflict records: open, owner-resolved and explicitly excluded; retain resolved/excluded decisions as history. The synthetic fixture's `conflicts` field counts records, not a count of resolved decisions. |

Apply this policy to conflicts:

- Duplicates of the same logical item: compare identity, source/version and values; retain cross-references, count one item and do not overwrite distinct reservations or transportation legs.
- Conflicting reservation facts (for example timing or status): current provider confirmation is stronger evidence than an older itinerary or research, but a disagreement between two authoritative confirmations remains `conflicted`; do not invent precedence or a booking action. The owner resolves the exact conflict or explicitly excludes the affected item.
- Itinerary and transportation disagreements: retain both source claims and linked reservations; flag overlaps or insufficient transfer buffers. Do not silently shift an event or replace a reservation to make the plan fit; obtain a decision for material changes.
- Document disagreement/inclusion: preserve provenance and distinguish metadata from bytes. Unapproved, sensitive or unavailable documents remain excluded; never copy bytes into Git, evidence or a public URL.
- Entry/readiness claims: official sources are preferred for applicability and freshness, but an official link does not confirm a traveler's eligibility. Unverified claims stay unverified; do not derive eligibility from a synthetic fixture.
- Any unresolved material conflict or mismatch in expected/observed counts blocks the #72 handoff. An exclusion explicitly approved by the owner can narrow scope but must remain visible in the protected register and redacted handoff; it does not erase the conflict.

## Concrete synthetic example

The following is only `SG-TEST`, not a real inventory or an owner decision. It is based on the [fixture](../src/Travel.Api/TripImport.cs) and [M02 tests](../tests/Travel.Api.Tests/TripImportTests.cs).

| Fixture key / type | Synthetic evidence and result |
| --- | --- |
| `hotel` / reservation | `SG-TEST:hotel` is a confirmed source; hotel reservation `SG-TEST-R1` is confirmed. The `arrival` itinerary entry is confirmed and links to that reservation and source. |
| `flight` / reservation | `SG-TEST:flight` is unverified; `SG-TEST:flight-conflict` is conflicted. Flight reservation `SG-TEST-R2` is conflicted, with one conflict record citing both sources. The current fixture does not approve a winner. |
| `transfer` / transportation | Links to the flight reservation and cites `SG-TEST:hotel`; 30 available minutes are below the 90 required. The fixture is unverified and exposes `bufferStatus=unverified`; the shortage is not a confirmed readiness result. The fixture does not supply a resolution. |
| `optional`, `research` / itinerary | Optional activity is date-only `2027-04-03`, without a time; research is unverified and timed in `America/New_York`. The latter is `2027-04-03T03:45:00Z`, displayed on `2027-04-02` in that zone (or `2027-04-03` in Singapore). |
| `sg-test-itinerary` / document metadata | One unverified metadata record cites `SG-TEST:hotel`; the fixture creates no raw document bytes. It must not be reported as a document transfer. |
| `dietary` / readiness source | `SG-TEST:dietary` is a suggested source for a vegetarian requirement and two synthetic suitable options; dietary eligibility remains `unverified`. It is not a second itinerary or document source. |
| `official` / readiness source | `SG-TEST:official-entry` references the official Singapore entry page as a suggested source; entry eligibility remains `unverified`. The URL is public; that does not confirm the synthetic traveler's eligibility. |

Synthetic baseline: **1 trip, 7 sources, 2 reservations, 3 itinerary entries, 1 transportation leg, 1 document metadata record, 0 raw document bytes, 1 readiness record, 1 conflict record**. The distinct source keys are `hotel`, `flight`, `flight-conflict`, `optional`, `research`, `dietary` and `official`; count sources independently from the records that cite them. The conflict affects one reservation and remains open; there are no owner-resolved or excluded conflicts in the fixture. The import response itself reports `trips=1`, `reservations=2`, `itineraryEntries=3`, `documents=1`, `conflicts=1` and `duplicates=0` on first import; a replay returns the same `importId`, `imported=false` and `duplicates=1` (the duplicate *attempt*, not a second stored record). The API's `documents` count is metadata, not bytes; fixture document metadata reports `contentAvailable=false`. The sources, transportation and readiness are verified via their respective reads, not inferred from the import response.

The fixture is a closed input: `scenario=conflict` exposes the same explicit flight conflict; it is not owner approval. `malformed`, `missing-reference` and `missing-trip` are rejected synthetic failure scenarios; arbitrary payloads are rejected. The tests also exercise database rollback after a broken reference. None of this is a production importer or a real-data approval.

## Owner evidence and #72 handoff

Keep the protected manifest and conflict/decision register under access approved by the owner, not in Git. The handoff to #72 must identify:

- The target trip and #55 inventory version identified in the owner's approval, the #39 reconciliation version and the conflict/exclusion policy identified in the recorded owner decision; identify changes since any prior decision.
- The unique item/source key mapping, primary/secondary provenance, versions, checked timestamps and relationship mapping; keep raw values and private locations protected.
- The expected counts and reconciled counts for trips, sources, reservations, itinerary, transportation, document metadata and included bytes; explicitly list any exclusions, conflicts, affected items and owner decisions.
- The owner approval reference for conflict resolutions and final reconciliation, the protected environment and import/recovery procedure approved for use, and the authorization to proceed (distinct from #55 inventory approval).
- The intended repeatability and rollback checks from #72: same import input repeated yields no duplicate records and unchanged IDs/source relationships; a synthetic failure must roll back atomically. The #72 evidence should include only redacted counts/conflicts and owner confirmation.

The #72 execution gate is separate: the owner must explicitly authorize the protected destination and real import, and the approved real-data capability and recovery procedure must be available. The current endpoint accepts only `SG-TEST`; it is not that capability, and the #50 dedicated synthetic release account is not an authorization to import real data. SQLite and fake-Cosmos fixture tests are not live Cosmos or protected real-import evidence.

GitHub evidence may contain only sanitized decision references, generic conflict codes, non-identifying aggregate counts and owner confirmation (for example `confirmed`/`pending`), plus links to #39/#55/#72 as appropriate. Do not copy real values to redact them in place: keep raw source material, booking references, passenger data, passport details, private document URLs/keys, tokens and recovery material out of GitHub, Git, logs and chat entirely. Use `pending` or `not provided` for unknown real evidence; do not use synthetic counts as real expectations. The owner must provide/approve sources, resolve or explicitly exclude conflicts, approve the final reconciliation and separately authorize protected execution in #72. #50 remains a separate GitHub blocker for #72; no release credential or recovery token should be requested in chat.

## Local verification

There is no dedicated documentation linter in the repository. The synthetic verification command for the referenced behavior is:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~TripImportTests
```

The existing [M02 test cases](test-cases.md#m02-singapore-migration-and-reconciliation) distinguish synthetic verification (`M02-I01` through `M02-I03`, `M02-U01` and `M02-S02`) from owner real-data approval (`M02-M01`). Passing synthetic checks does not close #39, #55 or #72.
