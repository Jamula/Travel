# M08: Existing-trip import E2E evidence

[#86](https://github.com/Jamula/Travel/issues/86) verifies the owner-reviewed
no-credential import path. The baseline evidence is the checked-in HTTP E2E
tests, not a live provider or private-trip import. The [calendar adapter](m08-tripit-calendar.md)
and [owner review and commit contract](m08-import-review.md) are separate.

## Reproduce

Run from the repository root:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter "FullyQualifiedName~ExistingTripImportE2ETests|FullyQualifiedName~TripImportReviewTests|FullyQualifiedName~TripItCalendarParserTests" --nologo
```

The E2E host uses in-process HTTP, an isolated SQLite gateway, a fixed clock
and synthetic owner/editor/viewer sessions. No external service, provider
credential, Azure resource or real trip is used. The calendar fixture is an
inline, synthetic no-credential `.ics` source; it exercises the actual
`text/calendar` preview and the JSON draft/confirmation/commit routes.

| Case | Sanitized evidence |
| --- | --- |
| Source, owner approval and replay | The raw calendar preview is read-only; malformed input returns `400 malformed_calendar` without the synthetic input sentinel. The owner-only draft is accessible to the owner but denied to anonymous/editor/viewer callers (`401`/`403`). The owner must confirm before commit (`409 import_not_confirmed`). First commit persists one itinerary entry at `2027-04-02T01:30:00Z`, timezone `Asia/Singapore`. Same-draft replay returns the same import ID, `imported:false` and one duplicate; a separate draft must select `keep-existing` and returns `imported:false` with one duplicate. The original itinerary ID and single provenance record remain unchanged. |
| Conflicts | The synthetic `SG-TEST` fixture exposes a conflict; confirmation without selection returns `400 import_selection` and no writes. The owner can select `keep-existing`; a controlled pre-write failure returns `409 import_rollback` with no itinerary, reservations or sources; a clean retry imports three itinerary entries and two reservations. |
| Access boundaries | Another trip owner is denied the original trip and draft (`404`), including preview, draft read, confirmation, commit and rollback. A draft lookup under that owner's different trip also returns `404`. The owner can commit and roll back; denied rollback leaves the other trip unchanged. |
| Rollback and retry | Editor/viewer rollback returns `403` without modifying records; owner rollback removes the calendar entry and provenance. A separate SQLite trigger fails only after source and provenance writes exist: HTTP commit returns a sanitized `500 internal_error` without the database or trigger text; command/provenance/source/itinerary rows are absent and the draft stays confirmed at the original revision. After the trigger is removed, retry succeeds and writes one row each. |

## Revision and limits

- Baseline checked: `a3452face7cef3c3d6eb8d251c1ee64d0ee4b8d5359f08e205b774111f3279c6` (`main` at checkout).
- The prior E2E implementation was published in [PR #141](https://github.com/Jamula/Travel/pull/141), merged as `b5b9a58f51b884e23ee8ba30e3d94dd63d0d91b06ee6a4c18972de9ecb5ed8c0`. Its review threads are resolved. The baseline's [PR #134](https://github.com/Jamula/Travel/pull/134) contains the adapter and E2E path integrated on `main`.
- The E2E class itself passed on the baseline (4 passed, 0 failed, 0 skipped). On this checkout, with the E2E assertions in this change still uncommitted, the combined command above passed 29 tests (0 failed, 0 skipped); `git diff --check` also passed. These are local results, not CI, deployed or live evidence.
- Real-trip import remains a separate owner-approved gate; do not use private bookings or passenger data as evidence. Real TripIt export compatibility is separately tracked in [#89](https://github.com/Jamula/Travel/issues/89); [#85](https://github.com/Jamula/Travel/issues/85) tracks broader privacy/retention/deletion. No real data, credentials or external calls are used here.
