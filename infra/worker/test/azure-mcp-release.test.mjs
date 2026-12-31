import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { verify } from "../../azure/verify-release.mjs";

const origin = "https://azure.test";
const tripId = "8ef3530a-44df-4f39-b35e-f4f6db2d368b";
const mcpToken = "a".repeat(43);
const sha = "a".repeat(64);
const credentials = { origin, buildId: sha, session: "session-secret", csrf: "csrf-secret", tripId, mcpToken };
const quiet = { log() {}, error() {} };
const noDelay = () => Promise.resolve();
const response = (status, body) => new Response(body === undefined ? "html" : JSON.stringify(body), { status });
const raw = (status, text) => new Response(text, { status });
const notFound = message => ({ error: message === undefined ? { code: "not_found" } : { code: "not_found", message } });
const rpc = (id, result) => ({ jsonrpc: "2.0", id, result });

function mock(failure) {
  const requests = [];
  const failures = new Set(Array.isArray(failure) ? failure : failure == null ? [] : [failure]);
  const fails = name => failures.has(name);
  const fetchImpl = async (url, options) => {
    const path = new URL(url).pathname;
    const body = options.body && JSON.parse(options.body);
    requests.push({ path, options, body });
    if (path === "/") return response(200);
    if (path === "/build.json") return response(200, { buildId: sha });
    if (path === "/api/live") return response(200, { status: "alive", buildId: sha });
    if (path === "/api/v1/auth/session") {
      if (!options.headers?.Cookie) return response(401);
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      return response(200, { userId: "synthetic", sessionId: "session", csrfToken: "csrf-secret",
        ...(fails("missing-owner") ? {} : { isOwner: fails("global-owner") }) });
    }
    if (path === "/api/v1/auth/bootstrap") return response(403);
    if (path === "/api/v1/trips") return response(200, { trips: [{ id: tripId, title: "private fixture title" }] });
    if (path === "/api/v1/auth/session/trips") {
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      if (fails("trips-unavailable")) return response(503);
      if (fails("membership-endpoint-missing")) return response(404, notFound("The resource was not found."));
      if (fails("membership-code-only-missing")) return response(404, notFound());
      if (fails("membership-empty-missing")) return raw(404, "");
      if (fails("membership-blank-missing")) return raw(404, " \n");
      if (fails("membership-html-missing")) return raw(404, "<html>private fixture title</html>");
      if (fails("membership-malformed-missing")) return raw(404, "{");
      if (fails("membership-text-missing")) return raw(404, "The resource was not found.");
      if (fails("membership-error-404")) return response(404, { error: { code: "unauthorized" } });
      if (fails("membership-empty-object")) return response(404, {});
      if (fails("membership-null")) return raw(404, "null");
      if (fails("membership-data-404")) return response(404, { trips: [{ id: tripId, role: "viewer", title: "private fixture title" }] });
      if (fails("membership-error-data-404")) return response(404, {
        error: { code: "not_found", message: "The resource was not found." },
        trips: [{ id: tripId, role: "viewer", title: "private fixture title" }] });
      if (fails("membership-error-extra-404")) return response(404, { error: { code: "not_found", trips: ["private fixture title"] } });
      if (fails("membership-duplicate-message")) return raw(404,
        '{"error":{"code":"not_found","message":{"trips":["private fixture title"]},"message":"missing"}}');
      if (fails("membership-duplicate-code")) return raw(404,
        '{"error":{"code":"unauthorized","code":"not_found","message":"missing"}}');
      if (fails("membership-nested-message")) return response(404, notFound({ trips: [{ id: tripId, title: "private fixture title" }] }));
      if (fails("membership-array-message")) return response(404, notFound(["private fixture title"]));
      if (fails("membership-number-message")) return response(404, notFound(404));
      const trips = [{ id: tripId, role: "viewer" }];
      if (fails("no-trips")) trips.length = 0;
      if (fails("extra-trip") || fails("multiple-trips")) trips.push({ id: "other-synthetic-trip", role: "viewer" });
      if (fails("wrong-configured-trip")) trips[0].id = "other-synthetic-trip";
      if (fails("wrong-role")) trips[0].role = "owner";
      if (fails("missing-role")) delete trips[0].role;
      return response(200, fails("invalid-trips") ? { trips: {} } : { trips });
    }
    if (path === "/api/v1/mcp/authorizations") {
      assert.equal(options.method, "POST");
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      assert.equal(options.headers.Origin, origin);
      assert.equal(options.headers["X-Travel-CSRF"], "csrf-secret");
      assert.deepEqual(body, { tripId, scope: "read" });
      if (failure === "grant") return response(403);
      return response(201, { token: failure === "malformed-grant-token" ? `${mcpToken}\n` : mcpToken,
        tripId: failure === "wrong-grant-trip" ? "wrong-trip" : tripId, scope: failure === "wrong-grant-scope" ? "write" : "read" });
    }
    if (path === "/api/v1/health") return fails("readiness") ? response(503) : response(200, { status: "ok" });
    if (path === "/api/mcp") {
      assert.equal(options.method, "POST");
      assert.equal(options.headers["Content-Type"], "application/json");
      assert.equal(options.headers.Accept, "application/json");
      const bearerOnly = !options.headers.Cookie;
      if (options.headers.Cookie) {
        assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
        assert.equal(options.headers.Origin, origin);
        assert.equal(options.headers["X-Travel-CSRF"], "csrf-secret");
        if (fails("mismatched-session")) return response(401, { jsonrpc: "2.0", id: body.id, error: { code: -32001 } });
      } else {
        assert.equal(options.headers.Origin, undefined);
        assert.equal(options.headers["X-Travel-CSRF"], undefined);
      }
      if (!options.headers.Authorization) return response(401, { jsonrpc: "2.0", id: body.id, error: { code: -32001 } });
      if (bearerOnly && fails("wrong-token") || options.headers.Authorization !== `Bearer ${mcpToken}`)
        return response(401, { jsonrpc: "2.0", id: body.id, error: { code: -32001 } });
      if (bearerOnly && failure === "missing-handler") return response(404);
      if (bearerOnly && failure === "rpc-error") return response(200, { jsonrpc: "2.0", id: body.id, error: { code: -32003 } });
      if (bearerOnly && failure === "wrong-rpc-id") return response(200, rpc(body.id + 1, {}));
      if (body.method === "tools/list")
        return response(200, rpc(body.id, { tools: bearerOnly && failure === "missing-tool" ? [] : bearerOnly && failure === "missing-feedback" ?
          [{ name: "travel.get_trip" }] : [{ name: "travel.get_trip" }, { name: "travel.send_feedback" }] }));
      assert.equal(body.method, "tools/call");
      assert.equal(body.params.name, "travel.get_trip");
      assert.deepEqual(body.params.arguments, { tripId });
      return response(200, rpc(body.id, failure === "trip" ? { isError: true } :
        { isError: false, structuredContent: { tripId: failure === "wrong-trip" ? "wrong-trip" : tripId } }));
    }
    return response(404);
  };
  return { requests, fetchImpl };
}

test("Azure full verification defaults on and only exact false allows a foundation-only preview", async () => {
  for (const value of [undefined, null, "", "true", "TRUE", "False", " false", "false ", "0", "typo"]) {
    const { fetchImpl } = mock();
    await assert.rejects(verify({ origin, buildId: sha, requireApi: value, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_SESSION/);
  }
  for (const value of [false, "false"]) {
    const { requests, fetchImpl } = mock();
    await verify({ origin, buildId: sha, requireApi: value, fetchImpl, sleep: noDelay, log: quiet });
    assert.deepEqual(requests.map(item => item.path), ["/", "/build.json", "/api/live"]);
  }
  const { requests, fetchImpl } = mock();
  await verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(requests.map(item => item.path), ["/", "/build.json", "/api/live", "/api/v1/auth/session", "/api/mcp",
    "/api/v1/auth/session", "/api/v1/auth/session/trips", "/api/v1/health", "/api/mcp", "/api/mcp", "/api/mcp"]);
  for (const key of ["session", "csrf", "tripId", "mcpToken"]) {
    await assert.rejects(verify({ ...credentials, [key]: undefined, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_/);
  }
});

test("Azure rejects a global owner or a release account with access outside its sole viewer trip", async () => {
  for (const failure of ["global-owner", "missing-owner"]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /release account must not have global-owner privilege/);
    assert.equal(requests.some(({ path }) => path === "/api/v1/auth/session/trips"), false);
  }
  for (const failure of ["no-trips", "extra-trip", "wrong-configured-trip", "wrong-role", "missing-role", "invalid-trips"]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }),
      /(?:access only to the configured dedicated synthetic trip|requires viewer access|expected a trips list)/);
    assert.equal(requests.some(({ path }) => path === "/api/v1/health"), false);
  }
  const { fetchImpl } = mock("trips-unavailable");
  await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /Release account trips: expected HTTP 200, got 503/);
  const missing = mock("membership-endpoint-missing");
  await assert.rejects(verify({ ...credentials, fetchImpl: missing.fetchImpl, sleep: noDelay, log: quiet }),
    /Release account trips: expected HTTP 200, got 404/);
  assert.equal(missing.requests.some(({ path }) => path === "/api/v1/trips"), false);
});

test("Azure legacy preflight and production rollback tolerate only missing minimal memberships without a dashboard fallback", async t => {
  const dir = join(process.cwd(), ".azure-legacy-membership-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const tokenFile = join(dir, "token");
  const legacy = mock("membership-endpoint-missing");
  const logs = [];
  await verify({ ...credentials, mcpToken: undefined, environment: "production", previewOrigin: "https://preview.test",
    preflight: true, mintToken: true, tokenFile, fetchImpl: legacy.fetchImpl, sleep: noDelay,
    log: { log: message => logs.push(message), error() {} } });
  assert.equal(readFileSync(tokenFile, "utf8"), mcpToken);
  assert.ok(logs.some(message => message.includes("normal post-deployment verification enforces it")));
  assert.equal(legacy.requests.some(({ path }) => path === "/api/v1/trips"), false);
  assert.ok(legacy.requests.some(({ path }) => path === "/api/v1/mcp/authorizations"));
  assert.equal(legacy.requests.some(({ body }) => body?.method === "tools/call"), false);
  assert.equal(legacy.requests.filter(({ body }) => body?.method === "tools/list" && body.id > 1).length, 2);
  const rollback = mock("membership-endpoint-missing");
  await verify({ ...credentials, environment: "production", previewOrigin: "https://preview.test",
    rollback: true, fetchImpl: rollback.fetchImpl, sleep: noDelay, log: quiet });
  assert.equal(rollback.requests.some(({ path }) => path === "/api/v1/trips"), false);
  assert.equal(rollback.requests.some(({ body }) => body?.method === "tools/call"), false);
  assert.equal(rollback.requests.filter(({ body }) => body?.method === "tools/list" && body.id > 1).length, 2);
  for (const failure of ["trips-unavailable", "extra-trip"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, environment: "production", previewOrigin: "https://preview.test",
      rollback: true, fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }), /Release account trips/);
  }
  await assert.rejects(verify({ ...credentials, rollback: true, fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }),
    /only available for production rollback/);
  await assert.rejects(verify({ ...credentials, environment: "production", previewOrigin: "https://preview.test",
    rollback: true, preflight: true, fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }), /only available for production rollback/);
});

test("Azure legacy 404 stages preview and production and keeps restored baseline binding", async t => {
  const dir = join(process.cwd(), ".azure-release-scope-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const preview = { environment: "preview", productionOrigin: "https://production.test" };
  const production = { environment: "production", previewOrigin: "https://preview.test" };
  const compatible = ["membership-endpoint-missing", "membership-code-only-missing", "membership-empty-missing", "membership-blank-missing"];
  for (const [index, environment] of [preview, production].entries()) {
    for (const failure of compatible) {
      const legacy = mock(failure);
      const tokenFile = join(dir, `${failure}-${index}`);
      await verify({ ...credentials, ...environment, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
        fetchImpl: legacy.fetchImpl, sleep: noDelay, log: quiet });
      assert.equal(readFileSync(tokenFile, "utf8"), mcpToken);
      assert.equal(legacy.requests.some(({ path }) => path === "/api/v1/trips"), false);
      assert.equal(legacy.requests.some(({ body }) => body?.method === "tools/call"), false);
      assert.equal(legacy.requests.filter(({ body }) => body?.method === "tools/list" && body.id > 1).length, 2);
    }
    const normal = mock("membership-empty-missing");
    await assert.rejects(verify({ ...credentials, ...environment, fetchImpl: normal.fetchImpl, sleep: noDelay, log: quiet }),
      /Release account trips: expected HTTP 200, got 404/);
    assert.equal(normal.requests.some(({ path }) => path === "/api/v1/trips"), false);
    assert.equal(normal.requests.some(({ body }) => body?.method === "tools/call"), false);
  }
  for (const failure of compatible) {
    const restored = mock(failure);
    await verify({ ...credentials, ...production, rollback: true, fetchImpl: restored.fetchImpl, sleep: noDelay, log: quiet });
    assert.equal(restored.requests.some(({ path }) => path === "/api/v1/trips"), false);
    assert.equal(restored.requests.some(({ body }) => body?.method === "tools/call"), false);
    assert.equal(restored.requests.filter(({ body }) => body?.method === "tools/list" && body.id > 1).length, 2);
  }
  for (const [failure, message] of [["global-owner", /global-owner privilege/], ["mismatched-session", /Release session MCP binding/],
    ["wrong-token", /Authenticated MCP tools/], ["readiness", /Persistence readiness/]]) {
    const restored = mock(["membership-endpoint-missing", failure]);
    await assert.rejects(verify({ ...credentials, ...production, rollback: true, fetchImpl: restored.fetchImpl, sleep: noDelay, log: quiet }), message);
    assert.equal(restored.requests.some(({ path }) => path === "/api/v1/trips"), false);
    assert.equal(restored.requests.some(({ body }) => body?.method === "tools/call"), false);
  }
  const current = mock();
  await verify({ ...credentials, ...production, rollback: true, fetchImpl: current.fetchImpl, sleep: noDelay, log: quiet });
  assert.equal(current.requests.some(({ body }) => body?.method === "tools/call"), true);
  for (const failure of ["extra-trip", "wrong-configured-trip", "wrong-role", "missing-role", "invalid-trips"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, ...production, rollback: true, fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }),
      /Release account trips/);
    assert.equal(failed.requests.some(({ body }) => body?.method === "tools/call"), false);
  }
});

test("Azure release scope rejects malformed or data-carrying 404 payloads before minting or rollback", async t => {
  const dir = join(process.cwd(), ".azure-release-invalid-scope-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const tokenFile = join(dir, "token");
  const rejected = ["membership-html-missing", "membership-malformed-missing", "membership-text-missing", "membership-error-404",
    "membership-empty-object", "membership-null", "membership-data-404", "membership-error-data-404", "membership-error-extra-404",
    "membership-duplicate-message", "membership-duplicate-code", "membership-nested-message",
    "membership-array-message", "membership-number-message"];
  for (const failure of rejected) {
    for (const mode of [{ environment: "preview", productionOrigin: "https://production.test", preflight: true, mintToken: true, tokenFile },
      { environment: "production", previewOrigin: "https://preview.test", preflight: true, mintToken: true, tokenFile },
      { environment: "production", previewOrigin: "https://preview.test", rollback: true }]) {
      const failed = mock(failure);
      const logs = [];
      await assert.rejects(verify({ ...credentials, ...mode, fetchImpl: failed.fetchImpl, sleep: noDelay,
        log: { log() {}, error: message => logs.push(message) } }), /Release account trips: expected only a missing-route 404/);
      assert.equal(failed.requests.some(({ path }) => path === "/api/v1/trips" || path === "/api/v1/mcp/authorizations"), false);
      assert.equal(failed.requests.some(({ path }) => path === "/api/v1/health"), false);
      assert.equal(failed.requests.some(({ body }) => body?.method === "tools/call"), false);
      assert.doesNotMatch(logs.join("\n"), /private fixture title|session-secret|csrf-secret|mcp-secret/);
      assert.throws(() => readFileSync(tokenFile), { code: "ENOENT" });
    }
  }
});

test("Azure MCP verification fails closed when the bearer endpoint or trip-scoped token is unusable", async () => {
  for (const failure of ["wrong-token", "missing-handler", "rpc-error", "wrong-rpc-id", "missing-tool", "missing-feedback", "trip", "wrong-trip"]) {
    const { fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet }), /Authenticated MCP/);
  }
  const { requests, fetchImpl } = mock();
  const delays = [];
  let attempts = 0;
  await verify({ ...credentials, fetchImpl: (url, options) => {
    if (new URL(url).pathname === "/api/v1/health" && attempts++ === 0) return Promise.resolve(response(503));
    return fetchImpl(url, options);
  }, sleep: delay => { delays.push(delay); return Promise.resolve(); }, log: quiet });
  assert.deepEqual(delays, [5000]);
  assert.equal(requests.filter(item => item.path === "/api/mcp" && item.options.headers.Authorization).length, 3);
});

test("Azure standalone verification rejects another session's bearer token but retains bearer-only probes", async () => {
  const failed = mock("mismatched-session");
  await assert.rejects(verify({ ...credentials, fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }),
    /Release session MCP binding: expected HTTP 200, got 401/);
  const calls = failed.requests.filter(item => item.path === "/api/mcp" && item.options.headers.Authorization);
  assert.equal(calls.length, 18);
  assert.ok(calls.every(item => item.options.headers.Cookie && item.body.method === "tools/list"));
  const success = mock();
  await verify({ ...credentials, fetchImpl: success.fetchImpl, sleep: noDelay, log: quiet });
  const verified = success.requests.filter(item => item.path === "/api/mcp" && item.options.headers.Authorization);
  assert.deepEqual(verified.map(item => Boolean(item.options.headers.Cookie)), [true, false, false]);
  assert.deepEqual(verified.map(item => item.body.method), ["tools/list", "tools/list", "tools/call"]);
});

test("Azure preflight acquires and probes a fresh private MCP token before upload", async t => {
  const dir = join(process.cwd(), ".azure-token-test-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const tokenFile = join(dir, "token");
  const { requests, fetchImpl } = mock();
  await verify({ ...credentials, mcpToken: undefined, environment: "production", previewOrigin: "https://preview.test",
    preflight: true, mintToken: true, tokenFile, fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(requests.map(item => item.path), ["/api/live", "/api/v1/auth/session", "/api/mcp",
    "/api/v1/auth/session", "/api/v1/auth/session/trips", "/api/v1/mcp/authorizations", "/api/v1/auth/session", "/api/v1/health",
    "/api/mcp", "/api/mcp", "/api/mcp"]);
  assert.equal(readFileSync(tokenFile, "utf8"), mcpToken);
  if (process.platform !== "win32") assert.equal((await import("node:fs")).statSync(tokenFile).mode & 0o777, 0o600);
  for (const failure of ["grant", "wrong-grant-trip", "wrong-grant-scope", "malformed-grant-token"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
      fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }), /Fresh release MCP token/);
  }
  await assert.rejects(verify({ ...credentials, preflight: true, mintToken: true, fetchImpl, sleep: noDelay, log: quiet }), /private token file/);
  await assert.rejects(verify({ ...credentials, environment: "production", preflight: true, fetchImpl, sleep: noDelay, log: quiet }), /distinct preview/);
});

test("Azure preflight validates release-account scope before minting and reports only missing credentials", async () => {
  for (const failure of ["global-owner", "extra-trip"]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile: "unused",
      fetchImpl, sleep: noDelay, log: quiet }), /(?:release account|Release account)/);
    assert.equal(requests.some(({ path }) => path === "/api/v1/mcp/authorizations"), false);
  }
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  const env = { ...process.env, PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_MODE: "preflight",
    RELEASE_MCP_TOKEN_FILE: "unused", RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "" };
  const result = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
  assert.equal(result.status, 1);
  assert.equal(result.stderr.trim(), "Authenticated Azure verification requires RELEASE_SESSION, RELEASE_CSRF, RELEASE_TRIP_ID");
  assert.doesNotMatch(result.stderr, /RELEASE_MCP_TOKEN/);
  const { fetchImpl } = mock();
  await assert.rejects(verify({ ...credentials, mcpToken: undefined, fetchImpl, sleep: noDelay, log: quiet }),
    /requires RELEASE_MCP_TOKEN/);
});

test("Azure preflight rejects a global owner or cross-trip account before minting a token", async t => {
  const dir = join(process.cwd(), ".azure-release-account-test-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  for (const [failure, message] of [["global-owner", /global-owner privilege/], ["multiple-trips", /access only/]]) {
    const tokenFile = join(dir, failure);
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
      fetchImpl, sleep: noDelay, log: quiet }), message);
    assert.ok(requests.every(({ path }) => path !== "/api/v1/mcp/authorizations"));
    assert.throws(() => readFileSync(tokenFile), { code: "ENOENT" });
  }
});

test("Azure preflight does not overwrite an existing token file or retry a local write failure", async t => {
  const dir = join(process.cwd(), ".azure-token-conflict-" + process.pid);
  mkdirSync(dir);
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const tokenFile = join(dir, "token");
  writeFileSync(tokenFile, "existing");
  const { requests, fetchImpl } = mock();
  const options = { ...credentials, preflight: true, mintToken: true, tokenFile, fetchImpl, sleep: noDelay, log: quiet };
  await assert.rejects(verify(options), { code: "EEXIST" });
  assert.equal(readFileSync(tokenFile, "utf8"), "existing");
  assert.equal(requests.filter(({ path }) => path === "/api/v1/mcp/authorizations").length, 1);
});

test("Azure explicit initial owner bootstrap never creates credentials and verifies the public bootstrap surface", async () => {
  const { requests, fetchImpl } = mock();
  const options = { origin, buildId: sha, initialBootstrap: true, fetchImpl, sleep: noDelay, log: quiet };
  await verify({ ...options, preflight: true, mintToken: true });
  assert.deepEqual(requests, []);
  await verify(options);
  assert.deepEqual(requests.map(item => item.path), ["/", "/build.json", "/api/live", "/api/v1/auth/session", "/api/mcp", "/api/v1/auth/bootstrap"]);
  const bootstrap = requests.at(-1);
  assert.equal(bootstrap.options.headers["X-Travel-Bootstrap-Key"], undefined);
  assert.deepEqual(JSON.parse(bootstrap.options.body), { displayName: "" });
  await assert.rejects(verify({ ...options, baselineAvailable: true, preflight: true }), /no verified production baseline/);
  await assert.rejects(verify({ ...options, session: "provided", preflight: true }), /either no release credentials/);
  await assert.rejects(verify({ origin, buildId: sha, preflight: true, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_SESSION/);
});

test("Azure verifier CLI defaults unset and misspelled flags to the full gate", () => {
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  for (const value of [undefined, "typo"]) {
    const env = { ...process.env, PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "" };
    if (value === undefined) delete env.REQUIRE_TRAVEL_API;
    else env.REQUIRE_TRAVEL_API = value;
    const result = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /RELEASE_SESSION.*RELEASE_CSRF.*RELEASE_TRIP_ID.*RELEASE_MCP_TOKEN/);
  }
});

test("Azure SWA forwards the managed API without a navigation fallback", async () => {
  const config = JSON.parse(await readFile(new URL("../../azure/staticwebapp.config.json", import.meta.url), "utf8"));
  assert.ok(config.navigationFallback.exclude.includes("/api/*"));
  assert.deepEqual(config.routes.find(route => route.route === "/build.json").headers, { "Cache-Control": "no-store" });
});
