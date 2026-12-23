# M02 travel readiness checklist

The trip page shows an entry-requirement checklist and protected travel document links to trip members. It is separate from itinerary and reservation editing. Owners, editors and viewers have the same read access; no checklist action grants write access. The owner-only source verification and import operations, and the existing owner/editor document-write rules, are unchanged.

## API and evidence

| Endpoint | Fields and behavior |
| --- | --- |
| `GET /api/v1/trips/{tripId}/readiness` | `tripId`, `entryRequirement`, `entryStatus`, `entryEligibility`, `sourceId`, `sourceReference`, `sourceUrl`, `sourceStatus`, `sourceType`, `checkedAt`, `sourceExpiresAt`. The API also retains its existing dietary and transfer fields; the checklist does not present or validate those fields. |
| `GET /api/v1/trips/{tripId}/documents` | `documents`: `id`, `key`, `title`, `mediaType`, `status`, `sourceId`, `sourceReference`, `sourceStatus`, `sourceType`, `sourceUrl`, `sourceCheckedAt`, `sourceExpiresAt`, `contentAvailable`. No private object key or bytes are included. |
| `GET /api/v1/trips/{tripId}/documents/{key}/metadata` | The same metadata fields for a single document; it does not retrieve bytes. |
| `GET /api/v1/trips/{tripId}/documents/{key}` | The existing protected download endpoint. The PWA links to it without exposing a storage key. It requires a current trip member session and never caches protected documents. |

For a member whose trip has no readiness data, `readiness` returns `200` with `entryStatus`, `entryEligibility` and `sourceStatus` set to `unverified`; requirement, source and verification date are null. No documents is `200` with an empty array. Nonmembers receive `404`; unauthenticated requests receive `401`. The PWA distinguishes a failed load from an empty, unverified checklist and does not cache either response.

`entryStatus` is the recorded item status (`confirmed`, `optional`, `unverified`, `conflicted`). `entryEligibility` is `confirmed` only when that status is `confirmed` and the linked source is currently `confirmed` with a verification date; otherwise it is `unverified`. Source freshness is evaluated against the linked source, not the import timestamp, and reflects owner verification and explicit/age-based staleness. Source status can be `confirmed`, `suggested`, `unverified`, `conflicted` or `stale`. The UI shows the linked source and its last verification date; suggestions and links never imply confirmation. Document status is separate from source freshness: a document recorded as `confirmed` is presented as unverified when its source is unverified or suggested, and as stale/conflicted when its source is stale/conflicted. A document without a confirmed status is never promoted by its source.

The PWA revalidates at the next known source expiry, at least every minute while visible, when the tab regains focus/visibility and when connectivity returns. Readiness and documents render independently, so a stalled endpoint does not hide the other result. If revalidation fails, it drops the prior confirmation and shows an explicit error; a 401/403/404 denial clears the checklist and parent trip state. Uploaded documents lacking import provenance use the document key as title, `application/octet-stream` as media type and unverified status. `contentAvailable` is checked through a metadata-only HEAD operation (Cosmos projects only the item ID), with at most four concurrent checks; if false, the PWA shows an unavailable message instead of a broken download link. Synthetic import metadata alone does not create content.

Links use HTTPS without embedded credentials and open separately without a referrer. The checklist labels a link official only when its source type explicitly records `official` or `synthetic-official-link`; other source types receive neutral labels. The checklist displays only the readiness source URL and any source URL attached to a document; it does not invent official guidance. The PWA reads metadata but does not download document content until a member follows an available protected document link.

Focused coverage: `TripImportTests.Readiness_requires_verified_evidence_and_documents_remain_member_scoped`, `TravelApiTests` readiness contracts, and `readiness.spec.js` in the worker Playwright suite use synthetic data only.
