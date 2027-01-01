# M01: ASF and operational evidence

This page separates Travel-owned implementation, public GitHub monitoring,
Azure OTel, and external ASF gates. It does not grant activation, transfer
ownership, or authorize paid services. GitHub issues remain the acceptance
record; a local test or a public liveness response is not proof of an
authenticated or live-verified milestone.

| Lane | Travel tracking | Evidence boundary |
| --- | --- | --- |
| ASF onboarding | [#18](https://github.com/Jamula/Travel/issues/18), [#52](https://github.com/Jamula/Travel/issues/52), [#70](https://github.com/Jamula/Travel/issues/70) | External [SoftwareFactory #316](https://github.com/Jamula/SoftwareFactory/issues/316) remains open. Registration, disabled-at-rest operation, independent review, protected merge and rollback evidence belong to the factory lane. Travel retains data, access, notifications and Azure resources. See [ASF policy and evidence](m01-asf.md). |
| Exact-head coverage | [#53](https://github.com/Jamula/Travel/issues/53) | External [SoftwareFactory #347](https://github.com/Jamula/SoftwareFactory/issues/347) remains open. The owner confirmed `Travel.Api`, `Travel.Web` and `Travel.Azure` as production scope; local AppHost/gateway and legacy Worker are separate. Preserve both metric floors and the stronger active 98%/zero-drop rule. See [coverage](../infra/coverage/README.md). |
| Azure OTel | [#45](https://github.com/Jamula/Travel/issues/45) | Local fixtures can prove redaction and correlation behavior, not delivery to an approved live destination. Owner-approved destination, cost and retention are separate from public GitHub operational monitoring. See [OTel evidence](m01-otel.md). |
| Public monitoring | [#109](https://github.com/Jamula/Travel/issues/109) | GitHub Actions public checks and native notifications are the $0 baseline; no Azure monitoring, Log Analytics or external collector is provisioned. A synthetic failure and successful rerun must be observed separately from ordinary passing checks. See [monitoring and dashboard](m01-monitoring.md). |
| Public dashboard | [#110](https://github.com/Jamula/Travel/issues/110) | Publish exact revision, last success, failures and external gates without secrets or trip data. The dashboard must distinguish public liveness, authenticated readiness, OTel evidence, recovery and owner approvals; refresh and retention must be explicit. See [monitoring and dashboard](m01-monitoring.md). |

## Evidence vocabulary

- **Local:** synthetic tests or scripts were executed in a checkout; record
  the exact revision and command when available. This does not verify GitHub
  protection, a notification, or Azure telemetry.
- **Public GitHub:** a linked workflow run and its exact head verify public
  checks or an artifact. A green run alone does not prove an owner received
  an alert or that an authenticated environment is healthy.
- **Live Azure:** record a linked run/revision and sanitized observations for
  the particular surface. Public routing does not establish authenticated
  Cosmos, OTel export, owner bootstrap or recovery.
- **External/owner gate:** record the exact issue, dependency or owner decision;
  do not mark the lane complete while a required gate remains open.

The active [Travel ruleset](https://github.com/Jamula/Travel/rules/30005293)
currently permits squash only, requires review-thread resolution, enables
Copilot review on push, and sets 98% coverage with zero drop. It requires
GitHub Actions checks `checks`, `coverage` and `release-gates` on up-to-date PR
branches and reports zero required approving reviews. These settings
do not by themselves prove an independent human review, exact-head producer,
or a protected merge in ASF. The public [release run](https://github.com/Jamula/Travel/actions/runs/51164787361)
is not evidence of authenticated readiness or of any change in this lane.
External #347 also records that the owner has not selected a first pilot
issue; the owner must separately authorize Stage 2 before a bounded issue is
used to demonstrate the factory workflow.

Release lane issues [#15](https://github.com/Jamula/Travel/issues/15),
[#17](https://github.com/Jamula/Travel/issues/17),
[#43](https://github.com/Jamula/Travel/issues/43),
[#49](https://github.com/Jamula/Travel/issues/49),
[#50](https://github.com/Jamula/Travel/issues/50), and
[#51](https://github.com/Jamula/Travel/issues/51) are separate from this
evidence page. See [Azure hosting](azure-hosting.md) for deployment and
operator prerequisites.
