import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";

const read = async path => (await readFile(new URL(path, import.meta.url), "utf8")).replace(/\r\n/g, "\n");
const ci = await read("../workflows/ci.yml");
const release = await read("../workflows/release-gates.yml");
const monitoring = await read("../workflows/monitoring.yml");
const roadmap = await read("../workflows/roadmap.yml");

function events(workflow) {
  return workflow.split(/^on:\n/m)[1].split(/^permissions:/m)[0];
}

function job(workflow, name) {
  const match = workflow.match(new RegExp(`^  ${name}:\\n([\\s\\S]*?)(?=^  [\\w-]+:|$(?![\\s\\S]))`, "m"));
  assert.ok(match, `missing job ${name}`);
  return match[1];
}

test("branch pushes and PRs cannot duplicate CI jobs, while main and release tags remain covered", () => {
  for (const workflow of [ci, release]) {
    const triggers = events(workflow);
    assert.match(triggers, /^  push:\n    branches: \[main\]/m);
    assert.match(triggers, /^  pull_request:\n/m);
    assert.match(triggers, /^  workflow_dispatch:\n/m);
    assert.doesNotMatch(triggers, /^    branches:.*\*/m);
    assert.match(workflow, /cancel-in-progress: \$\{\{ github\.event_name == 'pull_request' \}\}/);
  }
  assert.match(ci, /group: \$\{\{ github\.workflow \}\}-\$\{\{ github\.event\.pull_request\.number \|\| github\.ref \}\}/);
  assert.match(release, /group: \$\{\{ github\.workflow \}\}-\$\{\{ github\.event\.pull_request\.number \|\| inputs\.ref \|\| github\.ref \}\}/);
  assert.match(events(release), /^    tags: \['v\*'\]/m);
  assert.doesNotMatch(events(ci), /^    tags:/m);
  assert.match(events(release), /^  workflow_call:\n/m);
  assert.match(events(release), /^      ref:\n        type: string\n        required: false/m);
  assert.match(events(release), /^    outputs:\n      resolved_sha:/m);
});

test("the three required job names are stable and checkout the exact PR head", () => {
  for (const [workflow, name] of [[ci, "checks"], [ci, "coverage"], [release, "release-gates"]]) {
    assert.match(job(workflow, name), new RegExp(`^    name: ${name}$`, "m"));
  }
  assert.match(job(ci, "checks"), /EVENT_SHA: \$\{\{ github\.event\.pull_request\.head\.sha \|\| github\.sha \}\}/);
  assert.match(job(release, "release-gates"), /EVENT_SHA: \$\{\{ github\.event\.pull_request\.head\.sha \|\| github\.sha \}\}/);
  assert.match(job(ci, "coverage"), /EVENT_NAME: \$\{\{ github\.event_name \}\}/);
  assert.match(job(ci, "coverage"), /bash "\$tooling\/exact-head\.sh"/);
  assert.match(job(ci, "coverage"), /EXPECTED_COMMIT: \$\{\{ steps\.checkout\.outputs\.sha \}\}/);
});

test("functional gates and browser suites run once; coverage instrumentation is separate", () => {
  const checks = job(ci, "checks");
  const gates = job(release, "release-gates");
  for (const command of ["dotnet test Travel.sln", "npm --prefix infra/worker test", "npm --prefix infra/worker run test:mcp-oauth", "npm --prefix infra/worker run check"]) {
    assert.equal(checks.split(command).length - 1, 0, command);
    assert.equal(gates.split(command).length - 1, 1, command);
  }
  assert.equal(gates.split("npx playwright install").length - 1, 1);
  assert.equal(gates.split("npm --prefix infra/worker run test:release").length - 1, 1);
  assert.doesNotMatch(gates, /npm --prefix infra\/worker run test:e2e/);
  assert.doesNotMatch(checks, /npm --prefix infra\/worker run test:e2e/);
  assert.match(gates, /dotnet publish src\/Travel\.Web\//);
  assert.doesNotMatch(checks, /dotnet publish src\/Travel\.Web\//);
  assert.match(checks, /dotnet publish src\/Travel\.Azure\//);
  assert.match(checks, /docker build --platform linux\/arm64/);
  assert.match(job(ci, "coverage"), /pwsh -NoProfile -File "\$TOOLING\/measure\.ps1"/);
  assert.doesNotMatch(checks, /dotnet test/);
});

test("monitoring fixtures belong to PR CI; live monitoring remains separate", () => {
  assert.match(job(ci, "checks"), /node --test \.github\/scripts\/monitoring\.test\.mjs/);
  assert.doesNotMatch(events(monitoring), /^  (push|pull_request):/m);
  assert.match(events(monitoring), /^  schedule:\n    - cron:/m);
  assert.match(events(monitoring), /^  workflow_dispatch:/m);
  assert.match(job(monitoring, "monitor"), /github\.event_name == 'schedule' \|\| \(github\.event_name == 'workflow_dispatch'/);
  assert.doesNotMatch(monitoring, /^  tests:/m);
  assert.match(roadmap, /gh workflow run ci\.yml --repo "\$GITHUB_REPOSITORY" --ref "\$branch"/);
  assert.match(roadmap, /gh workflow run release-gates\.yml --repo "\$GITHUB_REPOSITORY" --ref "\$branch"/);
});
