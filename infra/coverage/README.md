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
or either raw report is missing, stale or inconsistent, without discarding the
measured counts. The receipt also binds the final Coverlet JSON filename and
SHA-256 plus per-assembly branch counts; method line and branch entries are
validated and reconciled with Cobertura and the receipt. Source documents,
classes, methods, line hits and branch identities must agree; compiler-generated
branches without source lines are checked separately.
Coverlet 6.0.4 truncates a single `in` parameter signature in Cobertura but
preserves it in JSON. The verifier matches that known `InAttribute` case only
when the same document, class and method have one unambiguous raw signature;
other mismatches still fail.
The receipt's `tests` entries record passed and skipped counts and a SHA-256
for each of the three TRX reports. The verifier fails closed when an entry or
report is missing or stale, the run summary is not completed or records a
run-level error, no test passed, any test outcome is neither passed nor
skipped, or summary counters, test outcomes and receipt counts disagree.
Keep the TRX files beside the receipt. Receipts
without `trxSha256` must be regenerated, or rechecked with the verifier from
their own commit.
Use synthetic data only; the command refuses to run when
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
schema-2 receipt requires raw Cobertura and Coverlet SHA-256 values and assembly
branch counts; regenerate older receipts that lack them.
Hosted receipts are validated independently of the verifier's Actions
environment. To also pin a recheck to a known producer, pass `-ExpectedRun`
with inline JSON or a JSON file, for example
`-ExpectedRun '{"id":"123","attempt":1,"workflow":"M01 checks","job":"coverage"}'`.
Supported fields are `repository`, `id`, `attempt`, `workflow`, `job`, `event`,
`eventSha` and `url`; at least one must be supplied. The producer alone passes
`-CurrentRun` to require an exact match with its own Actions environment. A
hosted classification always requires valid run metadata; a local classification
must not carry it.
The equivalent producer aliases `-ExpectedProducerRun`, `-ExpectedProducerAttempt`,
`-ExpectedProducerJob` and `-CurrentProducer` are also supported for callers
that pin individual fields.

In `M01 checks`, the separate `coverage` job runs these fixtures and measures
the exact PR head (not the merge commit), or the exact push/dispatch SHA. The
`travel-coverage-<run-attempt>` artifact (for example `travel-coverage-2`)
retains `measurement/coverage-receipt.json`, raw reports and
`coverage-gate-tests.json` for 5 days (the effective repository retention
cap), including below-floor runs. The attempt suffix keeps a rerun's upload
distinct from earlier attempts.
Hosted receipts add the GitHub repository, run ID, attempt, workflow/job, event,
and exact attempt URL; a local receipt does not claim a hosted run. The raw
report is validated against its receipt hash and counts; a missing or stale
artifact fails closed. The `coverage` job is a producer and a 95% gate; it is
also a required GitHub Actions check on `main` under the active
[repository ruleset 30005293](https://github.com/Jamula/Travel/rules/30005293)
which separately specifies **98% minimum / zero drop**. The repository rule
also requires `checks` and `release-gates` and up-to-date PR branches. The
producer and hosted evidence must still be independently verified; these scripts
do not change rulesets or authorize deployment or SoftwareFactory activation.

PR checkout reads `pull_request.head.sha` from the saved event payload and
compares it to the current PR head returned by GitHub before fetching. If the
head changed (including on a rerun), the job fails closed rather than
associating another commit with that event. It verifies both `FETCH_HEAD` and
the checked-out `HEAD`. It captures the executing workflow revision's checkout
script, fixture/measurement tools and `.config/dotnet-tools.json` separately
from the PR checkout, so an unrebased head cannot change which checkout script
is tested, remove the gate tooling or select a different Coverlet version. The
measurement tool uses the PR checkout as its repository and build/test working
directory; it installs the captured manifest's pinned Coverlet version into an
isolated tool path and runs that executable directly. Local measurement defaults
to the repository manifest; `-ToolManifest` can explicitly select another
manifest. The shell and receipt fixtures run independently, so a shell failure
does not suppress the receipt fixture report. Run the shell fixture locally
with `bash infra/coverage/exact-head.test.sh`.
