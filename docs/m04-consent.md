# M04: Group consent, revocation and derived-data purge

This is the backend contract for [#65](https://github.com/Jamula/Travel/issues/65).
It covers group-trip access and derived collaboration replay data. It does not
claim production, physical-device or PWA/offline verification. The fixtures use
synthetic users, trips and message sentinels only.

## Invitation and explicit consent

- Only a trip owner can create an invitation: `POST /api/v1/auth/invites`.
  Creation returns a single-use token and expiry; it does not create a member
  or grant access. Share the token privately with the intended traveler.
- Deliberate `POST /api/v1/auth/accept-invite` (alias
  `POST /api/v1/auth/invites/redeem`) is the participant's consent action.
  The token, not invitation creation or possession of a link alone, is
  redeemed by that explicit action. The request can include `displayName` for
  a new account and optional `consent`.
- `consent:true` explicitly accepts. Omitting `consent` remains compatible
  with existing clients: deliberately submitting the acceptance request is
  itself explicit consent. `consent:false` returns `400 consent_required`
  without consuming the invitation; the recipient can later explicitly
  accept it. Malformed tokens return `400 invalid_request`; expired, unknown
  or consumed tokens return `403`.
- An invitation for an existing `targetUserId` reuses that account and grants
  only its specified trip/role; it does not create another account or grant
  access to unrelated trips. The target must already have a valid Travel
  session and explicitly redeem it while authenticated as that same user;
  anonymous redemption returns `401`, and another user (including the
  inviter) returns `403`. Neither attempt consumes the invitation or issues
  a session. Untargeted invitations still support anonymous onboarding.
  Successful targeted redemption reuses the accepting session and CSRF,
  preserves its expiry and returns the trip; it does not mint or revoke a
  session. Untargeted onboarding creates a new session. Replaying the same
  invitation is denied.
- An existing non-owner account without a linked external identity cannot
  independently recover after its last session expires. Targeted invitations
  deliberately do not bypass authentication; the owner must enable and
  configure an existing OIDC provider for independent non-owner sign-in and
  renewal. Recovery remains owner-only. No live provider configuration is
  claimed here.
- An owner adding an existing account through `POST /api/v1/trips/{tripId}/members`
  receives `202 Accepted` and a privately shareable invitation token, not
  membership. The same flow applies when re-adding a removed member. The
  traveler can accept from the signed-in `/login` page; duplicate additions
  for current members return `409`.

## Revocation and isolation

- Removing a member with `DELETE /api/v1/trips/{tripId}/members/{userId}`
  preserves their account and valid session but removes that trip's access
  immediately. The next protected trip request returns `404`, including reads,
  history/conflicts, message reads/writes and idempotent replays. Other trips
  the member still belongs to remain available.
- Revoking a session with
  `POST /api/v1/trips/{tripId}/sessions/{sessionId}/revoke` makes its next
  protected request return `401`. An editor downgraded to viewer cannot write
  (`403`). Unrelated groups cannot read a trip (`404`); viewers cannot write.
  No route substitutes a replay key or cached response for current access.

## Owner-only purge of derived collaboration data

`DELETE /api/v1/trips/{tripId}/collaboration/derived-data/{userId}` deletes
the selected, removed member's trip-scoped replay commands and their dependent
conflicts. It is not automatic membership removal: the owner explicitly
requests it after removal. The account must exist and must no longer be a
member of the trip. An owner can repeat it; a removed member with no commands
returns `200` with zero deleted.

| Condition | Result |
| --- | --- |
| Trip owner; target account exists and is no longer a member | `200`, `{userId,purged,remaining}` |
| Target is still a member, including the owner | `409`; no data is deleted |
| Authenticated trip member without owner role | `403` |
| Unrelated caller, unknown trip, unknown target or invalid target ID | `404` |
| Anonymous caller | `401` |

Each call deletes at most **40 commands**, ordered by creation time and ID.
`purged` counts commands, not their dependent conflicts. `remaining:true`
means the owner should repeat the same request; `remaining:false` means no
matching commands remain. An empty or repeated call returns `purged:0` and
`remaining:false`. Commands include replay keys/fingerprints and conflict
records, not the shared messages themselves. Shared authored messages and
suggestions, sanitized audit events, and commands/conflicts belonging to
other users or trips are preserved. Purge is not deletion of the trip or
its itinerary, private documents or account.

Each nonempty batch appends one sanitized `collaboration.purge` audit event
in the same transaction as deletion: it records the owner, trip and time,
without a target, raw replay key, payload or message. Empty or rejected calls
do not add audit events; prior events are preserved. Purged keys are retained
only as trip/actor/key SHA-256 replay markers, not as readable keys or payloads.
After removal, purge and rejoin, reusing a previous key returns `409` and
cannot create a second shared message; use a fresh key for a new request.
Markers are permanent and trip/actor-scoped; the same key remains usable for
another trip or user.

Normal writers copy the command's trip and actor to a conflict. The SQLite
schema does not enforce equality on those fields; a dependent conflict can
therefore have a different actor (or trip) in legacy or manually altered
data. The SQL purge deletes dependents by `command_id`. Cosmos now does the
same using a targeted query for the selected command IDs across trips, so
an inconsistent actor or trip cannot orphan a conflict. Only conflicts
referencing selected command IDs are deleted. Cosmos also targets the first
40 trip/actor commands and a single-row remaining check rather than
materializing full collections; a composite index supports the ordered
command query. Legacy documents from an old writer remain visible through
trip-scoped or command-ID fallback reads, even if that writer runs alongside
the new version. A resumable background task backfills at most 40 documents
per minute without blocking requests; it does not write private data to index
fields.

## Synthetic verification

The scenarios exercise owner/editor/viewer and a second trip: invitation
creation versus rejection/acceptance, a targeted existing account, immediate
revocation and replay denial, owner and removed-member purge guards, 40/41/42
command boundaries, repeat/empty batches, atomic audit, remove/purge/rejoin
replay rejection, other-user/trip preservation, and legacy conflict actor/trip
mismatches. They use SQLite migrations and an in-memory fake Cosmos store;
no real accounts, tokens or trip data are used.

| Command | Result |
| --- | --- |
| `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~CollaborationTests` | 22 passed, 0 failed, 0 skipped |
| `dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --no-restore` | 185 passed, 0 failed, 1 skipped (Cosmos emulator test) |
| `git diff --check` | Passed |

The skipped test is `Retained_default_container_gets_indexes_and_serves_all_reminder_queries`;
the local suite does not claim live Cosmos, deployed data, or physical-device
evidence. The exact scenarios are in
[`CollaborationTests.cs`](../tests/Travel.Api.Tests/CollaborationTests.cs).
