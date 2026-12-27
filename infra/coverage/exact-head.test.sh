#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
checkout="${1:-$root/infra/coverage/exact-head.sh}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

if [[ ! -s "$checkout" ]]; then echo "Coverage checkout script not found" >&2; exit 1; fi

export MOCK_CALLS="$tmp/calls" GITHUB_OUTPUT="$tmp/output" GITHUB_EVENT_PATH="$tmp/event.json" RUNNER_TEMP="$tmp/runner"
export GH_TOKEN=synthetic GITHUB_REPOSITORY=Jamula/Travel
mkdir -p "$RUNNER_TEMP/travel-coverage-tooling"
cp "$checkout" "$RUNNER_TEMP/travel-coverage-tooling/exact-head.sh"
checkout="$RUNNER_TEMP/travel-coverage-tooling/exact-head.sh"

git() {
  printf 'git %s\n' "$*" >> "$MOCK_CALLS"
  if [[ "$1" == "rev-parse" && "$2" == "FETCH_HEAD" ]]; then printf '%s\n' "${MOCK_FETCH_HEAD:-$EVENT_SHA}"; fi
  if [[ "$1" == "rev-parse" && "$2" == "HEAD" ]]; then printf '%s\n' "${MOCK_CHECKOUT_HEAD:-$EVENT_SHA}"; fi
  if [[ "$1" == "fetch" && "${MOCK_FETCH_FAIL:-}" == "1" ]]; then return 1; fi
  if [[ "$1" == "cat-file" && "${MOCK_WORKFLOW_MISSING:-}" == "1" ]]; then
    if grep -Fq "git fetch --no-tags origin $WORKFLOW_SHA" "$MOCK_CALLS"; then return 0; fi
    return 1
  fi
  if [[ "$1" == "show" && "$2" == *:.config/dotnet-tools.json && "${MOCK_MISSING_MANIFEST:-}" == "1" ]]; then return 1; fi
  if [[ "$1" == "show" ]]; then printf 'mock %s\n' "$2"; fi
  return 0
}

gh() {
  printf 'gh %s\n' "$*" >> "$MOCK_CALLS"
  if [[ "$*" != "api repos/Jamula/Travel/pulls/142 --jq .head.sha" ]]; then return 1; fi
  if [[ "${MOCK_API_FAIL:-}" == "1" ]]; then return 1; fi
  printf '%s\n' "${MOCK_CURRENT_HEAD:-}"
}
export -f git gh

head="$(printf 'a%.0s' {1..64})"
other="$(printf 'b%.0s' {1..64})"
merge="$(printf 'c%.0s' {1..64})"

reset() {
  : > "$MOCK_CALLS"
  : > "$GITHUB_OUTPUT"
  export EVENT_NAME=pull_request EVENT_SHA="$merge" WORKFLOW_SHA="$head" MOCK_CURRENT_HEAD="$head" GITHUB_RUN_ATTEMPT=1
  unset MOCK_FETCH_HEAD MOCK_CHECKOUT_HEAD MOCK_API_FAIL MOCK_FETCH_FAIL MOCK_WORKFLOW_MISSING MOCK_MISSING_MANIFEST
  printf '{"pull_request":{"number":142,"head":{"sha":"%s"}}}\n' "$head" > "$GITHUB_EVENT_PATH"
}

run() {
  local expected="$1" error="$2" status=0
  bash -euo pipefail "$checkout" > "$tmp/log" 2>&1 || status=$?
  if [[ "$expected" == pass && "$status" -ne 0 ]] || [[ "$expected" == fail && "$status" -eq 0 ]]; then
    cat "$tmp/log" >&2; echo "Unexpected status $status ($expected)" >&2; exit 1
  fi
  if [[ -n "$error" ]] && ! grep -Fq "$error" "$tmp/log"; then cat "$tmp/log" >&2; exit 1; fi
}

assert_fetch() {
  local expected="$1"
  grep -Fxq "git fetch --no-tags origin $expected" "$MOCK_CALLS"
  grep -Fxq 'git rev-parse FETCH_HEAD' "$MOCK_CALLS"
  grep -Fxq 'git checkout --detach FETCH_HEAD' "$MOCK_CALLS"
  grep -Fxq 'git rev-parse HEAD' "$MOCK_CALLS"
  grep -Fxq "sha=$expected" "$GITHUB_OUTPUT"
  grep -Fxq "tooling=$RUNNER_TEMP/travel-coverage-tooling" "$GITHUB_OUTPUT"
  for file in exact-head.sh exact-head.test.sh verify.test.ps1 verify.ps1 measure.ps1 dotnet-tools.json; do
    test -s "$RUNNER_TEMP/travel-coverage-tooling/$file"
  done
  grep -Fxq "mock $WORKFLOW_SHA:.config/dotnet-tools.json" "$RUNNER_TEMP/travel-coverage-tooling/dotnet-tools.json"
}

assert_no_fetch() {
  if grep -Fq 'git fetch' "$MOCK_CALLS" || [[ -s "$GITHUB_OUTPUT" ]]; then
    cat "$MOCK_CALLS" >&2; exit 1
  fi
}

reset
run pass ''
assert_fetch "$head"
grep -Fxq 'gh api repos/Jamula/Travel/pulls/142 --jq .head.sha' "$MOCK_CALLS"
grep -Fxq "git show $head:.config/dotnet-tools.json" "$MOCK_CALLS"
echo 'same head uses event snapshot and verifies fetched and checked-out HEAD'

reset
export MOCK_CURRENT_HEAD="$other"
run fail 'Pull request head changed since the event'
assert_no_fetch
echo 'different current head fails before fetch'

reset
export WORKFLOW_SHA="$other"
run pass ''
assert_fetch "$head"
grep -Fxq "git cat-file -e $other^{commit}" "$MOCK_CALLS"
grep -Fxq "git show $other:infra/coverage/exact-head.test.sh" "$MOCK_CALLS"
grep -Fxq "git show $other:infra/coverage/verify.test.ps1" "$MOCK_CALLS"
grep -Fxq "git show $other:infra/coverage/verify.ps1" "$MOCK_CALLS"
grep -Fxq "git show $other:infra/coverage/measure.ps1" "$MOCK_CALLS"
grep -Fxq "git show $other:.config/dotnet-tools.json" "$MOCK_CALLS"
if grep -Fq "git show $head:.config/dotnet-tools.json" "$MOCK_CALLS"; then exit 1; fi
echo 'distinct executing revision tooling is captured separately from PR head'

reset
export WORKFLOW_SHA="$other" MOCK_MISSING_MANIFEST=1
run fail ''
grep -Fxq "git show $other:.config/dotnet-tools.json" "$MOCK_CALLS"
if grep -Fq 'git checkout' "$MOCK_CALLS" || [[ -s "$GITHUB_OUTPUT" ]]; then exit 1; fi
test ! -s "$RUNNER_TEMP/travel-coverage-tooling/dotnet-tools.json"
echo 'missing executing revision manifest fails before checkout'

reset
export WORKFLOW_SHA="$other" MOCK_WORKFLOW_MISSING=1
run pass ''
assert_fetch "$head"
grep -Fxq "git fetch --no-tags origin $other" "$MOCK_CALLS"
echo 'missing executing revision is fetched separately from PR head'

reset
export WORKFLOW_SHA=invalid
run fail 'A 64-character executing workflow SHA is required'
assert_no_fetch
echo 'missing or invalid executing workflow SHA fails closed'

reset
export GITHUB_RUN_ATTEMPT=2
run pass ''
assert_fetch "$head"
echo 'rerun with unchanged PR head uses original event snapshot'

reset
export GITHUB_RUN_ATTEMPT=2 MOCK_CURRENT_HEAD="$other"
run fail 'Pull request head changed since the event'
assert_no_fetch
echo 'rerun with changed PR head fails closed'

reset
export MOCK_CURRENT_HEAD="$(printf 'A%.0s' {1..64})"
run pass ''
assert_fetch "$head"
echo 'case-only SHA difference is accepted'

reset
export MOCK_FETCH_HEAD="$other"
run fail ''
if grep -Fq 'git checkout' "$MOCK_CALLS" || [[ -s "$GITHUB_OUTPUT" ]]; then exit 1; fi
echo 'FETCH_HEAD mismatch fails before checkout'

reset
export MOCK_CHECKOUT_HEAD="$other"
run fail ''
if [[ -s "$GITHUB_OUTPUT" ]]; then exit 1; fi
echo 'checked-out HEAD mismatch fails'

reset
export MOCK_API_FAIL=1
run fail ''
assert_no_fetch
echo 'GitHub API failure fails closed'

reset
printf '{"pull_request":{"number":142,"head":{}}}\n' > "$GITHUB_EVENT_PATH"
run fail 'Missing pull request event head or number'
assert_no_fetch
echo 'missing event snapshot fails closed'

reset
rm "$GITHUB_EVENT_PATH"
run fail 'A pull request event payload is required'
assert_no_fetch
echo 'missing event payload fails closed'

reset
printf '{"pull_request":{"number":142,"head":{"sha":"invalid"}}}\n' > "$GITHUB_EVENT_PATH"
run fail 'A 64-character pull request event head and number are required'
assert_no_fetch
echo 'invalid event snapshot fails closed'

reset
printf 'invalid-json' > "$GITHUB_EVENT_PATH"
run fail ''
assert_no_fetch
echo 'invalid event payload fails closed'

reset
export MOCK_CURRENT_HEAD=invalid
run fail 'A 64-character current pull request head is required'
assert_no_fetch
echo 'invalid current head fails closed'

reset
export EVENT_NAME=push EVENT_SHA="$merge" WORKFLOW_SHA="$merge"
run pass ''
assert_fetch "$merge"
if grep -Fq 'gh ' "$MOCK_CALLS"; then exit 1; fi
echo 'push uses exact event SHA without PR API'

reset
export EVENT_NAME=workflow_dispatch EVENT_SHA="$other" WORKFLOW_SHA="$other"
run pass ''
assert_fetch "$other"
echo 'dispatch uses exact event SHA'
