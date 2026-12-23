const safePath = /^\/(?:$|index\.html$|help$|(?:trips|login)(?:\/[^/]+)?$|_framework\/[^?#]+$|css\/[^?#]+$|(?:app\.js|feedback\.js|manifest\.webmanifest|service-worker(?:-assets)?\.js|icon(?:-192\.png|-512\.png|\.svg))$)/;
const tracePattern = /^(?!ff)[0-9a-f]{2}-(?!00000000000000000000000000000000)[0-9a-f]{32}-(?!0000000000000000)[0-9a-f]{16}-[0-9a-f]{2}$/;
const statePattern = /^[\x20-\x7e]{1,512}$/;
const keyPattern = /^[A-Za-z0-9_-][A-Za-z0-9_./-]{0,511}$/;
const safeContentType = /^(?:application\/(?:octet-stream|pdf|json)|image\/(?:png|jpeg|webp)|text\/plain)(?:;[^\r\n]*)?$/i;
const builtInMcpScopes = { "travel:read": "read", "travel:write": "write", read: "read", write: "write" };

export const internalHost = "travel-data.internal";
export const telemetryHost = "travel-otel.internal";
export const feedbackHost = "travel-feedback.internal";
export const mcpOAuthHost = "travel-mcp-oauth.internal";

export function canonicalOrigin(origin) {
  if (typeof origin !== "string" || /[\u0000-\u0020\u007f]/.test(origin))
    throw new Error("PUBLIC_ORIGIN must be an HTTPS origin with no credentials, path, query or fragment.");
  let url;
  try { url = new URL(origin); } catch { throw new Error("PUBLIC_ORIGIN must be an HTTPS origin with no credentials, path, query or fragment."); }
  if (url.protocol !== "https:" || url.username || url.password || url.pathname !== "/" || origin.includes("?") || origin.includes("#"))
    throw new Error("PUBLIC_ORIGIN must be an HTTPS origin with no credentials, path, query or fragment.");
  return url.origin;
}

export class ContainerReadiness {
  ready = false;
  starting;
  watching = false;

  async ensure(container, start, probe) {
    if (!container.running && (this.ready || this.watching)) this.invalidate();
    if (this.ready) return;
    this.starting ??= this.run(container, start, probe).finally(() => { this.starting = undefined; });
    await this.starting;
  }

  invalidate() {
    this.ready = false;
    this.watching = false;
  }

  async run(container, start, probe) {
    if (!container.running) await start();
    for (let attempt = 0; attempt < 100; attempt++) {
      if (await probe()) {
        this.ready = true;
        if (!this.watching && typeof container.monitor === "function") {
          const watch = {};
          this.watching = watch;
          try {
            const stopped = () => { if (this.watching === watch) this.invalidate(); };
            container.monitor().then(stopped, stopped);
          } catch { if (this.watching === watch) this.invalidate(); }
        }
        return;
      }
      await new Promise(resolve => setTimeout(resolve, 200));
    }
    throw new Error("API readiness timed out");
  }
}

export async function registerBindings(container, exports, telemetry) {
  await container.interceptOutboundHttp(internalHost, exports.DataGateway());
  await container.interceptOutboundHttp(feedbackHost, exports.FeedbackGateway());
  await container.interceptOutboundHttp(mcpOAuthHost, exports.McpOAuthGateway());
  if (telemetry) await container.interceptOutboundHttp(telemetryHost, exports.TelemetryGateway());
}

export function mcpOAuthConfig(value) {
  if (!value) return [];
  let parsed;
  try { parsed = JSON.parse(value); } catch { throw new Error("MCP_OAUTH_CONFIG must be an explicit issuer array."); }
  if (!Array.isArray(parsed) || parsed.length > 16) throw new Error("MCP_OAUTH_CONFIG must be an explicit issuer array.");
  const issuers = new Set();
  return parsed.map(item => {
    if (!item || !issuerUrl(item.issuer) || issuers.has(item.issuer) ||
        (item.jwksUri !== undefined && !issuerUrl(item.jwksUri)) ||
        (item.tokenAudience !== undefined && !mcpTokenAudience(item.tokenAudience)) ||
        (item.algorithms !== undefined && (!Array.isArray(item.algorithms) || item.algorithms.some(value => !["RS256", "ES256", "PS256"].includes(value)) ||
          new Set(item.algorithms).size !== item.algorithms.length)) ||
        (item.scopes !== undefined && (!Array.isArray(item.scopes) || item.scopes.some(scope => !scopeToken(scope)) || new Set(item.scopes).size !== item.scopes.length)) ||
        (item.scopeGrants !== undefined && (!item.scopeGrants || typeof item.scopeGrants !== "object" || Array.isArray(item.scopeGrants) ||
          Object.keys(item.scopeGrants).length > 64 || Object.entries(item.scopeGrants).some(([scope, grant]) =>
            !scopeToken(scope) || !["read", "write"].includes(grant) || Object.hasOwn(builtInMcpScopes, scope) && builtInMcpScopes[scope] !== grant))))
      throw new Error("MCP_OAUTH_CONFIG contains an invalid issuer.");
    issuers.add(item.issuer);
    return item;
  });
}

function issuerUrl(value) {
  if (typeof value !== "string" || /[\s?#]/.test(value)) return null;
  try {
    const url = new URL(value);
    return url.protocol === "https:" && !url.username && !url.password ? url : null;
  } catch { return null; }
}

function mcpTokenAudience(value) {
  if (typeof value !== "string" || value.length > 2048 || /[\s*?#]/.test(value)) return false;
  if (/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)) return true;
  try {
    const url = new URL(value);
    return !url.username && !url.password && (["https:", "api:"].includes(url.protocol) && Boolean(url.hostname) ||
      url.protocol === "urn:" && value.length > 4);
  } catch { return false; }
}

function scopeToken(value) {
  return typeof value === "string" && value.length <= 256 && /^[\x21\x23-\x5b\x5d-\x7e]+$/.test(value);
}

export function mcpOAuthScopes(value) {
  if (value === undefined || value === null || typeof value === "string" && !value.trim()) return [];
  let scopes;
  if (typeof value === "string" && value.trim().startsWith("[")) {
    try { scopes = JSON.parse(value); } catch { throw new Error("MCP_OAUTH_SCOPES must contain distinct OAuth scope tokens."); }
  } else if (typeof value === "string") {
    scopes = value.trim().split(/[,\s]+/);
  } else {
    scopes = value;
  }
  if (!Array.isArray(scopes) || scopes.some(scope => !scopeToken(scope)) ||
      new Set(scopes).size !== scopes.length)
    throw new Error("MCP_OAUTH_SCOPES must contain distinct OAuth scope tokens.");
  return scopes;
}

export function mcpOAuthAudience(value, origin) {
  if (value === undefined || value === null || value === "") return;
  const base = canonicalOrigin(origin);
  if (![base, `${base}/mcp`, `${base}/api/mcp`].includes(value))
    throw new Error("MCP_OAUTH_AUDIENCE must be the explicit canonical MCP resource (public origin or /mcp or /api/mcp).");
  return value;
}

export function configuredMcpOAuthScopes(value, issuers) {
  if (value !== undefined && value !== null && !(typeof value === "string" && !value.trim())) return mcpOAuthScopes(value);
  return [...new Set(issuers.flatMap(item => item.scopes ?? []))];
}

export function validateMcpOAuthScopes(scopes, issuers, audience) {
  if (!scopes.length) return;
  if (!issuers.length) throw new Error("MCP_OAUTH_AUDIENCE and MCP_OAUTH_SCOPES require MCP_OAUTH_CONFIG issuers.");
  if (scopes.some(scope => !Object.hasOwn(builtInMcpScopes, scope) && !issuers.some(item => Object.hasOwn(item.scopeGrants ?? {}, scope))))
    throw new Error("MCP_OAUTH_SCOPES must use built-in MCP scopes or names explicitly mapped by an issuer.");
  if (!audience && scopes.some(scope => !Object.hasOwn(builtInMcpScopes, scope)))
    throw new Error("MCP_OAUTH_AUDIENCE is required for explicitly mapped issuer scopes.");
}

export function mcpOAuthEnvironment(env, origin) {
  const issuers = mcpOAuthConfig(env.MCP_OAUTH_CONFIG);
  const oauth = {};
  if (!issuers.length) return oauth;
  oauth.Travel__McpPublicOrigin = origin;
  const scopes = configuredMcpOAuthScopes(env.MCP_OAUTH_SCOPES, issuers);
  for (const [index, scope] of scopes.entries()) oauth[`Travel__McpOAuthScopes__${index}`] = scope;
  const audience = mcpOAuthAudience(env.MCP_OAUTH_AUDIENCE, origin);
  if (audience) {
    oauth.Travel__McpOAuthAudience = audience;
    oauth.Travel__McpOAuthGatewayUrl = `http://${mcpOAuthHost}`;
  }
  for (const [index, item] of issuers.entries()) {
    oauth[`Travel__McpAuthorizationServers__${index}`] = item.issuer;
    if (audience) {
      oauth[`Travel__McpOAuthIssuers__${index}__Issuer`] = item.issuer;
      if (item.jwksUri) oauth[`Travel__McpOAuthIssuers__${index}__JwksUri`] = item.jwksUri;
      if (item.tokenAudience) oauth[`Travel__McpOAuthIssuers__${index}__TokenAudience`] = item.tokenAudience;
      if (item.algorithms) for (const [position, algorithm] of item.algorithms.entries())
        oauth[`Travel__McpOAuthIssuers__${index}__Algorithms__${position}`] = algorithm;
      if (item.scopeGrants) for (const [position, [scope, grant]] of Object.entries(item.scopeGrants).entries()) {
        oauth[`Travel__McpOAuthIssuers__${index}__ScopeMappings__${position}__Scope`] = scope;
        oauth[`Travel__McpOAuthIssuers__${index}__ScopeMappings__${position}__Grant`] = grant;
      }
    }
  }
  return oauth;
}

export async function mcpOAuthFetch(request, env) {
  const url = new URL(request.url);
  if (url.hostname !== mcpOAuthHost || url.protocol !== "http:" || url.port !== "" || request.method !== "GET" || url.pathname !== "/fetch") return error(404, "not_found");
  const raw = url.searchParams.get("url");
  const target = issuerUrl(raw);
  if (!target || [...url.searchParams.keys()].length !== 1) return error(400, "invalid_request");
  const configuration = mcpOAuthConfig(env.MCP_OAUTH_CONFIG);
  const allowed = configuration.some(item => {
    const issuer = issuerUrl(item.issuer);
    if (!issuer) return false;
    if (item.jwksUri) return target.href === issuerUrl(item.jwksUri).href;
    const base = issuer.origin + "/.well-known/oauth-authorization-server" + (issuer.pathname === "/" ? "" : issuer.pathname);
    const oidc = issuer.href.replace(/\/$/, "") + "/.well-known/openid-configuration";
    return target.href === base || target.href === oidc || target.origin === issuer.origin;
  });
  if (!allowed) return error(403, "forbidden");
  const response = await fetch(target, { method: "GET", headers: { Accept: "application/json" }, redirect: "manual", signal: AbortSignal.timeout(8000) });
  const headers = new Headers({ "Cache-Control": "no-store" });
  if (response.headers.has("content-type")) headers.set("Content-Type", response.headers.get("content-type"));
  return new Response(response.body, { status: response.status, headers });
}

export function error(status, code) {
  return Response.json({ error: { code, message: code } }, { status, headers: { "Cache-Control": "no-store" } });
}

function mcpPath(path) {
  return ["/mcp", "/api/mcp", "/api/v1/mcp"].some(base => path === base || path.startsWith(`${base}/`));
}

function mcpDiscoveryPath(path) {
  return ["/.well-known/oauth-protected-resource", "/api/.well-known/oauth-protected-resource"]
    .some(base => path === base || path === `${base}/mcp` || path === `${base}/api/mcp`);
}

export function operation(path) {
  if (path === "/healthz") return "health";
  if (mcpPath(path) || mcpDiscoveryPath(path)) return "mcp";
  if (path === "/api/v1/auth/session" || path === "/api/v1/auth/session/trips") return "session";
  if (path === "/api/v1/auth/bootstrap") return "bootstrap";
  if (path === "/api/v1/auth/invites") return "invite";
  if (path === "/api/v1/auth/accept-invite") return "accept_invite";
  if (path === "/api/v1/auth/logout") return "logout";
  if (path === "/api/v1/trips") return "trips";
  if (/^\/api\/v1\/trips\/[^/]+$/.test(path)) return "trip";
  return "api";
}

export function traceHeaders(request) {
  const headers = new Headers();
  const trace = request.headers.get("traceparent");
  const state = request.headers.get("tracestate");
  if (trace && tracePattern.test(trace) && trace.length === 55) {
    headers.set("traceparent", trace);
    if (state && statePattern.test(state)) headers.set("tracestate", state);
  } else {
    const bytes = crypto.getRandomValues(new Uint8Array(24));
    const hex = Array.from(bytes, n => n.toString(16).padStart(2, "0")).join("");
    headers.set("traceparent", `00-${hex.slice(0, 32)}-${hex.slice(32)}-01`);
  }
  return headers;
}

export function edgeSpan(headers) {
  const parent = headers.get("traceparent");
  if (!parent) return;
  const parts = parent.split("-");
  const bytes = crypto.getRandomValues(new Uint8Array(8));
  const span = Array.from(bytes, n => n.toString(16).padStart(2, "0")).join("");
  headers.set("traceparent", `${parts[0]}-${parts[1]}-${span}-${parts[3]}`);
  return { trace_id: parts[1], span_id: span };
}

export function measure(operation, status, duration, trace) {
  const outcome = status >= 200 && status < 400 ? "success" : status >= 400 && status < 500 ? "denied" : "failure";
  console.info(JSON.stringify({ event: "travel.edge.request", operation, outcome, http_status: status, duration_ms: Math.max(0, Math.min(300000, Math.round(duration))), ...trace }));
}

export async function publicFetch(request, env, ctx) {
  const url = new URL(request.url);
  if (url.hostname === internalHost) return error(404, "not_found");
  const mcp = mcpPath(url.pathname);
  const health = url.pathname === "/healthz";
  const discovery = mcpDiscoveryPath(url.pathname);
  if (mcp || health || discovery || url.pathname === "/api" || url.pathname.startsWith("/api/")) {
    if (!mcp && !health && !discovery && !url.pathname.startsWith("/api/v1/") && url.pathname !== "/api/v1") return error(404, "not_found");
    const start = Date.now();
    const headers = new Headers(request.headers);
    const trace = traceHeaders(request);
    const span = edgeSpan(trace);
    for (const [name, value] of trace) headers.set(name, value);
    headers.set("x-forwarded-proto", url.protocol.slice(0, -1));
    const forwarded = new Request(request, { headers });
    try {
      const stub = env.API_CONTAINER.getByName("travel-api");
      const response = await stub.fetch(forwarded);
      ctx?.waitUntil(Promise.resolve().then(() => measure(operation(url.pathname), response.status, Date.now() - start, span)));
      const responseHeaders = new Headers(response.headers);
      responseHeaders.set("Cache-Control", "no-store");
      responseHeaders.set("Pragma", "no-cache");
      return new Response(response.body, { status: response.status, headers: responseHeaders });
    } catch {
      ctx?.waitUntil(Promise.resolve().then(() => measure(operation(url.pathname), 503, Date.now() - start, span)));
      return error(503, "unavailable");
    }
  }
  if (!["GET", "HEAD"].includes(request.method)) return error(405, "method_not_allowed");
  if (!safePath.test(url.pathname)) return error(404, "not_found");
  if (url.pathname === "/" || url.pathname === "/index.html" || url.pathname === "/help" || url.pathname === "/login" || url.pathname === "/trips" || url.pathname.startsWith("/trips/")) {
    const target = new URL("/index.html", url);
    const response = await env.ASSETS.fetch(new Request(target, request));
    const headers = new Headers(response.headers);
    headers.set("Cache-Control", "no-store");
    headers.set("Referrer-Policy", "no-referrer");
    headers.set("X-Content-Type-Options", "nosniff");
    return new Response(response.body, { status: response.status, headers });
  }
  const response = await env.ASSETS.fetch(request);
  if (url.pathname.endsWith("service-worker.js") || url.pathname.endsWith("service-worker-assets.js")) {
    const headers = new Headers(response.headers);
    headers.set("Cache-Control", "no-cache");
    return new Response(response.body, { status: response.status, headers });
  }
  return response;
}

function documentKey(url) {
  let key;
  try { key = decodeURIComponent(url.pathname.slice("/documents/".length)); } catch { return null; }
  if (!keyPattern.test(key) || key.split("/").some(part => part === "." || part === ".." || part === "")) return null;
  return key;
}

export async function gatewayFetch(request, env) {
  const url = new URL(request.url);
  if (url.hostname !== internalHost || url.protocol !== "http:" || url.port !== "") return error(404, "not_found");
  if (url.pathname === "/health" && request.method === "GET") {
    try {
      await env.DB.prepare("SELECT 1 AS ready").first();
      return Response.json({ status: "ok" }, { headers: { "Cache-Control": "no-store" } });
    } catch {
      return error(503, "unavailable");
    }
  }
  if (url.pathname === "/query" && request.method === "POST") {
    let body;
    try { body = await request.json(); } catch { return error(400, "invalid_request"); }
    if (!body || typeof body.sql !== "string" || body.sql.length === 0 || body.sql.length > 100000 || (body.params !== undefined && (!Array.isArray(body.params) || body.params.length > 1000 || body.params.some(value => value !== null && !["string", "number", "boolean"].includes(typeof value))))) return error(400, "invalid_request");
    try {
      const statement = env.DB.prepare(body.sql).bind(...(body.params ?? []));
      const result = await statement.all();
      return Response.json({ results: result.results ?? [], success: result.success ?? true, meta: result.meta ?? {} }, { headers: { "Cache-Control": "no-store" } });
    } catch {
      return error(500, "query_failed");
    }
  }
  if (url.pathname.startsWith("/documents/")) {
    const key = documentKey(url);
    if (!key) return error(400, "invalid_key");
    if (request.method === "HEAD") {
      const object = await env.DOCUMENTS.head(key);
      return object ? new Response(null, { headers: { "Cache-Control": "private, no-store" } }) : error(404, "not_found");
    }
    if (request.method === "GET") {
      const object = await env.DOCUMENTS.get(key);
      if (!object) return error(404, "not_found");
      const headers = { "Cache-Control": "private, no-store", "Content-Type": object.httpMetadata?.contentType ?? "application/octet-stream" };
      if (object.etag) headers.ETag = object.etag;
      return new Response(object.body, { headers });
    }
    if (request.method === "PUT") {
      const contentType = request.headers.get("content-type") ?? "application/octet-stream";
      if (!safeContentType.test(contentType)) return error(415, "unsupported_media_type");
      const object = await env.DOCUMENTS.put(key, request.body, { httpMetadata: { contentType } });
      return Response.json({ key, etag: object?.etag ?? null }, { headers: { "Cache-Control": "private, no-store" } });
    }
  }
  return error(404, "not_found");
}

export async function telemetryFetch(request, env) {
  const url = new URL(request.url);
  if (url.hostname !== telemetryHost || url.protocol !== "http:" || request.method !== "POST" ||
      !["/v1/traces", "/v1/metrics", "/v1/logs"].includes(url.pathname) || !env.OTEL_ENDPOINT) return error(404, "not_found");
  const target = new URL(env.OTEL_ENDPOINT);
  if (target.protocol !== "https:" || target.username || target.password || target.search || target.hash) return error(503, "unavailable");
  const headers = new Headers();
  headers.set("Content-Type", request.headers.get("content-type") ?? "application/x-protobuf");
  if (env.OTEL_AUTH) headers.set("Authorization", `Bearer ${env.OTEL_AUTH}`);
  const destination = new URL(target);
  destination.pathname = `${target.pathname.replace(/\/$/, "")}${url.pathname}`;
  return fetch(destination, { method: "POST", headers, body: request.body, redirect: "manual" });
}

export async function feedbackFetch(request, env) {
  const url = new URL(request.url);
  if (url.hostname !== feedbackHost || url.protocol !== "http:" || url.port !== "" || request.method !== "POST") return error(404, "not_found");
  if (url.pathname === "/turnstile") {
    if (!env.FEEDBACK_TURNSTILE_SECRET) return error(503, "unavailable");
    const form = new FormData();
    try {
      const body = await request.formData();
      const token = body.get("response");
      if (typeof token !== "string" || token.length < 10 || token.length > 4096) return error(400, "invalid_request");
      form.set("secret", env.FEEDBACK_TURNSTILE_SECRET);
      form.set("response", token);
    } catch { return error(400, "invalid_request"); }
    return fetch("https://challenges.cloudflare.com/turnstile/v0/siteverify", { method: "POST", body: form, redirect: "manual" });
  }
  if (url.pathname === "/issues") {
    if (!env.GITHUB_FEEDBACK_TOKEN) return error(503, "unavailable");
    const headers = new Headers({
      "Authorization": `Bearer ${env.GITHUB_FEEDBACK_TOKEN}`,
      "Accept": "application/vnd.github+json",
      "User-Agent": "Jamula-Travel-Feedback",
      "X-GitHub-Api-Version": "2022-11-28",
      "Content-Type": "application/json"
    });
    if (!request.headers.get("content-type")?.startsWith("application/json")) return error(415, "unsupported_media_type");
    return fetch("https://api.github.com/repos/Jamula/Travel/issues", { method: "POST", headers, body: request.body, redirect: "manual" });
  }
  return error(404, "not_found");
}
