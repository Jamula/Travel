# Travel release coverage

Run from a clean checkout with PowerShell 7 and a stable .NET 10 SDK:

```powershell
pwsh -File infra/coverage/measure.ps1 -OutputDirectory path-to-new-results-directory
```

Use a new output directory outside the checkout. The command restores pinned
Coverlet tooling, rebuilds Release, and unions the API, Web, and Azure Functions
MSTest coverage. It prints and saves `coverage-receipt.json` beside the raw
Cobertura, Coverlet JSON and TRX reports. The receipt has `commitOid`, separate
covered/total `lines` and `branches` counts, independent 95% `floors`, producer
tool/version and .NET SDK, and the raw Cobertura filename and SHA-256. It exits
unsuccessfully if the exact-head receipt is invalid, either metric is below 95%,
or the raw report is missing, stale or inconsistent, without discarding the
measured counts. Use synthetic data only; the command refuses to run when
`TRAVEL_TEST_COSMOS` is configured.

The measured production scope is `Travel.Api`, `Travel.Web`, and `Travel.Azure`.
It does not include the local Aspire AppHost or development gateway, nor the
legacy Worker or JavaScript. Their existing validation is unchanged. The
owner-confirmed source and exclusive lane are recorded in
[Jamula/SoftwareFactory#347](https://github.com/Jamula/SoftwareFactory/issues/347);
the local baseline on `6d190adb4dd67c2726e421ce4f4a46242cb0a12e1240444e1db9be49e06aadf1`
was 4,012/5,074 lines (79.07%) and 3,816/5,865 branches (65.06%), not passing
evidence. The 167 passing tests and one opt-in Cosmos-emulator skip are separate
from gate enforcement.

To recheck a receipt against a specific Travel commit or run the gate fixtures:

```powershell
pwsh -File infra/coverage/verify.ps1 -Receipt path-to-coverage-receipt.json -ExpectedCommit (git rev-parse HEAD)
pwsh -File infra/coverage/verify.test.ps1 -Report path-to-new-coverage-gate-tests.json
```

`-Report` is optional; the fixtures also exit nonzero for any mismatch. They
independently prove below-floor failure for lines and branches, exact floors,
missing/stale receipts and raw reports, and receipt/raw count integrity. The
schema-2 receipt requires a raw SHA-256; regenerate older receipts that lack it.

In `M01 checks`, the separate `coverage` job runs these fixtures and measures
the exact PR head (not the merge commit), or the exact push/dispatch SHA. The
`travel-coverage` artifact retains `measurement/coverage-receipt.json`, raw
reports and `coverage-gate-tests.json` for 14 days, including below-floor runs.
Hosted receipts add the GitHub repository, run ID, attempt, workflow/job, event,
and exact attempt URL; a local receipt does not claim a hosted run. The raw
report is validated against its receipt hash and counts; a missing or stale
artifact fails closed. The `coverage` job is a producer and a 95% gate, not
evidence that it is protected. The active
[repository ruleset 30005293](https://github.com/Jamula/Travel/rules/30005293)
separately specifies **98% minimum / zero drop** and does not contain a required
coverage status check; the organization default branch ruleset also does not.
The producer and hosted evidence must be independently verified, and an owner
with settings authority must protect the exact `coverage` job if required. No
ruleset or settings are changed by these scripts, and they do not authorize
deployment or SoftwareFactory activation.

An independent verifier may check a downloaded artifact in a different Actions
job or run. It validates any supplied hosted provenance without implicitly
comparing it to its own run. Pass `-ExpectedProducerRun <id>`,
`-ExpectedProducerAttempt <number>` and/or `-ExpectedProducerJob <job>` to
require a specific producer; `-CurrentProducer` is reserved for the producing
job and checks its own run, attempt and job.

PR checkout reads `pull_request.head.sha` from the saved event payload and
compares it to the current PR head returned by GitHub before fetching. If the
head changed (including on a rerun), the job fails closed rather than
associating another commit with that event. It verifies both `FETCH_HEAD` and
the checked-out `HEAD`. Run the shell fixture locally with
`bash infra/coverage/exact-head.test.sh`.
