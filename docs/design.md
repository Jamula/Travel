# Specification: Travel planning and trip collaboration

> **Spec type:** Product/feature, split by roadmap milestone; supporting API contract and workflow concerns.
>
> **Load-bearing frameworks:** F01 Outcome, F02 Acceptance Criteria, F03 Scope, F04 Executor Context | **Supporting:** F05 Failure Conditions, F06 Ambiguity.
>
> **Date:** 2026-12-21 | **Author:** GitHub Copilot | **Decision owner:** @cyrusjamula
>
> **Zero-Question Score:** 0 unowned/unbounded questions; six explicitly owned decision groups remain for their respective phases. **Status:** approved planning document (2026-12-21); implementation now authorized. Travel is standalone and owns its data, access, notifications and Azure resources.

## How to Read This Spec

| Role | Must read | Reference as needed |
| --- | --- | --- |
| Decision owner / stakeholder | Outcome, scope, Open Tensions, Assumption Registry | Milestone acceptance criteria and [architecture gates](architecture.md#6-milestone-gates) |
| Engineer / executor | Outcome, scope, acceptance criteria, context | Failure conditions, implementation guidance, architecture |
| QA / tester | Acceptance criteria, failure conditions | [Test case catalog](test-cases.md), scope and dependencies |
| Designer | Outcome, scope, user flows, accessibility and edge cases | Milestone acceptance criteria and open decisions |

## Notation Key

- `[Validated]`: verified from repository/GitHub evidence; source is named. `[Assumed: verify]`: proposed decision requiring owner sign-off before the relevant implementation. `[Unknown: TBD]`: missing evidence with an owner and deadline below.
- Confidence: **H** >70%, **M** 40-70%, **L** <40%; L assumptions are explicitly called out. AC quality: **3** = binary-testable using an explicit observable condition or automated assertion; **2** = outsider-testable; **0-1** would need rewriting.
- M01-M08 are [GitHub milestones](https://github.com/Jamula/Travel/milestones) as well as product roadmap labels; they were created on 2026-12-22. The requirement IDs below are proposed traceability IDs, not GitHub issues. The generated status links the real milestones and open issues.
- Numbered planning identifiers use two digits (for example `S01`, `X01`, `DEP01`, `A01`, `P00`); GitHub issue/PR numbers and external framework names are not changed.

## 1. Outcome Statement

**After this spec is executed:** An authorized trip member can access the correct trip plan and its source-backed reservations/itinerary, collaborate only within their trip permissions, and move from initial Singapore migration to a reusable multi-trip and archive workflow as the corresponding milestones are delivered.

**Verification method:** For each milestone, run its mapped cases in [test-cases.md](test-cases.md); M02 must reconcile a synthetic Singapore fixture and separately obtain owner sign-off for real data, and M03 must prove cross-trip isolation and template independence. Later milestone completion is not implied by M01-M03 completion.

**Outcome rubric score:** 3; the first deliverable is observable, its boundary is explicit, and each milestone has pass/fail criteria. M01-M05 have local implementations; M06 is closed/manual-only; M07 and M08 have merged foundations for scheduling/archive and import/preview/commit. Live provider, Travel notification and rollout gates remain separate.

## 2. Scope

### IN Scope

| # | Capability | Description | Acceptance reference |
| --- | --- | --- | --- |
| S01 | M01 bootstrap and auth | Establish the deployable .NET PWA/API shell, data, OTel, quality gates and a first-class auth MVP: owner bootstrap, traveler onboarding, sessions, recovery, revocation and role/permission enforcement. | M01-01 to M01-09 |
| S02 | M02 Singapore migration | Reconcile itinerary, reservations, transportation, dietary needs and travel readiness; preserve provenance/conflicts and protected document metadata; authorize import and document access. | M02-01 to M02-06 |
| S03 | M03 multi-trip and lifecycle | Dashboard, independent templates, traveler preferences, budgets/time zones and lifecycle; per-trip member/role management and immediate revocation. | M03-01 to M03-06 |
| S04 | M04 PWA and collaboration | Installable client, explicitly governed offline behavior, shared suggestions/messages and audit history; reuse M01/M03 auth and add external identity (B) after invite-based access (A), proposed here. | M04-01 to M04-06 |
| S05 | M05 MCP | Authenticated, narrowly scoped read/write tools, sourced AI suggestions and explicit approval for consequential actions; reuse M01/M03 auth without a separate bypass. | M05-01 to M05-05 |
| S06 | M06 integrations | Email, calendar, travel, loyalty and credit-card adapters, benefit/credit eligibility and spending suggestions; provider fallback with provenance and credential boundaries. | M06-01 to M06-05 |
| S07 | M07 reminders and archive | Proactive reminders, source freshness, reliability and archive/export, including authorized memories and lessons. | M07-01 to M07-04 |
| S08 | M08 existing-trip import | Import TripIt calendar exports or owner-provided booking PDFs into reviewable drafts; qualify the optional read-only TripIt API separately. | M08-01 to M08-05 |

### OUT of Scope

| # | Named exclusion | Rationale / where addressed |
| --- | --- | --- |
| X01 | Production bookings, seat changes, payments or provider mutations without explicit approval | README explicitly prohibits silent consequential actions; an approved future operation is a separate authorization decision. |
| X02 | Shared ownership with another project, cross-project data/resources, or a separate notification service owned elsewhere | Travel is standalone; it owns its data, access, notifications and deployment resources. Optional provider adapters do not transfer project ownership. |
| X03 | A separate deployed site/repository per trip; private trip information in Git | README requires reusable configuration and no real trip records in Git. |
| X04 | Public sharing, accountless access to protected trips, and unrestricted offline sensitive caching | The README requires secure access; public/anonymous sharing and private caching are not approved. |
| X05 | Microservices, a realtime platform and provider-specific automation as M01 prerequisites | No existing implementation or demonstrated requirement; reconsider only when an in-scope milestone needs it. |
| X06 | New GitHub milestone/issue creation without explicit instruction | The planning phase did not create issues; the owner requested GitHub milestone/issue tracking on 2026-12-22. Future unrelated issue creation still requires an explicit request or a clear repository policy. |

### Scope Dependencies

M01 is a prerequisite for M02-M08 live verification; bounded M08 implementation can start independently using synthetic fixtures. M02 real-data import depends on an owner-provided source inventory and explicit approval, not an assumed artifact in Git. M03 can use synthetic data before real sources are available. M04-M08 may not be marked complete without their own gates. No OUT item is required to implement M01 itself; the hosting account and domain are external prerequisites, not delegated implementation work.

### Open Scope Tensions

| Boundary | Observation / implication | Proposed response and confidence | Watch |
| --- | --- | --- | --- |
| M01 access vs. traveler usability | The README calls for traveler-friendly access; owner selected invite-based access (A) first and external identity (B) afterward. | A01: implement invite/recovery in M01; B provider and timing remain open, with M04 proposed. **H** `[Validated - owner sequence]` | Missing invite/recovery behavior or dependency on ChatGPT accounts. |
| M02 source vs. privacy | The intended trip is Singapore; source inventory is absent. Guessing could overwrite real data or put PII in Git. | A03: use synthetic data first; owner supplies source and approves a protected import. **H** `[Assumed: verify]` | Any attempt to commit a real itinerary, document or booking reference. |
| M04 offline vs. privacy | Useful offline access conflicts with retaining sensitive content on shared devices. | A04: keep private data out of default caches; require opt-in if sensitive offline data is approved. **M** `[Assumed: verify]` | Private data retained after logout or stored without opt-in. |

## 3. Acceptance Criteria

The following are proposed testable requirements for owner approval; sources for each baseline are the [README roadmap](../README.md#initial-roadmap) and linked product areas. `3` is the AC quality score, not a claim that tests exist. Each section is a bounded milestone sub-spec, so each has fewer than 10 criteria.

### M01: Bootstrap, deployment and secure access

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M01-01 | Dependency | A clean checkout can run the documented install/check workflow; an isolated D1 migration applies and rolls forward on a disposable environment without touching production. | 3 | `[Assumed: verify - @cyrusjamula, before M01 coding]` |
| M01-02 | Behavioral | A missing, expired or revoked session receives `401` for a protected trip; an authorized member can access their trip; an inaccessible trip returns `404`. | 3 | `[Assumed: verify - @cyrusjamula, before M01 coding; statuses proposed]` |
| M01-03 | Non-behavioral / negative | Health reports availability without trip data, PII or tokens; no protected trip or document is public; protected requests are authorized server-side. | 3 | `[Validated - README privacy/security; health status shape proposed]` |
| M01-04 | Negative | Traveler access does not require a ChatGPT account; the selected initial flow is invite-based (A), with external identity (B) later. | 3 | `[Validated - README identity requirement; owner selected A then B]` |
| M01-05 | Non-behavioral / negative | OTel emits a structured log, metric and trace for an instrumented request; cross-boundary trace IDs correlate, and synthetic PII/token sentinels are absent from all signals. | 3 | `[Validated - @cyrusjamula requires OTel and broad measurement; safety from README]` |
| M01-06 | Dependency | The API and PWA use .NET (proposed C# / ASP.NET Core and Blazor WebAssembly); the only TypeScript/JavaScript permitted in M01 is a thin Cloudflare edge/bindings adapter. | 3 | `[Validated - @cyrusjamula prefers .NET; implementation split proposed]` |
| M01-07 | Behavioral / edge case | An initial owner can bootstrap access and onboard a trip member through the selected invite flow; expired/consumed invites are denied; owner recovery requires verified ownership. | 3 | `[Validated - @cyrusjamula selected invite first; exact invite/recovery UX proposed]` |
| M01-08 | Behavioral / negative | Logout and explicit revocation invalidate the affected session on its next protected request; a valid session is reusable until expiry/revocation; single-use recovery/invite tokens cannot be replayed. | 3 | `[Assumed: verify - @cyrusjamula, before M01 coding]` |
| M01-09 | Dependency / negative | The API/PWA enforce a common trip-role matrix: owner manages membership, editor writes content, viewer reads, and nonmembers are denied; MCP must reuse it later rather than define a separate authorization bypass. | 3 | `[Assumed: verify - @cyrusjamula, before M01 coding; exact roles proposed]` |

### M02: First-trip migration and reconciliation

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M02-01 | Behavioral | Synthetic Singapore fixture `SG-TEST` imports exactly one trip, two reservations, three itinerary entries and one document metadata record, preserving source references and relationships. | 3 | `[Assumed: verify - @cyrusjamula, before M02 coding; fixture is proposed]` |
| M02-02 | Edge case | Repeating the import yields zero duplicate records and unchanged IDs; a malformed record or missing reference yields atomic rollback and an actionable error without PII. | 3 | `[Assumed: verify - @cyrusjamula, before M02 coding]` |
| M02-03 | Negative | Confirmed, optional, unverified and conflicted items remain distinguishable; an unverified or optional item never appears as confirmed. | 3 | `[Validated - README provenance requirement; state names proposed]` |
| M02-04 | Dependency | Real migration is blocked until the owner provides an approved source inventory and checklist; real records, confirmations and documents are never committed to Git. | 3 | `[Validated - README privacy; owner approval required before real import]` |
| M02-05 | Behavioral / negative | Given dietary and transportation inputs, the trip shows suitable options and transfer buffers; entry requirements display an official source link and freshness, and absent evidence never implies confirmed entry eligibility. | 3 | `[Assumed: verify - @cyrusjamula, before M02; exact display and source policy proposed]` |
| M02-06 | Negative | Only a trip owner can run import; editor/viewer cannot import or manage sources; protected documents require a valid trip member session and a revoked member receives no document. | 3 | `[Assumed: verify - @cyrusjamula, before M02; owner-only import proposed]` |

### M03: Multi-trip dashboard and lifecycle

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M03-01 | Behavioral | The dashboard shows upcoming, active and archived trips only for the caller; a trip without dates remains in an explicit unscheduled state. | 3 | `[Assumed: verify - @cyrusjamula, before M03; unscheduled state proposed]` |
| M03-02 | Edge case | At fixed trip boundaries, a trip is active at start and end dates, upcoming before start, and not active after end; end earlier than start is rejected. | 3 | `[Assumed: verify - @cyrusjamula, before M03; inclusive dates proposed]` |
| M03-03 | Behavioral | Creating from a template produces new trip and itinerary IDs; later edits do not change the template or another trip. | 3 | `[Assumed: verify - @cyrusjamula, before M03]` |
| M03-04 | Negative | Templates exclude traveler PII, booking references and private documents; archive retains data and an owner can restore an archived trip. | 3 | `[Assumed: verify - @cyrusjamula, before M03; owner restore proposed]` |
| M03-05 | Behavioral | An authorized editor can maintain a trip's budget, time zone and non-sensitive traveler preferences; another traveler group's dashboard/API cannot disclose them. | 3 | `[Assumed: verify - @cyrusjamula, before M03; editable fields and roles proposed]` |
| M03-06 | Behavioral / edge case | An owner can add/remove members and change their trip role; role/removal takes effect on the next protected request, other trips are unaffected, and removing the last owner is denied. | 3 | `[Assumed: verify - @cyrusjamula, before M03]` |

### M04: PWA and trip collaboration

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M04-01 | Behavioral | The PWA installs and reopens on iPhone, Android and desktop; a test checks an approved offline itinerary is readable without a connection. | 3 | `[Assumed: verify - @cyrusjamula, before M04; offline content policy open]` |
| M04-02 | Non-behavioral / negative | Private trip data is absent from default caches; protected documents are never cached by default; logout clears private cached data. | 3 | `[Assumed: verify - @cyrusjamula, before M04; conservative cache policy proposed]` |
| M04-03 | Behavioral | A trip member can send a trip suggestion or message; it appears only to authorized trip members and is recorded in change history. | 3 | `[Assumed: verify - @cyrusjamula, before M04; roles proposed]` |
| M04-04 | Edge case | Two edits to the same revision cannot silently overwrite each other; disconnected replay produces no duplicate and surfaces conflicts under the approved conflict policy. | 3 | `[Assumed: verify - @cyrusjamula, before M04; conflict winner open]` |
| M04-05 | Negative | A member removed while offline cannot replay queued mutations or read shared messages after reconnect; the M01/M03 authorization layer is reapplied. | 3 | `[Assumed: verify - @cyrusjamula, before M04]` |
| M04-06 | Behavioral / negative | External identity (B) can link an existing invite-based Travel account without losing trip membership; it cannot grant new trip access or bypass M01/M03 roles. | 3 | `[Assumed: verify - @cyrusjamula; B provider and phase open, M04 proposed]` |

### M05: Authenticated MCP

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M05-01 | Dependency | Tool discovery and invocation require valid authentication; wrong-trip and out-of-scope calls are denied and no data is disclosed. | 3 | `[Validated - README MCP authorization; denial shape proposed]` |
| M05-02 | Behavioral / negative | A consequential action without explicit approval for its exact target/action makes zero external calls; a rejected action makes zero external calls. | 3 | `[Validated - README consequential-action rule]` |
| M05-03 | Edge case | Replaying a mutation or using an expired/revoked authorization produces no second mutation or unauthorized data; a duplicate approved mutation is idempotent. | 3 | `[Assumed: verify - @cyrusjamula, before M05; replay contract proposed]` |
| M05-04 | Behavioral / negative | A sourced AI planning suggestion is distinguishable from a confirmed reservation; an assistant cannot mutate trip data outside authorized write scope or silently book a suggestion. | 3 | `[Assumed: verify - @cyrusjamula, before M05; display and acceptance flow proposed]` |
| M05-05 | Dependency / negative | MCP authorization reuses M01/M03 trip roles and revocation; a tool scope cannot elevate a viewer or restore a removed member, and there is no parallel account bypass. | 3 | `[Assumed: verify - @cyrusjamula, before M05]` |

### M06: External integrations

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M06-01 | Dependency | Email, calendar, travel, loyalty and credit-card integrations each have an isolated adapter and provider fixture; no live account is needed for the default test suite. | 3 | `[Assumed: verify - @cyrusjamula, before M06]` |
| M06-02 | Edge case | Duplicate and out-of-order provider events do not duplicate data or regress status; invalid signatures and revoked credentials stop access. | 3 | `[Assumed: verify - @cyrusjamula, before M06]` |
| M06-03 | Non-behavioral / negative | Provider tokens never appear in client data, Git or logs; `429`, timeout and `5xx` failures surface explicitly without silently marking a booking confirmed. | 3 | `[Validated - README privacy and confirmed/unverified separation; exact failures proposed]` |
| M06-04 | Negative | A benefit/credit eligibility or spending suggestion without an applicable source is labeled unverified; it does not claim that a benefit is guaranteed or execute spending. | 3 | `[Assumed: verify - @cyrusjamula, before M06]` |
| M06-05 | Edge case | If an owner-selected provider has no usable API, an owner-approved import-only/manual fallback is explicitly labeled with source and freshness; it never claims automatic sync. | 3 | `[Assumed: verify - @cyrusjamula, before M06; fallback proposed]` |

### M07: Reminders, freshness, reliability and archive

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M07-01 | Behavioral | Travel schedules and deduplicates reminders; a fixed-clock reminder is due at its deadline, not before; Travel owns delivery/retry through a documented interface and a stable idempotency key. | 3 | `[Validated - standalone ownership clarified by @cyrusjamula]` |
| M07-02 | Edge case | A stale source shows its last-verified time and is not described as confirmed; failed notifications surface for retry and do not silently disappear. | 3 | `[Assumed: verify - @cyrusjamula, before M07; freshness display policy proposed]` |
| M07-03 | Behavioral / negative | Archive/export/restore preserves expected authorized records and excludes secrets; another trip's or another traveler group's data is absent. | 3 | `[Validated - README audit/export/recovery and authorization; export format proposed]` |
| M07-04 | Behavioral | An authorized trip member can view archived trip memories and lessons; a user outside the trip cannot view or export them. | 3 | `[Assumed: verify - @cyrusjamula, before M07; exact archive UX proposed]` |

### M08: Existing-trip import

| # | Type | Criterion | Score | Annotation |
| --- | --- | --- | --- | --- |
| M08-01 | Behavioral | A TripIt `.ics` export or owner-provided booking PDF creates a reviewable draft, not a committed trip; source, freshness and unknown fields remain visible. | 3 | `[Owner requested - 2026-12-22; use synthetic fixtures by default]` |
| M08-02 | Negative | Unsupported, unsafe or malformed input fails visibly; AI suggestions never become confirmed bookings without owner review. | 3 | `[Owner requested - 2026-12-22; preserve source status and privacy]` |
| M08-03 | Edge case | Repeating an approved import yields zero duplicate records; conflicting IDs require owner selection and failed writes roll back atomically. | 3 | `[Owner requested - 2026-12-22; M02 import safety remains applicable]` |
| M08-04 | Security | Only a trip owner can commit; private uploads, drafts and tokens are never exposed to another trip, editor/viewer or telemetry. | 3 | `[Owner requested - 2026-12-22; M01 roles remain authoritative]` |
| M08-05 | Dependency | Live TripIt API access requires separate owner-approved qualification and credentials; if unavailable, the owner explicitly decides whether to use the `.ics`/PDF fallback. | 3 | `[Owner requested - 2026-12-22; live access is not assumed]` |

**Definition of done:** All criteria for the selected milestone pass, required dependency gates are met, and all applicable P00 test cases pass. An approval of these planning documents alone does not mark any milestone complete.

## 4. Context and Decisions

### Executor Profile

| Field | Value |
| --- | --- |
| Executor | AI agent or engineer with no prior project context; parent coordinates and delegates bounded work. |
| Domain / code familiarity | Product context is supplied here; M01-M05 now have local implementations and tests, not live deployment evidence. |
| Availability for questions | Async owner approval before coding; phase-specific decisions remain explicitly owned. |

### Glossary

| Term | Definition |
| --- | --- |
| Trip | A traveler-owned set of travelers, dates/destination, itinerary, reservations and sources. |
| Confirmed / optional / unverified / conflicted | A sourced booking confirmation, an optional activity, unsupported research, or a discrepancy between sources; states are not interchangeable. |
| Owner / editor / viewer | Proposed trip roles: owner manages membership/settings; editor changes trip content; viewer reads only. These are distinct from a GitHub role. |
| Template | Reusable preferences/structure without PII, booking references or private documents. |
| MCP | Model Context Protocol; an authenticated assistant-facing interface, not a substitute for traveler access controls. |
| Notification delivery | Travel-owned scheduling, recipient policy, retry and delivery status; optional provider adapters do not change ownership. |

### Decisions Already Made

| # | Decision | Rationale | Date | Decided by |
| --- | --- | --- | --- | --- |
| D01 | No coding before approval of architecture, design and test cases. | User explicitly requested the gate. | 2026-12-21 | @cyrusjamula `[Validated]` |
| D02 | Use the README roadmap M01-M08 as the current milestone baseline. | The 2026-12-21 baseline covered M01-M07; M08 was added on 2026-12-22. M01-M05 are locally implemented; M06 is closed/manual-only, M07 has local foundations and M08 is planned. Azure Free is the active deployment target; Cloudflare is historical. | 2026-12-21; updated 2026-12-22 | Repository README and GitHub milestones `[Validated]` |
| D03 | No real records/secrets in Git, least privilege, and explicit approval for consequential actions. | README security and ownership boundaries. | 2026-12-21 | Repository README `[Validated]` |
| D04 | Travel is standalone; no other Jamula project owns its data, notifications or deployment resources. | Owner explicitly corrected the architecture boundary. | 2026-12-21 | @cyrusjamula `[Validated]` |
| D05 | Prefer .NET for the application; implement ASP.NET Core API and Blazor WebAssembly PWA. | Owner explicitly stated preference; local implementation exists. | 2026-12-21 | @cyrusjamula and working tree `[Validated - preference; hosting split selected]` |
| D06 | Require OpenTelemetry for measurements across major operations from M01 onward. | Owner explicitly requested OTel and broad measurement. | 2026-12-21 | @cyrusjamula `[Validated]` |
| D07 | Use two-digit suffixes in planning identifiers. | Owner explicitly requested examples `X01` and `DEP01`. | 2026-12-21 | @cyrusjamula `[Validated]` |
| D08 | The original Cloudflare Containers / Workers Paid selection is historical; Azure Free is the active target. | Azure foundation is merged and deployed; the full API/data port remains in progress. | 2026-12-21 | @cyrusjamula and Azure rollout evidence `[Validated - current target]` |
| D09 | Approve architecture, design and test-case planning documents. | Owner explicitly selected approval of all three. | 2026-12-21 | @cyrusjamula `[Validated]` |
| D10 | Select invite-based traveler access (A) first, then external identity (B). | Owner explicitly said A first then B; external provider and timing are not selected. | 2026-12-21 | @cyrusjamula `[Validated - sequence; M04 proposed for B]` |

### Dependencies

| # | Dependency | Type | Status | Owner | Blocker? |
| --- | --- | --- | --- | --- | --- |
| DEP01 | Architecture, design and test document approval | Approval | Approved 2026-12-21 | @cyrusjamula | No; gate satisfied |
| DEP02 | Azure subscription, resource group, Static Web App, preview/production resources, DNS and cost limits | Infrastructure | Azure production/preview are provisioned and public DNS/routing is verified; authenticated data/recovery remain open | @cyrusjamula | Yes, for M01 production |
| DEP03 | Singapore source inventory/access and owner real-data reconciliation | Data | Unknown; no source in repository | @cyrusjamula | Yes, for M02 real import only |
| DEP04 | Provider availability, sandbox credentials and scopes (M06) | External | Unknown | @cyrusjamula | Yes, for each live integration; synthetic tests do not require live credentials |
| DEP05 | Owner-approved OTLP collector/destination and safe retention/cost policy | Observability | Unknown; local/test collector can support development | @cyrusjamula | Yes, for M01 production export |
| DEP06 | Travel notification transport and retry/idempotency contract | Internal | In progress; Travel schedules, tracks and owns delivery | @cyrusjamula | Yes, for M07 live delivery |

### Constraints

| # | Constraint | Type | Source |
| --- | --- | --- | --- |
| C01 | At the initial audit no application, test framework, CI or migrations existed. M01 foundation, tests and CI now exist; public Azure routing/DNS is verified, while authenticated data/recovery remain separate gates. | Technical | Initial `HEAD`, current working tree and public routing evidence, 2026-12-26 |
| C02 | GitHub milestones M01-M08 exist; issue #2 is open and assigned to M02. | Planning | GitHub API inventory, 2026-12-22; supersedes the 2026-12-21 no-milestone observation |
| C03 | PWA, API-first, server-side authorization, Azure Free, MCP and low overhead are current direction; Cloudflare is the legacy/local reference. | Technical | [README proposed architecture](../README.md#proposed-architecture) |
| C04 | No production data, booking references, PII or credentials in Git; use synthetic/redacted fixtures. | Privacy | [README privacy rules](../README.md#privacy-security-and-data-ownership) |
| C05 | .NET is preferred; Azure managed Functions is the active host. The legacy Cloudflare Worker adapter is confined to local/legacy bindings. | Technical / cost | @cyrusjamula preference; [Azure hosting](azure-hosting.md) |
| C06 | OTel is required; no sensitive data in telemetry, and an OTLP collector/retention is not assumed. | Observability / privacy | @cyrusjamula; [Microsoft .NET OTel](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/observability-with-otel) |

### Stakeholders

| Role | Name | Involvement |
| --- | --- | --- |
| Decision owner / approver | @cyrusjamula | Approves three docs, phase priorities and open decisions; provides Singapore access if appropriate. |
| Planning / coordination | GitHub Copilot | Drafts docs, coordinates bounded work after authorization; does not approve on the owner's behalf. |
| Travel owner | @cyrusjamula | Owns scope, data, access, notifications and Azure resources for this project. |

## 5. Failure Conditions

| # | Type | Assumption at risk | Deviation signal | Escalation action | Severity |
| --- | --- | --- | --- | --- | --- |
| FC01 | Authorization | Trip roles and revocable sessions protect every protected surface. | Anonymous/cross-trip access succeeds, or logout retains private data. | Stop affected phase; report to @cyrusjamula; no real data until access is fixed. | Critical |
| FC02 | Data model | Singapore import is repeatable and source provenance is distinguishable. | Real data appears in Git, duplicate rows occur, or a conflict becomes confirmed silently. | Stop import; escalate to @cyrusjamula; use only synthetic fixtures until source and reconciliation are approved. | Critical |
| FC03 | Integration | Provider contracts and Cloudflare limits match proposed assumptions. | Provider authorization fails, account limits are exceeded, or a dependency is unavailable. | Stop that integration/deployment, surface cost or availability impact to @cyrusjamula; do not silently bypass. | Major |
| FC04 | Process/workflow | Offline and concurrent edits do not silently lose data. | Same revision overwrites another edit or reconnect duplicates an action. | Stop M04 affected behavior; obtain @cyrusjamula approval of conflict policy; never choose a silent winner. | Major |
| FC05 | Data model / integration | OTel stays privacy-safe and covers major operations. | A sensitive sentinel appears in a signal, the API/edge trace cannot correlate, or a major operation emits no measurement. | Stop affected release; fix instrumentation/privacy allowlist and escalate to @cyrusjamula if export/retention costs or destination block release. | Critical |

**Worst Misinterpretation Test:** A blank or unverified reservation must not count as confirmed; an invite must not give access to all trips; a template must not clone private documents; MCP read access must not imply write or external-action access; an offline cache must not retain private trip data after logout. The negative criteria above explicitly exclude these interpretations.

## 6. Ambiguity Audit

**Executor persona:** AI agent with no prior repository context. **Audit date:** 2026-12-21.

| # | Type | Question | Resolution | Confidence |
| --- | --- | --- | --- | --- |
| AMB01 | Ownership | Who approves and when can coding start? | @cyrusjamula approved all three docs on 2026-12-21; implementation may start, with phase-specific decisions still explicit. | H |
| AMB02 | Definitional | Are M01-M08 GitHub milestones or implemented features? | M01-M08 are real GitHub milestones; M01-M05 have local implementations, M06 is closed/manual-only, M07 has local foundations and M08 is planned. Issue #2 is open and assigned to M02. This supersedes the 2026-12-21 no-milestone observation. | H |
| AMB03 | Behavioral | Can a trip member read all trips or share protected documents? | No by default; explicit per-trip roles and protected document access; identity/role proposals require A01. | M |
| AMB04 | Temporal | When should real Singapore migration happen? | After M01 secure foundation and synthetic M02 reconciliation, plus owner source approval; no real data in Git. | H |
| AMB05 | Precedence | Which proposal wins if privacy conflicts with offline convenience or provider action? | Privacy/explicit approval wins; A04 remains for owner decisions before each affected phase. | H |
| AMB06 | Technical | How can .NET coexist with Cloudflare Workers, and does broad measurement imply collecting PII? | .NET API/PWA plus a thin Worker/bindings adapter; hosting and invite-first identity are selected, B remains A01 and export policy A05. OTel measures operations but never private data. | H |

**Zero-Question Score:** 0 unowned/unbounded questions. Approval decisions A01-A06 are explicitly owned and time-bounded below; the document remains draft for that approval.

## 7. Implementation Guidance

### Suggested Approach

1. After document approval, start M01 only; establish .NET API/PWA, a deployed Worker/D1/R2 vertical slice, disposable migrations, core auth (bootstrap/onboarding, sessions, recovery, revocation and shared role enforcement), health, OTel and checks before trip data.
2. Complete M02 synthetic import/reconciliation and separately approve real Singapore sources. Reconcile counts, relationships, sources and conflicts with the owner; never treat the README as a source dataset.
3. Generalize to M03 after M01/M02 foundations; then M04 offline/collaboration, M05 MCP, M06 integrations, M07 reminders/archive as separate gates.
4. After approval, split work into bounded agent assignments (foundation/security, data/import, UI/PWA, and tests) only where paths and interfaces are independent; re-integrate and verify before marking a milestone complete.

### Known Risks

| Risk | Likelihood | Impact | Mitigation |
| --- | --- | --- | --- |
| Source inventory is missing | H | High | Synthetic import first; owner checklist before real data. |
| Cloudflare account/limits differ from proposal | M | High | Verify before production; document explicit cost ceiling. |
| Offline or MCP handling leaks data | M | High | Default-deny, least privilege, revocation and test sentinels. |
| Notification transport or provider APIs are unavailable | M | High | Keep Travel scheduling/deduplication separate from delivery; surface unavailable transport explicitly and use import-only fallback where a provider API is unavailable. |

### Milestones / Checkpoints

| # | Milestone | Checkpoint criteria | Engineer-weeks |
| --- | --- | --- | --- |
| M01 | Bootstrap and auth | Core auth, role matrix, deployed Azure/Cosmos path, OTel and restore evidence pass before real trip data. | 3-5 |
| M02 | Singapore | Synthetic import and manual readiness are implemented; owner-only import/document authorization and owner real-data checklist remain gates. | 2-4; real data depends on source access |
| M03 | Multi-trip | Isolation, lifecycle, templates and membership/role revocation verified. | 2-3 |
| M04 | PWA/collaboration | Offline/privacy, role-aware replay and concurrency gates pass. | 4-6 |
| M05 | MCP | Authenticated scopes, consequential approval and reuse of M01/M03 authorization pass. | 2-4 |
| M06 | Integrations | Closed/manual-only; fixture-tested adapters and fallback are in scope, while live access is a separate owner decision. | Closed |
| M07 | Reminders/archive | Travel delivery contract, reminder failures, source freshness and restoration pass. | 3-5 |
| M08 | Existing-trip import | Calendar/PDF, owner confirmation and rollback foundations are merged; optional TripIt API and real owner-source verification remain separate. | Live gates depend on source and $0 eligibility |

**Planning estimate:** The original 23-45 engineer-week estimate was a planning assumption, not a measured forecast. Current GitHub milestones have no due dates; the generated chart now shows dependency order, not elapsed-time estimates. M01 protected release credentials and recovery are the shared live gate. M02 manual readiness and M08 import foundations can proceed independently; M03 live verification depends on protected accounts, while M04/M05/M07 live provider/device/notification work remains owner-gated. Do not promise a real Singapore migration before source access or a live TripIt/ChatGPT connection before owner approval and verification.

### Autonomous-agent schedule and Gantt

**Current plan:** Run independent local/fixture lanes in parallel, then collect exact revision and sanitized live evidence for each milestone gate. M06 is closed/manual-only and does not block later milestones. M08 import/preview/commit foundations are merged; live TripIt qualification and sanitized owner data remain separate. The Gantt anchor is 2026-12-26 and its short bars are illustrative only; GitHub has no milestone due dates. External source access, physical-device receipts, protected release credentials and live provider/notification approvals can add an unbounded delay.

<!-- roadmap:status:start -->
Last GitHub refresh: **2026-12-31 07:39 UTC**. 2 issue(s) are not mapped to M01-M08: [#219](https://github.com/Jamula/Travel/issues/219), [#220](https://github.com/Jamula/Travel/issues/220).

| Milestone | GitHub milestone | Issues closed | Open issues | Status | Last closure (UTC) |
| --- | --- | --- | --- | --- | --- |
| M01 | [#1](https://github.com/Jamula/Travel/milestone/1) (open) | 0/18 | [#15](https://github.com/Jamula/Travel/issues/15), [#16](https://github.com/Jamula/Travel/issues/16), [#17](https://github.com/Jamula/Travel/issues/17), [#18](https://github.com/Jamula/Travel/issues/18), [#43](https://github.com/Jamula/Travel/issues/43), [#45](https://github.com/Jamula/Travel/issues/45), [#49](https://github.com/Jamula/Travel/issues/49), [#50](https://github.com/Jamula/Travel/issues/50), [#51](https://github.com/Jamula/Travel/issues/51), [#52](https://github.com/Jamula/Travel/issues/52), [#53](https://github.com/Jamula/Travel/issues/53), [#70](https://github.com/Jamula/Travel/issues/70), [#109](https://github.com/Jamula/Travel/issues/109), [#110](https://github.com/Jamula/Travel/issues/110), [#185](https://github.com/Jamula/Travel/issues/185), [#186](https://github.com/Jamula/Travel/issues/186), [#191](https://github.com/Jamula/Travel/issues/191), [#192](https://github.com/Jamula/Travel/issues/192) | Azure release, DNS, ASF onboarding and recovery gates | — |
| M02 | [#2](https://github.com/Jamula/Travel/milestone/2) (open) | 0/10 | [#2](https://github.com/Jamula/Travel/issues/2), [#12](https://github.com/Jamula/Travel/issues/12), [#20](https://github.com/Jamula/Travel/issues/20), [#39](https://github.com/Jamula/Travel/issues/39), [#41](https://github.com/Jamula/Travel/issues/41), [#54](https://github.com/Jamula/Travel/issues/54), [#55](https://github.com/Jamula/Travel/issues/55), [#71](https://github.com/Jamula/Travel/issues/71), [#72](https://github.com/Jamula/Travel/issues/72), [#90](https://github.com/Jamula/Travel/issues/90) | Synthetic import and manual readiness; real Singapore import gate | — |
| M03 | [#3](https://github.com/Jamula/Travel/milestone/3) (open) | 1/7 | [#19](https://github.com/Jamula/Travel/issues/19), [#56](https://github.com/Jamula/Travel/issues/56), [#57](https://github.com/Jamula/Travel/issues/57), [#73](https://github.com/Jamula/Travel/issues/73), [#74](https://github.com/Jamula/Travel/issues/74), [#75](https://github.com/Jamula/Travel/issues/75) | In progress (GitHub); Local implementation; production verification gate | 2026-12-23 |
| M04 | [#4](https://github.com/Jamula/Travel/milestone/4) (open) | 0/12 | [#13](https://github.com/Jamula/Travel/issues/13), [#21](https://github.com/Jamula/Travel/issues/21), [#22](https://github.com/Jamula/Travel/issues/22), [#58](https://github.com/Jamula/Travel/issues/58), [#59](https://github.com/Jamula/Travel/issues/59), [#60](https://github.com/Jamula/Travel/issues/60), [#61](https://github.com/Jamula/Travel/issues/61), [#62](https://github.com/Jamula/Travel/issues/62), [#63](https://github.com/Jamula/Travel/issues/63), [#64](https://github.com/Jamula/Travel/issues/64), [#65](https://github.com/Jamula/Travel/issues/65), [#179](https://github.com/Jamula/Travel/issues/179) | Local implementation; OIDC and device E2E gates | — |
| M05 | [#5](https://github.com/Jamula/Travel/milestone/5) (open) | 0/7 | [#24](https://github.com/Jamula/Travel/issues/24), [#66](https://github.com/Jamula/Travel/issues/66), [#67](https://github.com/Jamula/Travel/issues/67), [#76](https://github.com/Jamula/Travel/issues/76), [#77](https://github.com/Jamula/Travel/issues/77), [#92](https://github.com/Jamula/Travel/issues/92), [#93](https://github.com/Jamula/Travel/issues/93) | Local MCP; ChatGPT integration gate | — |
| M06 | [#6](https://github.com/Jamula/Travel/milestone/6) (closed) | 1/1 | — | Closed | 2026-12-22 |
| M07 | [#7](https://github.com/Jamula/Travel/milestone/7) (open) | 2/8 | [#23](https://github.com/Jamula/Travel/issues/23), [#68](https://github.com/Jamula/Travel/issues/68), [#69](https://github.com/Jamula/Travel/issues/69), [#78](https://github.com/Jamula/Travel/issues/78), [#79](https://github.com/Jamula/Travel/issues/79), [#94](https://github.com/Jamula/Travel/issues/94) | In progress (GitHub); Scheduling/archive foundations; live delivery gate | 2026-12-28 |
| M08 | [#8](https://github.com/Jamula/Travel/milestone/8) (open) | 1/14 | [#80](https://github.com/Jamula/Travel/issues/80), [#81](https://github.com/Jamula/Travel/issues/81), [#82](https://github.com/Jamula/Travel/issues/82), [#83](https://github.com/Jamula/Travel/issues/83), [#84](https://github.com/Jamula/Travel/issues/84), [#85](https://github.com/Jamula/Travel/issues/85), [#86](https://github.com/Jamula/Travel/issues/86), [#88](https://github.com/Jamula/Travel/issues/88), [#89](https://github.com/Jamula/Travel/issues/89), [#95](https://github.com/Jamula/Travel/issues/95), [#99](https://github.com/Jamula/Travel/issues/99), [#111](https://github.com/Jamula/Travel/issues/111), [#197](https://github.com/Jamula/Travel/issues/197) | In progress (GitHub); Local import/preview/commit foundations; live source/provider gates | 2026-12-27 |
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

| Workstream | Autonomy / overlap | Gate |
| --- | --- | --- |
| M01 | Protected credentials/release, recovery, ASF/coverage and OTel evidence are parallel workstreams. | Public routing/DNS are verified; authenticated Cosmos/MCP and recovery remain separate live gates. |
| M02/M03 | Manual readiness/import and multi-trip verification can overlap; real Singapore data is separate from synthetic completion. | Owner source access and reconciliation; per-trip membership/roles and protected live accounts. |
| M04/M05 | PWA/collaboration and MCP can overlap; external identity (B) follows invite-based access (A). | B must preserve trip membership; MCP reuses auth and approval scopes. Real providers/devices and ChatGPT remain separate gates. |
| M06 | Closed/manual-only; fixture-tested adapters and fallback are in scope. | Live provider credentials/scopes are separately out of scope unless the owner approves a new gate. |
| M07 | Scheduling, freshness and archive foundations are merged; live delivery remains separate. | Interface, idempotency/retry and owner-approved notification delivery gate. |
| M08 | Calendar/PDF import, preview/commit and E2E foundations are merged; adapter and live qualification continue separately. | Sanitized owner data and live TripIt access are separate from fixture tests; live processing requires $0 eligibility and owner approval. |

The chart uses an illustrative dependency anchor, not a kickoff or completion promise. No milestone due dates are set in GitHub; reforecast from actual issue/PR evidence rather than agent throughput assumptions.

## Open Tensions

| ID | Tension | Proposed resolution | Decision owner | Deadline |
| --- | --- | --- | --- | --- |
| A01 | Traveler-friendly access and later external identity. | Invite-based access (A) selected for M01; external identity (B) follows, proposed M04; choose B provider and timing. | @cyrusjamula | A selected; B before its implementation |
| A02 | Free-tier direction versus unverified hosting, DNS and operating limits. | Confirm Azure account/domains, environment split and cost/restore policy before production. | @cyrusjamula | Before M01 production access |
| A03 | First-trip value versus absent source inventory and sensitive data. | Synthetic fixture first; owner provides source and approves real import checklist. | @cyrusjamula | Before M02 real-data import |
| A04 | Offline convenience, concurrent edits and integrations versus privacy/explicit approval. | Approve sensitive offline and conflict policies, MCP consequential scope, and provider priorities before each phase. | @cyrusjamula | Before M04/M05/M06 respectively |
| A05 | Broad measurement versus sensitive data and telemetry costs. | OTel is required; approve an OTLP collector/destination, safe client telemetry, volume/sampling and retention. | @cyrusjamula | Before M01 production export |
| A06 | Travel reminder scheduling versus notification transport; provider APIs may not exist. | Travel schedules, deduplicates, tracks and owns delivery/retry through a documented interface. For M06, owner approves import-only fallback for unavailable APIs. | @cyrusjamula | Before M07 delivery / each M06 live adapter |

## Assumption Registry

| # | Assumption | Section | Confidence | Evidence | What would invalidate |
| --- | --- | --- | --- | --- | --- |
| A-S01 | The active Azure Free stack can meet account, Cosmos and cost constraints. | Context / architecture | M | Azure Static Web Apps Free and Cosmos Free Tier are active; public routing is verified, but authenticated data/recovery remain separate gates. | A deployed transaction/OTel slice fails or storage/other metered usage exceeds the $0 boundary; revise before production. |
| A-S02 | The traveler group can approve an explicit per-trip role model without ChatGPT accounts. | M01 / M04 | M | README calls for traveler-friendly, permission-based access; owner selected invite-first, external later; provider open. | Owner requires a different permission model or B provider cannot preserve membership. |
| A-S03 | Singapore sources are obtainable outside Git and can be reconciled with the owner. | M02 | M | README names Singapore; no source inventory/access is verified. | Source cannot be provided or expected counts differ; revise import scope. |
| A-S04 | Offline sensitive data is opt-in and default private caches are empty. | M04 | M | README requests thoughtful offline behavior; this policy is proposed. | Owner approves a different cache policy; revise privacy tests. |
| A-S05 | A safe OTLP collector and volume/retention policy can be approved without private data. | M01 / all milestones | M | Owner requires OTel; no collector, limits or approved policy is known. | Owner selects a different collector/policy; update measurement and security tests. |
| A-S06 | Travel notification delivery can use a documented adapter contract; unavailable provider APIs can use an owner-approved import fallback. | M06 / M07 | M | Travel owns notifications; provider APIs and transport availability are unverified. | Notification transport or provider alternatives are unavailable; revise the milestone schedule and fallback. |

`[ASSUMPTION-HEAVY: 6 unvalidated M-confidence assumptions; owner sign-off is required before affected implementation, not before documentation review.]`

## Adversarial Self-Critique

### Weakness 1: The initial source inventory is absent

- **Assumption:** Singapore can be reconciled from an owner-provided inventory.
- **If wrong:** The executor could invent data or claim a real migration without evidence.
- **Watch:** Any M02 completion claim without synthetic reconciliation evidence and owner real-data approval.

### Weakness 2: Roadmap labels may be mistaken for issue tracking

- **Assumption:** M01-M08 are linked to GitHub milestones and issues.
- **If wrong:** Work could be assigned to nonexistent issue IDs or milestones.
- **Watch:** Use the generated milestone/issue links in this design and README; do not invent GitHub objects.

### Weakness 3: PWA/MCP convenience may bypass security

- **Assumption:** Shared service-layer authorization and conservative offline behavior are implementable.
- **If wrong:** PWA caches or MCP could expose a trip to a different member or retain private content.
- **Watch:** Missing negative tests for revocation, logout, cross-trip access or unapproved external action.

### Weakness 4: Broad telemetry could disclose private data

- **Assumption:** An allowlist and sentinel tests can cover measurement without collecting sensitive data.
- **If wrong:** Telemetry could expose trip contents or identifiers or incur unapproved costs.
- **Watch:** Any sensitive sentinel in logs, metrics or spans; unbounded attributes or an unapproved OTLP destination.

### Weakness 5: The estimate depends on external access

- **Assumption:** Provider APIs, Travel's notification transport and Singapore sources become available during their phases.
- **If wrong:** The two-engineer estimate could expand or a milestone could need an owner-approved fallback.
- **Watch:** Missing sandbox credentials, undefined notification interface or absent source inventory at each phase gate.

## Revision Triggers

1. GitHub issues or milestones are created, closed or reclassified: update the inventory and traceability in all three docs; do not silently replace roadmap labels with issue IDs.
2. The owner provides Singapore source inventory or changes document inclusion: revise M02 requirements, fixture expectations and migration checklist.
3. The owner changes stack, traveler identity, roles, offline policy or MCP/provider scope: revise affected milestone criteria, architecture decisions and tests before coding those phases.
4. Cloudflare account limits, DNS, costs or provider availability differ: revise infrastructure constraints and affected milestone gates before production.

## Appendix

- [Architecture](architecture.md), [test cases](test-cases.md), and the [project README](../README.md) are the planning sources.
- GitHub inventory refreshed 2026-12-22: [issue #2](https://github.com/Jamula/Travel/issues/2) is mapped to M02; [milestones](https://github.com/Jamula/Travel/milestones) M01-M08 exist. [PR #1](https://github.com/Jamula/Travel/pull/1) is merged documentation work.
