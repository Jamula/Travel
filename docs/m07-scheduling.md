# M07 unattended reminder scheduling

Travel owns scheduling, due claims, attempts and idempotency; this is not notification transport or a live delivery claim. [#68](https://github.com/Jamula/Travel/issues/68) requires an owner-approved, supported scheduling host and explicit cost/privacy selection before unattended use. No external scheduler, Azure resource or transport is provisioned or approved by this change. The owner has not selected a live host or approved a paid resource. The [owner decision](#owner-decision) lists the unapproved $0 options; it does not select one. Do not enable a real transport or use real trip/notification data in a fixture.

## Host and configuration gates

| Setting | Standalone `Travel.Api` | Azure Functions adapter |
| --- | --- | --- |
| `Travel:ReminderSchedulingSeconds` | Defaults to `30`; `0` disables; `1`–`3600` seconds supported | Same range and `0` behavior, even if enablement is set without host selection; a positive interval alone never enables it |
| `Travel:UnattendedRemindersEnabled` | Unset preserves the default timer; `false` disables it; `true` explicitly enables it | Unset or `false` leaves it disabled, even if the interval is positive or a host is selected |
| `Travel:ReminderSchedulingHost` | Optional `standalone` declaration; unset is compatible with the existing standalone host; `azure-functions` is rejected here | `true` additionally requires the exact value `azure-functions`; unset or `standalone` fails closed at host startup with a configuration error when the interval is positive |

The standalone timer is registered by `Api.AddTravelApi` and calls `ReliabilityService.DispatchDueAsync(null, 100, token)` from a fresh scope, without an HTTP principal or traffic. The process must remain running; process restarts, sleeping hosts and downtime are not scheduling guarantees. The timer checks every configured interval, not at exact wall-clock deadlines, and only due pending reminders are eligible. A scheduler instance serializes ticks; overlapping instances use the existing atomic claim to prevent duplicate handoff. Failed handoff is visible and never automatically re-submitted by the timer; owner retry remains separate. The default delivery implementation is unavailable and never contacts a network.

The Azure Static Web Apps **managed** Functions host is HTTP-only; its process is not a supported unattended timer. Leave `Travel:UnattendedRemindersEnabled` unset or `false` there even if an interval is positive. Do not set `true` and `azure-functions` on that managed host. The adapter starts its nested timer only if an explicitly selected, owner-approved, supported always-on host runs this adapter; the selection is configuration metadata, not automatic host detection or proof that a managed host supports scheduling. The nested scheduler itself also stays disabled unless both the Functions host and enablement are explicit; direct scheduler resolution does not bypass the gate. The adapter drains an in-flight scheduler tick when it is stopped or asynchronously disposed, before disposing its nested application. The managed deployment remains unchanged, and no supported external scheduler or host is selected here. Never point site traffic or the owner-only HTTP dispatch endpoint at this responsibility.

In Azure app settings use `Travel__ReminderSchedulingSeconds`, `Travel__UnattendedRemindersEnabled` and `Travel__ReminderSchedulingHost` (double underscores). For standalone configuration the equivalent environment variables are `Travel__...`; `0` is the local kill switch. Do not set host selection or enablement in a shared template as an implicit opt-in. Before enabling anywhere, the owner must explicitly approve the supported host and operating model (including uptime and restart behavior), confirm $0-only cost boundaries for scheduling/data/telemetry and select privacy/recipient boundaries separately from transport. The exact unapproved choices are in [Owner decision](#owner-decision). No paid resource or real notification transport setup is authorized here.

## Reproducible fixture and evidence

From the repository root with the .NET 10 SDK:

```powershell
dotnet test .\tests\Travel.Api.Tests\Travel.Api.Tests.csproj --filter "FullyQualifiedName~ReminderSchedulerTests"
dotnet test .\src\Travel.Azure\Tests\Travel.Azure.Tests.csproj --filter "FullyQualifiedName~TravelReminderSchedulerTests"
```

These use only synthetic data and in-memory persistence or test gateways; no Azure account, endpoint, real notification, external scheduler or secret is required. The standalone fixture runs a manual timer with a fixed UTC clock and three synthetic reminders across two trips: one tick before, exactly at, and one tick after the deadline. It stops/restarts the scheduler and verifies that accepted reminders are not handed off again, the final reminder becomes eligible at the exact boundary, each attempt is recorded once, and each captured key is exactly `travel-reminder:{id}`. The managed adapter fixture tests default/explicit disablement, a selected host without enablement, interval zero, enablement without host selection, explicit selection plus enablement without an HTTP request, and disposal while a scheduled query is in flight. The HTTP health check remains independent of scheduling.

`Scheduler_logs_only_safe_outcomes_and_continues_after_unexpected_failures` verifies `reminder.dispatch` logging with only `operation`/`outcome` and no exception or private sentinel. The existing `travel.reminder.count` OTel counter uses allowlisted operation/outcome tags; notification contents, trip IDs and exception text are not evidence to collect. For operational evidence retain only a sanitized result (for example host-selection state, enabled/disabled, interval, scheduler/claim outcome and coarse timing), with no real trip/reminder identifiers or notification bodies. These fixtures prove local behavior only, not managed-host uptime, a real transport, delivery or live verification.

## Owner decision

[#68](https://github.com/Jamula/Travel/issues/68) stays open until the owner records the decision below. This section does not approve an option, provision a resource, enable a deployed host, or claim live scheduling. No paid scheduler is authorized. Scheduling ownership stays in Travel; do not move it to another project. [#69](https://github.com/Jamula/Travel/issues/69) owns live delivery verification and is not decided here.

### Eligible $0 options

These are the only options that stay inside Travel, add no paid Azure resource, and do not depend on managed-site traffic. Neither is selected.

| Option | What it is | Cost and traffic | Already wired | Required before use |
| --- | --- | --- | --- | --- |
| A. Remain disabled | Leave unattended scheduling off. On standalone, unset enablement starts the default 30-second timer, so set `Travel:UnattendedRemindersEnabled=false` or `Travel:ReminderSchedulingSeconds=0`. On the managed adapter, leave enablement unset or `false`. Owner-only `POST /api/v1/trips/{tripId}/reminders/dispatch` remains for manual dispatch. | $0. No new resource and no site-traffic dependency. | Yes. The managed adapter does not start its timer unless enablement and `azure-functions` are both explicit, and that managed host is not an approved scheduler. | Managed Azure already stays disabled when unset; that is the current production posture. A standalone deployment stays off only after `false` or `0` is set. Choosing A does not complete unattended scheduling; #68 stays open until an unattended option is approved. |
| B. Standalone in-process timer | `ReminderScheduler`, registered by `Api.AddTravelApi`, calls `ReliabilityService.DispatchDueAsync(null, 100, token)` from a fresh scope with no HTTP principal. | $0 only on hardware the owner already operates. No new Azure SKU, VM, or paid host. It does not call the managed site or the owner-only HTTP dispatch endpoint. | Yes. This is the existing reminder boundary. Due reminders are claimed atomically; the idempotency key remains `travel-reminder:{id}`. | The owner must name the already-operated host, who runs it, and the uptime/restart model. Then set `Travel:UnattendedRemindersEnabled=true`, `Travel:ReminderSchedulingHost=standalone`, and `Travel:ReminderSchedulingSeconds` from 1 to 3600 only in that host's protected configuration. |

Option B is not a scheduling guarantee. The process must stay running. Sleep, restart, and downtime skip ticks. The timer checks on the configured interval, not at the exact deadline; a reminder is eligible at its deadline, not before. One instance serializes ticks. Overlapping instances rely on the existing atomic claim, so an accepted reminder is not handed off again. Failed handoff stays visible and is not automatically resubmitted; owner retry remains separate. The default delivery implementation returns unavailable and does not contact a network. Unset enablement on standalone still preserves the local default timer. That local default is not an approved production host. `0` or `false` disables the timer.

### Not eligible

Do not select any of these for #68:

- The Azure Static Web Apps managed Functions host. It is HTTP-only. Leave `Travel:UnattendedRemindersEnabled` unset or `false` there, even if the interval is positive. Do not set `true` together with `azure-functions` on that host. Adapter host selection is configuration metadata, not proof that the managed host can schedule, and no separate Functions resource is in the $0 template.
- Any design that wakes scheduling through managed-site traffic or the owner-only HTTP dispatch endpoint.
- A new or paid Azure scheduler, including Logic Apps, Dedicated or Premium Functions, always-on App Service, Container Apps, Automation, Key Vault, or another billable SKU. A Consumption or Flex grant is not a $0 resource and is not approved.
- Another Jamula project, or Cloudflare, as the scheduler owner. Travel owns scheduling, claims, attempts, and idempotency.

### Exact decision required

The owner must record all of the following before any deployed host is enabled. This document does not record that decision.

1. Choose A or B. Any other host is out of scope until it is shown to be $0, Travel-owned, and independent of managed-site traffic. A is not met by leaving standalone settings unset: set `Travel:UnattendedRemindersEnabled=false` or `Travel:ReminderSchedulingSeconds=0` on every standalone deployment that must stay off.
2. If B, name the already-operated host and operating model: who runs it, expected uptime, and what happens on sleep or restart. Confirm that no new paid Azure resource is provisioned for scheduling, data, or telemetry.
3. If B, confirm the privacy boundary separately from transport: the process may read due reminder records from Travel's store; logs and telemetry stay limited to allowlisted operation, outcome, and coarse timing; no real trip or notification content is collected. Recipient and transport approval remain with #69. The default delivery adapter stays unavailable.
4. Do not put enablement or host selection in a shared template. Apply them only in the approved host's protected configuration after the decision is recorded.

Until that decision is recorded, do not set `Travel:UnattendedRemindersEnabled=true` on a deployed host. Choosing A on standalone additionally requires `Travel:UnattendedRemindersEnabled=false` or `Travel:ReminderSchedulingSeconds=0`; leaving those unset does not disable the standalone timer.
