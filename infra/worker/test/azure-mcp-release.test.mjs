import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { constants, mkdtempSync, readFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { verify } from "../../azure/verify-release.mjs";

const origin = "https://azure.test";
const tripId = "8ef3530a-44df-4f39-b35e-f4f6db2d368b";
const mcpToken = "a".repeat(43);
const sha = "a".repeat(64);
const credentials = { origin, buildId: sha, session: "session-secret", csrf: "csrf-secret", tripId, mcpToken };
const quiet = { log() {}, error() {} };
function isolatedToken(t, name = "azure-preview-mcp-token") {
  const previous = process.env.RUNNER_TEMP;
  const root = mkdtempSync(join(tmpdir(), "travel-token-"));
  process.env.RUNNER_TEMP = root;
  t.after(() => {
    if (previous === undefined) delete process.env.RUNNER_TEMP;
    else process.env.RUNNER_TEMP = previous;
    rmSync(root, { recursive: true, force: true });
  });
  return join(root, name);
}
const noFollowSupported = typeof constants.O_NOFOLLOW === "number" && constants.O_NOFOLLOW > 0;
const missingNoFollow = /cannot be opened without no-follow support/;
async function settleMint(promise, tokenFile, expected) {
  if (noFollowSupported) {
    await promise;
    assert.equal(readFileSync(tokenFile, "utf8"), expected);
    return true;
  }
  await assert.rejects(promise, missingNoFollow);
  assert.throws(() => readFileSync(tokenFile), { code: "ENOENT" });
  return false;
}
const noDelay = () => Promise.resolve();
const response = (status, body) => new Response(body === undefined ? "html" : JSON.stringify(body), { status });
const raw = (status, text) => new Response(text, { status });
const notFound = message => ({ error: message === undefined ? { code: "not_found" } : { code: "not_found", message } });
const rpc = (id, result) => ({ jsonrpc: "2.0", id, result });

function mock(failure, token = mcpToken) {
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
      return response(201, { token: failure === "malformed-grant-token" ? `${token}\n` : token,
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
      if (bearerOnly && fails("wrong-token") || options.headers.Authorization !== `Bearer ${token}`)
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
    await verify({ origin, buildId: sha, environment: "preview", requireApi: value, fetchImpl, sleep: noDelay, log: quiet });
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
  const tokenFile = isolatedToken(t);
  const legacy = mock("membership-endpoint-missing");
  const logs = [];
  await settleMint(verify({ ...credentials, mcpToken: undefined, environment: "production", previewOrigin: "https://preview.test",
    preflight: true, mintToken: true, tokenFile, fetchImpl: legacy.fetchImpl, sleep: noDelay,
    log: { log: message => logs.push(message), error() {} } }), tokenFile, mcpToken);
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
  const preview = { environment: "preview", productionOrigin: "https://travel.jamula.net" };
  const production = { environment: "production", previewOrigin: "https://preview.test" };
  const compatible = ["membership-endpoint-missing", "membership-code-only-missing", "membership-empty-missing", "membership-blank-missing"];
  for (const environment of [preview, production]) {
    for (const failure of compatible) {
      const legacy = mock(failure);
      const tokenFile = isolatedToken(t);
      await settleMint(verify({ ...credentials, ...environment, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
        fetchImpl: legacy.fetchImpl, sleep: noDelay, log: quiet }), tokenFile, mcpToken);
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
  const tokenFile = isolatedToken(t);
  const rejected = ["membership-html-missing", "membership-malformed-missing", "membership-text-missing", "membership-error-404",
    "membership-empty-object", "membership-null", "membership-data-404", "membership-error-data-404", "membership-error-extra-404",
    "membership-duplicate-message", "membership-duplicate-code", "membership-nested-message",
    "membership-array-message", "membership-number-message"];
  for (const failure of rejected) {
    for (const mode of [{ environment: "preview", productionOrigin: "https://travel.jamula.net", preflight: true, mintToken: true, tokenFile },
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
  const tokenFile = isolatedToken(t);
  const { requests, fetchImpl } = mock();
  const wroteToken = await settleMint(verify({ ...credentials, mcpToken: undefined, environment: "production", previewOrigin: "https://preview.test",
    preflight: true, mintToken: true, tokenFile, fetchImpl, sleep: noDelay, log: quiet }), tokenFile, mcpToken);
  assert.deepEqual(requests.map(item => item.path), ["/api/live", "/api/v1/auth/session", "/api/mcp",
    "/api/v1/auth/session", "/api/v1/auth/session/trips", "/api/v1/mcp/authorizations", "/api/v1/auth/session", "/api/v1/health",
    "/api/mcp", "/api/mcp", "/api/mcp"]);
  if (wroteToken && process.platform !== "win32") assert.equal((await import("node:fs")).statSync(tokenFile).mode & 0o777, 0o600);
  for (const failure of ["grant", "wrong-grant-trip", "wrong-grant-scope", "malformed-grant-token"]) {
    const failed = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
      fetchImpl: failed.fetchImpl, sleep: noDelay, log: quiet }), /Fresh release MCP token/);
  }
  await assert.rejects(verify({ ...credentials, preflight: true, mintToken: true, fetchImpl, sleep: noDelay, log: quiet }), /private token file/);
  await assert.rejects(verify({ ...credentials, environment: "production", preflight: true, fetchImpl, sleep: noDelay, log: quiet }), /distinct preview/);
});

test("Azure preflight validates release-account scope before minting and reports only missing credentials", async t => {
  for (const failure of ["global-owner", "extra-trip"]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile: isolatedToken(t),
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
  const tokenFile = isolatedToken(t);
  for (const [failure, message] of [["global-owner", /global-owner privilege/], ["multiple-trips", /access only/]]) {
    const { requests, fetchImpl } = mock(failure);
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
      fetchImpl, sleep: noDelay, log: quiet }), message);
    assert.ok(requests.every(({ path }) => path !== "/api/v1/mcp/authorizations"));
    assert.throws(() => readFileSync(tokenFile), { code: "ENOENT" });
  }
});

test("Azure preflight does not overwrite an existing token file or retry a local write failure", async t => {
  const tokenFile = isolatedToken(t);
  writeFileSync(tokenFile, "existing");
  const { requests, fetchImpl } = mock();
  const options = { ...credentials, preflight: true, mintToken: true, tokenFile, fetchImpl, sleep: noDelay, log: quiet };
  await assert.rejects(verify(options), noFollowSupported ? { code: "EEXIST" } : missingNoFollow);
  assert.equal(readFileSync(tokenFile, "utf8"), "existing");
  assert.equal(requests.filter(({ path }) => path === "/api/v1/mcp/authorizations").length, 1);
});

test("Azure explicit initial owner bootstrap never creates credentials and verifies the public bootstrap surface", async () => {
  const { requests, fetchImpl } = mock();
  const options = { origin, buildId: sha, environment: "preview", initialBootstrap: true, fetchImpl, sleep: noDelay, log: quiet };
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

test("Azure verifier rejects rollback and production exceptions that skip authenticated checks", async () => {
  const production = { origin, buildId: sha, environment: "production", previewOrigin: "https://preview.test" };
  for (const [options, message] of [
    [{ ...production, rollback: true, initialBootstrap: true }, /Production rollback requires authenticated Azure verification/],
    [{ ...production, rollback: true, requireApi: false }, /Production rollback requires authenticated Azure verification/],
    [{ ...production, rollback: true, requireApi: "false", initialBootstrap: "true" }, /Production rollback requires authenticated Azure verification/],
    [{ ...production, requireApi: false }, /Authenticated Azure verification is required for production and rollback/],
    [{ ...production, requireApi: "false" }, /Authenticated Azure verification is required for production and rollback/],
  ]) {
    const { requests, fetchImpl } = mock();
    await assert.rejects(verify({ ...options, fetchImpl, sleep: noDelay, log: quiet }), message);
    assert.deepEqual(requests, []);
  }
  for (const [environment, foundationMessage, bootstrapMessage] of [
    [undefined, /Foundation-only Azure verification requires RELEASE_ENVIRONMENT=preview/, /Initial owner bootstrap requires RELEASE_ENVIRONMENT to be preview or production/],
    ["", /Foundation-only Azure verification requires RELEASE_ENVIRONMENT=preview/, /Initial owner bootstrap requires RELEASE_ENVIRONMENT to be preview or production/],
    ["typo", /RELEASE_ENVIRONMENT must be preview or production/, /RELEASE_ENVIRONMENT must be preview or production/],
  ]) {
    const foundation = mock();
    await assert.rejects(verify({ origin, buildId: sha, environment, requireApi: false, fetchImpl: foundation.fetchImpl, sleep: noDelay, log: quiet }),
      foundationMessage);
    assert.deepEqual(foundation.requests, []);
    const bootstrap = mock();
    await assert.rejects(verify({ origin, buildId: sha, environment, initialBootstrap: true, fetchImpl: bootstrap.fetchImpl, sleep: noDelay, log: quiet }),
      bootstrapMessage);
    assert.deepEqual(bootstrap.requests, []);
  }
  const typoAuthenticated = mock();
  await assert.rejects(verify({ ...credentials, environment: "typo", fetchImpl: typoAuthenticated.fetchImpl, sleep: noDelay, log: quiet }),
    /RELEASE_ENVIRONMENT must be preview or production/);
  assert.deepEqual(typoAuthenticated.requests, []);
  await assert.rejects(verify({ ...credentials, preflight: true, mintToken: true,
    tokenFile: join(process.cwd(), "..", "..", "azure-preview-mcp-token"),
    fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }), /private preview or production handoff/);
  for (const requireApi of [false, "false"]) {
    const credentialed = mock();
    await verify({ ...credentials, environment: "preview", initialBootstrap: true, requireApi,
      fetchImpl: credentialed.fetchImpl, sleep: noDelay, log: quiet });
    assert.ok(credentialed.requests.some(({ path }) => path === "/api/v1/health"));
    assert.ok(credentialed.requests.some(({ body }) => body?.method === "tools/call"));
    assert.equal(credentialed.requests.some(({ path }) => path === "/api/v1/auth/bootstrap"), false);
    const failedTrip = mock("trip");
    await assert.rejects(verify({ ...credentials, environment: "preview", initialBootstrap: true, requireApi,
      fetchImpl: failedTrip.fetchImpl, sleep: noDelay, log: quiet }), /Authenticated MCP trip/);
    const failedHealth = mock();
    const healthFetch = async (url, options) => new URL(url).pathname === "/api/v1/health"
      ? new Response(JSON.stringify({ status: "unavailable" }), { status: 503 })
      : failedHealth.fetchImpl(url, options);
    await assert.rejects(verify({ ...credentials, environment: "preview", initialBootstrap: true, requireApi,
      fetchImpl: healthFetch, sleep: noDelay, log: quiet }), /Persistence readiness/);
  }
  const supplied = mock();
  await verify({ ...credentials, ...production, rollback: true, initialBootstrap: true, fetchImpl: supplied.fetchImpl, sleep: noDelay, log: quiet });
  assert.ok(supplied.requests.some(({ path }) => path === "/api/v1/health"));
  assert.ok(supplied.requests.some(({ body }) => body?.method === "tools/call"));
  const legacy = mock("membership-endpoint-missing");
  await verify({ ...credentials, ...production, rollback: true, initialBootstrap: true, fetchImpl: legacy.fetchImpl, sleep: noDelay, log: quiet });
  assert.equal(legacy.requests.some(({ path }) => path === "/api/v1/health"), true);
  assert.equal(legacy.requests.some(({ body }) => body?.method === "tools/call"), false);
});

test("Azure verifier CLI defaults unset and misspelled flags to the full gate", () => {
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  for (const value of [undefined, "typo"]) {
    const env = { ...process.env, PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_ENVIRONMENT: "preview",
      RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "" };
    delete env.RELEASE_MODE;
    delete env.INITIAL_BOOTSTRAP;
    delete env.BASELINE_AVAILABLE;
    if (value === undefined) delete env.REQUIRE_TRAVEL_API;
    else env.REQUIRE_TRAVEL_API = value;
    const result = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /RELEASE_SESSION.*RELEASE_CSRF.*RELEASE_TRIP_ID.*RELEASE_MCP_TOKEN/);
    assert.doesNotMatch(`${result.stdout}${result.stderr}`, /passed/);
  }
  const invalid = { ...process.env, PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_ENVIRONMENT: "production",
    PREVIEW_ORIGIN: "https://preview.test", RELEASE_MODE: "typo", INITIAL_BOOTSTRAP: "true", REQUIRE_TRAVEL_API: "false",
    RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "" };
  delete invalid.BASELINE_AVAILABLE;
  const rejectedMode = spawnSync(process.execPath, [script], { env: invalid, encoding: "utf8" });
  assert.equal(rejectedMode.status, 1);
  assert.equal(rejectedMode.stderr.trim(), "RELEASE_MODE must be verify, preflight or rollback");
  const rollback = { ...invalid, RELEASE_MODE: "rollback", INITIAL_BOOTSTRAP: "true", REQUIRE_TRAVEL_API: "true" };
  const rejectedRollback = spawnSync(process.execPath, [script], { env: rollback, encoding: "utf8" });
  assert.equal(rejectedRollback.status, 1);
  assert.match(rejectedRollback.stderr, /Production rollback requires authenticated Azure verification/);
  assert.doesNotMatch(`${rejectedRollback.stdout}${rejectedRollback.stderr}`, /passed/);
});

test("Azure verifier accepts only the two fixed handoff paths", async t => {
  const tokenFile = isolatedToken(t);
  await settleMint(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
    fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }), tokenFile, mcpToken);
  const production = isolatedToken(t, "azure-production-mcp-token");
  await settleMint(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile: production,
    fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }), production, mcpToken);
  for (const value of [join(tmpdir(), "nested", "azure-preview-mcp-token"), join(process.cwd(), "nested", "azure-production-mcp-token")])
    await assert.rejects(verify({ ...credentials, preflight: true, mintToken: true, tokenFile: value,
      fetchImpl: mock().fetchImpl, sleep: noDelay, log: quiet }), /private preview or production handoff/);
});

test("Azure verifier retains the resolved token parent when runner temp is retargeted", async t => {
  const first = mkdtempSync(join(tmpdir(), "travel-token-a-"));
  const second = mkdtempSync(join(tmpdir(), "travel-token-b-"));
  const link = join(tmpdir(), "travel-token-link-" + process.pid);
  const kind = process.platform === "win32" ? "junction" : "dir";
  const previous = process.env.RUNNER_TEMP;
  t.after(() => {
    if (previous === undefined) delete process.env.RUNNER_TEMP;
    else process.env.RUNNER_TEMP = previous;
    rmSync(link, { force: true });
    rmSync(first, { recursive: true, force: true });
    rmSync(second, { recursive: true, force: true });
  });
  try { symlinkSync(first, link, kind); }
  catch (error) {
    if (error.code === "EPERM" || error.code === "EACCES" || error.code === "ENOTSUP") return;
    throw error;
  }
  process.env.RUNNER_TEMP = link;
  let retargeted = false;
  const fixture = mock();
  const fetchImpl = async (url, options) => {
    if (!retargeted) {
      retargeted = true;
      unlinkSync(link);
      symlinkSync(second, link, kind);
    }
    return fixture.fetchImpl(url, options);
  };
  const handoffName = "azure-preview-mcp-token";
  if (!noFollowSupported) {
    await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile: join(link, handoffName),
      fetchImpl, sleep: noDelay, log: quiet }), missingNoFollow);
    assert.throws(() => readFileSync(join(first, handoffName)), { code: "ENOENT" });
    assert.throws(() => readFileSync(join(second, handoffName)), { code: "ENOENT" });
    return;
  }
  await verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile: join(link, handoffName),
    fetchImpl, sleep: noDelay, log: quiet });
  assert.equal(readFileSync(join(first, handoffName), "utf8"), mcpToken);
  assert.throws(() => readFileSync(join(second, handoffName)), { code: "ENOENT" });
});

test("Azure verifier CLI does not follow a symlinked token handoff", t => {
  const root = mkdtempSync(join(tmpdir(), "travel-token-cli-"));
  const outsideRoot = mkdtempSync(join(tmpdir(), "travel-token-outside-"));
  const outside = join(outsideRoot, "sentinel");
  const handoff = join(root, "azure-preview-mcp-token");
  writeFileSync(outside, "sentinel-token-value-not-for-logs");
  t.after(() => {
    rmSync(root, { recursive: true, force: true });
    rmSync(outsideRoot, { recursive: true, force: true });
  });
  try { symlinkSync(outside, handoff, "file"); }
  catch (error) {
    if (error.code === "EPERM" || error.code === "EACCES" || error.code === "ENOTSUP") return;
    throw error;
  }
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  const env = { ...process.env, RUNNER_TEMP: root, RELEASE_MCP_TOKEN_FILE: handoff, RELEASE_MODE: "verify",
    PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_ENVIRONMENT: "preview" };
  const result = spawnSync(process.execPath, [script], { env, encoding: "utf8" });
  assert.equal(result.status, 1);
  assert.match(result.stderr, noFollowSupported ? /must not be a symlink/ : missingNoFollow);
  assert.doesNotMatch(`${result.stdout}${result.stderr}`, /sentinel-token-value/);
});

test("Azure verifier CLI does not open a handoff when no-follow support is unavailable", t => {
  const root = mkdtempSync(join(tmpdir(), "travel-token-nofollow-"));
  const outsideRoot = mkdtempSync(join(tmpdir(), "travel-token-substitute-"));
  const substitute = join(outsideRoot, "substitute");
  const sentinel = "substitute-token-value-not-for-logs";
  const handoff = join(root, "azure-preview-mcp-token");
  const log = join(root, "opens.log");
  const hook = join(root, "nofollow-hook.mjs");
  const wrapper = join(root, "nofollow-fs.mjs");
  writeFileSync(substitute, sentinel);
  writeFileSync(handoff, `${mcpToken}\n`, { mode: 0o600 });
  writeFileSync(hook, `import { registerHooks } from "node:module";
const wrapper = new URL("./nofollow-fs.mjs", import.meta.url).href;
registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier === "node:fs" && context.parentURL?.includes("verify-release.mjs"))
      return { url: wrapper, shortCircuit: true };
    return nextResolve(specifier, context);
  },
});
`);
  writeFileSync(wrapper, `import * as fs from "node:fs";
const log = process.env.TRAVEL_NOFOLLOW_LOG;
const substitute = process.env.TRAVEL_NOFOLLOW_SUBSTITUTE;
const constants = { ...fs.constants };
if (process.env.TRAVEL_NOFOLLOW_MODE === "zero") constants.O_NOFOLLOW = 0;
else delete constants.O_NOFOLLOW;
fs.appendFileSync(log, "wrapper-loaded " + String(constants.O_NOFOLLOW) + "\\n");
const note = kind => {
  fs.appendFileSync(log, kind + " " + fs.readFileSync(substitute, "utf8") + "\\n");
  throw Object.assign(new Error(kind + " followed a handoff"), { code: "EOPENED" });
};
export const closeSync = fs.closeSync;
export const fstatSync = fs.fstatSync;
export const readSync = () => note("readSync");
export const realpathSync = fs.realpathSync;
export const writeSync = fs.writeSync;
export const openSync = (path, flags, mode) => note("openSync " + path + " " + flags + " " + mode);
export { constants };
`);
  t.after(() => {
    rmSync(root, { recursive: true, force: true });
    rmSync(outsideRoot, { recursive: true, force: true });
  });
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  for (const mode of ["missing", "zero"]) {
    writeFileSync(log, "");
    const env = { ...process.env, RUNNER_TEMP: root, RELEASE_MCP_TOKEN_FILE: handoff, RELEASE_MODE: "verify",
      PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_ENVIRONMENT: "preview",
      TRAVEL_NOFOLLOW_LOG: log, TRAVEL_NOFOLLOW_SUBSTITUTE: substitute, TRAVEL_NOFOLLOW_MODE: mode };
    delete env.RELEASE_MCP_TOKEN;
    const result = spawnSync(process.execPath, ["--import", pathToFileURL(hook).href, script], { env, encoding: "utf8" });
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, missingNoFollow);
    assert.doesNotMatch(`${result.stdout}${result.stderr}`, new RegExp(sentinel));
    assert.doesNotMatch(`${result.stdout}${result.stderr}`, new RegExp(mcpToken));
    assert.equal(readFileSync(log, "utf8"), mode === "zero" ? "wrapper-loaded 0\n" : "wrapper-loaded undefined\n");
    assert.equal(readFileSync(substitute, "utf8"), sentinel);
    assert.equal(readFileSync(handoff, "utf8"), `${mcpToken}\n`);
  }
});

test("Azure verifier CLI reads a regular handoff into the authenticated MCP probes", t => {
  const root = mkdtempSync(join(tmpdir(), "travel-token-read-"));
  const handoff = join(root, "azure-preview-mcp-token");
  const log = join(root, "requests.log");
  const preload = join(root, "mock-fetch.mjs");
  writeFileSync(handoff, `${mcpToken}\n`, { mode: 0o600 });
  writeFileSync(preload, `import { appendFileSync } from "node:fs";
const record = process.env.TRAVEL_TEST_FETCH_LOG;
globalThis.fetch = async (url, options = {}) => {
  const path = new URL(url).pathname;
  const headers = options.headers ?? {};
  appendFileSync(record, path + " " + (headers.Authorization ?? "") + "\\n");
  const json = (status, body) => new Response(JSON.stringify(body), { status });
  const id = options.body ? JSON.parse(options.body).id : 1;
  if (path === "/") return new Response("html", { status: 200 });
  if (path === "/build.json" || path === "/api/live") return json(200, { status: "alive", buildId: process.env.EXPECTED_BUILD_ID });
  if (path === "/api/v1/auth/session" && !headers.Cookie) return json(401, {});
  if (path === "/api/mcp" && !headers.Authorization) return json(401, { jsonrpc: "2.0", id, error: { code: -32001 } });
  if (path === "/api/v1/auth/session") return json(200, { userId: "synthetic", sessionId: "session", csrfToken: process.env.RELEASE_CSRF, isOwner: false });
  if (path === "/api/v1/auth/session/trips") return json(200, { trips: [{ id: process.env.RELEASE_TRIP_ID, role: "viewer" }] });
  if (path === "/api/v1/health") return json(200, { status: "ok" });
  if (path === "/api/mcp" && headers.Authorization === "Bearer " + process.env.TRAVEL_TEST_TOKEN) {
    const body = JSON.parse(options.body);
    const result = body.method === "tools/call"
      ? { isError: false, structuredContent: { tripId: process.env.RELEASE_TRIP_ID } }
      : { tools: [{ name: "travel.get_trip" }, { name: "travel.send_feedback" }] };
    return json(200, { jsonrpc: "2.0", id: body.id, result });
  }
  return json(404, {});
};
`);
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  const env = { ...process.env, RUNNER_TEMP: root, RELEASE_MCP_TOKEN_FILE: handoff, RELEASE_MODE: "verify",
    PUBLIC_ORIGIN: origin, EXPECTED_BUILD_ID: sha, RELEASE_ENVIRONMENT: "preview", RELEASE_SESSION: "session-secret",
    RELEASE_CSRF: "csrf-secret", RELEASE_TRIP_ID: tripId, TRAVEL_TEST_FETCH_LOG: log, TRAVEL_TEST_TOKEN: mcpToken };
  delete env.RELEASE_MCP_TOKEN;
  const result = spawnSync(process.execPath, ["--import", pathToFileURL(preload).href, script], { env, encoding: "utf8" });
  if (!noFollowSupported) {
    assert.equal(result.status, 1);
    assert.match(result.stderr, missingNoFollow);
    assert.throws(() => readFileSync(log, "utf8"), { code: "ENOENT" });
    assert.doesNotMatch(`${result.stdout}${result.stderr}`, new RegExp(mcpToken));
    return;
  }
  assert.equal(result.status, 0, result.stderr);
  assert.match(readFileSync(log, "utf8"), new RegExp(`/api/mcp Bearer ${mcpToken}`));
  // The synthetic token is a substring of the revision in the evidence line, so remove the revision first.
  assert.doesNotMatch(`${result.stdout}${result.stderr}`.replaceAll(sha, ""), new RegExp(mcpToken));
});

test("Azure verifier requests only approved origins and writes a reconstructed private token", async t => {
  const calls = [];
  const fetchImpl = async url => {
    calls.push(String(url));
    return response(200, { status: "alive", buildId: sha });
  };
  for (const value of ["https://evil.example", "https://azure.test.evil.example", "https://attacker.azurestaticapps.net",
    "https://user:secret@azure.test", "https://azure.test/path", "https://azure.test?x=1", "https://azure.test:444"]) {
    calls.length = 0;
    await assert.rejects(verify({ origin: value, buildId: sha, environment: "preview", preflight: true, requireApi: false, fetchImpl, sleep: noDelay, log: quiet }),
      /approved Travel production, preview or synthetic fixture host|without a path/);
    assert.deepEqual(calls, []);
  }
  for (const value of ["https://travel.jamula.net", "https://blue-flower-061bd8910.5.azurestaticapps.net",
    "https://lively-beach-0225d8e10.6.azurestaticapps.net", "https://azure.test", "https://preview.test"]) {
    calls.length = 0;
    await verify({ origin: value, buildId: sha, environment: "preview", preflight: true, requireApi: false, fetchImpl, sleep: noDelay, log: quiet });
    assert.deepEqual(calls, [`${value}/api/live`]);
  }
  const tokenFile = isolatedToken(t);
  const minted = "Az9_-".repeat(8) + "Az9";
  const granted = mock(undefined, minted);
  await settleMint(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
    fetchImpl: granted.fetchImpl, sleep: noDelay, log: quiet }), tokenFile, minted);
  assert.equal(minted.length, 43);
  rmSync(tokenFile, { force: true });
  await assert.rejects(verify({ ...credentials, mcpToken: undefined, preflight: true, mintToken: true, tokenFile,
    fetchImpl: mock("malformed-grant-token", minted).fetchImpl, sleep: noDelay, log: quiet }), /Fresh release MCP token/);
  assert.throws(() => readFileSync(tokenFile), { code: "ENOENT" });
});

const releaseEvidence = async options => {
  const logs = [];
  await verify({ ...credentials, fetchImpl: mock().fetchImpl, ...options, sleep: noDelay,
    log: { log: message => logs.push(message), error: message => logs.push(message) } });
  // The synthetic token is a substring of the synthetic revision, so remove the revision first.
  for (const privateValue of [credentials.session, credentials.csrf, mcpToken, tripId])
    assert.ok(!logs.join("\n").replaceAll(sha, "").includes(privateValue), "Private fixture unexpectedly logged");
  return logs.filter(message => message.startsWith("Azure release evidence: "));
};

test("Azure release evidence reports only the checks that ran, without private values", async () => {
  assert.deepEqual(await releaseEvidence({ environment: "preview", buildId: sha.toUpperCase() }), [
    `Azure release evidence: environment=preview phase=verification revision=${sha} attempt=1 ` +
    "public_build=matched liveness=ok anonymous_auth=401 anonymous_mcp=401 bootstrap=not_run session=non_owner " +
    "membership=sole_viewer persistence=ok mcp_binding=ok mcp_bearer_tools=ok mcp_trip_read=ok"]);
  const [legacy] = await releaseEvidence({ environment: "production", previewOrigin: "https://preview.test", rollback: true,
    fetchImpl: mock("membership-endpoint-missing").fetchImpl });
  assert.match(legacy, /phase=rollback .*membership=legacy_404 .*mcp_trip_read=skipped_legacy_membership$/);
  const [bootstrap] = await releaseEvidence({ environment: "preview", initialBootstrap: true, session: undefined,
    csrf: undefined, tripId: undefined, mcpToken: undefined });
  assert.match(bootstrap, /bootstrap=anonymous_403 session=not_run membership=not_run persistence=not_run .*mcp_trip_read=not_run$/);
});

test("Azure release evidence is not emitted for a failed verification", async () => {
  const logs = [];
  await assert.rejects(verify({ ...credentials, fetchImpl: mock("membership-endpoint-missing").fetchImpl, sleep: noDelay,
    log: { log: message => logs.push(message), error() {} } }), /Release account trips: expected HTTP 200, got 404/);
  assert.ok(!logs.some(message => message.startsWith("Azure release evidence: ")));
});

test("Azure SWA forwards the managed API without a navigation fallback", async () => {
  const config = JSON.parse(await readFile(new URL("../../azure/staticwebapp.config.json", import.meta.url), "utf8"));
  assert.ok(config.navigationFallback.exclude.includes("/api/*"));
  assert.deepEqual(config.routes.find(route => route.route === "/build.json").headers, { "Cache-Control": "no-store" });
});
