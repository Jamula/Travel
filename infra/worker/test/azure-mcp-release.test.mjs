import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { verify } from "../../azure/verify-release.mjs";

const origin = "https://azure.test";
const tripId = "8ef3530a-44df-4f39-b35e-f4f6db2d368b";
const mcpToken = "a".repeat(43);
const credentials = { origin, session: "session-secret", csrf: "csrf-secret", tripId, mcpToken };
const quiet = { log() {}, error() {} };
const noDelay = () => Promise.resolve();
const response = (status, body) => new Response(body === undefined ? "html" : JSON.stringify(body), { status });
const rpc = (id, result) => ({ jsonrpc: "2.0", id, result });

function mock(failure) {
  const requests = [];
  const fetchImpl = async (url, options) => {
    const path = new URL(url).pathname;
    const body = options.body && JSON.parse(options.body);
    requests.push({ path, options, body });
    if (path === "/") return response(200);
    if (path === "/api/live") return response(200, { status: "alive" });
    if (path === "/api/v1/auth/session") {
      if (!options.headers?.Cookie) return response(401);
      assert.equal(options.headers.Cookie, "__Host-travel_session=session-secret; __Host-travel_csrf=csrf-secret");
      return response(200, { userId: "synthetic", sessionId: "session", csrfToken: "csrf-secret" });
    }
    if (path === "/api/v1/health") return response(200, { status: "ok" });
    if (path === "/api/mcp") {
      assert.equal(options.method, "POST");
      assert.equal(options.headers["Content-Type"], "application/json");
      assert.equal(options.headers.Accept, "application/json");
      assert.equal(options.headers.Cookie, undefined);
      assert.equal(options.headers.Origin, undefined);
      assert.equal(options.headers["X-Travel-CSRF"], undefined);
      if (!options.headers.Authorization) return response(401, { jsonrpc: "2.0", id: body.id, error: { code: -32001 } });
      if (failure === "wrong-token" || options.headers.Authorization !== `Bearer ${mcpToken}`)
        return response(401, { jsonrpc: "2.0", id: body.id, error: { code: -32001 } });
      if (failure === "missing-handler") return response(404);
      if (failure === "rpc-error") return response(200, { jsonrpc: "2.0", id: body.id, error: { code: -32003 } });
      if (failure === "wrong-rpc-id") return response(200, rpc(body.id + 1, {}));
      if (body.method === "tools/list")
        return response(200, rpc(body.id, { tools: failure === "missing-tool" ? [] : failure === "missing-feedback" ?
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
    await assert.rejects(verify({ origin, requireApi: value, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_SESSION/);
  }
  for (const value of [false, "false"]) {
    const { requests, fetchImpl } = mock();
    await verify({ origin, requireApi: value, fetchImpl, sleep: noDelay, log: quiet });
    assert.deepEqual(requests.map(item => item.path), ["/", "/api/live"]);
  }
  const { requests, fetchImpl } = mock();
  await verify({ ...credentials, fetchImpl, sleep: noDelay, log: quiet });
  assert.deepEqual(requests.map(item => item.path), ["/", "/api/live", "/api/v1/auth/session", "/api/mcp",
    "/api/v1/auth/session", "/api/v1/health", "/api/mcp", "/api/mcp"]);
  for (const key of ["session", "csrf", "tripId", "mcpToken"]) {
    await assert.rejects(verify({ ...credentials, [key]: undefined, fetchImpl, sleep: noDelay, log: quiet }), /RELEASE_/);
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
  assert.equal(requests.filter(item => item.path === "/api/mcp" && item.options.headers.Authorization).length, 2);
});

test("Azure verifier CLI defaults unset and misspelled flags to the full gate", () => {
  const script = fileURLToPath(new URL("../../azure/verify-release.mjs", import.meta.url));
  for (const value of [undefined, "typo"]) {
    const env = { ...process.env, PUBLIC_ORIGIN: origin, RELEASE_SESSION: "", RELEASE_CSRF: "", RELEASE_TRIP_ID: "", RELEASE_MCP_TOKEN: "" };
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
});
