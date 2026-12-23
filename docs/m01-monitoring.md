# M01: zero-cost operational monitoring

The [M01 operational monitoring workflow](https://github.com/Jamula/Travel/actions/workflows/monitoring.yml) is Travel's $0 baseline for public release health and owner-approved synthetic authenticated checks. It uses GitHub-hosted Actions, the native GitHub Actions dashboard and a native GitHub issue for owner-visible failures and recovery. The repository is public; do not treat a public Actions link or a public liveness response as proof of private application readiness. See [M01 evidence](m01-evidence.md), [#109](https://github.com/Jamula/Travel/issues/109) and [#110](https://github.com/Jamula/Travel/issues/110).

## Dashboard and evidence

- [Open the latest monitoring dashboard](https://github.com/Jamula/Travel/actions/workflows/monitoring.yml): select the latest `schedule` or `workflow_dispatch` run from `main`, then `monitor` and its job summary. The linked workflow page is stable; the latest run and attempt are linked in each generated report. `push` and `pull_request` runs test the scripts only and do not probe production or notify.
- The workflow publishes a generated Markdown report and matching sanitized JSON as a GitHub Actions artifact named `m01-monitoring-<run-id>-<attempt>`; artifact retention is **14 days**. The same Markdown is in the job summary and persists according to GitHub workflow/log retention; GitHub defaults are generally 90 days for public repositories but repository policy can change them. The GitHub alert issue and its comments are separate, durable GitHub issue history; no alert means no open monitoring incident, not that no failure ever occurred.
- The report includes the exact 64-character workflow checkout revision, public static/API revisions, an expected revision when verified or explicitly configured, latest verified production baseline, last successful check, latest five failures (including prior attempts when available), native alert issue and separate gates. Workflow history is queried for `main` only; this report does not claim to include expired history or reruns older than GitHub retains.
- Refresh is scheduled every six hours at minute 17 UTC (`17 */6 * * *`), plus manual dispatch on `main`. GitHub scheduling can be delayed during load or repository inactivity; do not infer continued health from an old report. The workflow uses a single concurrency group for default-branch live runs without cancelling an active run.

## Checks and external gates

| Check or gate | What is verified |
| --- | --- |
| Public liveness and build identity | `GET /` must return `200`; `/build.json` and `/api/live` must both contain the same exact 64-character revision, and `/api/live` must say `alive`. Anonymous `/api/v1/auth/session` and `/api/mcp` must return `401`. Redirects are not followed. |
| Expected revision | The workflow uses the latest successful `azure-deploy.yml` production job from `main` or a `v*` ref with both `Verify production Azure surface` and `Save verified production artifact for recovery` successful. An optional owner-controlled `MONITORING_EXPECTED_REVISION` overrides that lookup for comparison; invalid values fail. Without either, public static/API revisions must still match, but the report labels the production baseline unverified. An initial-bootstrap rollout does not count as a saved baseline. |
| Synthetic authenticated readiness | Disabled by default; explicitly enable only for an owner-approved, dedicated synthetic release account and trip. It verifies synthetic session/CSRF, persistence readiness (`/api/v1/health`), a fresh read-only MCP grant, tools list and `travel.get_trip` for the configured synthetic trip only, then revokes the temporary grant. Partial configuration, invalid credentials, mismatch or revocation failure fails closed. |
| Azure OTel | [#45](https://github.com/Jamula/Travel/issues/45) is separate. This GitHub workflow does not configure an exporter or report live Azure OTel collection, privacy filtering or traces. Local instrumentation tests are not live evidence. |
| Recovery | A saved production artifact is evidence of a release baseline, not recovery execution. Global-owner bootstrap and one-time recovery tokens belong to the operator; they are never collected or used here. See [Azure hosting and release](azure-hosting.md) and [#16](https://github.com/Jamula/Travel/issues/16). |
| Other owner/external gates | The owner must approve authenticated monitoring, configure protected credentials and verify native notification/recovery. ASF remains separately tracked in [#18](https://github.com/Jamula/Travel/issues/18), [Jamula/SoftwareFactory#316](https://github.com/Jamula/SoftwareFactory/issues/316) and [Jamula/SoftwareFactory#347](https://github.com/Jamula/SoftwareFactory/issues/347); it does not own Travel data or operations. |

## Owner configuration

Create or review a GitHub Actions environment named `monitoring`; use no required reviewer or delayed deployment rule for unattended runs. The workflow targets `main` only for live checks and has `contents: read`, `actions: read` and `issues: write`. Its `GITHUB_TOKEN` is used only against GitHub, never against the public production origin.

| Scope | Name | Use |
| --- | --- | --- |
| Repository or `monitoring` variable | `MONITORING_ORIGIN` | Optional; default `https://travel.jamula.net`. The only accepted alternatives are `https://blue-flower-061bd8910.5.azurestaticapps.net` and the default; no credentials, paths, redirects, private hosts or preview targets. |
| Repository or `monitoring` variable | `MONITORING_EXPECTED_REVISION` | Optional 64-character override; otherwise a saved verified production baseline is discovered automatically. |
| Repository or `monitoring` variable | `MONITORING_AUTHENTICATED_ENABLED` | Set to `true` only after owner approval and dedicated synthetic account setup. Disabled by default; missing enabled credentials are a failure. |
| `monitoring` environment secrets | `MONITORING_SESSION`, `MONITORING_CSRF` | Separate invited synthetic release-account session and matching CSRF token. Never put the global owner or a real traveler session here. |
| `monitoring` environment variable | `MONITORING_TRIP_ID` | Dedicated synthetic trip accessible to that account; never a real trip ID. The ID is sent only to the approved production origin and never appears in evidence or alerts. |
| Repository or `monitoring` variable | `MONITORING_OWNER` | GitHub username to assign and mention in the native alert; default `cyrusjamula`. The organization `Jamula` itself cannot be assigned an issue. The account must have access to the repository and GitHub notifications enabled. |

Follow [Azure hosting](azure-hosting.md) for operator setup and inviting a separate synthetic release account. Do not bootstrap a global owner or expose a recovery token through this workflow. Use a dedicated synthetic trip and read-only MCP scope; rotate the synthetic session/CSRF before expiry (14 days). The workflow mints a fresh token on each enabled run and revokes it in `finally`; it never writes it to GitHub outputs, artifacts or logs. If an external credential expires, the workflow explicitly fails.

## Prove notification and recovery

1. On `main`, open **Actions → M01 operational monitoring → Run workflow**. Set `synthetic_failure` to `true` and run it. Attempt 1 deliberately fails **after** the real checks; it still reports their separate outcomes. The native GitHub issue `M01 operational monitoring alert` is created/opened, assigned and mentions the configured owner. GitHub Actions also supplies native run-failure notifications; no external email, webhook or paid service is required.
2. The configured owner must dispatch attempt 1 to approve the deliberate failure; a different actor fails explicitly without generating the synthetic `#109` notification. The workflow also comments on [#109](https://github.com/Jamula/Travel/issues/109), explicitly mentioning `@MONITORING_OWNER` (default `@cyrusjamula`), and links the exact run/attempt. Confirm the owner actually receives the native issue/Actions notification. The dedicated alert and tracking comment record only fixed check names, the safe workflow link and timestamp, never response payloads, trip IDs or credentials. GitHub Actions email/watch settings can vary and are not the only proof.
3. Select **Re-run failed jobs** or **Re-run all jobs** on that **same** run. GitHub increments `run_attempt`; the deliberately injected failure is suppressed from attempt 2 onward, even though the original input remains `true`. The real public and owner-approved authenticated checks must still pass. A successful rerun comments on and closes the same dedicated issue (`completed`), posts an explicit recovery comment on `#109` only when that run's failure comment exists, and links the prior failed attempt in the report. Comments are idempotent per run and phase; repeated real failures keep the alert open. A fresh owner dispatch with `synthetic_failure=true` starts a new attempt 1 and can intentionally reopen the alert.
4. Keep the failing and successful run links and owner confirmation as live acceptance evidence; local tests simulate GitHub API responses and do not prove native delivery. Confirm accessibility of the public workflow summary and the 14-day artifact link, then attach evidence to [#109](https://github.com/Jamula/Travel/issues/109) and [#110](https://github.com/Jamula/Travel/issues/110). No tracking issue or milestone is closed by this workflow.

No Azure monitoring resource, Log Analytics workspace, Application Insights resource, external collector, metered exporter or paid dashboard is provisioned or required. GitHub-hosted Actions usage is subject to GitHub's public-repository included usage; the workflow uses no paid Azure service. If GitHub changes repository Actions permissions or issue notification access, those are owner/external gates and must be surfaced explicitly.

## Local validation

```powershell
node --test .github/scripts/monitoring.test.mjs
node .github/scripts/check-action-pins.mjs
```

The tests use synthetic fixtures and local GitHub API simulations. They cover public revision mismatches, anonymous boundaries, credential and response privacy, opt-in authenticated checks, cleanup failure, synthetic failure/rerun, GitHub history and alert creation/recovery. They are not live public or authenticated evidence.
