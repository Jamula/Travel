import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { readFileSync, writeFileSync } from "node:fs";

const mcp = (id, method, params = {}) => ({ jsonrpc: "2.0", id, method, params });
const buildPattern = /^[0-9a-f]{64}$/i;
const tokenPattern = /^[A-Za-z0-9_-]{43}$/;
const tripPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function releaseMode(value, tokenFile) {
  switch (value) {
    case "preflight": return typeof tokenFile === "string" ? { preflight: true, mintToken: true, rollback: false } :
      { preflight: true, mintToken: false, rollback: false };
    case "rollback": return { preflight: false, mintToken: false, rollback: true };
    default: return { preflight: false, mintToken: false, rollback: false };
  }
}

export async function verify({
  origin, previewOrigin, productionOrigin, session, csrf, tripId, mcpToken, buildId, environment, preflight = false,
  initialBootstrap = false, baselineAvailable = false, mintToken = false, rollback = false, tokenFile, requireApi = true, fetchImpl = fetch,
  sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), log = console,
}) {
  requireApi = requireApi !== false && requireApi !== "false";
  preflight = preflight === true || preflight === "true";
  rollback = rollback === true || rollback === "true";
  initialBootstrap = initialBootstrap === true || initialBootstrap === "true";
  baselineAvailable = baselineAvailable === true || baselineAvailable === "true";
  mintToken = mintToken === true || mintToken === "true";
  if (rollback && (preflight || environment !== "production"))
    throw new Error("Legacy Azure membership compatibility is only available for production rollback");
  if (typeof origin !== "string" || !origin) throw new Error("The Azure public origin is required");
  const parseOrigin = value => {
    const url = new URL(value);
    if (url.protocol !== "https:" || url.username || url.password || url.pathname !== "/" || url.search || url.hash)
      throw new Error("The Azure public origin must be HTTPS without a path, query or fragment");
    return url;
  };
  const publicUrl = parseOrigin(origin);
  if (previewOrigin && parseOrigin(previewOrigin).origin === publicUrl.origin ||
    productionOrigin && parseOrigin(productionOrigin).origin === publicUrl.origin)
    throw new Error("Production and preview must have distinct Azure public origins");
  if (environment === "production" && !previewOrigin)
    throw new Error("Production preflight requires the distinct preview public origin");
  if (typeof buildId !== "string" || !buildPattern.test(buildId))
    throw new Error("A 64-character Azure release build identifier is required");
  buildId = buildId.toLowerCase();
  if (initialBootstrap && baselineAvailable)
    throw new Error("Initial owner bootstrap is only available when no verified production baseline exists");
  const credentials = [session, csrf, tripId];
  const absent = value => typeof value !== "string" || value.trim() === "";
  const emptyBootstrap = initialBootstrap && credentials.every(value => !value) && !mcpToken;
  if (initialBootstrap && !emptyBootstrap && credentials.some(absent))
    throw new Error("Initial owner bootstrap requires either no release credentials or all of RELEASE_SESSION, RELEASE_CSRF and RELEASE_TRIP_ID");
  if (emptyBootstrap) requireApi = false;
  if (requireApi) {
    const missing = [
      ["RELEASE_SESSION", session], ["RELEASE_CSRF", csrf], ["RELEASE_TRIP_ID", tripId],
      ...(!preflight || !mintToken ? [["RELEASE_MCP_TOKEN", mcpToken]] : []),
    ].filter(([, value]) => absent(value)).map(([name]) => name);
    if (missing.length) throw new Error(`Authenticated Azure verification requires ${missing.join(", ")}`);
    if (!tripPattern.test(tripId))
      throw new Error("RELEASE_TRIP_ID must be a UUID for the dedicated synthetic release trip");
    tripId = tripId.toLowerCase();
  }
  if (preflight && requireApi && mintToken && !tokenFile)
    throw new Error("Preflight token acquisition requires a private token file");

  const root = publicUrl.origin;
  const cookie = `__Host-travel_session=${session}; __Host-travel_csrf=${csrf}`;
  const auth = { Cookie: cookie };
  const mcpHeaders = { "Content-Type": "application/json", Accept: "application/json" };
  const bearer = token => ({ ...mcpHeaders, Authorization: `Bearer ${token}` });
  const call = async (path, options = {}) => {
    const response = await fetchImpl(`${root}${path}`, { ...options, redirect: "manual", signal: AbortSignal.timeout(10000) });
    const text = await response.text();
    const empty = text.trim() === "";
    let body;
    let parsed = empty;
    if (!empty) {
      try { body = JSON.parse(text); parsed = true; }
      catch { /* HTML is valid for the PWA root, not for API checks. */ }
    }
    return { status: response.status, body, text, parsed };
  };
  const duplicateMembers = text => {
    let index = 0;
    const skip = () => { while (index < text.length && " \n\r\t".includes(text[index])) index++; };
    const string = () => {
      index++;
      while (index < text.length) {
        const char = text[index++];
        if (char === "\\") { index++; continue; }
        if (char === '"') return;
      }
      throw new Error("unterminated");
    };
    const value = () => {
      skip();
      const char = text[index];
      if (char === "{") return object();
      if (char === "[") return array();
      if (char === '"') return string();
      if (char === "-" || char >= "0" && char <= "9") {
        while (index < text.length && "0123456789eE+-.".includes(text[index])) index++;
        return;
      }
      const literal = char === "t" ? "true" : char === "f" ? "false" : char === "n" ? "null" : "";
      if (!literal || !text.startsWith(literal, index)) throw new Error("invalid");
      index += literal.length;
    };
    const object = () => {
      index++;
      const keys = new Set();
      skip();
      if (text[index] === "}") { index++; return; }
      for (;;) {
        skip();
        if (text[index] !== '"') throw new Error("key");
        const start = index;
        string();
        const key = JSON.parse(text.slice(start, index));
        if (keys.has(key)) throw new Error("duplicate");
        keys.add(key);
        skip();
        if (text[index] !== ":") throw new Error("colon");
        index++;
        value();
        skip();
        if (text[index] === "}") { index++; return; }
        if (text[index] !== ",") throw new Error("comma");
        index++;
      }
    };
    const array = () => {
      index++;
      skip();
      if (text[index] === "]") { index++; return; }
      for (;;) {
        value();
        skip();
        if (text[index] === "]") { index++; return; }
        if (text[index] !== ",") throw new Error("comma");
        index++;
      }
    };
    try {
      value();
      skip();
      return index !== text.length;
    } catch { return true; }
  };
  const missingRoute = response => {
    if (!response.parsed) return false;
    if (response.text.trim() === "") return true;
    if (duplicateMembers(response.text)) return false;
    const body = response.body;
    if (body === null || typeof body !== "object" || Array.isArray(body) ||
      Object.keys(body).length !== 1 || !Object.hasOwn(body, "error")) return false;
    const error = body.error;
    if (error === null || typeof error !== "object" || Array.isArray(error) || error.code !== "not_found") return false;
    const keys = Object.keys(error);
    return keys.every(key => key === "code" || key === "message") &&
      (!Object.hasOwn(error, "message") || typeof error.message === "string");
  };
  const expected = (condition, message) => { if (!condition) throw new Error(message); };
  const status = (response, code, label) => expected(response.status === code, `${label}: expected HTTP ${code}, got ${response.status}`);
  const rpc = (response, id, label) => {
    status(response, 200, label);
    expected(response.body?.jsonrpc === "2.0" && response.body.id === id && !response.body.error && response.body.result, `${label}: invalid JSON-RPC success`);
    return response.body.result;
  };
  const build = (response, label) => expected(typeof response.body?.buildId === "string" &&
    response.body.buildId.toLowerCase() === buildId, `${label}: deployed build identifier does not match the gated commit`);
  const anonymous = async () => {
    status(await call("/api/v1/auth/session"), 401, "Anonymous auth");
    status(await call("/api/mcp", { method: "POST", headers: mcpHeaders,
      body: JSON.stringify(mcp(1, "tools/list")) }), 401, "Anonymous MCP");
  };
  const releaseSession = async () => {
    const sessionResult = await call("/api/v1/auth/session", { headers: auth });
    status(sessionResult, 200, "Authenticated session");
    expected(typeof sessionResult.body?.userId === "string" && sessionResult.body.userId.length > 0 &&
      typeof sessionResult.body?.sessionId === "string" && sessionResult.body.sessionId.length > 0 &&
      sessionResult.body.csrfToken === csrf, "Authenticated session: expected matching session and CSRF");
    expected(sessionResult.body.isOwner === false, "Authenticated session: release account must not have global-owner privilege");
  };
  const releaseTrips = async () => {
    const memberships = await call("/api/v1/auth/session/trips", { headers: auth });
    if (memberships.status === 404 && (preflight || rollback)) {
      expected(missingRoute(memberships), "Release account trips: expected only a missing-route 404");
      log.log("Azure legacy release API lacks minimal memberships; preflight or rollback skips trip-data reads without dashboard fallback; normal post-deployment verification enforces it");
      return false;
    }
    status(memberships, 200, "Release account trips");
    const trips = memberships.body?.trips;
    expected(Array.isArray(trips), "Release account trips: expected a trips list");
    expected(Object.keys(memberships.body).every(key => key === "trips"),
      "Release account trips: membership must expose only trip IDs and roles");
    expected(trips.every(trip => trip !== null && typeof trip === "object" && !Array.isArray(trip) &&
      Object.keys(trip).every(key => key === "id" || key === "role")),
      "Release account trips: membership must expose only trip IDs and roles");
    expected(trips.length === 1 && typeof trips[0]?.id === "string" && trips[0].id.toLowerCase() === tripId,
      "Release account trips: account must have access only to the configured dedicated synthetic trip");
    expected(trips[0].role === "viewer", "Release account trips: dedicated synthetic trip requires viewer access");
    return true;
  };
  const authenticated = async (token, tripsVerified) => {
    await releaseSession();
    const scopeVerified = tripsVerified ?? await releaseTrips();
    const readiness = await call("/api/v1/health", { headers: auth });
    status(readiness, 200, "Persistence readiness");
    expected(readiness.body?.status === "ok", "Persistence readiness: expected status ok");
    const bound = rpc(await call("/api/mcp", { method: "POST",
      headers: { ...bearer(token), ...auth, Origin: root, "X-Travel-CSRF": csrf },
      body: JSON.stringify(mcp(2, "tools/list")) }), 2, "Release session MCP binding");
    expected(Array.isArray(bound.tools) && bound.tools.some(tool => tool.name === "travel.get_trip"),
      "Release session MCP binding: travel.get_trip missing");
    const tools = rpc(await call("/api/mcp", { method: "POST", headers: bearer(token), body: JSON.stringify(mcp(3, "tools/list")) }), 3, "Authenticated MCP tools");
    expected(Array.isArray(tools.tools) && tools.tools.some(tool => tool.name === "travel.get_trip"), "Authenticated MCP tools: travel.get_trip missing");
    expected(tools.tools.some(tool => tool.name === "travel.send_feedback"), "Authenticated MCP tools: travel.send_feedback missing");
    if (!scopeVerified) return;
    const trip = rpc(await call("/api/mcp", { method: "POST", headers: bearer(token),
      body: JSON.stringify(mcp(4, "tools/call", { name: "travel.get_trip", arguments: { tripId } })) }), 4, "Authenticated MCP trip");
    expected(trip.isError === false && trip.structuredContent?.tripId === tripId, "Authenticated MCP trip: expected the configured synthetic trip");
  };
  const once = async () => {
    if (preflight && emptyBootstrap) {
      log.log("Azure initial owner-bootstrap preflight passed; release credentials are intentionally absent");
      return;
    }
    if (!preflight) {
      status(await call("/"), 200, "PWA");
      const staticBuild = await call("/build.json");
      status(staticBuild, 200, "PWA build identifier");
      build(staticBuild, "PWA build identifier");
    }
    const live = await call("/api/live");
    status(live, 200, "Azure liveness");
    expected(live.body?.status === "alive", "Azure liveness: expected status alive");
    if (!preflight) build(live, "Azure API build identifier");
    if (initialBootstrap && !requireApi) {
      if (!preflight) {
        await anonymous();
        status(await call("/api/v1/auth/bootstrap", { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ displayName: "" }) }), 403, "Owner bootstrap");
      }
      return;
    }
    if (!requireApi) return;
    await anonymous();
    if (mintToken && preflight) {
      await releaseSession();
      const scopeVerified = await releaseTrips();
      const grant = await call("/api/v1/mcp/authorizations", { method: "POST",
        headers: { ...auth, "Content-Type": "application/json", Origin: root, "X-Travel-CSRF": csrf },
        body: JSON.stringify({ tripId, scope: "read" }) });
      status(grant, 201, "Fresh release MCP token");
      const token = grant.body?.token;
      expected(typeof token === "string" && token.length === 43 && tokenPattern.test(token) &&
        grant.body.tripId === tripId && grant.body.scope === "read", "Fresh release MCP token: expected a trip-scoped read token");
      await authenticated(token, scopeVerified);
      return token;
    }
    await authenticated(mcpToken);
  };

  for (let attempt = 1; attempt <= 18; attempt++) {
    let token;
    try {
      token = await once();
    } catch (error) {
      log.error(`Azure verification attempt ${attempt}: ${error.message}`);
      if (attempt === 18) throw error;
      await sleep(5000);
      continue;
    }
    // The verified token is intentionally handed to later steps in the same runner job.
    // Never follow a symlink or reuse an existing file's permissions.
    if (token !== undefined) writeFileSync(tokenFile, token, { mode: 0o600, flag: "wx" });
    log.log(`Azure ${preflight ? "preflight" : "verification"} ${requireApi ? "API and persistence" : "liveness"} passed on attempt ${attempt}`);
    return;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const mode = releaseMode(process.env.RELEASE_MODE, process.env.RELEASE_MCP_TOKEN_FILE);
  let mcpToken = process.env.RELEASE_MCP_TOKEN;
  if (process.env.RELEASE_MCP_TOKEN_FILE && !mode.preflight) {
    try { mcpToken = readFileSync(process.env.RELEASE_MCP_TOKEN_FILE, "utf8").trim(); }
    catch (error) { if (error.code !== "ENOENT") throw error; }
  }
  await verify({
    origin: process.env.PUBLIC_ORIGIN,
    previewOrigin: process.env.RELEASE_ENVIRONMENT === "production" ? process.env.PREVIEW_ORIGIN : undefined,
    productionOrigin: process.env.RELEASE_ENVIRONMENT === "preview" ? process.env.PRODUCTION_ORIGIN : undefined,
    session: process.env.RELEASE_SESSION,
    csrf: process.env.RELEASE_CSRF,
    tripId: process.env.RELEASE_TRIP_ID,
    mcpToken,
    buildId: process.env.EXPECTED_BUILD_ID,
    environment: process.env.RELEASE_ENVIRONMENT,
    preflight: mode.preflight,
    initialBootstrap: process.env.INITIAL_BOOTSTRAP,
    baselineAvailable: process.env.BASELINE_AVAILABLE,
    mintToken: mode.mintToken,
    rollback: mode.rollback,
    tokenFile: process.env.RELEASE_MCP_TOKEN_FILE,
    requireApi: process.env.REQUIRE_TRAVEL_API,
  }).catch(error => { console.error(error.message); process.exitCode = 1; });
}
