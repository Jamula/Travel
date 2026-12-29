# M02 dietary and transfer readiness

`GET /api/v1/trips/{tripId}/readiness` is read-only for trip owners, editors and viewers. An unauthenticated request returns `401`; an inaccessible trip returns `404`. An accessible trip without import evidence returns `200` with empty options/transfer buffers and `unverified` statuses. The PWA shows the same states in **Dietary and transfer options**; it never caches these records offline or uses itinerary opt-in to retain them.

## API fields

| Field | Meaning |
| --- | --- |
| `dietaryRequirement` | The recorded requirement, not a guarantee of eligibility. |
| `suitableOptions`, `dietaryStatus` | Options from the trip's `dietary` source. A verified `suggested` source exposes suggestions; absent options, absent/unverified sources, stale sources and conflicts return an empty array and `unverified`. A confirmed source may expose confirmed evidence, not confirmed eligibility. |
| `dietaryEvidenceStatus`, `dietaryEligibility` | The source freshness (`confirmed`, `suggested`, `unverified`, `stale`, `conflicted`). Eligibility remains `unverified`; a suggestion never establishes it. |
| `dietarySourceId`, `dietarySourceReference`, `dietarySourceUrl`, `dietaryCheckedAt`, `dietaryExpiresAt` | Trip-scoped provenance and freshness; missing provenance is unverified. `dietaryExpiresAt` is the optional exact UTC age-policy deadline. Only absolute HTTPS source URLs without credentials are exposed as links. The synthetic fixture uses `SG-TEST:dietary` and has no URL. |
| `transferStatus`, `transferBuffers` | Aggregate status is unverified when there are no legs or any leg is unverified; otherwise it is `suggested` when any leg is suggested, and `confirmed` when all legs have confirmed evidence. This is not a booking guarantee. |
| `transferBuffers[].sourceId`, `.sourceReference`, `.sourceUrl`, `.checkedAt`, `.stale`, `.expiresAt` | Transfer source provenance and freshness, including explicit staleness and age policy. The stale flag is independent of linked reservation conflicts; `expiresAt` is the optional exact UTC age-policy deadline. |
| `transferBuffers[].evidenceStatus`, `.verificationStatus`, `.bufferStatus` | Source/linked reservation conflicts, stale or absent evidence, and missing/invalid numeric or time data result in unverified buffers. `sufficient`/`insufficient` compare provided minutes only when evidence is not unverified. A suggested source or optional leg is explicitly suggested, never booking confirmation. |
| `transferBuffers[].bufferMinutes`, `.requiredBufferMinutes` | The recorded available and required minutes; these are distinct from the verification label. |
| `transferBuffers[].status`, `.bookingConfirmed` | An explicit transfer status of `confirmed` with a matching, nonstale confirmed source and valid times/buffers is required for `bookingConfirmed`. Source confirmation alone is not booking confirmation. Linked reservation conflicts always suppress it. |

The existing entry requirement and official link remain separate from dietary evidence. The fixture's dietary source is `dietary` (`SG-TEST:dietary`); older imports without that source keep their stored options unverified and do not expose them as suitable. The fixture's transfer is linked to a conflicted flight reservation; its numeric buffer remains visible but is unverified and not booked. No real trip data or booking references are included.

The PWA warns when valid recorded minutes are below the required minutes, even when the buffer remains unverified. It discards displayed readiness on disconnection or at its age-policy deadline and revalidates on reconnect or expiry. If all API requests are unavailable, the trip's offline itinerary remains separate and the readiness section still shows an explicit retry that reloads trip access. A readiness `404` rechecks trip access: only confirmed trip-level denial clears the separately opted-in itinerary or queue, not an endpoint-only failure. A successful recheck explicitly says that trip access is unchanged; failed or forbidden rechecks say access could not be verified. Both offer a readiness retry without clearing trip data.
