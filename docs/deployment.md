# Legacy Cloudflare deployment and first-run verification

This guide documents the historical Cloudflare deployment path. Azure Free is the active target; see [Azure hosting](azure-hosting.md) for the current resources, release workflow and remaining gates.

## Current evidence

- GitHub release [`v0.1.0`](https://github.com/Jamula/Travel/releases/tag/v0.1.0) exists and points to merged `main`. A GitHub Release is not a Cloudflare deployment.
- The repository previously had CI and Wrangler dry-run checks but no workflow that deploys. The manual `Deploy Travel` workflow is now provided; it does not run automatically.
- `https://travel.jamula.net` did not resolve in DNS during verification. GitHub listed no deployment records or `preview`/`production` environments; only `copilot` was listed. No live Cloudflare account, D1 database IDs, R2 resources, DNS, secrets or OTLP endpoint were verified.
- The `M01 checks` and `Release gates` workflows previously reported `startup_failure` without jobs/logs. GitHub's workflow annotation identified unpinned actions; all external actions are now pinned to full commit SHAs, and a release gate verifies that policy.
- Checkout pre-initializes SHA-256 Git and fetches the exact event SHA (or resolves an explicitly supplied ref to an immutable commit). This repository exposes 64-character commit IDs, which checkout v4 otherwise interprets as a branch name; the workflows use Git directly and verify `HEAD` rather than following a mutable ref. Deployment consumes the commit resolved by its gates, including after approval waits.

## Configure GitHub and Cloudflare

1. Confirm the Cloudflare account has Workers Paid/Containers access and that `jamula.net` is a Cloudflare-managed zone if using the `travel.jamula.net` custom domain.
2. Create separate D1 databases and private R2 buckets for preview and production, for example:

   ```powershell
   npx wrangler d1 create travel-preview
   npx wrangler d1 create travel-production
   npx wrangler r2 bucket create travel-documents-preview
   npx wrangler r2 bucket create travel-documents-production
   ```

3. GitHub `release` and `production` environments are configured with `cyrusjamula` as a required reviewer. Configure the `preview` environment if a separate preview approval policy is desired. The manual workflow accepts `main` or `v*` tags for production; preview can run from a branch. Deployments are serialized separately per environment and are never canceled by newer runs.
4. Configure environment secrets `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ACCOUNT_ID`, and `TRAVEL_BOOTSTRAP_SECRET` (a random value of at least 32 non-padding characters). Configure `TRAVEL_OTEL_AUTH` only when the approved collector requires authentication; removing it or disabling the endpoint deletes any prior Worker auth secret.
5. Configure `TRAVEL_PREVIEW_D1_ID` and `TRAVEL_PRODUCTION_D1_ID` as environment variables with the real D1 IDs. Set `TRAVEL_PREVIEW_ORIGIN` to the actual HTTPS preview origin, for example `https://travel-preview.<account-subdomain>.workers.dev`, and `TRAVEL_PRODUCTION_ORIGIN` to `https://travel.jamula.net`. Each deployment requires its own D1 ID and origin; no cross-environment defaults are used. Origins are canonicalized (lowercase hostname, no default HTTPS port). `TRAVEL_OTEL_ENDPOINT` is optional and must be an approved HTTPS collector URL.
6. Verify `travel.jamula.net` DNS/custom-domain configuration in Cloudflare. The production Wrangler config declares the custom domain; creating it requires access to the managed zone.
7. Run **Actions > Deploy Travel > Run workflow**, choose `preview` first, and inspect the exact commit and migration output. Promote production only after preview smoke tests and owner approval.

The workflow configures Worker secrets, applies D1 migrations, deploys the Worker/container, and requires a `200` from the selected origin's `/healthz` with bounded cold-start retries. Preview and production use separate account-wide container application names (`travel-api-preview` and `travel-api-production`). The workflow does not provision D1/R2, configure DNS outside the Worker custom-domain integration, create GitHub environment reviewers, or claim production verification. It does not run automatically from release publication.

## Release gates

- The repository's [default-branch ruleset](https://github.com/Jamula/Travel/rules/30005293) requires GitHub Actions checks `checks`, `coverage` and `release-gates` before squash merge into `main`. The ruleset requires up-to-date branches; a failed, pending or missing check cannot be bypassed by an older successful run. The repository's [tag ruleset](https://github.com/Jamula/Travel/rules/30155421) independently requires `release-gates` for `v*` tag creation.
- `M01 checks` runs once on pull requests and on pushes to `main`; `Release gates` also runs for `v*` tags and is called by publication/deployment. Both can be dispatched manually, including by the roadmap workflow because `GITHUB_TOKEN`-authored pushes and PRs do not trigger the usual events. Superseded PR runs are canceled, but a new revision must pass its own checks. Different explicit release refs have separate concurrency groups. The PR checkouts use the exact 64-character PR head, not the synthetic merge commit.
- `checks` owns tooling fixtures (including monitoring and CI policy), managed Azure Functions packaging and the ARM64 container image. `coverage` separately instruments the exact-head .NET tests and preserves its evidence. `release-gates` owns functional .NET tests, Worker/MCP tests and the complete browser suite (including first-owner bootstrap, MCP compatibility and latency); these are not repeated in `checks`. Live monitoring runs only on schedule or manual dispatch from `main`, not on PRs.
- The gate runs .NET functional tests, Worker/configuration tests, an explicit real-browser owner bootstrap/trip/invitation gate, MCP protocol/schema/authorization/approval tests, and fixed p95 latency ceilings. It also publishes the PWA and cross-publishes the API for Linux ARM64 and validates Wrangler configuration.
- MCP compatibility covers `2025-03-26`, `2025-06-18`, and `2025-11-25`, exact tool names and required fields, trip/role boundaries, stale revisions, idempotency and exact consequential-action approval. External actions remain simulated and never book or pay.
- Initial latency ceilings are `750 ms` for health, `1000 ms` for MCP tool discovery and `1000 ms` for MCP trip lookup, measured as p95 over 20 requests after 3 warmups. These are isolated CI regression ceilings, not production SLOs; revise them only with measured evidence and owner approval.
- The gate also compares against the recorded local p95 reference with a 3x regression budget and minimum CI noise floors (`200 ms` health, `300 ms` MCP operations). The effective ceiling is the lower of that budget and the absolute ceiling; this catches regressions before they reach the hard limit.
- The `Publish Travel release` workflow requires an existing `v*` tag, runs gates against that tag, and uses the GitHub `release` environment. The `Deploy Travel` workflow runs the same gates before promotion and uses `preview` or `production`. The owner is configured as reviewer on `release` and `production`.
- `v0.1.0` was published before these gates existed; it is not retroactively revalidated. Future tags must pass the required check before creation. A release is not a deployment, and failed gates must not be bypassed.

## Local first-run verification

```powershell
dotnet build Travel.sln
npm --prefix infra/worker ci
npx --prefix infra/worker playwright install chromium
npm --prefix infra/worker run test:e2e
npm --prefix infra/worker run test:release
```

Playwright starts isolated API, PWA and gateway processes on ports `5180`, `5181` and `5182`; it uses disposable data and a synthetic bootstrap secret. The test covers anonymous access, bootstrap, recovery-token display, trip creation and invitation acceptance by a separate browser context.

On Windows ARM64, if npm omits Wrangler's x64 native binary, install it explicitly for x64 emulation: `npm install --prefix infra/worker --no-save --force @cloudflare/workerd-windows-64@1.20261208.1`.

## Smoke checks after deployment

- Open `/` and `/help`; no authentication is required for those public PWA routes.
- `GET /healthz` must return `200` only when the API can reach D1; it must return `503` when the gateway is unavailable and never expose private data.
- `GET /api/v1/auth/session` must return `401` without a session.
- Complete owner bootstrap and traveler invitation with synthetic data in preview only. Production data must not be committed to Git.
- Confirm the deployed commit/tag and inspect Worker/container logs and OTel if a collector was configured.
