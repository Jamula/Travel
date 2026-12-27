# Jamula Travel

**Plan together. Travel smarter. Remember everything.**

An AI-first, cloud-native travel management platform for planning, organizing, and coordinating trips. Travel unifies itineraries, reservations, flights, hotels, transportation, travel documents, loyalty rewards, credit card benefits, and trip collaboration through a secure PWA and MCP integrations.

> **Project status:** M01-M05 are implemented locally; M06 is closed/manual-only and M07 has local foundations. M08 is planned. Azure production routing and `travel.jamula.net` are live; the authenticated release baseline, real Singapore trip, ChatGPT MCP connection, production OIDC and ASF onboarding remain unverified.

## Current status and remaining work

Use [GitHub milestones](https://github.com/Jamula/Travel/milestones) for the roadmap and [open GitHub issues](https://github.com/Jamula/Travel/issues?q=is%3Aissue+is%3Aopen) for actionable work. The generated [GitHub status table](#project-gantt-and-github-status) links each milestone and its open issues and refreshes on GitHub events. The following manual snapshot is dated **2026-12-22**; check linked issues for newer evidence. No secrets, real bookings or private trip data belong in this README or GitHub.

| Gate | Current evidence | Tracking |
| --- | --- | --- |
| Azure production | [PR #27](https://github.com/Jamula/Travel/pull/27) fixed managed Functions routing; [run 51164787361](https://github.com/Jamula/Travel/actions/runs/51164787361) passed preview and production for revision `275a4771be7090a15e3197a259f75a725b49d1244b415c9db1bacfb8974dc196`. Public `/`, `/build.json` and `/api/live` return `200`; anonymous `/api/v1/auth/session` and `/api/mcp` return `401`. This initial rollout does not prove authenticated Cosmos, OTel or recovery, and saved no recovery baseline. | [M01](https://github.com/Jamula/Travel/milestone/1), [routing and release](https://github.com/Jamula/Travel/issues/15), [Cosmos/OTel/recovery](https://github.com/Jamula/Travel/issues/16) |
| Public DNS | `travel.jamula.net` is configured in Microsoft 365 DNS; Azure reports `Ready` and HTTPS returns `200`. The routing and DNS issues remain open in GitHub pending closure/acceptance; verified public routes are not proof of authenticated application readiness. | [M01](https://github.com/Jamula/Travel/milestone/1), [DNS](https://github.com/Jamula/Travel/issues/17) |
| Autonomous Software Factory (ASF) | Owner clarified ASF means [Jamula/SoftwareFactory](https://github.com/Jamula/SoftwareFactory). Its onboarding issue is still open; exact-head line/branch coverage and failure evidence are separately open. Travel's active ruleset requires 98% coverage with zero drop; that does not prove a coverage producer exists. ASF does not own Travel data, access, notifications or Azure resources. | [M01](https://github.com/Jamula/Travel/milestone/1), [Travel mirror](https://github.com/Jamula/Travel/issues/18), [onboarding](https://github.com/Jamula/SoftwareFactory/issues/316), [coverage](https://github.com/Jamula/SoftwareFactory/issues/347) |
| Singapore trip | Synthetic `SG-TEST` import exists. Real source inventory, reconciliation and owner-approved import are not verified. | [M02](https://github.com/Jamula/Travel/milestone/2), [real import](https://github.com/Jamula/Travel/issues/20), [manual planning](https://github.com/Jamula/Travel/issues/12) |
| ChatGPT over MCP | Local MCP supports trip-scoped bearer tokens; provider-neutral OAuth discovery merged in [PR #28](https://github.com/Jamula/Travel/pull/28), after the deployed revision `275a477`. No real ChatGPT connection is verified; production currently exposes anonymous MCP `401`, not an authenticated ChatGPT session. | [M05](https://github.com/Jamula/Travel/milestone/5), [ChatGPT connection](https://github.com/Jamula/Travel/issues/24) |
| OIDC sign-in | Multi-provider OIDC linking and invite/session role preservation merged in [PR #34](https://github.com/Jamula/Travel/pull/34); Microsoft/Hotmail, Google/Gmail and Meta are not registered or live-verified. Live multi-provider evidence requires at least two owner-approved providers and is separate from MCP bearer authentication. | [M04](https://github.com/Jamula/Travel/milestone/4), [OIDC tracker](https://github.com/Jamula/Travel/issues/21), [live verification](https://github.com/Jamula/Travel/issues/61) |
| Other live gates | M03 production persistence, M04 physical-device E2E, M06 live provider credentials/scopes, M07 unattended scheduling and notification delivery remain open. | [M03](https://github.com/Jamula/Travel/milestone/3), [M04](https://github.com/Jamula/Travel/milestone/4), [M06](https://github.com/Jamula/Travel/milestone/6), [M07](https://github.com/Jamula/Travel/milestone/7) |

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

## Proposed architecture

| Layer | Approach |
| --- | --- |
| Client | Responsive, accessible Progressive Web Application; Blazor WebAssembly is the proposed .NET client |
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

## Initial roadmap

| Milestone | Goal |
| --- | --- |
| M01 | Bootstrap repository, development environment, deployment, and secure traveler access: onboarding, sessions, recovery, roles and permissions |
| M02 | Migrate first trip and reconcile existing itinerary and collaboration data; authorize owner-only import and member document access |
| M03 | Multi-trip dashboard, reusable templates, trip lifecycle, and per-trip membership/role management |
| M04 | Mobile PWA and trip collaboration |
| M05 | Authenticated Travel MCP server and assistant integration |
| M06 | Email, calendar, travel, loyalty, and credit-card integrations |
| M07 | Proactive reminders, source freshness, reliability, and archive experience |
| M08 | Import existing trips from TripIt calendar/API or owner-provided booking PDFs; preserve provenance and require owner review |

The immediate priority is a secure, usable traveler experience for the first trip, followed by incremental generalization. Integrations and capabilities are planned until independently implemented and verified.

## Project Gantt and GitHub status

The chart shows planned work, not a delivery commitment. GitHub milestones M01–M08 are now real; their links and open issue links are generated below. The roadmap updater recognizes milestone titles, issue titles and labels. An explicitly closed GitHub milestone is authoritative; without a linked milestone, an item is marked closed only when all mapped issues are closed. M06 is closed/manual-only; live provider access is not part of that milestone. The table uses issue numbers, not private issue titles or data.

<!-- roadmap:status:start -->
Last GitHub refresh: **2026-12-27 23:29 UTC**. 0 issue(s) are not mapped to M01-M08.

| Milestone | GitHub milestone | Issues closed | Open issues | Status | Last closure (UTC) |
| --- | --- | --- | --- | --- | --- |
| M01 | [#1](https://github.com/Jamula/Travel/milestone/1) (open) | 0/18 | [#15](https://github.com/Jamula/Travel/issues/15), [#16](https://github.com/Jamula/Travel/issues/16), [#17](https://github.com/Jamula/Travel/issues/17), [#18](https://github.com/Jamula/Travel/issues/18), [#43](https://github.com/Jamula/Travel/issues/43), [#45](https://github.com/Jamula/Travel/issues/45), [#49](https://github.com/Jamula/Travel/issues/49), [#50](https://github.com/Jamula/Travel/issues/50), [#51](https://github.com/Jamula/Travel/issues/51), [#52](https://github.com/Jamula/Travel/issues/52), [#53](https://github.com/Jamula/Travel/issues/53), [#70](https://github.com/Jamula/Travel/issues/70), [#109](https://github.com/Jamula/Travel/issues/109), [#110](https://github.com/Jamula/Travel/issues/110), [#185](https://github.com/Jamula/Travel/issues/185), [#186](https://github.com/Jamula/Travel/issues/186), [#191](https://github.com/Jamula/Travel/issues/191), [#192](https://github.com/Jamula/Travel/issues/192) | Azure release, DNS, ASF onboarding and recovery gates | — |
| M02 | [#2](https://github.com/Jamula/Travel/milestone/2) (open) | 0/10 | [#2](https://github.com/Jamula/Travel/issues/2), [#12](https://github.com/Jamula/Travel/issues/12), [#20](https://github.com/Jamula/Travel/issues/20), [#39](https://github.com/Jamula/Travel/issues/39), [#41](https://github.com/Jamula/Travel/issues/41), [#54](https://github.com/Jamula/Travel/issues/54), [#55](https://github.com/Jamula/Travel/issues/55), [#71](https://github.com/Jamula/Travel/issues/71), [#72](https://github.com/Jamula/Travel/issues/72), [#90](https://github.com/Jamula/Travel/issues/90) | Synthetic implementation; real Singapore import gate | — |
| M03 | [#3](https://github.com/Jamula/Travel/milestone/3) (open) | 1/7 | [#19](https://github.com/Jamula/Travel/issues/19), [#56](https://github.com/Jamula/Travel/issues/56), [#57](https://github.com/Jamula/Travel/issues/57), [#73](https://github.com/Jamula/Travel/issues/73), [#74](https://github.com/Jamula/Travel/issues/74), [#75](https://github.com/Jamula/Travel/issues/75) | In progress (GitHub); Local implementation; production verification gate | 2026-12-23 |
| M04 | [#4](https://github.com/Jamula/Travel/milestone/4) (open) | 0/12 | [#13](https://github.com/Jamula/Travel/issues/13), [#21](https://github.com/Jamula/Travel/issues/21), [#22](https://github.com/Jamula/Travel/issues/22), [#58](https://github.com/Jamula/Travel/issues/58), [#59](https://github.com/Jamula/Travel/issues/59), [#60](https://github.com/Jamula/Travel/issues/60), [#61](https://github.com/Jamula/Travel/issues/61), [#62](https://github.com/Jamula/Travel/issues/62), [#63](https://github.com/Jamula/Travel/issues/63), [#64](https://github.com/Jamula/Travel/issues/64), [#65](https://github.com/Jamula/Travel/issues/65), [#179](https://github.com/Jamula/Travel/issues/179) | Local implementation; OIDC and device E2E gates | — |
| M05 | [#5](https://github.com/Jamula/Travel/milestone/5) (open) | 0/7 | [#24](https://github.com/Jamula/Travel/issues/24), [#66](https://github.com/Jamula/Travel/issues/66), [#67](https://github.com/Jamula/Travel/issues/67), [#76](https://github.com/Jamula/Travel/issues/76), [#77](https://github.com/Jamula/Travel/issues/77), [#92](https://github.com/Jamula/Travel/issues/92), [#93](https://github.com/Jamula/Travel/issues/93) | Local MCP; ChatGPT integration gate | — |
| M06 | [#6](https://github.com/Jamula/Travel/milestone/6) (closed) | 1/1 | — | Closed | 2026-12-22 |
| M07 | [#7](https://github.com/Jamula/Travel/milestone/7) (open) | 0/8 | [#23](https://github.com/Jamula/Travel/issues/23), [#68](https://github.com/Jamula/Travel/issues/68), [#69](https://github.com/Jamula/Travel/issues/69), [#78](https://github.com/Jamula/Travel/issues/78), [#79](https://github.com/Jamula/Travel/issues/79), [#94](https://github.com/Jamula/Travel/issues/94), [#172](https://github.com/Jamula/Travel/issues/172), [#177](https://github.com/Jamula/Travel/issues/177) | Local foundations; notification delivery gate | — |
| M08 | [#8](https://github.com/Jamula/Travel/milestone/8) (open) | 1/14 | [#80](https://github.com/Jamula/Travel/issues/80), [#81](https://github.com/Jamula/Travel/issues/81), [#82](https://github.com/Jamula/Travel/issues/82), [#83](https://github.com/Jamula/Travel/issues/83), [#84](https://github.com/Jamula/Travel/issues/84), [#85](https://github.com/Jamula/Travel/issues/85), [#86](https://github.com/Jamula/Travel/issues/86), [#88](https://github.com/Jamula/Travel/issues/88), [#89](https://github.com/Jamula/Travel/issues/89), [#95](https://github.com/Jamula/Travel/issues/95), [#99](https://github.com/Jamula/Travel/issues/99), [#111](https://github.com/Jamula/Travel/issues/111), [#197](https://github.com/Jamula/Travel/issues/197) | In progress (GitHub); Planned; calendar/PDF import and optional TripIt API qualification | 2026-12-27 |
<!-- roadmap:status:end -->

<!-- roadmap:gantt:start -->
```mermaid
gantt
    title Travel: autonomous-agent plan (illustrative kickoff)
    dateFormat YYYY-MM-DD
    axisFormat %d %b
    section Foundation
    M01 .NET, invite auth A, OTel and Azure hosting :crit, active, m01, 2026-12-21, 14d
    section Domain
    M02 Singapore synthetic import and auth :active, m02, after m01, 10d
    M03 Multi-trip and membership :active, m03, after m01, 10d
    section Parallel features
    M04 PWA, collaboration and OIDC :active, m04, after m03, 14d
    M05 MCP and ChatGPT :active, m05, after m03, 10d
    M06 Five fixture-tested adapters in parallel :done, m06, after m03, 21d
    M07 Reminders and archive :active, m07, after m03, 14d
    M08 TripIt calendar and PDF import :active, m08, after m01, 14d
    section External gates
    Singapore real-data approval and import :sg, after m02, 7d
    Travel notification delivery and live gate :notify, after m07, 7d
    section Release
    End-to-end integration, QA and release :crit, qa, after m06 notify m08, 10d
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
- [Azure hosting and release](docs/azure-hosting.md), [M01 global-owner verification before bootstrap](docs/m01-owner-bootstrap.md), and [legacy Cloudflare deployment](docs/deployment.md).
- [Security triage and remaining release blockers](docs/security-triage.md).
- [M06 integration boundaries](docs/m06-integrations.md) and [M07 reliability and archive](docs/m07-reliability.md).
- [M08 TripIt API live verification runbook and evidence template](docs/m08-tripit-live-verification.md).

These planning documents were approved by @cyrusjamula on 2026-12-21. .NET is the owner preference and OpenTelemetry is required. Azure Free is the active deployment target; the original Cloudflare Containers / Workers Paid selection is historical. Invite-based traveler access comes first; external identity follows.

## Development

M01 now has a .NET 10 API/auth foundation, a Blazor PWA, a Cosmos data gateway, local tests, and a GitHub Actions check workflow. Azure public routing and DNS are live; authenticated Cosmos, OTel and recovery remain separate gates. M02 synthetic Singapore import, M03 multi-trip/templates/lifecycle/membership, M04 collaboration/offline/identity linking, and M05 authenticated MCP are implemented locally. M06 provides fixture-tested provider-neutral adapters and owner-approved import-only fallback; M07 provides fixed-clock reminders, source freshness and owner-safe archive/export/restore. Real Singapore data, real-device E2E, provider credentials, Travel notification delivery, and an OTLP destination are not verified. Use synthetic data only.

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
