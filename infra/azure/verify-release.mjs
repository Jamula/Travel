import { tmpdir } from "node:os";
import { basename, dirname, join, resolve, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { closeSync, constants, fstatSync, openSync, readSync, realpathSync, writeSync } from "node:fs";

const mcp = (id, method, params = {}) => ({ jsonrpc: "2.0", id, method, params });
const buildPattern = /^[0-9a-f]{64}$/i;
const tripPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function releaseMode(value, tokenFile) {
  switch (value) {
    case "preflight": return typeof tokenFile === "string" ? { preflight: true, mintToken: true, rollback: false } :
      { preflight: true, mintToken: false, rollback: false };
    case "rollback": return { preflight: false, mintToken: false, rollback: true };
    case undefined:
    case "":
    case "verify": return { preflight: false, mintToken: false, rollback: false };
    default: throw new Error("RELEASE_MODE must be verify, preflight or rollback");
  }
}

function approvedOrigin(value) {
  const url = new URL(value);
  if (url.protocol !== "https:" || url.username || url.password || url.pathname !== "/" || url.search || url.hash || url.port)
    throw new Error("The Azure public origin must be HTTPS without a path, query or fragment");
  switch (url.hostname) {
    case "travel.jamula.net": return "https://travel.jamula.net";
    case "blue-flower-061bd8910.5.azurestaticapps.net": return "https://blue-flower-061bd8910.5.azurestaticapps.net";
    case "lively-beach-0225d8e10.6.azurestaticapps.net": return "https://lively-beach-0225d8e10.6.azurestaticapps.net";
    case "azure.test": return "https://azure.test";
    case "preview.test": return "https://preview.test";
    default: throw new Error("The Azure public origin must be an approved Travel production, preview or synthetic fixture host");
  }
}

function canonicalReleaseToken(value) {
  if (typeof value !== "string" || value.length !== 43) return undefined;
  let token = "";
  for (const character of value) {
    switch (character) {
      case "A": token += "A"; break; case "B": token += "B"; break; case "C": token += "C"; break; case "D": token += "D"; break;
      case "E": token += "E"; break; case "F": token += "F"; break; case "G": token += "G"; break; case "H": token += "H"; break;
      case "I": token += "I"; break; case "J": token += "J"; break; case "K": token += "K"; break; case "L": token += "L"; break;
      case "M": token += "M"; break; case "N": token += "N"; break; case "O": token += "O"; break; case "P": token += "P"; break;
      case "Q": token += "Q"; break; case "R": token += "R"; break; case "S": token += "S"; break; case "T": token += "T"; break;
      case "U": token += "U"; break; case "V": token += "V"; break; case "W": token += "W"; break; case "X": token += "X"; break;
      case "Y": token += "Y"; break; case "Z": token += "Z"; break; case "a": token += "a"; break; case "b": token += "b"; break;
      case "c": token += "c"; break; case "d": token += "d"; break; case "e": token += "e"; break; case "f": token += "f"; break;
      case "g": token += "g"; break; case "h": token += "h"; break; case "i": token += "i"; break; case "j": token += "j"; break;
      case "k": token += "k"; break; case "l": token += "l"; break; case "m": token += "m"; break; case "n": token += "n"; break;
      case "o": token += "o"; break; case "p": token += "p"; break; case "q": token += "q"; break; case "r": token += "r"; break;
      case "s": token += "s"; break; case "t": token += "t"; break; case "u": token += "u"; break; case "v": token += "v"; break;
      case "w": token += "w"; break; case "x": token += "x"; break; case "y": token += "y"; break; case "z": token += "z"; break;
      case "0": token += "0"; break; case "1": token += "1"; break; case "2": token += "2"; break; case "3": token += "3"; break;
      case "4": token += "4"; break; case "5": token += "5"; break; case "6": token += "6"; break; case "7": token += "7"; break;
      case "8": token += "8"; break; case "9": token += "9"; break; case "_": token += "_"; break; case "-": token += "-"; break;
      default: return undefined;
    }
  }
  return token;
}

function realDirectory(value) {
  try { return realpathSync(value); }
  catch { return undefined; }
}

function containedTokenPath(value) {
  if (typeof value !== "string" || value.trim() === "" || value.includes("\0"))
    throw new Error("Preflight token acquisition requires a private token file");
  const resolved = resolve(value);
  const name = basename(resolved);
  if (name !== "azure-preview-mcp-token" && name !== "azure-production-mcp-token")
    throw new Error("Release token file must use a private preview or production handoff inside the working directory, system temp, or runner temp");
  const parent = realDirectory(dirname(resolved));
  const roots = [process.cwd(), tmpdir()];
  if (typeof process.env.RUNNER_TEMP === "string" && process.env.RUNNER_TEMP.trim() !== "") roots.push(process.env.RUNNER_TEMP);
  const realRoot = parent && roots.map(realDirectory).find(root => root === parent);
  if (!realRoot) throw new Error("Release token file must use a private preview or production handoff inside the working directory, system temp, or runner temp");
  const anchored = join(realRoot, name);
  if (!anchored.startsWith(realRoot.endsWith(sep) ? realRoot : realRoot + sep))
    throw new Error("Release token file must use a private preview or production handoff inside the working directory, system temp, or runner temp");
  return anchored;
}

function openPrivateToken(path, flags) {
  const noFollow = constants.O_NOFOLLOW;
  if (typeof noFollow !== "number" || !(noFollow > 0))
    throw new Error("Release token file cannot be opened without no-follow support");
  try { return openSync(path, flags | noFollow, 0o600); }
  catch (error) {
    if (error.code !== "ELOOP" && error.code !== "EPERM") throw error;
    const rejected = new Error("Release token file must not be a symlink");
    rejected.code = "ELOOP";
    throw rejected;
  }
}

function readPrivateToken(path) {
  const fd = openPrivateToken(path, constants.O_RDONLY);
  try {
    const stat = fstatSync(fd);
    if (!stat.isFile()) throw new Error("Release token file must be a regular file");
    const buffer = Buffer.alloc(stat.size);
    readSync(fd, buffer, 0, buffer.length, 0);
    return buffer.toString("utf8");
  } finally { closeSync(fd); }
}

function writePrivateToken(path, token) {
  const fd = openPrivateToken(path, constants.O_WRONLY | constants.O_CREAT | constants.O_EXCL);
  try { writeSync(fd, token); }
  finally { closeSync(fd); }
}

function verificationMode({ environment, requireApi, initialBootstrap, rollback, session, csrf, tripId, mcpToken }) {
  const absent = value => typeof value !== "string" || value.trim() === "";
  const credentials = [session, csrf, tripId];
  const empty = credentials.every(value => !value) && !mcpToken;
  if (environment !== undefined && environment !== "" && environment !== "preview" && environment !== "production")
    throw new Error("RELEASE_ENVIRONMENT must be preview or production");
  const foundation = requireApi === false || requireApi === "false";
  if (rollback && (foundation || (initialBootstrap && empty)))
    throw new Error("Production rollback requires authenticated Azure verification");
  if (foundation && environment === "production")
    throw new Error("Authenticated Azure verification is required for production and rollback");
  if (initialBootstrap) {
    if (!empty && credentials.some(absent))
      throw new Error("Initial owner bootstrap requires either no release credentials or all of RELEASE_SESSION, RELEASE_CSRF and RELEASE_TRIP_ID");
    if (!empty) return "authenticated";
    if (environment !== "preview" && environment !== "production")
      throw new Error("Initial owner bootstrap requires RELEASE_ENVIRONMENT to be preview or production");
    return "bootstrap";
  }
  if (foundation) {
    if (environment !== "preview")
      throw new Error("Foundation-only Azure verification requires RELEASE_ENVIRONMENT=preview");
    return "foundation";
  }
  return "authenticated";
}

// Only fixed labels, the validated build ID and the attempt number are emitted; never add response or credential values.
function evidence({ environment, preflight, rollback, mode, scopeVerified, buildId, attempt }) {
  const authenticated = mode === "authenticated";
  const bootstrap = mode === "bootstrap";
  const publicOnlyPreflight = preflight && bootstrap;
  const anonymous = publicOnlyPreflight || mode === "foundation" ? "not_run" : "401";
  const values = {
    environment: environment === "preview" || environment === "production" ? environment : "unspecified",
    phase: preflight ? "preflight" : rollback ? "rollback" : "verification",
    revision: buildId,
    attempt,
    public_build: preflight ? "not_checked" : "matched",
    liveness: publicOnlyPreflight ? "not_run" : "ok",
    anonymous_auth: anonymous,
    anonymous_mcp: anonymous,
    bootstrap: bootstrap && !preflight ? "anonymous_403" : "not_run",
    session: authenticated ? "non_owner" : "not_run",
    membership: authenticated ? scopeVerified ? "sole_viewer" : "legacy_404" : "not_run",
    persistence: authenticated ? "ok" : "not_run",
    mcp_binding: authenticated ? "ok" : "not_run",
    mcp_bearer_tools: authenticated ? "ok" : "not_run",
    mcp_trip_read: authenticated ? scopeVerified ? "ok" : "skipped_legacy_membership" : "not_run",
  };
  return `Azure release evidence: ${Object.entries(values).map(([key, value]) => `${key}=${value}`).join(" ")}`;
}

export async function verify({
  origin, previewOrigin, productionOrigin, session, csrf, tripId, mcpToken, buildId, environment, preflight = false,
  initialBootstrap = false, baselineAvailable = false, mintToken = false, rollback = false, tokenFile, requireApi = true, fetchImpl = fetch,
  sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), log = console,
}) {
  preflight = preflight === true || preflight === "true";
  rollback = rollback === true || rollback === "true";
  initialBootstrap = initialBootstrap === true || initialBootstrap === "true";
  baselineAvailable = baselineAvailable === true || baselineAvailable === "true";
  mintToken = mintToken === true || mintToken === "true";
  if (rollback && (preflight || environment !== "production"))
    throw new Error("Legacy Azure membership compatibility is only available for production rollback");
  if (typeof origin !== "string" || !origin) throw new Error("The Azure public origin is required");
  let root;
  switch (approvedOrigin(origin)) {
    case "https://travel.jamula.net": root = "https://travel.jamula.net"; break;
    case "https://blue-flower-061bd8910.5.azurestaticapps.net": root = "https://blue-flower-061bd8910.5.azurestaticapps.net"; break;
    case "https://lively-beach-0225d8e10.6.azurestaticapps.net": root = "https://lively-beach-0225d8e10.6.azurestaticapps.net"; break;
    case "https://azure.test": root = "https://azure.test"; break;
    case "https://preview.test": root = "https://preview.test"; break;
    default: throw new Error("The Azure public origin must be an approved Travel production, preview or synthetic fixture host");
  }
  if (previewOrigin && approvedOrigin(previewOrigin) === root || productionOrigin && approvedOrigin(productionOrigin) === root)
    throw new Error("Production and preview must have distinct Azure public origins");
  if (environment === "production" && !previewOrigin)
    throw new Error("Production preflight requires the distinct preview public origin");
  if (typeof buildId !== "string" || !buildPattern.test(buildId))
    throw new Error("A 64-character Azure release build identifier is required");
  buildId = buildId.toLowerCase();
  if (initialBootstrap && baselineAvailable)
    throw new Error("Initial owner bootstrap is only available when no verified production baseline exists");
  const mode = verificationMode({ environment, requireApi, initialBootstrap, rollback, session, csrf, tripId, mcpToken });
  const absent = value => typeof value !== "string" || value.trim() === "";
  if (mode === "authenticated") {
    const missing = [
      ["RELEASE_SESSION", session], ["RELEASE_CSRF", csrf], ["RELEASE_TRIP_ID", tripId],
      ...(!preflight || !mintToken ? [["RELEASE_MCP_TOKEN", mcpToken]] : []),
    ].filter(([, value]) => absent(value)).map(([name]) => name);
    if (missing.length) throw new Error(`Authenticated Azure verification requires ${missing.join(", ")}`);
    if (!tripPattern.test(tripId))
      throw new Error("RELEASE_TRIP_ID must be a UUID for the dedicated synthetic release trip");
    tripId = tripId.toLowerCase();
  }
  const privateTokenPath = preflight && mode === "authenticated" && mintToken ? containedTokenPath(tokenFile) : undefined;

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
    if (!scopeVerified) return scopeVerified;
    const trip = rpc(await call("/api/mcp", { method: "POST", headers: bearer(token),
      body: JSON.stringify(mcp(4, "tools/call", { name: "travel.get_trip", arguments: { tripId } })) }), 4, "Authenticated MCP trip");
    expected(trip.isError === false && trip.structuredContent?.tripId === tripId, "Authenticated MCP trip: expected the configured synthetic trip");
    return scopeVerified;
  };
  const once = async () => {
    if (preflight && mode === "bootstrap") {
      log.log("Azure initial owner-bootstrap preflight passed; release credentials are intentionally absent");
      return {};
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
    if (mode === "bootstrap") {
      if (!preflight) {
        await anonymous();
        status(await call("/api/v1/auth/bootstrap", { method: "POST", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ displayName: "" }) }), 403, "Owner bootstrap");
      }
      return {};
    }
    if (mode === "foundation") return {};
    await anonymous();
    if (mintToken && preflight) {
      await releaseSession();
      const scopeVerified = await releaseTrips();
      const grant = await call("/api/v1/mcp/authorizations", { method: "POST",
        headers: { ...auth, "Content-Type": "application/json", Origin: root, "X-Travel-CSRF": csrf },
        body: JSON.stringify({ tripId, scope: "read" }) });
      status(grant, 201, "Fresh release MCP token");
      const token = canonicalReleaseToken(grant.body?.token);
      expected(token !== undefined && grant.body.tripId === tripId && grant.body.scope === "read",
        "Fresh release MCP token: expected a trip-scoped read token");
      await authenticated(token, scopeVerified);
      return { token, scopeVerified };
    }
    return { scopeVerified: await authenticated(mcpToken) };
  };

  for (let attempt = 1; attempt <= 18; attempt++) {
    let result;
    try {
      result = await once();
    } catch (error) {
      log.error(`Azure verification attempt ${attempt}: ${error.message}`);
      if (attempt === 18) throw error;
      await sleep(5000);
      continue;
    }
    // The verified token is intentionally handed to later steps in the same runner job.
    // Never follow a symlink, open without no-follow support, or reuse an existing file's permissions.
    if (result.token !== undefined) writePrivateToken(privateTokenPath, canonicalReleaseToken(result.token));
    log.log(`Azure ${preflight ? "preflight" : "verification"} ${mode === "authenticated" ? "API and persistence" : "liveness"} passed on attempt ${attempt}`);
    log.log(evidence({ environment, preflight, rollback, mode, scopeVerified: result.scopeVerified, buildId, attempt }));
    return;
  }
}

async function runReleaseCli() {
  const entry = process.argv[1];
  if (typeof entry !== "string" || import.meta.url !== pathToFileURL(resolve(entry)).href) return;
  try {
    const mode = releaseMode(process.env.RELEASE_MODE, process.env.RELEASE_MCP_TOKEN_FILE);
    let mcpToken = process.env.RELEASE_MCP_TOKEN;
    if (process.env.RELEASE_MCP_TOKEN_FILE && !mode.preflight) {
      const tokenPath = containedTokenPath(process.env.RELEASE_MCP_TOKEN_FILE);
      try { mcpToken = readPrivateToken(tokenPath).trim(); }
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
    });
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}

await runReleaseCli();
