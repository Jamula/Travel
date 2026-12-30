import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { constants, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { verify } from "../../azure/verify-release.mjs";

const workflow = () => readFile(new URL("../../../.github/workflows/azure-deploy.yml", import.meta.url), "utf8");
const script = () => readFile(new URL("../../azure/deploy.sh", import.meta.url), "utf8");
const sha = "a".repeat(64);
const otherSha = "b".repeat(64);

function step(text, name) {
  const match = text.replaceAll("\r", "").match(new RegExp(`      - name: ${name}\\n([\\s\\S]*?)(?=      - |$)`));
  assert.ok(match, `Missing workflow step ${name}`);
  const run = match[1].match(/        run: \|\n([\s\S]*)/);
  assert.ok(run, `Missing script for ${name}`);
  return run[1].split("\n").map(line => line.startsWith("          ") ? line.slice(10) : line).join("\n");
}

function bash(command, { cwd, env = {}, args = [] } = {}) {
  const result = spawnSync("bash", ["-c", command, "_", ...args], { cwd, env: { ...process.env, ...env }, encoding: "utf8" });
  assert.ifError(result.error);
  return result;
}

function fixture(t) {
  const path = mkdtempSync(join(process.cwd(), ".azure-release-test-"));
  t.after(() => rmSync(path, { recursive: true, force: true }));
  return path;
}

test("Azure releases use the exact gated SHA and environment-isolated concurrency", async () => {
  const text = await workflow();
  assert.match(text, /uses: \.\/\.github\/workflows\/release-gates\.yml/);
  assert.match(text, /RESOLVED_SHA: \$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.match(text, /git fetch --no-tags origin "\$RESOLVED_SHA"\s+git checkout --detach "\$RESOLVED_SHA"\s+test "\$\(git rev-parse HEAD\)" = "\$RESOLVED_SHA"/);
  assert.match(text, /group: azure-deploy-\$\{\{ github\.repository \}\}-preview\s+cancel-in-progress: false/);
  assert.match(text, /group: azure-deploy-\$\{\{ github\.repository \}\}-production\s+cancel-in-progress: false/);
  assert.match(text, /inputs\.environment == 'preview' \|\| github\.ref == 'refs\/heads\/main'/);
  assert.match(text, /pwsh -NoProfile -File infra\/azure\/publish\.ps1/);
  assert.match(text, /name: azure-release-\$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.equal([...text.matchAll(/name: azure-release-\$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/g)].length, 3);
  assert.match(text, /Upload gated Azure packages[\s\S]*?overwrite: true/);
  assert.doesNotMatch(text, /Save verified production artifact for recovery[\s\S]*?overwrite: true/);
  assert.match(text, /EXPECTED_BUILD_ID: \$\{\{ needs\.release-gates\.outputs\.resolved_sha \}\}/);
  assert.match(text, /EXPECTED_BUILD_ID: \$\{\{ steps\.baseline\.outputs\.sha \}\}/);
});

test("Azure packaging embeds the gated revision in both public packages and the API assembly", async () => {
  const publish = await readFile(new URL("../../azure/publish.ps1", import.meta.url), "utf8");
  assert.match(publish, /\$env:RESOLVED_SHA/);
  assert.match(publish, /\$commit -notmatch '\^\[0-9a-fA-F\]\{64\}\$'/);
  assert.equal([...publish.matchAll(/-p:InformationalVersion=1\.0\.0\+\$commit/g)].length, 2);
  assert.equal([...publish.matchAll(/-p:IncludeSourceRevisionInInformationalVersion=false/g)].length, 2);
  assert.match(publish, /Copy-Item -LiteralPath \(Join-Path \$PSScriptRoot 'staticwebapp\.config\.json'\) -Destination \(Join-Path \$web 'wwwroot'\)/);
  assert.match(publish, /wwwroot\\build\.json/);
  assert.match(publish, /api 'build\.json'/);
});

test("published Azure Functions routes cannot trigger Static Web Apps route-prefix rejection", async t => {
  const dir = fixture(t);
  const api = join(dir, "api");
  const generated = join(dir, "generated");
  const project = fileURLToPath(new URL("../../../src/Travel.Azure/Travel.Azure.csproj", import.meta.url));
  const built = spawnSync("dotnet", ["build", project, "--configuration", "Release", "--no-incremental",
    "-p:EmitCompilerGeneratedFiles=true", `-p:CompilerGeneratedFilesOutputPath=${generated.replaceAll("\\", "/")}`], { encoding: "utf8" });
  assert.ifError(built.error);
  assert.equal(built.status, 0, built.stdout + built.stderr);
  const published = spawnSync("dotnet", ["publish", project, "--configuration", "Release", "--no-build", "--no-restore",
    "--output", api], { encoding: "utf8" });
  assert.ifError(published.error);
  assert.equal(published.status, 0, built.stdout + published.stdout + published.stderr);
  const host = JSON.parse(await readFile(join(api, "host.json"), "utf8"));
  const prefix = host.extensions.http.routePrefix;
  assert.equal(prefix, "api");
  const worker = JSON.parse(await readFile(join(api, "worker.config.json"), "utf8"));
  assert.equal(String(worker.description.workerIndexing), "true");
  assert.equal(worker.description.defaultWorkerPath, "Travel.Azure.dll");
  await readFile(join(api, worker.description.defaultWorkerPath));
  const sourcePath = join(generated, "Microsoft.Azure.Functions.Worker.Sdk.Generators",
    "Microsoft.Azure.Functions.Worker.Sdk.Generators.FunctionMetadataProviderGenerator", "GeneratedFunctionMetadataProvider.g.cs");
  const source = await readFile(sourcePath, "utf8").catch(error => {
    throw new Error(`${error.message}\n${built.stdout}\n${built.stderr}\n${published.stdout}\n${published.stderr}`, { cause: error });
  });
  const routes = {};
  const functions = [...source.matchAll(/var Function(\d+)RawBindings = new List<string>\(\);([\s\S]*?)var Function\1 = new DefaultFunctionMetadata\s*\{([\s\S]*?)\};/g)];
  assert.ok(functions.length >= 5);
  for (const [, , rawBindings, metadata] of functions) {
    const name = metadata.match(/Name = "([^"]+)"/)[1];
    assert.match(metadata, /ScriptFile = "Travel\.Azure\.dll"/);
    const bindings = [...rawBindings.matchAll(/RawBindings\.Add\(@"((?:""|[^"])*)"\);/g)].map(match => JSON.parse(match[1].replaceAll('""', '"')));
    const trigger = bindings.find(binding => binding.type === "httpTrigger");
    assert.ok(trigger, `Missing HTTP trigger on ${name}`);
    assert.equal(trigger.authLevel.toLowerCase(), "anonymous");
    assert.equal(typeof trigger.route, "string");
    assert.doesNotMatch(trigger.route, /(^\/|^api(?:\/|$))/);
    assert.equal(routes[name], undefined, `Duplicate function ${name}`);
    routes[name] = { path: `/${prefix}/${trigger.route}`, methods: trigger.methods };
  }
  for (const [name, route] of Object.entries({
    Api: { path: "/api/v1/{*path}", methods: undefined },
    Mcp: { path: "/api/mcp/{*path}", methods: undefined },
    Readiness: { path: "/api/healthz", methods: ["get"] },
    Health: { path: "/api/live", methods: ["get"] },
    McpDiscovery: { path: "/api/.well-known/oauth-protected-resource/{*path}", methods: ["get"] }
  })) assert.deepEqual(routes[name], route);
  assert.equal(new Set(Object.values(routes).map(route => route.path)).size, Object.keys(routes).length);
  const staticConfig = JSON.parse(await readFile(new URL("../../azure/staticwebapp.config.json", import.meta.url), "utf8"));
  assert.ok(staticConfig.navigationFallback.exclude.includes("/api"));
  assert.ok(staticConfig.navigationFallback.exclude.includes("/api/*"));
  assert.ok(!staticConfig.navigationFallback.exclude.includes("/mcp"));
  assert.ok(!staticConfig.navigationFallback.exclude.includes("/healthz"));
});

test("Azure SWA forwards root OAuth discovery without swallowing the PWA navigation fallback", async () => {
  const config = JSON.parse(await readFile(new URL("../../azure/staticwebapp.config.json", import.meta.url), "utf8"));
  for (const [route, target] of [
    ["/.well-known/oauth-protected-resource/api/mcp", "/api/.well-known/oauth-protected-resource/api/mcp"],
    ["/.well-known/oauth-protected-resource", "/api/.well-known/oauth-protected-resource"]
  ]) {
    assert.deepEqual(config.routes.filter(rule => rule.route === route),
      [{ route, redirect: target, statusCode: 302 }]);
  }
  assert.ok(config.navigationFallback.exclude.includes("/.well-known/oauth-protected-resource"));
  assert.ok(config.navigationFallback.exclude.includes("/.well-known/oauth-protected-resource/*"));
  assert.equal(config.navigationFallback.rewrite, "/index.html");
  assert.ok(!config.navigationFallback.exclude.includes("/*"));
  assert.ok(!config.navigationFallback.exclude.includes("/.well-known/*"));
  assert.deepEqual(config.routes.find(rule => rule.route === "/build.json").headers, { "Cache-Control": "no-store" });
});

test("Azure releases pin the official deployment binary and never echo its token", async () => {
  const text = await workflow();
  const deploy = await script();
  assert.match(text, /DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_API_TOKEN \}\}/);
  assert.match(text, /DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_PREVIEW_API_TOKEN \}\}/);
  assert.match(deploy, /if \[\[ -z "\$\{DEPLOYMENT_TOKEN:-\}" \]\]; then/);
  assert.match(deploy, /38108a93c2f2386114379516cfd798a5498e7390a523e52e5affb566dfe16446/);
  assert.match(deploy, /sha256sum -c -/);
  assert.match(deploy, /APP_LOCATION="\$root\/web\/wwwroot" API_LOCATION="\$root\/api" CONFIG_FILE_LOCATION="\$root\/web\/wwwroot"/);
  assert.match(deploy, /FUNCTION_LANGUAGE=dotnetisolated FUNCTION_LANGUAGE_VERSION=10\.0/);
  assert.match(deploy, /unset DEPLOYMENT_ENVIRONMENT/);
  assert.doesNotMatch(deploy, /print-token|echo "\$DEPLOYMENT_TOKEN"|printf .*DEPLOYMENT_TOKEN/);
  assert.doesNotMatch(text, /blue-flower-061bd8910-preview/);
});

test("Azure production verifies preview first and restores only a verified production baseline", async () => {
  const text = await workflow();
  assert.match(text, /needs: \[release-gates, package, preview\]/);
  assert.match(text, /inputs\.environment == 'production' && needs\.preview\.result == 'success'/);
  assert.match(text, /inputs\.environment == 'production' && 'true' \|\| \(vars\.AZURE_TRAVEL_REQUIRE_API \|\| 'true'\)/);
  assert.match(text, /REQUIRE_TRAVEL_API: 'true'/);
  assert.match(text, /node artifacts\/azure\/verify-release\.mjs/);
  assert.equal([...text.matchAll(/RELEASE_MCP_TOKEN: \$\{\{ secrets\.AZURE_TRAVEL_RELEASE_MCP_TOKEN \}\}/g)].length, 5);
  assert.match(text, /name: azure-production-known-good-\$\{\{ github\.run_id \}\}-\$\{\{ github\.run_attempt \}\}/);
  assert.match(text, /if: \$\{\{ success\(\) && steps\.verify\.outcome == 'success' && inputs\.initial_bootstrap != true \}\}/);
  assert.equal([...text.matchAll(/if: \$\{\{ failure\(\) && \(steps\.deploy\.outcome == 'failure' \|\| steps\.verify\.outcome == 'failure'\) && steps\.baseline\.outputs\.available == 'true' \}\}/g)].length, 2);
  assert.match(text, /Preflight production Azure configuration and credentials[\s\S]*?DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_API_TOKEN \}\}[\s\S]*?RELEASE_MODE: preflight[\s\S]*?Deploy Azure production/);
  assert.match(text, /Preflight preview Azure configuration and credentials[\s\S]*?DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_PREVIEW_API_TOKEN \}\}[\s\S]*?RELEASE_MODE: preflight[\s\S]*?Deploy Azure preview/);
  assert.match(text, /Verify restored Azure surface[\s\S]*?RELEASE_MODE: rollback[\s\S]*?EXPECTED_BUILD_ID: \$\{\{ steps\.baseline\.outputs\.sha \}\}/);
  assert.match(text, /initial_bootstrap:[\s\S]*?type: boolean[\s\S]*?default: false/);
  assert.match(text, /AZURE_PACKAGE_ROOT: \$\{\{ github\.workspace \}\}\/artifacts\/rollback\s+run: bash artifacts\/azure\/deploy\.sh/);
  assert.doesNotMatch(text, /bash artifacts\/rollback\/deploy\.sh/);
  assert.match(text, /startsWith\("azure-production-known-good-"\)/i);
  assert.match(text, /actions\/artifacts\/\$\{artifact\}\/zip/);
  assert.match(text, /actions\/workflows\/azure-deploy\.yml/);
  assert.match(text, /\.expired == false.*\.workflow_run\.id != null.*GITHUB_RUN_ID/);
  assert.match(text, /\.workflow_id, \.event, \.status, \.conclusion, \.head_repository\.full_name, \.head_branch, \.head_sha, \.run_attempt/);
  assert.match(text, /\.jobs\[\] \| select\(\.name == "production" and \.conclusion == "success"/);
  assert.match(text, /\.steps\[\] \| select\(\.name == "Verify production Azure surface" and \.conclusion == "success"\)/);
  assert.match(text, /\.steps\[\] \| select\(\.name == "Save verified production artifact for recovery" and \.conclusion == "success"\)/);
  assert.doesNotMatch(text, /travel\.jamula\.(net|com)|custom.?domain/i);
});

test("Azure release account configuration is scoped to each protected GitHub environment", async () => {
  const text = (await workflow()).replaceAll("\r", "");
  const preview = text.split("  preview:\n")[1].split("  production:\n")[0];
  const production = text.split("  production:\n")[1];
  for (const [name, job, steps] of [
    ["preview", preview, ["Preflight preview Azure configuration and credentials", "Verify preview Azure surface"]],
    ["production", production, ["Preflight production Azure configuration and credentials", "Verify production Azure surface", "Verify restored Azure surface"]]
  ]) {
    assert.match(job, new RegExp(`    environment: ${name}\\n`));
    for (const stepName of steps) {
      const section = job.split("      - name: ").find(section => section.startsWith(`${stepName}\n`));
      assert.ok(section, `Missing ${name} step ${stepName}`);
      assert.match(section, /RELEASE_SESSION: \$\{\{ secrets\.AZURE_TRAVEL_RELEASE_SESSION \}\}/);
      assert.match(section, /RELEASE_CSRF: \$\{\{ secrets\.AZURE_TRAVEL_RELEASE_CSRF \}\}/);
      assert.match(section, /RELEASE_TRIP_ID: \$\{\{ vars\.AZURE_TRAVEL_RELEASE_TRIP_ID \}\}/);
      assert.match(section, /RELEASE_MCP_TOKEN: \$\{\{ secrets\.AZURE_TRAVEL_RELEASE_MCP_TOKEN \}\}/);
      assert.doesNotMatch(section, /secrets\.[A-Z_]*(?:BOOTSTRAP|RECOVERY|GLOBAL_OWNER|OPERATOR)[A-Z_]*/);
    }
    assert.match(job, /RELEASE_MCP_TOKEN_FILE: \$\{\{ runner\.temp \}\}\/azure-(?:preview|production)-mcp-token/);
  }
  assert.match(production, /REQUIRE_TRAVEL_API: 'true'/);
  assert.match(preview, /inputs\.environment == 'production' && 'true' \|\| \(vars\.AZURE_TRAVEL_REQUIRE_API \|\| 'true'\)/);
  assert.doesNotMatch(preview, /AZURE_STATIC_WEB_APPS_API_TOKEN/);
  assert.doesNotMatch(production, /AZURE_STATIC_WEB_APPS_PREVIEW_API_TOKEN/);
});

test("Azure deployment exits before upload when a required package file is missing or empty", async t => {
  const dir = fixture(t);
  const deploy = await script();
  const mock = `curl() { echo reached-upload >&2; return 88; }\n${deploy}`;
  const packageRoot = join(dir, "package").replaceAll("\\", "/");
  const web = join(dir, "package", "web", "wwwroot");
  const api = join(dir, "package", "api");
  const config = join(web, "staticwebapp.config.json");
  mkdirSync(web, { recursive: true });
  mkdirSync(api, { recursive: true });
  const run = () => bash(mock, { cwd: dir, env: { DEPLOYMENT_TOKEN: "synthetic", AZURE_PACKAGE_ROOT: packageRoot } });
  writeFileSync(join(api, "host.json"), "{}");
  writeFileSync(config, "{}");
  let result = run();
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /Azure package is missing web\/wwwroot\/index\.html or api\/host\.json/);
  assert.doesNotMatch(result.stderr, /reached-upload/);
  rmSync(join(api, "host.json"));
  writeFileSync(join(web, "index.html"), "html");
  result = run();
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /Azure package is missing/);
  assert.doesNotMatch(result.stderr, /reached-upload/);
  rmSync(join(web, "index.html"));
  result = run();
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /Azure package is missing/);
  writeFileSync(join(web, "index.html"), "html");
  writeFileSync(join(api, "host.json"), "{}");
  rmSync(config);
  result = run();
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /Azure package is missing web\/wwwroot\/staticwebapp\.config\.json/);
  assert.doesNotMatch(result.stderr, /reached-upload/);
  writeFileSync(config, "");
  result = run();
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /Azure package is missing web\/wwwroot\/staticwebapp\.config\.json/);
  assert.doesNotMatch(result.stderr, /reached-upload/);
  writeFileSync(config, "{}");
  result = run();
  assert.equal(result.status, 88, result.stderr);
  assert.match(result.stderr, /reached-upload/);
});

const baselineMock = `
gh() {
  local endpoint=$2 id archive date name run
  if [[ "$2" == "--paginate" ]]; then endpoint=$3; fi
  printf '%s\\n' "$endpoint" >> gh-calls
  case "$endpoint" in
    */actions/artifacts\\?*)
      while IFS=$'\\t' read -r date id run name; do
        if [[ -n "$id" && "$run" != "$GITHUB_RUN_ID" && "$name" == azure-production-known-good-* ]]; then
          printf '%s\\t%s\\t%s\\t%s\\n' "$date" "$id" "$run" "$name"
        fi
      done <<< "$MOCK_ARTIFACTS" ;;
    */actions/workflows/azure-deploy.yml) printf '77\\n' ;;
    */actions/runs/*/jobs\\?*)
      id=\${endpoint%/jobs*}; id=\${id##*/}
      if [[ ",$MOCK_UNVERIFIED," != *,"$id",* ]]; then printf '42\\n'; fi ;;
    */actions/runs/*)
      id=\${endpoint##*/}
      while IFS='|' read -r candidate data; do
        if [[ "$candidate" == "$id" ]]; then printf '%s\\n' "$data"; return; fi
      done <<< "$MOCK_RUNS" ;;
    */git/ref/tags/*) printf '%s\\t%s\\n' "$MOCK_TAG_TYPE" "$MOCK_TAG_OBJECT" ;;
    */git/tags/*) printf 'commit\\t%s\\n' "$MOCK_TAG_SHA" ;;
    */actions/artifacts/*/zip)
      id=\${endpoint%/zip}; id=\${id##*/}
      while IFS='|' read -r archive data; do
        if [[ "$archive" == "$id" ]]; then printf '%s\\n' "$data"; return; fi
      done <<< "$MOCK_ZIPS" ;;
    *) return 1 ;;
  esac
}
unzip() {
  local kind
  read -r kind < artifacts/rollback.zip
  mkdir -p artifacts/rollback/web/wwwroot artifacts/rollback/api
  if [[ "$kind" == "broken" ]]; then return 1; fi
  if [[ "$kind" != "no-index" ]]; then touch artifacts/rollback/web/wwwroot/index.html; fi
  if [[ "$kind" != "no-host" ]]; then touch artifacts/rollback/api/host.json; fi
  if [[ "$kind" != "no-config" ]]; then
    if [[ "$kind" == "empty-config" ]]; then touch artifacts/rollback/web/wwwroot/staticwebapp.config.json;
    else printf '{}' > artifacts/rollback/web/wwwroot/staticwebapp.config.json; fi
  fi
  if [[ "$kind" != "no-deploy" ]]; then touch artifacts/rollback/deploy.sh; fi
  if [[ "$kind" != "no-build" && "$kind" != "no-api-build" ]]; then printf '{"buildId":"%s"}' "$MOCK_BASELINE_SHA" > artifacts/rollback/api/build.json; fi
  if [[ "$kind" != "no-build" && "$kind" != "no-web-build" ]]; then
    if [[ "$kind" == "mismatched-build" ]]; then printf '{"buildId":"%s"}' "$MOCK_WRONG_SHA" > artifacts/rollback/web/wwwroot/build.json;
    else printf '{"buildId":"%s"}' "$MOCK_BASELINE_SHA" > artifacts/rollback/web/wwwroot/build.json; fi
  fi
  return 0
}`;

const runInfo = (id, overrides = {}) => {
  const data = { workflow: "77", event: "workflow_dispatch", status: "completed", conclusion: "success",
    repository: "Jamula/Travel", ref: "main", sha, attempt: "1", ...overrides };
  return `${id}|${Object.values(data).join("\t")}`;
};
const artifact = (id, runId, name = `azure-production-known-good-${runId}-1`) => `2026-01-01T00:00:00Z\t${id}\t${runId}\t${name}`;
const baseline = async (t, { artifacts = [], runs = [], zips = [], unverified = "", tagType = "commit", tagObject = sha, tagSha = sha } = {}) => {
  const dir = fixture(t);
  const command = `${baselineMock}\n${step(await workflow(), "Find the last verified production artifact")}`;
  const result = bash(command, { cwd: dir, env: { GITHUB_REPOSITORY: "Jamula/Travel", GITHUB_RUN_ID: "999", GITHUB_OUTPUT: "output",
    MOCK_ARTIFACTS: artifacts.join("\n"), MOCK_RUNS: runs.join("\n"), MOCK_ZIPS: zips.join("\n"), MOCK_UNVERIFIED: unverified,
    MOCK_TAG_TYPE: tagType, MOCK_TAG_OBJECT: tagObject, MOCK_TAG_SHA: tagSha, MOCK_BASELINE_SHA: sha, MOCK_WRONG_SHA: otherSha } });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  const output = await readFile(join(dir, "output"), "utf8");
  const calls = await readFile(join(dir, "gh-calls"), "utf8");
  return { output, calls, stdout: result.stdout, stderr: result.stderr, dir };
};

test("Azure recovery rejects unrelated, unverified and unapproved workflow runs", async t => {
  const invalid = [runInfo("101", { workflow: "99" }), runInfo("102", { event: "pull_request" }),
    runInfo("103", { status: "in_progress" }), runInfo("104", { conclusion: "failure" }),
    runInfo("105", { repository: "fork/Travel" }), runInfo("106", { ref: "feature" }),
    runInfo("107", { attempt: "2" }), runInfo("108"), runInfo("109", { ref: "v1.2.3" }), runInfo("110")];
  const artifacts = [101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 999].map(id => artifact(id, id));
  artifacts.push(artifact(111, 111, "azure-production-known-good-111-2"), artifact(112, 112));
  invalid.push(runInfo("111"), runInfo("112", { sha: "invalid" }));
  const result = await baseline(t, { artifacts, runs: invalid, unverified: "108,110", tagObject: "b".repeat(64) });
  assert.equal(result.output, "available=false\n");
  assert.match(result.stdout, /No previous verified production artifact/);
  assert.doesNotMatch(result.calls, /\/actions\/artifacts\/\d+\/zip/);
  assert.doesNotMatch(result.calls, /\/actions\/runs\/(101|102|103|104|105|106|107|111|112|999)\/jobs/);
  assert.match(result.calls, /\/git\/ref\/tags\/v1\.2\.3/);
  assert.match(result.calls, /\/actions\/runs\/108\/jobs/);
  assert.match(result.calls, /\/actions\/runs\/110\/jobs/);
});

test("Azure recovery skips incomplete artifacts and never requires an archived deploy script", async t => {
  const artifacts = [artifact(600, 102), artifact(500, 101), artifact(400, 100), artifact(300, 99), artifact(200, 98), artifact(100, 97)];
  const runs = [runInfo("102"), runInfo("101"), runInfo("100"), runInfo("99"), runInfo("98"), runInfo("97")];
  const zips = ["600|no-config", "500|empty-config", "400|no-index", "300|no-host", "200|broken", "100|no-deploy"];
  const result = await baseline(t, { artifacts, runs, zips });
  assert.equal(result.output, `available=true\nsha=${sha}\n`);
  assert.match(result.stdout, /Ignoring incomplete Azure production artifact 600/);
  assert.match(result.stdout, /Ignoring incomplete Azure production artifact 500/);
  assert.match(result.stdout, /Ignoring incomplete Azure production artifact 400/);
  assert.match(result.stdout, /Ignoring incomplete Azure production artifact 300/);
  assert.match(result.stdout, /Previous verified production artifact: 100/);
  assert.doesNotMatch(result.stdout, /No previous verified production artifact/);
  assert.match(result.calls, /\/actions\/artifacts\/100\/zip/);
  assert.doesNotMatch(result.calls, /\/actions\/artifacts\/(400|300|200|100)\/zip[\s\S]*\/actions\/runs\/999/);
  assert.equal(await readFile(join(result.dir, "artifacts", "rollback", "web", "wwwroot", "index.html"), "utf8"), "");
  assert.equal(await readFile(join(result.dir, "artifacts", "rollback", "api", "host.json"), "utf8"), "");
  assert.equal(await readFile(join(result.dir, "artifacts", "rollback", "web", "wwwroot", "staticwebapp.config.json"), "utf8"), "{}");
  await assert.rejects(readFile(join(result.dir, "artifacts", "rollback", "deploy.sh")));
});

test("Azure recovery never reports a baseline when the only verified artifact is incomplete", async t => {
  for (const kind of ["no-index", "no-config", "empty-config"]) {
    const result = await baseline(t, { artifacts: [artifact(200, 100)], runs: [runInfo("100")], zips: [`200|${kind}`] });
    assert.equal(result.output, "available=false\n");
    assert.match(result.stdout, /Ignoring incomplete Azure production artifact 200/);
    assert.match(result.stdout, /No previous verified production artifact/);
    assert.doesNotMatch(result.stdout, /Previous verified production artifact:/);
  }
});

test("Azure recovery requires matching public and API identifiers in the archived artifact", async t => {
  const artifacts = [artifact(400, 100), artifact(300, 99), artifact(200, 98), artifact(100, 97)];
  const runs = [runInfo("100"), runInfo("99"), runInfo("98"), runInfo("97")];
  const zips = ["400|no-build", "300|no-api-build", "200|mismatched-build", "100|complete"];
  const result = await baseline(t, { artifacts, runs, zips });
  assert.equal(result.output, `available=true\nsha=${sha}\n`);
  assert.match(result.stdout, /Ignoring Azure production artifact 400 without revision identifiers/);
  assert.match(result.stdout, /Ignoring Azure production artifact 300 without revision identifiers/);
  assert.match(result.stdout, /Ignoring Azure production artifact 200 with mismatched revision identifiers/);
  assert.match(result.stdout, /Previous verified production artifact: 100/);
  const invalid = await baseline(t, { artifacts: [artifact(500, 101)], runs: [runInfo("101")], zips: ["500|no-web-build"] });
  assert.equal(invalid.output, "available=false\n");
});

test("Azure recovery accepts successful production runs from approved annotated release tags", async t => {
  const result = await baseline(t, { artifacts: [artifact(200, 100)], runs: [runInfo("100", { ref: "v1.2.3" })],
    zips: ["200|complete"], tagType: "tag", tagObject: "b".repeat(64) });
  assert.equal(result.output, `available=true\nsha=${sha}\n`);
  assert.match(result.calls, /\/git\/ref\/tags\/v1\.2\.3/);
  assert.match(result.calls, new RegExp(`/git/tags/${"b".repeat(64)}`));
  assert.match(result.stdout, /Previous verified production artifact: 200/);
});

const origin = "https://azure.test";
const tripId = "8ef3530a-44df-4f39-b35e-f4f6db2d368b";
const otherTripId = "9ef3530a-44df-4f39-b35e-f4f6db2d368b";
const credentials = { origin, buildId: sha, session: "session-secret", csrf: "csrf-secret", tripId, mcpToken: "mcp-secret" };
const noDelay = () => Promise.resolve();
const quiet = { log() {}, error() {} };
const response = (status, body) => new Response(body === undefined ? "html" : JSON.stringify(body), { status });
const mock = (failure = "", mintedToken) => {
  const requests = [];
  const fetchImpl = async (url, options) => {
    const path = new URL(url).pathname;
    requests.push({ path, options });
    if (path === "/") return response(200);
    if (path === "/build.json") return response(200, { buildId: failure === "wrong-web-build" ? otherSha : failure === "missing-build" ? undefined : sha });
    if (path === "/api/live") return response(200, { status: "alive", buildId: failure === "wrong-api-build" ? otherSha : sha });
    if (path === "/api/v1/auth/session") {
      if (!options.headers?.Cookie) return response(failure === "anonymous-auth" ? 404 : 401);
      return response(200, { userId: failure === "empty-user" ? "" : "synthetic", sessionId: failure === "empty-session" ? "" : "session",
        csrfToken: failure === "wrong-csrf" ? "wrong" : "csrf-secret",
        isOwner: failure === "global-owner" ? true : failure === "missing-owner" ? undefined : failure === "string-owner" ? "false" : false });
    }
    if (path === "/api/v1/trips") return response(200, { trips: [{ id: tripId, title: "private fixture title", budget: 42, preferences: { private: true } }] });
    if (path === "/api/v1/auth/session/trips") {
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      if (failure === "dashboard-unauthorized") return response(403);
      if (failure === "dashboard-unavailable") return response(503);
      if (failure === "missing-trips") return response(200, {});
      if (failure === "invalid-trips") return response(200, { trips: {} });
      if (failure === "private-top-fields") return response(200, { trips: [{ id: tripId, role: "viewer" }], title: "private fixture title" });
      const row = { id: failure === "missing-trip-id" ? undefined : failure === "wrong-trip" ? otherTripId :
        failure === "uppercase-trip" ? tripId.toUpperCase() : tripId,
        role: failure === "trip-owner" ? "owner" : failure === "trip-editor" ? "editor" : failure === "missing-role" ? undefined : "viewer" };
      if (failure === "private-fields") Object.assign(row, { title: "private fixture title", budget: 42, preferences: { private: true } });
      const trips = failure === "no-trips" ? [] : failure === "multiple-trips" ? [row, { id: otherTripId, role: "viewer" }] :
        failure === "duplicate-trip" ? [row, row] : [row];
      return response(200, { trips });
    }
    if (path === "/api/v1/mcp/authorizations" && mintedToken) return response(201, { token: mintedToken, tripId, scope: "read" });
    if (path === "/api/v1/health") return failure === "readiness" ? response(503, { error: "unavailable" }) : response(200, { status: "ok" });
    if (path === "/api/mcp") {
      if (!options.headers?.Authorization) return response(failure === "anonymous-mcp" ? 404 : 401);
      assert.equal(options.headers.Authorization, `Bearer ${mintedToken ?? "mcp-secret"}`);
      const body = JSON.parse(options.body);
      if (options.headers.Cookie) {
        assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
        assert.equal(options.headers["X-Travel-CSRF"], "csrf-secret");
        assert.equal(options.headers.Origin, origin);
        if (failure === "mismatched-session") return response(401);
      } else {
        assert.equal(options.headers["X-Travel-CSRF"], undefined);
        assert.equal(options.headers.Origin, undefined);
      }
      const bearerOnly = !options.headers.Cookie;
      if (bearerOnly && failure === "rpc-error") return response(200, { jsonrpc: "2.0", id: body.id, error: { code: -32000 } });
      if (bearerOnly && failure === "wrong-rpc-id") return response(200, { jsonrpc: "2.0", id: body.id + 1, result: {} });
      if (body.method === "tools/list") return bearerOnly && failure === "missing-handler" ? response(404) : response(200,
        { jsonrpc: "2.0", id: body.id, result: { tools: bearerOnly && failure === "missing-tool" ? [] :
          bearerOnly && failure === "missing-feedback-tool" ? [{ name: "travel.get_trip" }] : [{ name: "travel.get_trip" }, { name: "travel.send_feedback" }] } });
      return response(200, { jsonrpc: "2.0", id: body.id, result: failure === "trip" ? { isError: true } :
        { isError: false, structuredContent: { tripId, slug: failure === "operator-slug" ? "operator-selected-synthetic" :
          failure === "slug-suffix" ? "release-verification-preview" : undefined } } });
    }
    return response(404);
  };
  return { requests, fetchImpl };
};

test("Azure verification allows explicit foundation preview but blocks missing API for promotion", async () => {
  const { requests, fetchImpl } = mock("anonymous-auth");
  await verify({ origin, buildId: sha, environment: "preview", requireApi: false, fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(requests.map(item => item.path), ["/", "/build.json", "/api/live"]);
  for (const failure of ["anonymous-auth", "anonymous-mcp", "readiness", "missing-handler", "missing-tool", "missing-feedback-tool", "rpc-error", "wrong-rpc-id", "trip"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }), /Azure|Anonymous|Authenticated|Persistence/);
  }
  const success = mock();
  await verify({ ...credentials, fetchImpl: success.fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(success.requests.map(item => item.path), ["/", "/build.json", "/api/live", "/api/v1/auth/session", "/api/mcp",
    "/api/v1/auth/session", "/api/v1/auth/session/trips", "/api/v1/health", "/api/mcp", "/api/mcp", "/api/mcp"]);
  await assert.rejects(verify({ origin, buildId: sha, requireApi: true, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_SESSION/);
  await assert.rejects(verify({ ...credentials, previewOrigin: origin, fetchImpl, sleep: noDelay, log: quiet }), /distinct/);
});

test("Azure preflight reports only missing mandatory inputs and treats the MCP token as optional when minting", async t => {
  const previousRunner = process.env.RUNNER_TEMP;
  const runner = mkdtempSync(join(tmpdir(), "travel-release-token-"));
  process.env.RUNNER_TEMP = runner;
  t.after(() => {
    if (previousRunner === undefined) delete process.env.RUNNER_TEMP;
    else process.env.RUNNER_TEMP = previousRunner;
    rmSync(runner, { recursive: true, force: true });
  });
  const tokenFile = join(runner, "azure-preview-mcp-token");
  const mintedToken = "a".repeat(43);
  const { requests, fetchImpl } = mock("", mintedToken);
  const options = { ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile, fetchImpl, sleep: noDelay, log: quiet };
  for (const [missing, names] of [
    [{ session: "", csrf: "", tripId: "" }, ["RELEASE_SESSION", "RELEASE_CSRF", "RELEASE_TRIP_ID"]],
    [{ session: "" }, ["RELEASE_SESSION"]],
    [{ csrf: "" }, ["RELEASE_CSRF"]],
    [{ tripId: "" }, ["RELEASE_TRIP_ID"]],
    [{ session: "", tripId: "" }, ["RELEASE_SESSION", "RELEASE_TRIP_ID"]],
  ]) {
    await assert.rejects(verify({ ...options, ...missing }), {
      message: `Authenticated Azure verification requires ${names.join(", ")}`,
    });
  }
  assert.deepEqual(requests, []);
  if (typeof constants.O_NOFOLLOW === "number" && constants.O_NOFOLLOW > 0) {
    await verify(options);
    assert.equal(await readFile(tokenFile, "utf8"), mintedToken);
  } else {
    await assert.rejects(verify(options), /cannot be opened without no-follow support/);
    await assert.rejects(readFile(tokenFile, "utf8"), { code: "ENOENT" });
  }
  const grant = requests.find(item => item.path === "/api/v1/mcp/authorizations");
  assert.equal(grant.options.headers["X-Travel-CSRF"], credentials.csrf);
  assert.equal(grant.options.headers.Origin, origin);
  assert.deepEqual(JSON.parse(grant.options.body), { tripId, scope: "read" });
  assert.equal(requests.filter(item => item.path === "/api/mcp" && item.options.headers.Authorization).length, 3);
});

test("Azure verification reports the static MCP token only when required and missing", async () => {
  const { requests, fetchImpl } = mock();
  const options = { ...credentials, fetchImpl, sleep: noDelay, log: quiet };
  for (const [missing, names] of [
    [{ mcpToken: "" }, ["RELEASE_MCP_TOKEN"]],
    [{ session: "", csrf: "", tripId: "", mcpToken: "" }, ["RELEASE_SESSION", "RELEASE_CSRF", "RELEASE_TRIP_ID", "RELEASE_MCP_TOKEN"]],
    [{ csrf: "", mcpToken: "" }, ["RELEASE_CSRF", "RELEASE_MCP_TOKEN"]],
    [{ mcpToken: "", mintToken: true }, ["RELEASE_MCP_TOKEN"]],
  ]) {
    await assert.rejects(verify({ ...options, ...missing }), {
      message: `Authenticated Azure verification requires ${names.join(", ")}`,
    });
  }
  assert.deepEqual(requests, []);
});

test("Azure preflight CLI reports only the missing protected inputs without a token secret", t => {
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  const env = { ...process.env, PUBLIC_ORIGIN: origin, PRODUCTION_ORIGIN: "", EXPECTED_BUILD_ID: sha,
    RELEASE_ENVIRONMENT: "preview", RELEASE_MODE: "preflight", INITIAL_BOOTSTRAP: "false", REQUIRE_TRAVEL_API: "true",
    RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "",
    RELEASE_MCP_TOKEN_FILE: join(fixture(t), "token") };
  const result = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
  assert.ifError(result.error);
  assert.equal(result.status, 1);
  assert.equal(result.stderr.trim(), "Authenticated Azure verification requires RELEASE_SESSION, RELEASE_CSRF, RELEASE_TRIP_ID");
});

test("Azure release accounts must explicitly lack global privilege and expose only their dedicated viewer trip", async () => {
  for (const failure of ["global-owner", "missing-owner", "string-owner"]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /global-owner privilege/);
    assert.ok(requests.every(({ path }) => path !== "/api/v1/auth/session/trips" && path !== "/api/v1/mcp/authorizations"));
  }
  for (const failure of ["wrong-csrf", "empty-user", "empty-session"]) {
    const { fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /matching session and CSRF/);
  }
  for (const [failure, message] of [
    ["dashboard-unauthorized", /HTTP 200, got 403/], ["dashboard-unavailable", /HTTP 200, got 503/],
    ["missing-trips", /expected a trips list/], ["invalid-trips", /expected a trips list/],
    ["no-trips", /access only to the configured dedicated synthetic trip/],
    ["wrong-trip", /access only to the configured dedicated synthetic trip/],
    ["multiple-trips", /access only to the configured dedicated synthetic trip/],
    ["duplicate-trip", /access only to the configured dedicated synthetic trip/],
    ["missing-trip-id", /access only to the configured dedicated synthetic trip/],
    ["private-fields", /membership must expose only trip IDs and roles/],
    ["private-top-fields", /membership must expose only trip IDs and roles/],
    ["trip-owner", /requires viewer access/], ["trip-editor", /requires viewer access/], ["missing-role", /requires viewer access/]
  ]) {
    const { requests, fetchImpl } = mock(failure);
    const logs = [];
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: { log() {}, error: message => logs.push(message) } }), message);
    assert.ok(requests.every(({ path }) => path !== "/api/v1/trips" && path !== "/api/v1/health" && path !== "/api/v1/mcp/authorizations"));
    assert.ok(requests.filter(({ path }) => path === "/api/mcp").every(({ options }) => !options.headers.Authorization));
    assert.doesNotMatch(logs.join("\n"), /private fixture title|private other trip|preferences|budget|session-secret|csrf-secret|mcp-secret/);
  }
  for (const failure of ["uppercase-trip", "slug-suffix", "missing-slug", "operator-slug"]) {
    const { fetchImpl } = mock(failure);
    await verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet });
  }
  const { fetchImpl } = mock();
  await assert.rejects(verify({ ...credentials, tripId: "not-a-uuid", fetchImpl, sleep: noDelay, log: quiet }),
    /RELEASE_TRIP_ID must be a UUID/);
  await assert.rejects(verify({ ...credentials, tripId: " ", fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_TRIP_ID/);
  await verify({ ...credentials, tripId: tripId.toUpperCase(), fetchImpl, sleep: noDelay, log: quiet });
});

test("Azure verification rejects missing and stale public identifiers in either package", async () => {
  for (const failure of ["wrong-web-build", "wrong-api-build", "missing-build"]) {
    const { fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /build identifier.*gated commit/);
  }
  const { fetchImpl } = mock();
  await assert.rejects(verify({ ...credentials, buildId: undefined, fetchImpl, sleep: noDelay, log: quiet }), /64-character/);
  await assert.rejects(verify({ ...credentials, previewOrigin: "https://preview.test/path", fetchImpl, sleep: noDelay, log: quiet }), /without a path/);
});

test("Azure verification retries transient failures without exposing credentials", async () => {
  const { fetchImpl } = mock();
  let checks = 0;
  const flaky = (url, options) => {
    if (new URL(url).pathname === "/api/v1/health" && checks++ === 0) return Promise.resolve(response(503));
    return fetchImpl(url, options);
  };
  const delays = [];
  await verify({ ...credentials, fetchImpl: flaky, sleep: delay => { delays.push(delay); return Promise.resolve(); }, log: quiet });
  assert.deepEqual(delays, [5000]);
});

test("Azure infrastructure provisions only Travel-owned Cosmos Free Tier with a hard throughput cap", async () => {
  const bicep = await readFile(new URL("../../azure/main.bicep", import.meta.url), "utf8");
  assert.match(bicep, /enableCosmosFreeTier bool = true/);
  assert.match(bicep, /cosmosThroughput int = 1000/);
  assert.match(bicep, /defaultConsistencyLevel: 'Strong'/);
  assert.match(bicep, /totalThroughputLimit: cosmosThroughput/);
  assert.match(bicep, /disableLocalAuth: true/);
  assert.match(bicep, /partitionKey:[\s\S]*paths: \['\/partitionKey'\]/);
  assert.match(bicep, /roleDefinitionId: '\$\{cosmos\.id\}\/sqlRoleDefinitions\/00000000-0000-0000-0000-000000000002'/);
  assert.match(bicep, /resource site '[^']+' existing/);
  assert.match(bicep, /param cosmosPrincipalId string = ''/);
  assert.match(bicep, /resource dataRole [^\n]+ = if \(deployProduction && !empty\(cosmosPrincipalId\)\)/);
  assert.match(bicep, /principalId: cosmosPrincipalId/);
  assert.doesNotMatch(bicep, /principalId: site\.identity\.principalId/);
  assert.match(bicep, /param previewSiteName string = 'travel-web-preview'/);
  assert.match(bicep, /param previewCosmosContainerName string = 'preview-data'/);
  assert.match(bicep, /resource previewDataRole [^\n]+ = if \(deployPreview && !empty\(previewCosmosPrincipalId\)\)/);
  assert.match(bicep, /scope: '\$\{cosmos\.id\}\/dbs\/\$\{cosmosDatabaseName\}\/colls\/\$\{previewCosmosContainerName\}'/);
});
