import assert from "node:assert/strict";
import test from "node:test";
import { canonicalOrigin, ContainerReadiness, feedbackFetch, gatewayFetch, mcpOAuthConfig, mcpOAuthFetch, operation, publicFetch, registerBindings, telemetryFetch, traceHeaders } from "../src/core.mjs";

const trace = "00-1234567890abcdef1234567890abcdef-1234567890abcdef-01";
const privateUrl = "http://travel-data.internal";

function fakeEnv() {
  return {
    DB: {
      prepare(sql) {
        return {
          bind(...params) {
            if (sql === "fail") throw new Error("private failure");
            return { all: async () => ({ success: true, results: [{ sql, params }], meta: {} }) };
          },
          first: async () => ({ ready: 1 })
        };
      }
    },
    DOCUMENTS: {
      objects: new Map(),
      async get(key) { return this.objects.get(key); },
      async put(key, body, options) {
        this.objects.set(key, { body: await new Response(body).text(), etag: "synthetic", httpMetadata: options.httpMetadata });
        return { etag: "synthetic" };
      }
    }
  };
}

test("public Worker proxies versioned API and W3C context, not data bindings", async () => {
  const seen = [];
  const env = {
    API_CONTAINER: { getByName(name) { assert.equal(name, "travel-api"); return { fetch: async request => { seen.push(request); return new Response("ok"); } }; } },
    ASSETS: { fetch: async () => new Response("shell") }
  };
  const response = await publicFetch(new Request("https://travel.test/api/v1/trips?private=sentinel", { headers: { traceparent: trace, tracestate: "vendor=safe" } }), env);
  assert.equal(response.status, 200);
  assert.equal(response.headers.get("cache-control"), "no-store");
  assert.equal(seen[0].headers.get("traceparent").split("-")[1], trace.split("-")[1]);
  assert.notEqual(seen[0].headers.get("traceparent").split("-")[2], trace.split("-")[2]);
  assert.equal(seen[0].headers.get("tracestate"), "vendor=safe");
  assert.equal((await publicFetch(new Request("https://travel.test/query"), env)).status, 404);
  assert.equal((await publicFetch(new Request("https://travel.test/documents/private"), env)).status, 404);
  assert.equal((await publicFetch(new Request("http://travel-data.internal/health"), env)).status, 404);
  assert.equal((await publicFetch(new Request("https://travel.test/api/v2/trips"), env)).status, 404);
  assert.equal((await publicFetch(new Request("https://travel.test/mcp", { method: "POST" }), env)).status, 200);
  assert.equal(new URL(seen.at(-1).url).pathname, "/mcp");
  assert.equal((await publicFetch(new Request("https://travel.test/healthz"), env)).status, 200);
  assert.equal(new URL(seen.at(-1).url).pathname, "/healthz");
});

test("MCP aliases forward unchanged on the configured legacy hostname without exposing other API routes", async () => {
  const seen = [], measurements = [];
  const origin = "https://travel.jamula.net";
  const env = {
    PUBLIC_ORIGIN: origin,
    API_CONTAINER: { getByName(name) {
      assert.equal(name, "travel-api");
      return { fetch: async request => {
        const url = new URL(request.url);
        seen.push({ url, method: request.method, headers: request.headers, body: await request.text() });
        return Response.json({ endpoint: url.pathname }, { status: 401, headers: { "Cache-Control": "public", "X-Container": "synthetic" } });
      } };
    } },
    ASSETS: { fetch: async () => { assert.fail("MCP must not reach assets"); } }
  };
  const ctx = { waitUntil(promise) { measurements.push(promise); } };
  const payload = JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" });
  for (const path of ["/api/mcp", "/mcp", "/api/v1/mcp", "/api/mcp/authorizations", "/mcp/authorizations", "/api/v1/mcp/authorizations"]) {
    const request = new Request(`${origin}${path}?client=synthetic`, {
      method: "POST", headers: { "Content-Type": "application/json", "Authorization": "Bearer synthetic", "MCP-Protocol-Version": "2025-11-25", "traceparent": trace }, body: payload
    });
    const response = await publicFetch(request, env, ctx);
    assert.equal(response.status, 401);
    assert.deepEqual(await response.json(), { endpoint: path });
    assert.equal(response.headers.get("cache-control"), "no-store");
    assert.equal(response.headers.get("pragma"), "no-cache");
    assert.equal(response.headers.get("x-container"), "synthetic");
    assert.equal(response.headers.get("location"), null);
    const forwarded = seen.at(-1);
    assert.equal(forwarded.url.origin, origin);
    assert.equal(forwarded.url.pathname, path);
    assert.equal(forwarded.url.search, "?client=synthetic");
    assert.equal(forwarded.method, "POST");
    assert.equal(forwarded.headers.get("authorization"), "Bearer synthetic");
    assert.equal(forwarded.headers.get("content-type"), "application/json");
    assert.equal(forwarded.headers.get("mcp-protocol-version"), "2025-11-25");
    assert.equal(forwarded.headers.get("traceparent").split("-")[1], trace.split("-")[1]);
    assert.equal(forwarded.headers.get("x-forwarded-proto"), "https");
    assert.equal(forwarded.body, payload);
    assert.equal(operation(path), "mcp");
  }
  await Promise.all(measurements);
  assert.equal(measurements.length, 6);
  for (const path of ["/api", "/api/private", "/api/mcp-like", "/api/mcpx", "/api/v2/mcp"]) {
    const response = await publicFetch(new Request(`${origin}${path}`, { method: "POST" }), env);
    assert.equal(response.status, 404, path);
  }
  for (const path of ["/query", "/documents/private"]) {
    assert.equal((await publicFetch(new Request(`${origin}${path}`), env)).status, 404, path);
  }
  assert.equal(seen.length, 6);
  assert.equal((await publicFetch(new Request(`${origin}/api/v1/mcp-like`, { method: "POST" }), env)).status, 401);
  assert.equal(seen.length, 7);
  assert.equal(seen.at(-1).url.pathname, "/api/v1/mcp-like");
  assert.equal(operation("/api/mcp-like"), "api");
  assert.equal(operation("/api/v1/mcp-like"), "api");
  assert.equal((await publicFetch(new Request("http://travel-data.internal/api/mcp"), env)).status, 404);
  assert.equal(seen.length, 7);
});

test("telemetry gateway never exposes a public proxy or arbitrary outbound routes", async () => {
  assert.equal((await telemetryFetch(new Request("http://travel-otel.internal/other", { method: "POST" }), { OTEL_ENDPOINT: "https://collector.test" })).status, 404);
  assert.equal((await telemetryFetch(new Request("http://external.test/v1/traces", { method: "POST" }), { OTEL_ENDPOINT: "https://collector.test" })).status, 404);
  assert.equal((await telemetryFetch(new Request("http://travel-otel.internal/v1/traces", { method: "POST" }), { OTEL_ENDPOINT: "http://collector.test" })).status, 503);
});

test("invalid trace is not forwarded and a fresh W3C trace is generated", () => {
  const headers = traceHeaders(new Request("https://travel.test", { headers: { traceparent: "invalid", tracestate: "private" } }));
  assert.match(headers.get("traceparent"), /^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/);
  assert.equal(headers.get("tracestate"), null);
});

test("private gateway binds parameterized SQL and redacts failures", async () => {
  const env = fakeEnv();
  const health = await gatewayFetch(new Request(`${privateUrl}/health`), env);
  assert.deepEqual(await health.json(), { status: "ok" });
  const response = await gatewayFetch(new Request(`${privateUrl}/query`, { method: "POST", body: JSON.stringify({ sql: "select ?", params: ["synthetic's value"] }) }), env);
  assert.deepEqual((await response.json()).results, [{ sql: "select ?", params: ["synthetic's value"] }]);
  const failed = await gatewayFetch(new Request(`${privateUrl}/query`, { method: "POST", body: JSON.stringify({ sql: "fail" }) }), env);
  assert.equal(failed.status, 500);
  assert.doesNotMatch(await failed.text(), /private failure/);
  assert.equal((await gatewayFetch(new Request(`${privateUrl}/query`, { method: "POST", body: "{}" }), env)).status, 400);
  assert.equal((await gatewayFetch(new Request("https://external.test/health"), env)).status, 404);
});

test("private OAuth gateway fetches only explicitly approved issuer and JWKS destinations", async t => {
  const env = { MCP_OAUTH_CONFIG: JSON.stringify([{ issuer: "https://issuer.test/tenant", jwksUri: "https://keys.test/jwks", tokenAudience: "11111111-2222-4333-8444-555555555555" }]) };
  assert.equal(mcpOAuthConfig(env.MCP_OAUTH_CONFIG)[0].tokenAudience, "11111111-2222-4333-8444-555555555555");
  const calls = [];
  t.mock.method(globalThis, "fetch", async (url, options) => {
    calls.push([url.toString(), options]);
    return Response.json({ keys: [] });
  });
  const request = (target, path = "/fetch") => new Request(`http://travel-mcp-oauth.internal${path}?url=${encodeURIComponent(target)}`);
  for (const target of ["https://issuer.test/.well-known/oauth-authorization-server/tenant", "https://issuer.test/tenant/.well-known/openid-configuration", "https://issuer.test/tenant/keys", "https://keys.test/jwks"])
    assert.equal((await mcpOAuthFetch(request(target), env)).status, 200, target);
  for (const target of ["https://attacker.test/keys", "http://issuer.test/keys", "https://issuer.test@attacker.test/keys", "https://keys.test/other", "https://issuer.test/keys?secret=1"])
    assert.equal((await mcpOAuthFetch(request(target), env)).status, target.startsWith("http://") || target.includes("@") || target.includes("?") ? 400 : 403, target);
  assert.equal((await mcpOAuthFetch(new Request("https://external.test/fetch"), env)).status, 404);
  assert.equal((await mcpOAuthFetch(request("https://issuer.test/keys", "/other"), env)).status, 404);
  assert.equal(calls.length, 4);
  assert.ok(calls.every(([, options]) => options.redirect === "manual" && options.headers.Accept === "application/json"));
});

test("container registers instantiated Worker entrypoints and optional telemetry", async () => {
  const calls = [];
  const data = {}, telemetry = {}, feedback = {}, oauth = {};
  const container = { async interceptOutboundHttp(host, entrypoint) { calls.push([host, entrypoint]); } };
  const exports = { DataGateway: () => data, TelemetryGateway: () => telemetry, FeedbackGateway: () => feedback, McpOAuthGateway: () => oauth };
  await registerBindings(container, exports, true);
  assert.deepEqual(calls, [["travel-data.internal", data], ["travel-feedback.internal", feedback], ["travel-mcp-oauth.internal", oauth], ["travel-otel.internal", telemetry]]);
  calls.length = 0;
  await registerBindings(container, exports, false);
  assert.deepEqual(calls, [["travel-data.internal", data], ["travel-feedback.internal", feedback], ["travel-mcp-oauth.internal", oauth]]);
});

test("container readiness is cached and invalidated when the container stops or restarts", async () => {
  const state = new ContainerReadiness();
  const stops = [];
  const container = { running: true, monitor() { return new Promise(resolve => stops.push(resolve)); } };
  let checks = 0, starts = 0;
  const probe = async () => { checks++; return true; };
  const start = async () => { starts++; container.running = true; };
  await Promise.all([state.ensure(container, start, probe), state.ensure(container, start, probe)]);
  await state.ensure(container, start, probe);
  assert.equal(checks, 1);
  assert.equal(starts, 0);
  assert.equal(stops.length, 1);
  stops[0]();
  await Promise.resolve();
  await state.ensure(container, start, probe);
  assert.equal(checks, 2);
  container.running = false;
  await state.ensure(container, start, probe);
  assert.equal(starts, 1);
  assert.equal(checks, 3);
  stops[1]();
  await Promise.resolve();
  await state.ensure(container, start, probe);
  assert.equal(checks, 3);
  stops[2]();
  await Promise.resolve();
  await state.ensure(container, start, probe);
  assert.equal(checks, 4);
});

test("container retries failed readiness and does not mark 503 as ready", async () => {
  const state = new ContainerReadiness();
  const container = { running: true };
  let checks = 0;
  const probe = async () => ++checks > 1;
  await state.ensure(container, () => {}, probe);
  await state.ensure(container, () => {}, probe);
  assert.equal(checks, 2);
  assert.equal(state.ready, true);
});

test("origin normalization matches the browser but does not accept credentials or non-origins", () => {
  assert.equal(canonicalOrigin("HTTPS://TRAVEL.JAMULA.NET:443/"), "https://travel.jamula.net");
  assert.equal(canonicalOrigin("https://PREVIEW.test:8443"), "https://preview.test:8443");
  for (const origin of ["https://user@travel.test", "https://travel.test/path", "https://travel.test?", "https://travel.test#"]) {
    assert.throws(() => canonicalOrigin(origin), /HTTPS origin/);
  }
});

test("private feedback gateway only forwards fixed endpoints and injects server secrets", async () => {
  const original = globalThis.fetch;
  const calls = [];
  globalThis.fetch = async (url, options) => { calls.push({ url, options }); return new Response("ok"); };
  try {
    const env = { FEEDBACK_TURNSTILE_SECRET: "private-turnstile", GITHUB_FEEDBACK_TOKEN: "private-github" };
    assert.equal((await feedbackFetch(new Request("https://external.test/issues", { method: "POST" }), env)).status, 404);
    assert.equal((await feedbackFetch(new Request("http://travel-feedback.internal/other", { method: "POST" }), env)).status, 404);
    assert.equal((await feedbackFetch(new Request("http://travel-feedback.internal/issues", { method: "POST", headers: { "content-type": "application/json" }, body: "{}" }), {})).status, 503);
    const form = new URLSearchParams({ response: "synthetic.challenge-token" });
    await feedbackFetch(new Request("http://travel-feedback.internal/turnstile", { method: "POST", body: form }), env);
    assert.equal(calls[0].url, "https://challenges.cloudflare.com/turnstile/v0/siteverify");
    assert.equal(calls[0].options.body.get("secret"), "private-turnstile");
    await feedbackFetch(new Request("http://travel-feedback.internal/issues", { method: "POST", headers: { "content-type": "application/json" }, body: "{}" }), env);
    assert.equal(calls[1].url, "https://api.github.com/repos/Jamula/Travel/issues");
    assert.equal(calls[1].options.headers.get("authorization"), "Bearer private-github");
  } finally { globalThis.fetch = original; }
});

test("private R2 documents are round-tripped and cannot traverse paths", async () => {
  const env = fakeEnv();
  assert.equal((await gatewayFetch(new Request(`${privateUrl}/documents/missing`), env)).status, 404);
  assert.equal((await gatewayFetch(new Request(`${privateUrl}/documents/%2e%2e%2fsecret`), env)).status, 400);
  const response = await gatewayFetch(new Request(`${privateUrl}/documents/trips/synthetic`, { method: "PUT", body: "synthetic document", headers: { "content-type": "application/octet-stream" } }), env);
  assert.equal(response.status, 200);
  const get = await gatewayFetch(new Request(`${privateUrl}/documents/trips/synthetic`), env);
  assert.equal(await get.text(), "synthetic document");
  assert.equal(get.headers.get("cache-control"), "private, no-store");
  assert.equal((await gatewayFetch(new Request(`${privateUrl}/documents/trips/synthetic`, { method: "PUT", body: "x", headers: { "content-type": "text/html" } }), env)).status, 415);
});

test("SPA requests serve the private-safe shell without caching and missing assets are 404", async () => {
  const env = { ASSETS: { fetch: async request => new Response(new URL(request.url).pathname) } };
  const result = await publicFetch(new Request("https://travel.test/trips/id"), env);
  assert.equal(await result.text(), "/index.html");
  assert.equal(result.headers.get("cache-control"), "no-store");
  const help = await publicFetch(new Request("https://travel.test/help"), env);
  assert.equal(await help.text(), "/index.html");
  assert.equal(help.headers.get("cache-control"), "no-store");
  assert.equal((await publicFetch(new Request("https://travel.test/missing"), env)).status, 404);
  assert.equal((await publicFetch(new Request("https://travel.test/feedback.js"), env)).status, 200);
});
