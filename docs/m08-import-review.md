# M08 owner review and commit

The M08 review flow is separate from the M02 direct synthetic import. It never commits on preview or confirmation alone. The owner must explicitly select each conflict and then commit the exact confirmed revision. Editors and viewers cannot preview, confirm, commit or roll back; unknown and inaccessible trips return the same `404`.

| Method/path | Input | Result |
| --- | --- | --- |
| `POST /api/v1/trips/{tripId}/imports/preview` | `{fixture:"SG-TEST"}` or `{source:"icalendar",content:"..."}` | `201`: owner-only draft, revision `1`, state `draft` |
| `GET /api/v1/trips/{tripId}/imports/{draftId}` | Owner | `200`: current draft |
| `POST /api/v1/trips/{tripId}/imports/{draftId}/confirm` | `{revision:1,selections:[{conflictId,choice:"keep-existing"|"accept-import"}]}` | `200`: revision `2`, state `confirmed`; all conflicts must have exactly one selection |
| `POST /api/v1/trips/{tripId}/imports/{draftId}/commit` | `{revision:2}` | `200`: revision `3`, state `committed`; `imported:true` when new records were written |
| `POST /api/v1/trips/{tripId}/imports/{draftId}/rollback` | `{revision:3}` | `200`: revision `4`, state `rolled_back`; only drafts that created data can roll back |

The draft response contains `draftId`, `tripId`, `revision`, `state`, `importId`, `imported`, `duplicates` (numeric), `duplicateKeys` (stable strings), `sources`, `source` (the first source), `changes`, `conflicts`, `warnings` and `counts`. Sources expose `id`, `key`, `reference`, `type`, `status`, `checkedAt`, `confidence` and `unknowns`; changes expose `kind`, `key`, `title`, `status`, `sourceId`, `sourceReference`, `action`, `duplicateKeys` and `unknowns`. Conflicts expose `id`, `targetType`, `targetId`, `sourceId`, `otherSourceId` and `detail`. `keep-existing` does not overwrite existing data; `accept-import` explicitly accepts the candidate as an import, never as an externally confirmed booking when its source is unverified.

Commit retries accept either confirmed revision `2` or committed revision `3`, return the original `importId`, report `imported:false` and `duplicates:1`, and never write duplicate rows. Rollback retries accept revision `3` or `4`. A stale revision returns `409 import_revision`; commit before confirmation returns `409 import_not_confirmed`. The bounded synthetic failure `{revision:2,scenario:"rollback"}` returns `409 import_rollback` without changing persisted data. Calendar input is limited to 256 KiB and 200 items; parser failures return sanitized `400` errors and raw input is never returned or logged.

Calendar candidates are normalized by the #87 contract and parsed by #88. Calendar source type is `TripItCalendar`, reference `tripit-calendar`; stable record keys are uppercase SHA-256 values from source type/reference/recurrence. Only itinerary records with a bounded date are persisted; unknowns remain unverified and canceled calendar records are not confirmed. The M02 `POST /import` and `POST /imports` routes are unchanged for legacy synthetic reconciliation. The M08 persistence command and migration are atomic; explicit rollback removes only data owned by that draft, preserves existing imports and trip membership, and records sanitized audit actions.
