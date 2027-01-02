# M07 independent reminder delivery and retry

[#69](https://github.com/Jamula/Travel/issues/69) verifies delivery independently of [#68](https://github.com/Jamula/Travel/issues/68) scheduler wiring. This document covers the owner-triggered delivery path, disposable fixture contract and the remaining live gate. It does not configure a transport, recipient or scheduler and does not claim live verification.

## Delivery contract

Travel owns delivery and retry. `AddReliability()` registers `UnavailableTravelNotificationDelivery` only when no `ITravelNotificationDelivery` was registered. The default returns `Unavailable` without contacting a network. An owner-approved implementation can be registered in the application host before `AddTravelApi()` (or explicitly replace the default afterwards). Do not select a provider, recipient or live endpoint without owner approval; there is no production transport here.

`ITravelNotificationDelivery.SubmitAsync(TravelNotificationRequest, CancellationToken)` receives `TripId`, `ReminderId`, `IdempotencyKey`, `Kind`, `Message` and UTC `DueAt`. The transport must honor these guarantees:

- `idempotencyKey` is exactly `travel-reminder:{reminderId}` for the lifetime of the reminder. The key comes from the persisted reminder and is unchanged across retries, process restarts and providers' ambiguous outcomes. It is not a new key per attempt, trip or scheduler tick.
- The transport must durably deduplicate on that key before producing an external effect, or use a provider that guarantees equivalent idempotency and can recognize a replay. A replay of an already accepted handoff must return `Accepted`; it must not produce a second effect. Travel cannot guarantee exactly-once external delivery if the transport does not implement this.
- `Accepted` means the transport durably accepted the handoff or recognized an already accepted replay. It is not a claim that a human received or read a notification. `Unavailable`, `Rejected`, `Timeout` and `Failed` are surfaced as `unavailable`, `rejected`, `timeout` and `provider_failure`; typed `TravelNotificationException`, HTTP failures and timeouts are mapped without retaining provider error text.
- On an ambiguous timeout or a lost response after external acceptance, preserve the effect by the same key and return `Accepted` for a replay. Do not silently retry internally and report success if the effect is unknown. Travel leaves failed delivery visible; only an owner may retry it.
- An adapter must honor cancellation and must not put notification content, trip IDs, recipient details or keys into logs or telemetry. Use owner-approved, disposable recipient and synthetic fixture content for any live verification.

## Manual operations and recovery

All endpoints below are authenticated and relative to `/api/v1/trips/{tripId}/reminders`. Use the normal session cookie and CSRF header for mutations. `GET` and list are member-visible; `dispatch` and `retry` require trip ownership. No unattended scheduler is required for these operations.

| Operation | Behavior |
| --- | --- |
| `POST` with `{key,kind,message,dueAt}` | Owner schedules once; repeating the same key/content returns the same reminder and key, conflicting content returns `409`, and `dueAt` needs an explicit offset or `Z`. |
| `POST /dispatch` | Owner manually dispatches due pending reminders; concurrent claims submit once. Failed reminders are not automatically resubmitted on subsequent dispatches. |
| `GET` or `GET /{reminderId}` | Members can see `state`, `attempts`, `failure`, `lastAttemptAt` and `retryable`. A failed handoff remains visible and retryable. |
| `POST /{reminderId}/retry` with `{attempt}` | Owner retries the latest failed attempt; omit the body to retry the current failed attempt. A stale attempt is a read-only replay of current state. An accepted or currently submitting reminder is never resubmitted. |

States are `pending`, `submitting`, `accepted` and `failed`. The claim lease is five minutes. A submitting claim at or beyond the lease is changed to `failed` with `interrupted` at the next dispatch or retry; the next owner retry uses the same key. `GET` alone does not recover claims. An owner retry can recover and retry in the same call if the supplied attempt matches the expired claim. An interrupted outcome is not proof that an external effect did not occur: replay is safe only with transport idempotency.

If a previous process returns after the lease expired, it cannot overwrite a recovered or newer attempt; the latest durable state (including a newer attempt still `submitting`) is returned and `delivery/superseded` is recorded instead of treating it as a data failure. A missing reminder, a lower attempt count or an unchanged attempt still `submitting` when completion cannot be recorded is a data failure and does not emit `superseded`. A caller cancellation leaves the claim `submitting` until the next recovery. No automatic retry follows failure or recovery.

## Disposable fixture and sanitized evidence

Run from the repository root; no external service, Azure resources, credentials or recipient is needed:

```powershell
dotnet test tests/Travel.Api.Tests/Travel.Api.Tests.csproj --filter FullyQualifiedName~ReminderDeliveryTests --nologo
```

`ReminderDeliveryTests` runs the same fixture against SQLite and an in-memory Cosmos store. It rebuilds the API host and delivery adapter while preserving the data store and a separate, in-memory transport effect ledger. The ledger tracks submissions and unique effects; it simulates durable provider idempotency but is not a real provider. The contract tests cover failed handoff visibility and owner-only retry, overlapping retries of the same failed attempt, stale retry replay, ambiguous timeout after external effect, cancellation before or after an effect, recovery at the lease, restart and late completion, safe failure categories and the absence of duplicate external effects. They also assert in-flight retry supersession, data-unavailable fault outcomes and legacy Cosmos key backfill across older attempts. Cosmos finish, recovery and retry reconstruct a missing current attempt from its available durable fields and stable key; unavailable earlier history or timestamps are not fabricated. SQLite attempt rows and Cosmos attempt history expose the same stable key. The test fixture is disposable and no evidence from it proves live delivery.

OTel `travel.reminder.count` records only safe `operation` and `outcome` values such as `delivery/accepted`, `failure/unavailable`, `recovery/interrupted`, `retry/attempted`, `retry/duplicate` and `delivery/superseded`. A live evidence record should contain only an operator-controlled environment label, date, revision, sanitized check labels, observed state transitions, attempt counts and unique-effect counts (or explicitly unavailable evidence); key equality may be recorded as a boolean, not as the real key. Do not record notification content, trip/reminder IDs, recipient identifiers, cookies, CSRF headers, provider responses or other private values. Keep raw operational data outside Git and chat.

## Remaining live gate

Owner approval is required for the delivery transport, recipient policy and disposable environment before any live call. The operator should confirm the transport's durable replay behavior and independently observe receipt/external effect without exposing it in Git or chat. Then reproduce: initial delivery, failed handoff visibility and owner retry without a duplicate; interrupted claim and restart/replay without a second external effect; and collect sanitized evidence for each. The current fixture proves only the local contract and does not satisfy that live gate. The API default transport returns `Unavailable` and does not contact a network; no live transport, disposable recipient/environment or delivery evidence was authorized or verified here. Unattended end-to-end completion additionally depends on #68; it is not a prerequisite for this manual verification.
