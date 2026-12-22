import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { verify } from "../../azure/verify-release.mjs";

const workflow = () => readFile(new URL("../../../.github/workflows/azure-deploy.yml", import.meta.url), "utf8");
const script = () => readFile(new URL("../../azure/deploy.sh", import.meta.url), "utf8");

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
});

test("Azure releases pin the official deployment binary and never echo its token", async () => {
  const text = await workflow();
  const deploy = await script();
  assert.match(text, /DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_API_TOKEN \}\}/);
  assert.match(text, /DEPLOYMENT_TOKEN: \$\{\{ secrets\.AZURE_STATIC_WEB_APPS_PREVIEW_API_TOKEN \}\}/);
  assert.match(deploy, /if \[\[ -z "\$\{DEPLOYMENT_TOKEN:-\}" \]\]; then/);
  assert.match(deploy, /38108a93c2f2386114379516cfd798a5498e7390a523e52e5affb566dfe16446/);
  assert.match(deploy, /sha256sum -c -/);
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
  assert.match(text, /name: azure-production-known-good-\$\{\{ github\.run_id \}\}-\$\{\{ github\.run_attempt \}\}/);
  assert.match(text, /if: \$\{\{ success\(\) && steps\.verify\.outcome == 'success' \}\}/);
  assert.match(text, /if: \$\{\{ failure\(\) && steps\.deploy\.outcome == 'success' && steps\.verify\.outcome == 'failure' && steps\.baseline\.outputs\.available == 'true' \}\}/);
  assert.match(text, /bash artifacts\/rollback\/deploy\.sh/);
  assert.match(text, /startsWith\("azure-production-known-good-"\)/i);
  assert.match(text, /actions\/artifacts\/\$\{artifact\}\/zip/);
  assert.doesNotMatch(text, /travel\.jamula\.(net|com)|custom.?domain/i);
});

const origin = "https://azure.test";
const tripId = "8ef3530a-44df-4f39-b35e-f4f6db2d368b";
const credentials = { origin, session: "session-secret", csrf: "csrf-secret", tripId };
const noDelay = () => Promise.resolve();
const quiet = { log() {}, error() {} };
const response = (status, body) => new Response(body === undefined ? "html" : JSON.stringify(body), { status });
const mock = (failure = "") => {
  const requests = [];
  const fetchImpl = async (url, options) => {
    const path = new URL(url).pathname;
    requests.push({ path, options });
    if (path === "/") return response(200);
    if (path === "/api/live") return response(200, { status: "alive" });
    if (path === "/api/v1/auth/session") {
      if (!options.headers?.Cookie) return response(failure === "anonymous-auth" ? 404 : 401);
      return response(200, { userId: "synthetic", sessionId: "session", csrfToken: "csrf-secret" });
    }
    if (path === "/api/v1/health") return failure === "readiness" ? response(503, { error: "unavailable" }) : response(200, { status: "ok" });
    if (path === "/api/v1/mcp") {
      if (!options.headers?.Cookie) return response(failure === "anonymous-mcp" ? 404 : 401);
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      assert.equal(options.headers["X-Travel-CSRF"], "csrf-secret");
      assert.equal(options.headers.Origin, origin);
      const body = JSON.parse(options.body);
      if (failure === "rpc-error") return response(200, { jsonrpc: "2.0", id: body.id, error: { code: -32000 } });
      if (failure === "wrong-rpc-id") return response(200, { jsonrpc: "2.0", id: body.id + 1, result: {} });
      if (body.method === "tools/list") return failure === "missing-handler" ? response(404) : response(200,
        { jsonrpc: "2.0", id: body.id, result: { tools: failure === "missing-tool" ? [] :
          failure === "missing-feedback-tool" ? [{ name: "travel.get_trip" }] : [{ name: "travel.get_trip" }, { name: "travel.send_feedback" }] } });
      return response(200, { jsonrpc: "2.0", id: body.id, result: failure === "trip" ? { isError: true } :
        { isError: false, structuredContent: { tripId } } });
    }
    return response(404);
  };
  return { requests, fetchImpl };
};

test("Azure verification allows explicit foundation preview but blocks missing API for promotion", async () => {
  const { requests, fetchImpl } = mock("anonymous-auth");
  await verify({ origin, requireApi: false, fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(requests.map(item => item.path), ["/", "/api/live"]);
  for (const failure of ["anonymous-auth", "anonymous-mcp", "readiness", "missing-handler", "missing-tool", "missing-feedback-tool", "rpc-error", "wrong-rpc-id", "trip"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }), /Azure|Anonymous|Authenticated|Persistence/);
  }
  const success = mock();
  await verify({ ...credentials, fetchImpl: success.fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(success.requests.map(item => item.path), ["/", "/api/live", "/api/v1/auth/session", "/api/v1/mcp",
    "/api/v1/auth/session", "/api/v1/health", "/api/v1/mcp", "/api/v1/mcp"]);
  await assert.rejects(verify({ origin, requireApi: true, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_SESSION/);
  await assert.rejects(verify({ ...credentials, previewOrigin: origin, fetchImpl, sleep: noDelay, log: quiet }), /distinct/);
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
  assert.match(bicep, /totalThroughputLimit: cosmosThroughput/);
  assert.match(bicep, /disableLocalAuth: true/);
  assert.match(bicep, /partitionKey:[\s\S]*paths: \['\/partitionKey'\]/);
  assert.match(bicep, /roleDefinitionId: '\$\{cosmos\.id\}\/sqlRoleDefinitions\/00000000-0000-0000-0000-000000000002'/);
  assert.match(bicep, /resource site '[^']+' existing/);
  assert.match(bicep, /param cosmosPrincipalId string = ''/);
  assert.match(bicep, /resource dataRole [^\n]+ = if \(!empty\(cosmosPrincipalId\)\)/);
  assert.match(bicep, /principalId: cosmosPrincipalId/);
  assert.doesNotMatch(bicep, /principalId: site\.identity\.principalId/);
  assert.match(bicep, /param previewSiteName string = 'travel-web-preview'/);
  assert.match(bicep, /param previewCosmosContainerName string = 'preview-data'/);
  assert.match(bicep, /resource previewDataRole [^\n]+ = if \(!empty\(previewCosmosPrincipalId\)\)/);
  assert.match(bicep, /scope: '\$\{cosmos\.id\}\/dbs\/\$\{cosmosDatabaseName\}\/colls\/\$\{previewCosmosContainerName\}'/);
});
