# Jamula Travel

**Plan together. Travel smarter. Remember everything.**

An AI-first, cloud-native travel management platform for planning, organizing, and coordinating trips. Travel unifies itineraries, reservations, flights, hotels, transportation, travel documents, loyalty rewards, credit card benefits, and trip collaboration through a secure PWA and MCP integrations.

> **Project status:** M01-M05 have local implementations; M06/M07 have local foundations. The Azure Free foundation is deployed to preview and default hostnames, but the full API, auth and persistence are not ported there. Real Singapore data, provider credentials and live notification delivery remain unverified.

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
| Backend | Azure Static Web Apps Free with managed .NET 10 isolated Functions is the deployment target. The Azure host check is implemented; the existing ASP.NET Core API remains the reference implementation until the port is complete. |
| Data | Azure Cosmos DB for NoSQL Free Tier is the candidate for the Azure deployment, pending storage cost controls and authorization/transaction parity. Existing D1 and R2 adapters remain available for local and legacy use. |
| Identity | Traveler access without requiring ChatGPT accounts, with secure, revocable sessions and individual permissions where appropriate |
| Collaboration | Shared persisted trip plans and messages, with audit history and real-time updates when needed |
| AI | Authenticated MCP tools with narrowly scoped read/write operations and explicit authorization for consequential actions |
| Delivery | Travel-owned GitHub Actions and release workflows |
| Observability | OpenTelemetry (OTel) logs, metrics and distributed traces; health checks and privacy-conscious monitoring; OTLP destination pending approval |

Keep the architecture portable, economical, and maintainable. Start with free-tier infrastructure where practical; validate service limits and deployment requirements before expanding.

See [Azure hosting](docs/azure-hosting.md) for what is buildable now and what must be in place before publishing Travel.

### Proposed URLs

- `travel.jamula.net` — Travel dashboard.
- `travel.jamula.net/<trip-slug>` — individual trip.
- Optional trip shortlinks are outside the Travel application and are not a deployment dependency.

Custom domains depend on DNS and hosting configuration; these routes are design targets.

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

The immediate priority is a secure, usable traveler experience for the first trip, followed by incremental generalization. Integrations and capabilities are planned until independently implemented and verified.

## Project Gantt and GitHub status

The chart shows planned work, not a delivery commitment. GitHub-linked milestones and issues update the status and chart after closure; dates remain illustrative. To map work, use `M01`–`M07` in a GitHub milestone title, issue title, or issue label. A milestone explicitly closed in GitHub is authoritative; without a linked milestone, a roadmap item is marked closed only when all mapped issues are closed.

<!-- roadmap:status:start -->
Last GitHub refresh: **2026-12-22 06:39 UTC**. 1 issue(s) are not mapped to M01-M07.

| Milestone | GitHub milestone | Issues closed | Status | Last closure (UTC) |
| --- | --- | --- | --- | --- |
| M01 | Not linked | — | Implemented locally; live gate pending | — |
| M02 | Not linked | — | Synthetic implemented; real source pending | — |
| M03 | Not linked | — | Implemented locally | — |
| M04 | Not linked | — | Implemented locally; device E2E pending | — |
| M05 | Not linked | — | Implemented locally | — |
| M06 | Not linked | — | Local foundations; live provider gates pending | — |
| M07 | Not linked | — | Local foundations; notification gate pending | — |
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
    M04 PWA, collaboration and external identity B :active, m04, after m03, 14d
    M05 MCP and approval scopes :active, m05, after m03, 10d
    M06 Five fixture-tested adapters in parallel :active, m06, after m03, 21d
    M07 Reminders and archive :active, m07, after m03, 14d
    section External gates
    Singapore real-data approval and import :sg, after m02, 7d
    Travel notification delivery and live gate :notify, after m07, 7d
    section Release
    End-to-end integration, QA and release :crit, qa, after m06 notify, 10d
```
<!-- roadmap:gantt:end -->

The [roadmap workflow](.github/workflows/roadmap.yml) refreshes this README and the design document on issue/milestone changes and can be run manually. It must be present on the default branch to receive repository events; it commits generated status only, never issue titles or private trip data.

## Planning documents

- [Architecture](docs/architecture.md)
- [Design and milestone requirements](docs/design.md)
- [Test cases and release gates](docs/test-cases.md)
- [Checkpoint skill](.github/skills/checkpoint/SKILL.md) for progress review, GitHub tracking, CI triage, and retrospectives.
- [Impeccable design skill](.github/skills/impeccable/README.md) for UI refinement, accessibility, and responsive design.
- [Traveler setup and trip guide](docs/traveler-setup.md) and [MCP connection guide](docs/mcp-setup.md).
- [Azure hosting and release](docs/azure-hosting.md) and [legacy Cloudflare deployment](docs/deployment.md).
- [Security triage and remaining release blockers](docs/security-triage.md).
- [M06 integration boundaries](docs/m06-integrations.md) and [M07 reliability and archive](docs/m07-reliability.md).

These planning documents were approved by @cyrusjamula on 2026-12-21. .NET is the owner preference and OpenTelemetry is required. Azure Free is the active deployment target; the original Cloudflare Containers / Workers Paid selection is historical. Invite-based traveler access comes first; external identity follows.

## Development

M01 now has a .NET 10 API/auth foundation, a Blazor PWA, a private Cloudflare Worker D1/R2 adapter, local tests, and a GitHub Actions check workflow. M02 synthetic Singapore import, M03 multi-trip/templates/lifecycle/membership, M04 collaboration/offline/identity linking, and M05 authenticated MCP are implemented locally. M06 provides fixture-tested provider-neutral adapters and owner-approved import-only fallback; M07 provides fixed-clock reminders, source freshness and owner-safe archive/export/restore. Live Azure API/data rollout, real Singapore data, real-device E2E, provider credentials, Travel notification delivery, and an OTLP destination are not verified. Use synthetic data only.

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

Aspire starts the API at `http://localhost:5080`, the PWA at `http://localhost:5173`, and a local SQLite/R2 gateway at `http://localhost:8788`. The gateway is development-only and stores disposable data outside Git. The dashboard receives API OpenTelemetry when configured by Aspire; Cloudflare deployment remains separate.

See the [API development guide](src/Travel.Api/README.md) for the invite/bootstrap flow and local configuration. The [public feedback guide](docs/feedback.md) covers the in-app public GitHub issue flow and owner configuration. The Worker dry-run does not deploy; Cloudflare account/D1 IDs, DNS, protected bootstrap secret and OTLP destination still need owner configuration. Use GitHub issues to track work, keep changes scoped, and require verification before merging.
