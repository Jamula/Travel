# Jamula Travel

**Plan together. Travel smarter. Remember everything.**

An AI-first, cloud-native travel management platform for planning, organizing, and coordinating trips. Travel unifies itineraries, reservations, flights, hotels, transportation, travel documents, loyalty rewards, credit card benefits, and trip collaboration through a secure PWA and MCP integrations.

> **Project status:** M01-M05 have local implementations; M06 is closed/manual-only. M07 and M08 have merged foundations for reminders/archive and import/preview/commit. Azure public routing and `travel.jamula.net` are live; authenticated release, real Singapore import, physical-device and provider verification, and live notification delivery remain separate gates.

## Current status and remaining work

Use [GitHub milestones](https://github.com/Jamula/Travel/milestones) for the roadmap and [open GitHub issues](https://github.com/Jamula/Travel/issues?q=is%3Aissue+is%3Aopen) for actionable work. The generated [GitHub status table](#project-gantt-and-github-status) links each milestone and its open issues and refreshes on GitHub events. The manual roadmap snapshot in the table below was last broadly updated **2026-12-26**. The Azure production row in that same snapshot was rechecked **2026-12-31** and records public liveness only; it is not authenticated readiness. No secrets, real bookings or private trip data belong in this README or GitHub.

**Operational dashboard:** [Open the latest M01 monitoring report](https://github.com/Jamula/Travel/actions/workflows/monitoring.yml) and select a scheduled or manually dispatched `main` run. Sign in to view the `monitor` job summary on the run's **Summary** page or download the report from **Artifacts**. It publishes exact revisions, the last successful check, failures and separate owner gates without paid Azure services. See the [report and access guide](docs/m01-monitoring.md) for refresh, retention and evidence boundaries.

| Gate | Current evidence | Tracking |
| --- | --- | --- |
| Azure production | Public liveness rechecked 2026-12-31: `/` returned `200`; `/build.json` and `/api/live` returned `200` with revision `275a4771be7090a15e3197a259f75a725b49d1244b415c9db1bacfb8974dc196`; anonymous auth and MCP returned `401`. [Monitoring run 52915431389](https://github.com/Jamula/Travel/actions/runs/52915431389) records public liveness as observed, authenticated readiness as owner-blocked, and Azure OTel and recovery as not-verified. No production known-good artifact was found in the retrievable Actions history. The Actions API returned HTTP 404 for previously cited rollout runs 51164787361 and 51196150156, so those links are not currently retrievable evidence and do not prove an earlier artifact never existed. This is not authenticated Cosmos, MCP, OTel or recovery acceptance. | [M01](https://github.com/Jamula/Travel/milestone/1), [routing and release](https://github.com/Jamula/Travel/issues/15), [Cosmos/OTel/recovery](https://github.com/Jamula/Travel/issues/16) |
| Public DNS | `travel.jamula.net` is configured in Microsoft 365 DNS; Azure reports `Ready` and HTTPS returns `200`. The routing and DNS issues remain open in GitHub pending closure/acceptance; verified public routes are not proof of authenticated application readiness. | [M01](https://github.com/Jamula/Travel/milestone/1), [DNS](https://github.com/Jamula/Travel/issues/17) |
| Autonomous Software Factory (ASF) | Owner clarified ASF means [Jamula/SoftwareFactory](https://github.com/Jamula/SoftwareFactory). Its onboarding issue is still open; exact-head line/branch coverage and failure evidence are separately open. Travel's active ruleset requires 98% coverage with zero drop; that does not prove a coverage producer exists. ASF does not own Travel data, access, notifications or Azure resources. | [M01](https://github.com/Jamula/Travel/milestone/1), [Travel mirror](https://github.com/Jamula/Travel/issues/18), [onboarding](https://github.com/Jamula/SoftwareFactory/issues/316), [coverage](https://github.com/Jamula/SoftwareFactory/issues/347) |
| Singapore trip | Synthetic `SG-TEST` import exists. Manual readiness and dietary/transfer work merged in [#146](https://github.com/Jamula/Travel/pull/146) and [#140](https://github.com/Jamula/Travel/pull/140); real source inventory, reconciliation and owner-approved import remain unverified. | [M02](https://github.com/Jamula/Travel/milestone/2), [real import](https://github.com/Jamula/Travel/issues/20), [manual planning](https://github.com/Jamula/Travel/issues/12) |
| ChatGPT over MCP | Local MCP supports trip-scoped bearer tokens; provider-neutral OAuth discovery merged in [PR #28](https://github.com/Jamula/Travel/pull/28), after the deployed revision `275a477`. No real ChatGPT connection is verified; production currently exposes anonymous MCP `401`, not an authenticated ChatGPT session. | [M05](https://github.com/Jamula/Travel/milestone/5), [ChatGPT connection](https://github.com/Jamula/Travel/issues/24) |
| OIDC sign-in | Multi-provider OIDC linking and invite/session role preservation merged in [PR #34](https://github.com/Jamula/Travel/pull/34); Microsoft/Hotmail, Google/Gmail and Meta are not registered or live-verified. Live multi-provider evidence requires at least two owner-approved providers and is separate from MCP bearer authentication. | [M04](https://github.com/Jamula/Travel/milestone/4), [OIDC tracker](https://github.com/Jamula/Travel/issues/21), [live verification](https://github.com/Jamula/Travel/issues/61) |
| Other live gates | M03 production persistence, M04 physical-device E2E, M07 unattended scheduling and notification delivery remain open. M06 is closed/manual-only; future live provider access is a separate owner decision. M08 import/preview/commit foundations exist, but real source import and live TripIt access are separate gates. | [M03](https://github.com/Jamula/Travel/milestone/3), [M04](https://github.com/Jamula/Travel/milestone/4), [M06](https://github.com/Jamula/Travel/milestone/6), [M07](https://github.com/Jamula/Travel/milestone/7), [M08](https://github.com/Jamula/Travel/milestone/8) |

**Definitions:** *implemented locally* means source and synthetic verification exist, not that the feature is live. An open GitHub issue is not complete; production claims require a linked run/revision and observable public or sanitized evidence. Owner approval is required for real-trip data, external accounts, onboarding activation and paid services.

## Vision

Travel replaces one-off itinerary websites and scattered booking information with one traveler-owned application. Every journey follows a reusable playbook, from initial research and booking to preparation, travel, and archiving. Authorized trip members and AI assistants collaborate on the same trip information without creating a new website or repository for every vacation.

## Product capabilities

| Area | Intended capabilities |
| --- | --- |
| Trip management | Upcoming, active, and archived trips; reusable templates; travelers, preferences, budgets, and time zones |
| Itineraries | Daily schedules, maps, opening hours, optional alternatives, conflict checks, and transportation buffers |
| Reservations | Flights, hotels, seats, meals, baggage, check-in, activities, confirmation details, and cancellation deadlines |
| Transportation | Ground transfers, public transit, rideshare, rentals, layovers, terminal transfers, and airport lounge eligibility |
| Food | Dietary preferences, suitable restaurants, local cuisine, reservation guidance, and flexible fallback plans |
| Travel readiness | Entry requirements, visas, arrival cards, travel documents, preparation checklists, reminders, and official source links |
| Travel rewards | Loyalty balances, points, miles, credit card benefits, eligible credits, and spending optimization |
| Trip collaboration | Shared plans, suggestions, trip chat, synchronized updates, and change history |
| AI and MCP | Natural-language trip planning, sourced research, and authorized data retrieval and itinerary updates |
| Mobile | Installable PWA for iPhone, Android, and desktop, with thoughtfully designed low-connectivity behavior |
| Trip archive | Completed itineraries, expense summaries, memories, and lessons for future planning |

## Reusable trip playbook

1. Create a trip and identify travelers, dates, destination, budget, and preferences.
2. Gather bookings and reconcile their current status against source confirmations.
3. Confirm documentation, entry requirements, transport, and important deadlines.
4. Develop a practical, time-zone-aware itinerary with optional alternatives, travel buffers, and dietary requirements.
5. Share the plan securely with travelers; accept suggestions and coordinate changes.
6. Monitor relevant updates and highlight uncertainties before and during travel.
7. Archive the trip and carry reusable preferences and lessons forward.

<a id="proposed-architecture"></a>

## Architecture overview

```mermaid
flowchart LR
    Traveler["Traveler browser / installable Blazor PWA"] --> Host["Azure Static Web Apps Free<br/>production and separate preview"]
    Assistant["ChatGPT / MCP client"] --> Host
    Host --> API[".NET 10 ASP.NET Core API<br/>managed Azure Functions adapter"]
    API --> Auth["Travel auth<br/>invites, sessions, trip roles"]
    API --> Domain["Trip domain<br/>itinerary, reservations, documents, collaboration"]
    API --> Cosmos["Travel-owned Cosmos DB<br/>separate preview/production data"]
    API -.-> OTel["OpenTelemetry<br/>logs, metrics, traces"]
    API -.-> Providers["Optional adapters<br/>OIDC, TripIt, email/calendar"]
    API -.-> Feedback["GitHub Issues<br/>public feedback only"]
    CI["GitHub Actions / release gates"] -.-> Host
```

The PWA and MCP share the same API and trip authorization; an MCP scope cannot elevate a viewer or bypass trip membership. Production and preview use separate apps, Cosmos containers and certificate-based identities. Private document data stays in Travel-owned storage, not public object storage. Local Aspire runs the same PWA/API with a Cosmos emulator; it is not a production dependency.

See [detailed architecture](docs/architecture.md) for the logical, Azure and local Aspire topologies.

| Layer | Approach |
| --- | --- |
| Client | Responsive, accessible Progressive Web Application implemented in Blazor WebAssembly |
| Backend | Azure Static Web Apps Free hosts the managed .NET 10 isolated Functions adapter and ASP.NET Core API; public auth and MCP routing are deployed, while authenticated Cosmos, OTel and recovery remain separate gates. |
| Data | Azure Cosmos DB for NoSQL is the default for Azure and local Aspire. The legacy D1/R2 Worker gateway is opt-in only; Cloudflare is not required for hosting or data. |
| Identity | Traveler access without requiring ChatGPT accounts, with secure, revocable sessions and individual permissions where appropriate |
| Collaboration | Shared persisted trip plans and messages, with audit history and real-time updates when needed |
| AI | Authenticated MCP tools with narrowly scoped read/write operations and explicit authorization for consequential actions |
| Delivery | Travel-owned GitHub Actions and release workflows |
| Observability | OpenTelemetry (OTel) logs, metrics and distributed traces; health checks and privacy-conscious monitoring; OTLP destination pending approval |

Keep the architecture portable, economical, and maintainable. Start with free-tier infrastructure where practical; validate service limits and deployment requirements before expanding.

See [Azure hosting](docs/azure-hosting.md) for what is buildable now and what must be in place before publishing Travel.

### URLs

- `travel.jamula.net` — Travel dashboard.
- `travel.jamula.net/<trip-slug>` — individual trip.
- Optional trip shortlinks are outside the Travel application and are not a deployment dependency.

`travel.jamula.net` is live: Azure reports `Ready` and HTTPS returns `200`. Authenticated application readiness is separate; see the [tracking issue](https://github.com/Jamula/Travel/issues/17).

## Project boundaries

Travel is standalone. It owns its application, trip data, access model, notifications, Azure resources and release workflows. No other Jamula project is required to deploy or operate it. External providers are optional adapters; they do not own Travel data or delivery policy.

### Trip planning deferred from Andreja

[Issue #2](https://github.com/Jamula/Travel/issues/2) is the open ownership tracker for trip planning deferred from Jamula/Andreja on 2026-12-21. Travel owns itineraries, reservations, travel documents, family-trip collaboration, loyalty/miles/points and itinerary rewards, and the first-trip migration. Andreja retains tasks and links only. This handoff does not amend Andreja's ratified plan, decide Andreja sharing or D1, or authorize copying Andreja content into Travel. The original [Andreja #335](https://github.com/Jamula/Andreja/issues/335) is closed there as not planned; it is not evidence that Travel's work is complete.

| Travel tracker | Current GitHub state | Boundary |
| --- | --- | --- |
| [#12: Manual trip planning and travel readiness](https://github.com/Jamula/Travel/issues/12) | Open; M02 | Itinerary, reservations, documents, reminders and export/delete needs as applicable; distinguish confirmed bookings from suggestions. The [Andreja #346](https://github.com/Jamula/Andreja/issues/346) handoff is travel-only; non-travel work remains in Andreja. |
| [#13: Group trips with consent and revocable access](https://github.com/Jamula/Travel/issues/13) | Open; M04 | Explicit consent, trip-scoped access, revocation, recovery, deletion/purge and isolation; validate with synthetic data before any separately authorized participant or live-data work. |
| [#14: Travel loyalty, miles, points and provider access](https://github.com/Jamula/Travel/issues/14) | Closed; M06 manual-only | The owner explicitly accepted manual-only completion; [PR #31](https://github.com/Jamula/Travel/pull/31) is not live provider qualification. Live provider credentials/scopes, external revocation and spending remain outside that approval. The original [Andreja #362](https://github.com/Jamula/Andreja/issues/362) and [#363](https://github.com/Jamula/Andreja/issues/363) scopes exclude unrelated Andreja rewards/benefits. |

The related [Singapore real-trip tracker #20](https://github.com/Jamula/Travel/issues/20) also points to #2. Its owner gates remain open: [#55](https://github.com/Jamula/Travel/issues/55) supplies and approves the protected source inventory; [#39](https://github.com/Jamula/Travel/issues/39) reconciles it and obtains approval for conflicts or exclusions; [#72](https://github.com/Jamula/Travel/issues/72) performs the separately authorized protected import and verifies repeatability and rollback. [#50](https://github.com/Jamula/Travel/issues/50) is a separate GitHub blocker for #72; release-account evidence is not authorization to import real data. See the [inventory and approval checklist](docs/m02-singapore-inventory.md) and [reconciliation and handoff procedure](docs/m02-singapore-reconciliation.md).

Use synthetic fixtures until real data is separately authorized. No real sources, bookings, passenger information, documents or recovery material belong in Git, logs, PRs or chat; no bookings, payments, provider access or consequential actions are authorized by this tracker. The owner, `@cyrusjamula`, must provide/approve sources outside Git and separately authorize protected transfer/import and any live participant/provider work. An open tracker or a merged child PR does not establish owner approval, live verification or milestone completion.

## Privacy, security, and data ownership

- Never store real trip records, booking references, passenger information, passport details, access tokens, or private trip messages in Git.
- Keep production data and secrets in protected runtime storage. Use synthetic, redacted test fixtures.
- Enforce authorization on every protected request, data operation, and MCP tool.
- Protect sensitive pages and documents from anonymous access; use secure, revocable sessions and least-privilege permissions.
- Distinguish confirmed bookings from optional activities, suggested plans, and unverified research. Track sources and freshness.
- Require explicit approval for bookings, seat changes, payments, or other consequential actions; do not silently make external changes.
- Avoid logging sensitive information. Support auditable changes, data export, and recovery.

## Engineering principles

- AI-first, API-first, cloud-native, and MCP-enabled.
- User-owned code and portable data; avoid unnecessary proprietary coupling.
- Mobile-first, accessible, simple user experience.
- Configuration-driven planning; no new deployment for each trip.
- Small, testable components and documented interfaces.
- Secure-by-default behavior, automated quality gates, and reliable releases.
- Low operational overhead; prefer free-tier services and explicit cost controls.
- Track roadmap and implementation work in GitHub issues and milestones.

<a id="initial-roadmap"></a>

## Project roadmap

| Milestone | Goal |
| --- | --- |
| M01 | Bootstrap repository, development environment, deployment, and secure traveler access: onboarding, sessions, recovery, roles and permissions |
| M02 | Migrate first trip and reconcile existing itinerary and collaboration data; authorize owner-only import and member document access |
| M03 | Multi-trip dashboard, reusable templates, trip lifecycle, and per-trip membership/role management |
| M04 | Mobile PWA and trip collaboration |
| M05 | Authenticated Travel MCP server and assistant integration |
| M06 | Email, calendar, travel, loyalty, and credit-card integrations; closed/manual-only, with live provider access separately out of scope |
| M07 | Proactive reminders, source freshness, reliability, and archive experience |
| M08 | Import existing trips from TripIt calendar/API or owner-provided booking PDFs; preserve provenance and require owner review |

### Current project plan

| Order | Work | Completion gate |
| --- | --- | --- |
| 1 | **M01: secure release** — public routing/DNS are verified; finish protected release credentials, authenticated preview/production Cosmos and MCP, recovery and ASF/OTel evidence. | [#49](https://github.com/Jamula/Travel/issues/49) owner setup → [#50](https://github.com/Jamula/Travel/issues/50) protected synthetic release accounts → [#43](https://github.com/Jamula/Travel/issues/43) authenticated release → [#51](https://github.com/Jamula/Travel/issues/51) recovery. |
| 2 | **M02/M03: traveler value** — manual readiness is merged; continue reservation/itinerary edits and multi-trip verification. | M02 real Singapore import needs owner source inventory, reconciliation and explicit approval. M03 needs protected live isolation, membership and lifecycle evidence. |
| 2 | **M04/M05: access and assistants** — PWA and MCP foundations exist; continue OIDC/device evidence and ChatGPT verification in parallel. | M04 requires physical device receipts and owner-approved providers; M05 requires a real owner-approved ChatGPT connection and protected verification. |
| 2 | **M07/M08: reliability and import** — scheduling/archive and import/preview/commit foundations are merged; continue live delivery and source/provider gates. | M07 needs owner-approved scheduling/transport policy. M08 needs sanitized owner data for live compatibility; live TripIt access is separate from fixture-tested import. |
| 3 | **Milestone closure** — reconcile each issue's exit criteria and evidence. | A merged PR is not a closed issue or a live milestone; owner gates and protected evidence remain explicit. M06 is already closed/manual-only. |

No milestone has a GitHub due date. The chart below shows dependency order, not a delivery commitment; bars and dates are illustrative. M02-M08 can overlap where their work is local or independently testable, but live gates must not bypass M01 protected access or owner approval. Only $0 resources are allowed; paid or metered options must not be silently enabled.

Cross-cutting CI work: [#172](https://github.com/Jamula/Travel/issues/172) tracks the shared reminder-test gateway compile blocker; [#175](https://github.com/Jamula/Travel/pull/175) is its separate fix PR. M02's readiness/raw-document baseline expectation fix is tracked separately in [#176](https://github.com/Jamula/Travel/pull/176).

## Project Gantt and GitHub status

The chart shows dependency order, not a delivery commitment. GitHub milestones M01–M08 are real; their links and open issue links are generated below. The roadmap updater recognizes milestone titles, issue titles and labels. An explicitly closed GitHub milestone is authoritative; without a linked milestone, an item is marked closed only when all mapped issues are closed. M06 is closed/manual-only; live provider access is not part of that milestone. The table uses issue numbers, not private issue titles or data.

<!-- roadmap:status:start -->
Last GitHub refresh: **2027-01-01 16:51 UTC**. 2 issue(s) are not mapped to M01-M08: [#219](https://github.com/Jamula/Travel/issues/219), [#220](https://github.com/Jamula/Travel/issues/220).

| Milestone | GitHub milestone | Issues closed | Open issues | Status | Last closure (UTC) |
| --- | --- | --- | --- | --- | --- |
| M01 | [#1](https://github.com/Jamula/Travel/milestone/1) (open) | 5/18 | [#15](https://github.com/Jamula/Travel/issues/15), [#17](https://github.com/Jamula/Travel/issues/17), [#18](https://github.com/Jamula/Travel/issues/18), [#43](https://github.com/Jamula/Travel/issues/43), [#45](https://github.com/Jamula/Travel/issues/45), [#49](https://github.com/Jamula/Travel/issues/49), [#50](https://github.com/Jamula/Travel/issues/50), [#51](https://github.com/Jamula/Travel/issues/51), [#52](https://github.com/Jamula/Travel/issues/52), [#53](https://github.com/Jamula/Travel/issues/53), [#70](https://github.com/Jamula/Travel/issues/70), [#109](https://github.com/Jamula/Travel/issues/109), [#110](https://github.com/Jamula/Travel/issues/110) | In progress (GitHub); Azure release, DNS, ASF onboarding and recovery gates | 2026-12-31 |
| M02 | [#2](https://github.com/Jamula/Travel/milestone/2) (open) | 3/11 | [#2](https://github.com/Jamula/Travel/issues/2), [#12](https://github.com/Jamula/Travel/issues/12), [#20](https://github.com/Jamula/Travel/issues/20), [#39](https://github.com/Jamula/Travel/issues/39), [#41](https://github.com/Jamula/Travel/issues/41), [#54](https://github.com/Jamula/Travel/issues/54), [#55](https://github.com/Jamula/Travel/issues/55), [#72](https://github.com/Jamula/Travel/issues/72) | In progress (GitHub); Synthetic import and manual readiness; real Singapore import gate | 2027-01-01 |
| M03 | [#3](https://github.com/Jamula/Travel/milestone/3) (open) | 1/7 | [#19](https://github.com/Jamula/Travel/issues/19), [#56](https://github.com/Jamula/Travel/issues/56), [#57](https://github.com/Jamula/Travel/issues/57), [#73](https://github.com/Jamula/Travel/issues/73), [#74](https://github.com/Jamula/Travel/issues/74), [#75](https://github.com/Jamula/Travel/issues/75) | In progress (GitHub); Local implementation; production verification gate | 2026-12-23 |
| M04 | [#4](https://github.com/Jamula/Travel/milestone/4) (open) | 2/13 | [#13](https://github.com/Jamula/Travel/issues/13), [#21](https://github.com/Jamula/Travel/issues/21), [#22](https://github.com/Jamula/Travel/issues/22), [#58](https://github.com/Jamula/Travel/issues/58), [#59](https://github.com/Jamula/Travel/issues/59), [#60](https://github.com/Jamula/Travel/issues/60), [#61](https://github.com/Jamula/Travel/issues/61), [#62](https://github.com/Jamula/Travel/issues/62), [#63](https://github.com/Jamula/Travel/issues/63), [#65](https://github.com/Jamula/Travel/issues/65), [#258](https://github.com/Jamula/Travel/issues/258) | In progress (GitHub); Local implementation; OIDC and device E2E gates | 2026-12-31 |
| M05 | [#5](https://github.com/Jamula/Travel/milestone/5) (open) | 1/7 | [#24](https://github.com/Jamula/Travel/issues/24), [#67](https://github.com/Jamula/Travel/issues/67), [#76](https://github.com/Jamula/Travel/issues/76), [#77](https://github.com/Jamula/Travel/issues/77), [#92](https://github.com/Jamula/Travel/issues/92), [#93](https://github.com/Jamula/Travel/issues/93) | In progress (GitHub); Local MCP; ChatGPT integration gate | 2026-12-31 |
| M06 | [#6](https://github.com/Jamula/Travel/milestone/6) (closed) | 1/1 | — | Closed | 2026-12-22 |
| M07 | [#7](https://github.com/Jamula/Travel/milestone/7) (open) | 3/8 | [#23](https://github.com/Jamula/Travel/issues/23), [#69](https://github.com/Jamula/Travel/issues/69), [#78](https://github.com/Jamula/Travel/issues/78), [#79](https://github.com/Jamula/Travel/issues/79), [#94](https://github.com/Jamula/Travel/issues/94) | In progress (GitHub); Scheduling/archive foundations; live delivery gate | 2026-12-31 |
| M08 | [#8](https://github.com/Jamula/Travel/milestone/8) (open) | 4/14 | [#80](https://github.com/Jamula/Travel/issues/80), [#82](https://github.com/Jamula/Travel/issues/82), [#83](https://github.com/Jamula/Travel/issues/83), [#84](https://github.com/Jamula/Travel/issues/84), [#86](https://github.com/Jamula/Travel/issues/86), [#88](https://github.com/Jamula/Travel/issues/88), [#89](https://github.com/Jamula/Travel/issues/89), [#99](https://github.com/Jamula/Travel/issues/99), [#111](https://github.com/Jamula/Travel/issues/111), [#197](https://github.com/Jamula/Travel/issues/197) | In progress (GitHub); Local import/preview/commit foundations; live source/provider gates | 2027-01-01 |
<!-- roadmap:status:end -->

<!-- roadmap:gantt:start -->
```mermaid
gantt
    title Travel: dependency order (dates and bar lengths are illustrative)
    dateFormat YYYY-MM-DD
    axisFormat %d %b
    section Verified and closed
    Public routing and DNS verified :done, dns, 2026-12-22, 1d
    M06 manual-only rewards :done, m06, 2026-12-22, 1d
    section M01 - Foundation
    M01 protected release credentials and recovery :crit, active, m01, 2026-12-26, 2d
    M01 ASF, coverage and OTel evidence :active, ops, 2026-12-26, 3d
    section Parallel milestone work
    M02 manual readiness and Singapore import :active, m02, 2026-12-26, 2d
    M03 live multi-trip and membership :active, m03, after m01, 2d
    M04 PWA, devices and OIDC :active, m04, 2026-12-26, 3d
    M05 MCP and ChatGPT :active, m05, 2026-12-26, 3d
    M07 scheduling, freshness and archive :active, m07, 2026-12-26, 3d
    M08 calendar, PDF and owner review :active, m08, 2026-12-26, 3d
    section External gates
    Singapore owner approval and protected import :milestone, sg, after m01 m02 ops, 0d
    Live providers, devices and ChatGPT :milestone, live, after m01 m04 m05, 0d
    Reminder delivery and live TripIt :milestone, notify, after m01 m07 m08, 0d
    End-to-end live acceptance :crit, qa, after m01 m03 sg live notify, 1d
```
<!-- roadmap:gantt:end -->

The [roadmap workflow](.github/workflows/roadmap.yml) refreshes this README and the design document on issue/milestone changes and can be run manually. It must be present on the default branch to receive repository events; it opens or updates a protected pull request for generated status only, never issue titles or private trip data. It enables automatic squash merge only after repository policy allows it. The manual snapshot above is dated separately; do not treat a passing test or a merged PR as proof of a live feature.

## Planning documents

- [Architecture](docs/architecture.md)
- [Design and milestone requirements](docs/design.md)
- [Test cases and release gates](docs/test-cases.md)
- [Checkpoint skill](.github/skills/checkpoint/SKILL.md) for progress review, GitHub tracking, CI triage, and retrospectives.
- [Impeccable design skill](.github/skills/impeccable/README.md) for UI refinement, accessibility, and responsive design.
- [Traveler setup and trip guide](docs/traveler-setup.md) and [MCP connection guide](docs/mcp-setup.md).
- [M02 manual planning and readiness](docs/traveler-setup.md#manual-trip-planning-and-readiness): itinerary, reservations, protected documents and dietary/transfer evidence.
- [Azure hosting and release](docs/azure-hosting.md), [M01 global-owner verification before bootstrap](docs/m01-owner-bootstrap.md), and [legacy Cloudflare deployment](docs/deployment.md).
- [Security triage and remaining release blockers](docs/security-triage.md).
- [M06 integration boundaries](docs/m06-integrations.md), [M07 reliability and archive](docs/m07-reliability.md), and [M07 scheduling owner decision](docs/m07-scheduling.md).
- [M08 TripIt API qualification](docs/m08-tripit-api-qualification.md) and [live verification runbook and evidence template](docs/m08-tripit-live-verification.md).

These planning documents were approved by @cyrusjamula on 2026-12-21. .NET is the owner preference and OpenTelemetry is required. Azure Free is the active deployment target; the original Cloudflare Containers / Workers Paid selection is historical. Invite-based traveler access comes first; external identity follows.

## Development

M01 has a .NET 10 API/auth foundation, a Blazor PWA, a Cosmos data gateway, local tests, and GitHub Actions gates. Azure public routing and DNS are live; authenticated Cosmos, OTel and recovery remain separate gates. M02 includes synthetic Singapore import and merged manual readiness work; M03 includes multi-trip/templates/lifecycle/membership; M04 includes collaboration/offline/identity linking; M05 includes authenticated MCP. M06 provides fixture-tested provider-neutral adapters and owner-approved import-only fallback; M07 includes fixed-clock reminders, source freshness and owner-safe archive/export/restore. M08 has merged import/preview/commit foundations and fixture-tested PDF/TripIt paths, but live source import and TripIt access remain separate gates. Real Singapore data, physical-device E2E, provider credentials, Travel notification delivery, and an OTLP destination are not verified. Use synthetic data only.

```powershell
dotnet restore Travel.sln
dotnet build Travel.sln --no-restore
dotnet test Travel.sln --no-build --no-restore
dotnet publish src/Travel.Web/Travel.Web.csproj -c Release
npm --prefix infra/worker ci
npm --prefix infra/worker test
npm --prefix infra/worker run check
```

For local orchestration, use Aspire (the CLI is optional):

```powershell
dotnet user-secrets set "Parameters:bootstrap-secret" "<generate-at-least-32-random-characters>" --project src/Travel.AppHost
dotnet run --project src/Travel.AppHost
```

Aspire starts the API at `http://localhost:5080`, the PWA at `http://localhost:5173`, and the Cosmos DB emulator. The emulator uses a named local volume so data survives restarts; it does not copy existing legacy SQLite data. The dashboard receives API OpenTelemetry when configured by Aspire. The legacy Worker/D1/R2 gateway is opt-in only and is not required for local or Azure data.

See the [API development guide](src/Travel.Api/README.md) for the invite/bootstrap flow and local configuration. The [public feedback guide](docs/feedback.md) covers the in-app public GitHub issue flow and owner configuration. The Worker dry-run does not deploy; legacy Cloudflare account/D1 IDs, owner bootstrap and an OTLP destination still need owner configuration where applicable. DNS is already configured. Use GitHub issues to track work, keep changes scoped, and require verification before merging.
