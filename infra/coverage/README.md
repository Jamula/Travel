# Travel release coverage

Run from a clean checkout with PowerShell 7 and a stable .NET 10 SDK:

```powershell
pwsh -File infra/coverage/measure.ps1 -OutputDirectory path-to-new-results-directory
```

Use a new output directory outside the checkout. The command restores pinned
Coverlet tooling, rebuilds Release, and unions the API, Web, and Azure Functions
MSTest coverage. It prints and saves `coverage-receipt.json` beside the raw
Cobertura and Coverlet JSON reports. It exits unsuccessfully if the exact-head
receipt is invalid or either line or branch coverage is below 95%, without
discarding the measured counts. Use synthetic data only; the command refuses
to run when `TRAVEL_TEST_COSMOS` is configured.

The measured production scope is `Travel.Api`, `Travel.Web`, and `Travel.Azure`.
It does not include the local Aspire AppHost or development gateway, nor the
legacy Worker or JavaScript. Their existing validation is unchanged.

To recheck a receipt against a specific Travel commit or run the gate fixtures:

```powershell
pwsh -File infra/coverage/verify.ps1 -Receipt path-to-coverage-receipt.json -ExpectedCommit (git rev-parse HEAD)
pwsh -File infra/coverage/verify.test.ps1
```

This local receipt is not a protected check or enforcement of the GitHub 98%
minimum and zero-drop ruleset. It does not publish to GitHub, change any workflow
or rule, or authorize deployment or SoftwareFactory activation. See
[Jamula/SoftwareFactory#347](https://github.com/Jamula/SoftwareFactory/issues/347).
