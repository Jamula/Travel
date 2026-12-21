# Deployment and first-run verification

## Current evidence

- GitHub release [`v0.1.0`](https://github.com/Jamula/Travel/releases/tag/v0.1.0) exists and points to merged `main`. A GitHub Release is not a Cloudflare deployment.
- The repository previously had CI and Wrangler dry-run checks but no workflow that deploys. The manual `Deploy Travel` workflow is now provided; it does not run automatically.
- `https://travel.jamula.net` did not resolve in DNS during verification. GitHub listed no deployment records or `preview`/`production` environments; only `copilot` was listed. No live Cloudflare account, D1 database IDs, R2 resources, DNS, secrets or OTLP endpoint were verified.
- The `M01 checks` workflow previously reported `startup_failure` without jobs/logs. The workflow now quotes the Node input and includes the Playwright gate; remote CI must be rerun after merge to verify the change.

## Configure GitHub and Cloudflare

1. Confirm the Cloudflare account has Workers Paid/Containers access and that `jamula.net` is a Cloudflare-managed zone if using the `travel.jamula.net` custom domain.
2. Create separate D1 databases and private R2 buckets for preview and production, for example:

   ```powershell
   npx wrangler d1 create travel-preview
   npx wrangler d1 create travel-production
   npx wrangler r2 bucket create travel-documents-preview
   npx wrangler r2 bucket create travel-documents-production
   ```

3. Create GitHub environments `preview` and `production`. Configure required reviewers on `production` and restrict production dispatch to trusted refs. The manual workflow accepts `main` or `v*` tags for production; preview can run from a branch.
4. Configure environment secrets `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ACCOUNT_ID`, and `TRAVEL_BOOTSTRAP_SECRET` (a random value of at least 32 characters). Configure `TRAVEL_OTEL_AUTH` only when the approved collector requires authentication.
5. Configure `TRAVEL_PREVIEW_D1_ID` and `TRAVEL_PRODUCTION_D1_ID` as environment variables with the real D1 IDs. Set `TRAVEL_PREVIEW_ORIGIN` to the actual HTTPS preview origin, for example `https://travel-preview.<account-subdomain>.workers.dev`. `TRAVEL_OTEL_ENDPOINT` is optional and must be an approved HTTPS collector URL.
6. Verify `travel.jamula.net` DNS/custom-domain configuration in Cloudflare. The production Wrangler config declares the custom domain; creating it requires access to the managed zone.
7. Run **Actions > Deploy Travel > Run workflow**, choose `preview` first, and inspect the exact commit and migration output. Promote production only after preview smoke tests and owner approval.

The workflow configures Worker secrets, applies D1 migrations, and deploys the Worker/container; it does not provision D1/R2, configure DNS outside the Worker custom-domain integration, create GitHub environment reviewers, or claim production verification. It does not run automatically from release publication.

## Local first-run verification

```powershell
dotnet build Travel.sln
npm --prefix infra/worker ci
npx --prefix infra/worker playwright install chromium
npm --prefix infra/worker run test:e2e
```

Playwright starts isolated API, PWA and gateway processes on ports `5180`, `5181` and `5182`; it uses disposable data and a synthetic bootstrap secret. The test covers anonymous access, bootstrap, recovery-token display, trip creation and invitation acceptance by a separate browser context.

On Windows ARM64, if npm omits Wrangler's x64 native binary, install it explicitly for x64 emulation: `npm install --prefix infra/worker --no-save --force @cloudflare/workerd-windows-64@1.20261208.1`.

## Smoke checks after deployment

- Open `/` and `/help`; no authentication is required for those public PWA routes.
- `GET /healthz` must return `200` only when the API can reach D1; it must return `503` when the gateway is unavailable and never expose private data.
- `GET /api/v1/auth/session` must return `401` without a session.
- Complete owner bootstrap and family invitation with synthetic data in preview only. Production data must not be committed to Git.
- Confirm the deployed commit/tag and inspect Worker/container logs and OTel if a collector was configured.
