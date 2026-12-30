# M07 unattended reminder scheduling

Travel owns scheduling, due claims, attempts and idempotency; this is not notification transport or a live delivery claim. [#68](https://github.com/Jamula/Travel/issues/68) requires an owner-approved, supported scheduling host and explicit cost/privacy selection before unattended use. No external scheduler, Azure resource or transport is provisioned or approved by this change. The owner has not selected a live host or approved a paid resource. Do not enable a real transport or use real trip/notification data in a fixture.

## Host and configuration gates

| Setting | Standalone `Travel.Api` | Azure Functions adapter |
| --- | --- | --- |
| `Travel:ReminderSchedulingSeconds` | Defaults to `30`; `0` disables; `1`–`3600` seconds supported | Same range and `0` behavior, even if enablement is set without host selection; a positive interval alone never enables it |
| `Travel:UnattendedRemindersEnabled` | Unset preserves the default timer; `false` disables it; `true` explicitly enables it | Unset or `false` leaves it disabled, even if the interval is positive or a host is selected |
| `Travel:ReminderSchedulingHost` | Optional `standalone` declaration; unset is compatible with the existing standalone host; `azure-functions` is rejected here | `true` additionally requires the exact value `azure-functions`; unset or `standalone` fails closed at host startup with a configuration error when the interval is positive |

The standalone timer is registered by `Api.AddTravelApi` and calls `ReliabilityService.DispatchDueAsync(null, 100, token)` from a fresh scope, without an HTTP principal or traffic. The process must remain running; process restarts, sleeping hosts and downtime are not scheduling guarantees. The timer checks every configured interval, not at exact wall-clock deadlines, and only due pending reminders are eligible. A scheduler instance serializes ticks; overlapping instances use the existing atomic claim to prevent duplicate handoff. Failed handoff is visible and never automatically re-submitted by the timer; owner retry remains separate. The default delivery implementation is unavailable and never contacts a network.

The Azure Static Web Apps **managed** Functions host is HTTP-only; its process is not a supported unattended timer. Leave `Travel:UnattendedRemindersEnabled` unset or `false` there even if an interval is positive. Do not set `true` and `azure-functions` on that managed host. The adapter starts its nested timer only if an explicitly selected, owner-approved, supported always-on host runs this adapter; the selection is configuration metadata, not automatic host detection or proof that a managed host supports scheduling. The nested scheduler itself also stays disabled unless both the Functions host and enablement are explicit; direct scheduler resolution does not bypass the gate. The adapter drains an in-flight scheduler tick when it is stopped or asynchronously disposed, before disposing its nested application. The managed deployment remains unchanged, and no supported external scheduler or host is selected here. Never point site traffic or the owner-only HTTP dispatch endpoint at this responsibility.

In Azure app settings use `Travel__ReminderSchedulingSeconds`, `Travel__UnattendedRemindersEnabled` and `Travel__ReminderSchedulingHost` (double underscores). For standalone configuration the equivalent environment variables are `Travel__...`; `0` is the local kill switch. Do not set host selection or enablement in a shared template as an implicit opt-in. Before enabling anywhere, the owner must explicitly approve the supported host and operating model (including uptime and restart behavior), confirm $0-only cost boundaries for scheduling/data/telemetry and select privacy/recipient boundaries separately from transport. No paid resource or real notification transport setup is authorized here.

## Reproducible fixture and evidence

From the repository root with the .NET 10 SDK:

```powershell
dotnet test .\tests\Travel.Api.Tests\Travel.Api.Tests.csproj --filter "FullyQualifiedName~ReminderSchedulerTests"
dotnet test .\src\Travel.Azure\Tests\Travel.Azure.Tests.csproj --filter "FullyQualifiedName~TravelReminderSchedulerTests"
```

These use only synthetic data and in-memory persistence or test gateways; no Azure account, endpoint, real notification, external scheduler or secret is required. The standalone fixture runs a manual timer with a fixed UTC clock and three synthetic reminders across two trips: one tick before, exactly at, and one tick after the deadline. It stops/restarts the scheduler and verifies that accepted reminders are not handed off again, the final reminder becomes eligible at the exact boundary, each attempt is recorded once, and each captured key is exactly `travel-reminder:{id}`. The managed adapter fixture tests default/explicit disablement, a selected host without enablement, interval zero, enablement without host selection, explicit selection plus enablement without an HTTP request, and disposal while a scheduled query is in flight. The HTTP health check remains independent of scheduling.

`Scheduler_logs_only_safe_outcomes_and_continues_after_unexpected_failures` verifies `reminder.dispatch` logging with only `operation`/`outcome` and no exception or private sentinel. The existing `travel.reminder.count` OTel counter uses allowlisted operation/outcome tags; notification contents, trip IDs and exception text are not evidence to collect. For operational evidence retain only a sanitized result (for example host-selection state, enabled/disabled, interval, scheduler/claim outcome and coarse timing), with no real trip/reminder identifiers or notification bodies. These fixtures prove local behavior only, not managed-host uptime, a real transport, delivery or live verification.
