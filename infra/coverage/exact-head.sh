#!/usr/bin/env bash
set -euo pipefail

tooling="$RUNNER_TEMP/travel-coverage-tooling"
mkdir -p "$tooling" "$RUNNER_TEMP/travel-coverage"
if [[ "$EVENT_NAME" == "pull_request" ]]; then
  if [[ -z "${GITHUB_EVENT_PATH:-}" || ! -f "$GITHUB_EVENT_PATH" ]]; then echo "A pull request event payload is required" >&2; exit 1; fi
  snapshot="$(node -e 'const fs = require("node:fs"); const e = JSON.parse(fs.readFileSync(process.argv[1], "utf8")); const p = e.pull_request; if (!p || !p.head || typeof p.head.sha !== "string" || !Number.isSafeInteger(p.number) || p.number < 1) throw Error("Missing pull request event head or number"); process.stdout.write(`${p.head.sha}\n${p.number}`);' "$GITHUB_EVENT_PATH")"
  EVENT_SHA="${snapshot%%$'\n'*}"
  PULL_ID="${snapshot##*$'\n'}"
  if [[ ! "$EVENT_SHA" =~ ^[0-9a-fA-F]{64}$ || ! "$PULL_ID" =~ ^[1-9][0-9]*$ ]]; then echo "A 64-character pull request event head and number are required" >&2; exit 1; fi
  EVENT_SHA="${EVENT_SHA,,}"
  current="$(gh api "repos/${GITHUB_REPOSITORY}/pulls/${PULL_ID}" --jq '.head.sha')"
  if [[ ! "$current" =~ ^[0-9a-fA-F]{64}$ ]]; then echo "A 64-character current pull request head is required" >&2; exit 1; fi
  if [[ "${current,,}" != "$EVENT_SHA" ]]; then echo "Pull request head changed since the event; refusing to measure a different commit ($EVENT_SHA != ${current,,})" >&2; exit 1; fi
else
  if [[ ! "$EVENT_SHA" =~ ^[0-9a-fA-F]{64}$ ]]; then echo "A 64-character event SHA is required" >&2; exit 1; fi
  EVENT_SHA="${EVENT_SHA,,}"
fi
if [[ ! "$WORKFLOW_SHA" =~ ^[0-9a-fA-F]{64}$ ]]; then echo "A 64-character executing workflow SHA is required" >&2; exit 1; fi
WORKFLOW_SHA="${WORKFLOW_SHA,,}"
if [[ "$WORKFLOW_SHA" != "$EVENT_SHA" ]]; then
  if ! git cat-file -e "$WORKFLOW_SHA^{commit}" 2>/dev/null; then git fetch --no-tags origin "$WORKFLOW_SHA"; fi
  git cat-file -e "$WORKFLOW_SHA^{commit}"
fi
git fetch --no-tags origin "$EVENT_SHA"
test "$(git rev-parse FETCH_HEAD)" = "$EVENT_SHA"
test -s "$tooling/exact-head.sh"
for file in .config/dotnet-tools.json infra/coverage/exact-head.test.sh infra/coverage/verify.test.ps1 infra/coverage/verify.ps1 infra/coverage/measure.ps1; do
  git show "$WORKFLOW_SHA:$file" > "$tooling/$(basename "$file")"
  test -s "$tooling/$(basename "$file")"
done
git checkout --detach FETCH_HEAD
test "$(git rev-parse HEAD)" = "$EVENT_SHA"
echo "Verified exact coverage commit $EVENT_SHA"
printf 'sha=%s\n' "$EVENT_SHA" >> "$GITHUB_OUTPUT"
printf 'tooling=%s\n' "$tooling" >> "$GITHUB_OUTPUT"
