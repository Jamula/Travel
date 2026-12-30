#!/usr/bin/env bash
set -euo pipefail

if [[ -z "${DEPLOYMENT_TOKEN:-}" ]]; then echo "The environment-specific Azure deployment token is required" >&2; exit 1; fi
root=${AZURE_PACKAGE_ROOT:-"$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"}
if [[ ! -f "$root/web/wwwroot/index.html" || ! -f "$root/api/host.json" ]]; then
  echo "Azure package is missing web/wwwroot/index.html or api/host.json" >&2
  exit 1
fi
if [[ ! -s "$root/web/wwwroot/staticwebapp.config.json" ]]; then
  echo "Azure package is missing web/wwwroot/staticwebapp.config.json" >&2
  exit 1
fi
client_url=https://swalocaldeployv2-bndtgugjgqc3dhdx.b01.azurefd.net/downloads/9c31012ec256eea5bd193b0ce58ab25c1d469209/linux/StaticSitesClient
client_sha=38108a93c2f2386114379516cfd798a5498e7390a523e52e5affb566dfe16446
client_dir=${RUNNER_TEMP:-$root}
curl -fsSL "$client_url" -o "$client_dir/StaticSitesClient"
printf '%s  %s\n' "$client_sha" "$client_dir/StaticSitesClient" | sha256sum -c -
chmod +x "$client_dir/StaticSitesClient"
export DEPLOYMENT_ACTION=upload DEPLOYMENT_PROVIDER=SwaCli
export REPOSITORY_BASE="${GITHUB_WORKSPACE:-$root}" SKIP_APP_BUILD=true SKIP_API_BUILD=true VERBOSE=false
export APP_LOCATION="$root/web/wwwroot" API_LOCATION="$root/api" CONFIG_FILE_LOCATION="$root/web/wwwroot"
export FUNCTION_LANGUAGE=dotnetisolated FUNCTION_LANGUAGE_VERSION=10.0
unset DEPLOYMENT_ENVIRONMENT
"$client_dir/StaticSitesClient" upload
