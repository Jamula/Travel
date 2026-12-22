# Architecture: Jamula Travel

**Status:** M01-M05 are implemented for the original Cloudflare architecture. That deployment design below is historical; the active deployment target is [Azure Free](azure-hosting.md). The Azure host foundation does not yet serve the Travel API or persist trip data.

**Date:** 2026-12-21

**Decision owner:** @cyrusjamula

**Related:** [Design and requirements](design.md) | [Test cases](test-cases.md) | [Project README](../README.md)

## 1. Evidence and decisions

| Evidence | Status | Source |
| --- | --- | --- |
| At the initial audit only `README.md`, `LICENSE`, and `.gitignore` were tracked. M01 now has an uncommitted working-tree API/PWA/Worker foundation, tests and CI checks; no live deployment is verified. | Verified baseline / current worktree | Repository `HEAD` and M01 working tree |
| The README is a product roadmap, not a report of implemented behavior. Singapore is the intended first migration. | Verified | [Project README](../README.md) |
| The initial audit found no issues or milestones; [issue #2](https://github.com/Jamula/Travel/issues/2) was subsequently observed open and unmapped. No GitHub milestones were observed. | Initial audit and later GitHub refresh, 2026-12-21 | [Issues](https://github.com/Jamula/Travel/issues) / [Milestones](https://github.com/Jamula/Travel/milestones) / [PR #1](https://github.com/Jamula/Travel/pull/1) |
| The roadmap labels M01-M07 are README headings only; there are no GitHub milestone objects, issue IDs, assignments, or due dates to reconcile. | Verified 2026-12-21 | [README roadmap](../README.md#initial-roadmap) |
| Cloudflare Workers, D1, private R2 when needed, PWA, server-side authorization, authenticated MCP, GitHub Actions/SoftwareFactory, and structured privacy-conscious observability are proposed. | README-backed proposal | [Proposed architecture](../README.md#proposed-architecture) |
| .NET is the owner-directed stack preference; OpenTelemetry (OTel) is required for measurements. Cloudflare Containers / Workers Paid was selected; concrete service layout, data model, roles and API routes remain proposals. | Owner-directed choices / proposed implementation | @cyrusjamula, 2026-12-21 |
| All three planning documents were approved; invite-based family access (A) comes first, followed by external identity (B). Provider and exact timing for B are not selected; M04 is proposed. | Owner-directed approval / sequence | @cyrusjamula, 2026-12-21 |

The `.gitignore` is .NET-oriented, but no .NET project is present. The owner explicitly prefers .NET and requires OTel measurements. The proposed stack is C# / ASP.NET Core for the API and Blazor WebAssembly for the PWA; a minimal TypeScript/JavaScript Worker is permitted solely as the Cloudflare edge/bindings adapter. Cloudflare's [supported Worker languages](https://developers.cloudflare.com/workers/languages/) do not list .NET as first-class; [Cloudflare Containers](https://developers.cloudflare.com/containers/) supports arbitrary runtime/container images but requires a Workers Paid plan. No external provider, DNS, Cloudflare account, production environment, or Singapore data source was verified.

## 2. Architecture principles and boundaries

1. Use a single deployable application initially: one Cloudflare Worker edge for PWA delivery and routing, a .NET API container for application logic, and a Worker entrypoint for D1/R2 bindings; D1 is relational and R2 is private when documents are needed. Do not introduce separate microservices, a queue, or a realtime platform without a demonstrated need. The container and edge are parts of the same application, not separately hosted microservices.
2. Keep data access and authorization behind explicit service boundaries; never trust a client, MCP caller, or booking import to enforce access. Reuse the same domain and authorization rules for PWA and MCP.
3. Keep family-owned data portable: use ordinary relational schemas, versioned migrations, an explicit export format, and protected runtime data. Travel must not depend on a separate project to deploy.
4. Keep security and privacy on by default: no public trip endpoints, public document URLs, real personal data in Git, secrets in clients, or PII in logs.
5. Use narrowly scoped, documented integration boundaries. Cloudflare is the selected README direction; domain-specific behavior should not require a new deployment for each trip.
6. Instrument all major operations from M01 using OpenTelemetry. Measure behavior and failures without collecting private data; apply this consistently to API, edge, client, database, MCP and future integrations.

### Component view

```text
Blazor WebAssembly PWA (iPhone / Android / desktop)
             |
             v
Cloudflare edge Worker: PWA assets + /api/v1 routing
             |
ASP.NET Core .NET API (Cloudflare Container)
             |        \-- OTel logs / metrics / traces --> approved OTLP collector
      HTTP/auth and application services
             |
Cloudflare Worker outbound/bindings gateway
         /       |        \
       D1       R2       Future adapters
 (records)  (private     (MCP, email,
             documents)   calendar, travel,
                          loyalty, rewards)

GitHub Actions / SoftwareFactory -> checks -> preview / production deploy
```

MCP is proposed as an authenticated interface to the same .NET application services, not a separate data owner. A later adapter may be a separate Worker only if transport requirements justify it. The website owns shortlinks; FamilyHub owns family coordination, calendars and notifications; SoftwareFactory owns reusable delivery/quality automation. Travel owns trip data, trip APIs, PWA and travel-specific integrations.

## 3. Proposed runtime and deployment

| Concern | Initial proposal | Verification or approval gate |
| --- | --- | --- |
| Runtime and language | C# / ASP.NET Core API in a Cloudflare Container and Blazor WebAssembly PWA; thin TypeScript/JavaScript Worker edge only as needed for Cloudflare runtime integration. | .NET and Cloudflare Containers / Workers Paid selected by owner; account and cost verification remain. |
| PWA | Responsive accessible Blazor WebAssembly client, with private data absent from default caches; offline behavior is explicitly opt-in and governed by M04. | Owner approves offline-sensitive-data policy before M04; M01 shell may be responsive without offline trip caching. |
| Relational data | D1 with versioned migrations; a Worker entrypoint/outbound intercept gives the container access to D1 and R2 without making data bindings public. | M01 deployment gate; test restoration before production family data. |
| Documents | R2 private by default; store an opaque object key in D1 and authorize each short-lived access request; no public bucket. | M01 if documents are needed there; definitely before M02 documents; owner decides whether source documents are in M02 scope. |
| Environments | Local disposable data, isolated preview data, and separate production resources. No preview/CI credentials with production access. | Owner confirms Cloudflare account, DNS, domains and least-privilege deployment approach before M01 deployment. |
| Delivery | GitHub Actions checks; SoftwareFactory reused only where compatible. Production deploys after checks and migration/restore validation; document rollback/recovery. | CI checks exist; owner confirms hosting and rollback/recovery policy before M01 production. |
| Local development | Aspire AppHost starts the .NET API, Blazor PWA and disposable SQLite/R2 gateway; the dashboard receives API OTel. | Local only; Cloudflare deployment remains separate. |
| Operations | OTel logs, metrics and distributed traces from M01; .NET SDK, `ILogger`, `Meter`, `ActivitySource` and OTLP exporter; health without private data. | Owner-directed; select an approved OTLP destination and retention/cost policy before production. |

Cloudflare's official [container documentation](https://developers.cloudflare.com/containers/) states that containers require a Workers Paid plan and can run arbitrary languages/runtimes; [Worker connections](https://developers.cloudflare.com/containers/configuration/workers-connections/) documents outbound intercepts for D1/R2 and other bindings. The .NET container is therefore a supported hosting route, not a claim that .NET runs natively inside the Worker runtime. The owner selected Cloudflare Containers / Workers Paid; no account-specific limits, pricing, DNS or region availability were verified. A deployed M01 vertical slice must prove .NET -> Worker -> D1/R2, transactions/rollback and OTel propagation; do not silently substitute a different host or bypass D1/R2 boundaries. The proposed public routes are `travel.jamula.net` and `travel.jamula.net/<trip-slug>`; `s.jamula.net/travel` and trip shortlinks belong to the website project and are not implemented here.

## 4. Domain model and API boundaries

### Initial relational model (proposed)

| Area | Proposed records | Boundary |
| --- | --- | --- |
| Identity/access | `users`, `sessions`, `trips`, `trip_members` | A trip has explicit members and roles; sessions are revocable. No public default access. |
| Trip content | `itinerary_entries`, `reservations`, `transportation_legs`, `travel_documents` metadata | Store trip ID, source status and source reference; timed events use UTC plus an IANA time zone; date-only entries are distinct from timed entries. Model dietary preferences, travel readiness and budgets as separate fields/records when those requirements enter scope. |
| Provenance and audit | `sources`, `audit_events`, and import/conflict records | Record source type, freshness, conflict status, actor and action; never store raw credentials or sensitive document bodies in audit records. |
| M03 generalization | `trip_templates`, lifecycle state, and revision IDs | New trips get independent IDs and data; templates exclude booking references, private documents and traveler PII. |
| Later expansion | Collaboration messages and changes; MCP approvals; integrations; reminders; archive/export manifests | Add only when its milestone is in scope; version the schema and retain explicit ownership. |

Never store real passenger information, passport details, booking references, access tokens, or family messages in Git. Use synthetic/redacted fixtures in tests and protected runtime data for real trips. Documents belong in private R2 when needed; D1 stores metadata and opaque keys, not public URLs or document contents. Treat a source as `confirmed`, `suggested`, `unverified`, or `conflicted` according to evidence; optional activities and unverified research must not appear confirmed.

### HTTP and MCP contracts (proposed)

| Boundary | Proposal |
| --- | --- |
| Protected API | Versioned `/api/v1`; representative routes: `GET /api/v1/trips`, `GET/POST /api/v1/trips/:tripId/itinerary`, `GET/POST /api/v1/trips/:tripId/reservations`. Final endpoints are a design decision before M01 coding. |
| Fail-closed authorization | `401` for missing/invalid/expired sessions; `403` for a known operation the caller cannot perform; the same `404` for unknown and inaccessible trips to avoid enumeration. Apply trip-role checks to each operation and to MCP. |
| Sessions | Secure HttpOnly cookies, revocation, expiration, explicit origin/CSRF handling for cookie-authenticated mutations, and an owner recovery path. M01 uses invite-based family access (A); external identity (B) follows, proposed M04, with provider unselected. Family access must not require ChatGPT accounts. Reuse valid sessions until expiry/revocation; replay protection applies to single-use invite/recovery tokens, not ordinary session cookies. |
| Mutations | Editors may change trip content; viewers cannot; only owners manage membership. Validate scope, revision/concurrency policy, and payloads on the server. |
| MCP | Authenticate each tool call; map read/write scopes and trip IDs to existing authorization. Consequential external actions require explicit approval with exact target/action; no implicit booking, payment, seat change or external mutation. |
| Failure and audit | Stable machine-readable errors without sensitive data; retries must not duplicate mutations; record actor, operation, trip and revision for protected changes, with no sensitive payloads. |

## 5. Milestone-to-component map

| Milestone | Architecture work | Gate |
| --- | --- | --- |
| M01: Bootstrap and auth | .NET API/PWA shell, deployed Worker/bindings vertical slice, D1 migrations, owner bootstrap and family onboarding, sessions, revocation/recovery, role and authorization service, protected health, OTel and CI. | Core auth, role matrix, deployed D1/R2 path, OTel and restore evidence before real family data. |
| M02: First trip | Reconcile and import Singapore sources; itinerary/reservations and protected document metadata; provenance and conflicts; owner-only import and member document authorization. | Synthetic reconciliation, auth-protected import/documents and owner approval of a real-data checklist. |
| M03: Multi-trip | Dashboard, templates, lifecycle, per-trip membership/role management and isolation. | Deterministic state transitions, template isolation and immediate effect of member removal/role changes. |
| M04: PWA/collaboration | Installable PWA, policy-bound offline behavior, shared messages and revision/conflict support; reuse M01/M03 authorization and add external identity (B) after invite-based access (A), proposed here. | Offline privacy, revoked/offline replay denial and concurrent edit policy verified; B must preserve membership and cannot bypass trip roles. |
| M05: MCP | Authenticated tools over the same M01/M03 authorization layer; explicit approval for consequential operations. | Contract/security tests plus denied cross-trip, replay and unapproved action tests; no separate auth bypass. |
| M06: Integrations | Narrow adapters for email, calendar, travel, loyalty and credit cards; no provider tokens in Git/client/logs. | Provider availability/scope and sandbox fixtures verified per adapter. |
| M07: Proactive/archive | Travel owns scheduling, deduplication and reminder status; FamilyHub owns actual notification delivery/retry through a documented interface; archive/export and restoration. | Reminder failure/retry, stale-source and recovery gates; FamilyHub contract verified. |

## 6. Open decisions and risks

| ID | Decision | Owner and deadline | Why it matters |
| --- | --- | --- | --- |
| A01 | .NET/Cloudflare Containers (Workers Paid plan) selected; invite-based family access (A) is M01, followed by external identity (B). | @cyrusjamula; B provider and exact phase before its implementation (M04 proposed) | A is selected; B provider and phase remain open; docs approve the owner/editor/viewer baseline. |
| A02 | Confirm Cloudflare account, domain/DNS access, preview/production split, budget/limits, and backup/restore objectives. | @cyrusjamula; before M01 production access | No access or account/region limits were verified. |
| A03 | Approve real Singapore source access, document inclusion and owner reconciliation checklist; keep data out of Git. | @cyrusjamula; before M02 real-data migration | The source inventory, access and expected counts are not known. |
| A04 | Approve M04 offline-sensitive-data and concurrency policies; M05 approval scope; provider priorities/credentials for M06. | @cyrusjamula; before the relevant phase starts | Do not silently choose private caching, conflict winners, external side effects or provider scope. |
| A05 | Choose approved OTLP collector/destination and retention/cost policy; approve a safe client telemetry approach. | @cyrusjamula; before M01 production access | OTel is required; the backend and account cost are not selected. |
| A06 | Confirm FamilyHub notification interface and its idempotency/retry contract; confirm M06 provider priorities and import fallback where APIs are unavailable. | @cyrusjamula; before M07 delivery / each M06 live adapter | Travel schedules and tracks; FamilyHub owns delivery; no interface or provider availability has been verified. |

| Risk | Mitigation |
| --- | --- |
| Cloudflare limits, DNS or costs differ from assumptions | Verify account and service limits before production; document a cost ceiling and degrade explicitly rather than hiding failures. |
| A protected document, session or log leaks data | Default-deny; expire/revoke access; keep private caches opt-in; exercise redacted sentinels and authorization tests. |
| A real import overwrites or duplicates trip data | Synthetic, repeatable import; provenance, counts and checksums; owner sign-off and rollback/restore plan before real data. |
| Integrations or offline sync produce silent external effects | Scope and explicit approval for consequential actions; retry/idempotency and conflict rules; surface failures to the user. |
| Broad measurement accidentally collects sensitive data or overwhelms costs | Use an allowlist of safe attributes, sampling/retention limits and an exporter test; never collect names, booking references, document URLs, PII or tokens. |

## 7. OpenTelemetry measurement design

| Area | Proposed implementation / coverage |
| --- | --- |
| Signals | .NET OpenTelemetry SDK: structured `ILogger` logs, `System.Diagnostics.Metrics.Meter` metrics and `System.Diagnostics.ActivitySource` traces. Use ASP.NET Core and `HttpClient` instrumentation plus explicit business-operation instrumentation. |
| Propagation | W3C trace context across PWA/edge/API/bindings and authorized outbound integration requests; correlate failures and cross-boundary latency without logging sensitive headers or payloads. Use an OTel-compatible edge/client bridge where .NET browser instrumentation is unavailable; no parallel proprietary telemetry model. |
| Business and operational measures | HTTP latency/status; dependency latency/failures; import counts, conflicts and duplicates; authorization denials; MCP approval/denial counts; provider failures/retries; reminder attempts/failures; archive/export results; client flow durations and errors. Instrument all major operations in each milestone, not just M01. |
| Safety | Allowlist route templates, operation names, outcome codes, service/version and coarse timings; never capture names, booking references, documents or URLs, raw query strings, PII, credentials or payloads. Prefer aggregate counts and no per-traveler identifiers. |
| Export and retention | Use OTLP to an owner-approved collector/backend; test export in local/CI with an in-memory or test collector. No backend or retention window is assumed; owner sets volume/sampling and cost controls, keeping failures and consequential denials observable. |
| Verification | M01 tests cover all three signals, correlation across edge/API and a synthetic PII/token sentinel; M02-M05 add operation-specific coverage. Local instrumentation is implemented; live export and collector configuration remain unverified. |

Reference: [Microsoft .NET observability with OpenTelemetry](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/observability-with-otel).

Approved: architecture, [design](design.md), and [test cases](test-cases.md) were approved by @cyrusjamula on 2026-12-21. This planning phase did not create application code, dependency manifests, migrations, CI or tests.

The [design milestone estimates](design.md#milestones--checkpoints) are conditional on staffing, account access and provider availability; they are not delivery commitments.
