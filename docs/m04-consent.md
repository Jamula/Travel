# M04: Group consent, revocation and derived-data purge

This is the backend contract for [#65](https://github.com/Jamula/Travel/issues/65),
the implementation child of the [#13 group-trip tracking issue](https://github.com/Jamula/Travel/issues/13).
It covers group-trip access and derived collaboration replay data. It does not
claim production, physical-device or PWA/offline verification. The fixtures use
synthetic users, trips and message sentinels only.

## Umbrella tracking and evidence boundaries

[#13](https://github.com/Jamula/Travel/issues/13) tracks the group-travel work
deferred from [Jamula/Andreja#335](https://github.com/Jamula/Andreja/issues/335)
under [#2](https://github.com/Jamula/Travel/issues/2). Travel owns its access
model and data; this does not transfer Andreja content or decide Andreja D1.
The tracker is not a single implementation PR; keep the following lanes distinct:

| Lane | Evidence and remaining gate |
| --- | --- |
| [#65](https://github.com/Jamula/Travel/issues/65): consent, revocation and purge | [PR #144](https://github.com/Jamula/Travel/pull/144) merged on 2026-12-29; it explicitly references but does not close #65 or #13. Synthetic API, Web, Azure adapter and Worker checks are recorded there. The GitHub issues remain open; a merge is not authenticated Cosmos, deployed group-access or participant evidence. |
| [#22](https://github.com/Jamula/Travel/issues/22): physical PWA and accessibility | [#62 iPhone](https://github.com/Jamula/Travel/issues/62), [#63 Android](https://github.com/Jamula/Travel/issues/63) and [#64 desktop](https://github.com/Jamula/Travel/issues/64) own physical install/reopen, offline/privacy and accessibility receipts; #64 also owns cross-client conflicts/reconnect and revocation. Browser automation is supplementary; owner-run sanitized evidence remains required. Shared browser CI failures are separately tracked in [#179](https://github.com/Jamula/Travel/issues/179); they are not physical-device evidence or a substitute for #65. |
| [#21](https://github.com/Jamula/Travel/issues/21): external sign-in | [#58 Microsoft/Hotmail](https://github.com/Jamula/Travel/issues/58), [#59 Google/Gmail](https://github.com/Jamula/Travel/issues/59), [#60 Meta](https://github.com/Jamula/Travel/issues/60) and [#61 live verification](https://github.com/Jamula/Travel/issues/61) own provider registrations and live evidence. An existing account without a linked provider cannot independently renew after its last session expires; external sign-in never grants trip membership. |
| [#50](https://github.com/Jamula/Travel/issues/50): authenticated release access | This M01-owned gate is a dependency for live collaboration checks, not a duplicate M04 task. Public routing or liveness is not authenticated access, and the [Cosmos index/readiness gate](m04-consent-cosmos.md) verifies infrastructure only, not consent or purge behavior. |

For the tracker to advance, review the child gates and link sanitized evidence
against the exact deployed revision; do not infer closure from local tests, a
merged PR, public liveness or provider configuration alone. Any separately
authorized live check must use synthetic participants and trips only. Keep
tokens, cookies, recovery material, private messages and real participant data
out of Git and GitHub.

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
  session. The validated CSRF header is reissued in the body and cookie even
  when the old CSRF cookie is stale or absent. Untargeted onboarding creates
  a new session. Replaying the same invitation is denied.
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
  for current members return `409`. The owner UI retains the token when a
  follow-up dashboard, trip or member-list refresh is transiently unavailable;
  a confirmed access loss or selection of another trip clears it.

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

Use separate owner, editor and viewer sessions on trip A and an unrelated owner
on trip B. The scenarios exercise invitation creation versus
rejection/acceptance, a targeted existing account, immediate revocation and
replay denial, owner and removed-member purge guards, 40/41/42 command
boundaries, repeat/empty batches, atomic audit, remove/purge/rejoin replay
rejection, other-user/trip preservation, and legacy conflict actor/trip
mismatches. The follow-up also verifies stale or absent CSRF cookies on targeted
acceptance, sanitized anonymous/removed/outsider denials without derived-data
mutations, shareable invitation state across transient UI refresh failures, and
allowlisted consent/purge telemetry. They use SQLite migrations and an in-memory
fake Cosmos store; no real accounts, tokens or trip data are used.

Run the focused group-consent suite with:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~CollaborationTests
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter 'FullyQualifiedName~CollaborationTests|FullyQualifiedName~ObservabilityTests' --no-restore
dotnet test tests/Travel.Web.Tests/Travel.Web.Tests.csproj --filter FullyQualifiedName~InvitationUiTests
dotnet test src/Travel.Azure/Tests/Travel.Azure.Tests.csproj --filter FullyQualifiedName~TravelCollaborationIndexTests
```

For broader regression coverage, use
`dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --no-restore`.
[PR #144](https://github.com/Jamula/Travel/pull/144) recorded 360 API tests
passed, none failed and two emulator-only tests skipped; that is published PR
evidence, not a claim about a different revision or live Cosmos. The skipped
checks require `TRAVEL_TEST_COSMOS` and a disposable localhost emulator. The
local suite does not claim deployed data or physical-device evidence. The exact
scenarios are in
[`CollaborationTests.cs`](../tests/Travel.Api.Tests/CollaborationTests.cs).
The [#65 follow-up](https://github.com/Jamula/Travel/issues/65) also adds
[`InvitationUiTests.cs`](../tests/Travel.Web.Tests/InvitationUiTests.cs) and
checks the maintenance warning against the allowlisted operation/outcome.

## Protected deployment gate

The owner must confirm that any serving and rollback artifact is compatible
with invitation fences and purge replay markers before enabling these mutations
in an environment. Older writers may ignore these protections; the
[linked review](https://github.com/Jamula/Travel/pull/144#discussion_r5080427870)
identifies the rollback concern. No live environment, paid service or real
participant is used for this contract. The [Cosmos rollout guide](m04-consent-cosmos.md)
records the index/readiness prerequisites; local fixtures do not satisfy them.
