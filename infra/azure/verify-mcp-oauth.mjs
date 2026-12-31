import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { createPublicKey } from "node:crypto";

const defaults = new URL("./mcp-oauth.json", import.meta.url);
const fields = new Set(["publicOrigin", "audience", "issuer", "jwksUri", "tokenAudience", "algorithms", "scopes", "scopeGrants", "discoveryUrl"]);
const algorithms = new Set(["RS256", "ES256", "PS256"]);
const grants = new Map([["read", "read"], ["write", "write"], ["travel:read", "read"], ["travel:write", "write"]]);
const scopeToken = value => typeof value === "string" && value.length <= 256 && /^[\x21\x23-\x5b\x5d-\x7e]+$/.test(value);
const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const buildPattern = /^[0-9a-f]{64}$/i;
const maxDocument = 262144;
const maxDepth = 16;

export function requireMcpOAuthRuntime(version = process.versions.node, main = import.meta.main) {
  const [major, minor] = version.split(".").map(Number);
  if (typeof main !== "boolean" || !(major === 22 && minor >= 18 || major === 24 && minor >= 2 || major >= 25))
    throw new Error("MCP OAuth verifier requires Node 22.18+ (22.x) or Node 24.2+ (24.x or later); import.meta.main is unavailable on older runtimes.");
}

requireMcpOAuthRuntime();

function safeUrl(value, { allowQuery = false } = {}) {
  if (typeof value !== "string" || /[\s#]/.test(value) || !allowQuery && value.includes("?")) return;
  try {
    const url = new URL(value);
    if (url.protocol === "https:" && url.hostname && !url.username && !url.password) return url;
  } catch { /* Invalid values are reported below without echoing them. */ }
}

function origin(value) {
  const url = safeUrl(value);
  if (!url || url.origin !== value) throw new Error("publicOrigin must be the exact canonical HTTPS origin.");
  return url;
}

function tokenAudience(value) {
  if (typeof value !== "string" || value.length > 2048 || /[\s*?#\u0000-\u001f\u007f-\u009f]/.test(value)) return false;
  if (guid.test(value)) return true;
  try {
    const url = new URL(value);
    return !url.username && !url.password && (["https:", "api:"].includes(url.protocol) && Boolean(url.hostname) ||
      url.protocol === "urn:" && value.length > 4);
  } catch { return false; }
}

function distinct(values) { return new Set(values).size === values.length; }

function base64url(value) {
  if (typeof value !== "string" || !/^[A-Za-z0-9_-]+$/.test(value)) return;
  const bytes = Buffer.from(value, "base64url");
  if (bytes.toString("base64url") === value) return bytes;
}

function signingKey(key, allowed) {
  if (!key || typeof key !== "object" || Array.isArray(key) || typeof key.kid !== "string" || key.kid.length < 1 ||
    key.kid.length > 256 || /[\u0000-\u001f\u007f-\u009f]/.test(key.kid) ||
    key.use !== undefined && key.use !== "sig" || key.key_ops !== undefined &&
    (!Array.isArray(key.key_ops) || key.key_ops.some(value => typeof value !== "string") || !key.key_ops.includes("verify"))) return [];
  if (key.kty === "RSA") {
    const n = base64url(key.n); const e = base64url(key.e);
    if (!(n?.length >= 256 && n.length <= 1024 && e?.length >= 3 && e.length <= 8 && (e[e.length - 1] & 1) === 1)) return [];
    return key.alg === undefined ? allowed.filter(value => ["RS256", "PS256"].includes(value)) :
      ["RS256", "PS256"].includes(key.alg) && allowed.includes(key.alg) ? [key.alg] : [];
  }
  if (key.kty === "EC") {
    return key.crv === "P-256" && base64url(key.x)?.length === 32 && base64url(key.y)?.length === 32 &&
      (key.alg === undefined || key.alg === "ES256") && allowed.includes("ES256") ? ["ES256"] : [];
  }
  return [];
}

function importSigningKey(key, algorithm) {
  if (algorithm !== "ES256" && (base64url(key.n)[0] === 0 || base64url(key.e)[0] === 0)) return false;
  try {
    const material = key.kty === "EC" ? { kty: "EC", crv: "P-256", x: key.x, y: key.y } : { kty: "RSA", n: key.n, e: key.e };
    createPublicKey({ format: "jwk", key: material });
    return true;
  } catch { return false; }
}

export function validateMcpOAuthConfiguration(value) {
  if (!value || typeof value !== "object" || Array.isArray(value) || Object.keys(value).some(key => !fields.has(key)))
    throw new Error("OAuth configuration must contain only supported public settings.");
  const base = origin(value.publicOrigin);
  if (![base.origin, `${base.origin}/mcp`, `${base.origin}/api/mcp`].includes(value.audience))
    throw new Error("audience must be the public origin or its /mcp or /api/mcp resource.");
  if (!safeUrl(value.issuer)) throw new Error("issuer must be an exact HTTPS URL without credentials, query or fragment.");
  if (value.jwksUri !== undefined && !safeUrl(value.jwksUri)) throw new Error("jwksUri must be an exact HTTPS URL without credentials, query or fragment.");
  if (value.tokenAudience !== undefined && !tokenAudience(value.tokenAudience)) throw new Error("tokenAudience must be an exact GUID or safe absolute URI.");
  if (value.discoveryUrl !== undefined && !value.jwksUri)
    throw new Error("discoveryUrl requires an explicit jwksUri pin; the API does not use custom discovery URLs.");
  if (value.discoveryUrl !== undefined && (!safeUrl(value.discoveryUrl) ||
    ![new URL(value.issuer).origin, value.jwksUri && new URL(value.jwksUri).origin].includes(new URL(value.discoveryUrl).origin)))
    throw new Error("discoveryUrl must be HTTPS on the issuer or pinned JWKS origin.");
  if (value.algorithms !== undefined && (!Array.isArray(value.algorithms) || !value.algorithms.length ||
    value.algorithms.some(algorithm => !algorithms.has(algorithm)) || !distinct(value.algorithms)))
    throw new Error("algorithms must contain distinct approved values from RS256, ES256 and PS256.");
  if (value.scopes !== undefined && (!Array.isArray(value.scopes) || value.scopes.length > 64 ||
    value.scopes.some(scope => !scopeToken(scope)) || !distinct(value.scopes)))
    throw new Error("scopes must contain distinct OAuth scope tokens (at most 64).");
  if (value.scopeGrants !== undefined && (!value.scopeGrants || typeof value.scopeGrants !== "object" || Array.isArray(value.scopeGrants) ||
    Object.keys(value.scopeGrants).length > 64 || Object.entries(value.scopeGrants).some(([scope, grant]) =>
      !scopeToken(scope) || !["read", "write"].includes(grant) || grants.has(scope) && grants.get(scope) !== grant)))
    throw new Error("scopeGrants must map valid scopes to read or write without changing built-in grants.");
  for (const scope of value.scopes ?? [])
    if (!grants.has(scope) && !Object.hasOwn(value.scopeGrants ?? {}, scope))
      throw new Error("Advertised scopes must be built in or explicitly mapped.");
  return value;
}

function discoveryPaths(issuer) {
  const url = new URL(issuer);
  return [`${url.origin}/.well-known/oauth-authorization-server${url.pathname === "/" ? "" : url.pathname}`,
    `${issuer.replace(/\/$/, "")}/.well-known/openid-configuration`];
}

function resourcePaths(audience) {
  const url = new URL(audience);
  if (url.pathname === "/mcp") return { endpoint: "/mcp", advertised: "/.well-known/oauth-protected-resource/mcp",
    canonical: "/.well-known/oauth-protected-resource/mcp", managed: null };
  if (url.pathname === "/api/mcp") return { endpoint: "/api/mcp", advertised: "/api/mcp/.well-known/oauth-protected-resource",
    canonical: "/.well-known/oauth-protected-resource/api/mcp", managed: "/api/.well-known/oauth-protected-resource/api/mcp" };
  return { endpoint: "/api/mcp", advertised: "/api/mcp/.well-known/oauth-protected-resource",
    canonical: "/.well-known/oauth-protected-resource", managed: "/api/.well-known/oauth-protected-resource" };
}

function same(actual, expected, label) {
  if (actual !== expected) throw new Error(`${label} does not match the configured value.`);
}

function metadata(body, config, label) {
  if (!body || typeof body !== "object" || Array.isArray(body)) throw new Error(`${label}: expected a JSON object.`);
  same(body.resource, config.audience, `${label}: resource`);
  if (!Array.isArray(body.authorization_servers) || !body.authorization_servers.includes(config.issuer) ||
    !distinct(body.authorization_servers) || body.authorization_servers.some(value => !safeUrl(value)))
    throw new Error(`${label}: authorization_servers must include the configured issuer.`);
  if (!Array.isArray(body.bearer_methods_supported) || !body.bearer_methods_supported.includes("header"))
    throw new Error(`${label}: bearer_methods_supported must include header.`);
  if (config.scopes?.length) {
    if (!Array.isArray(body.scopes_supported) || !distinct(body.scopes_supported) ||
      body.scopes_supported.length !== config.scopes.length || config.scopes.some(scope => !body.scopes_supported.includes(scope)))
      throw new Error(`${label}: scopes_supported does not match the configured scopes.`);
  } else if (body.scopes_supported !== undefined && (!Array.isArray(body.scopes_supported) || body.scopes_supported.length))
    throw new Error(`${label}: scopes were not configured and must not be advertised.`);
}

async function request(fetchImpl, target, label, options = {}) {
  let response;
  try { response = await fetchImpl(target, { redirect: "manual", signal: AbortSignal.timeout(10000), ...options }); }
  catch { throw new Error(`${label}: request failed.`); }
  return response;
}

async function documentBytes(response, label) {
  const length = response.headers?.get("content-length");
  if (length !== null && length !== undefined && /^\d+$/.test(length) && Number(length) > maxDocument) {
    if (response.body?.cancel) void response.body.cancel().catch(() => {});
    throw new Error(`${label}: expected JSON (maximum ${maxDocument} bytes).`);
  }
  if (!response.body) return Buffer.alloc(0);
  const reader = response.body.getReader();
  const chunks = [];
  let size = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > maxDocument) {
        void reader.cancel().catch(() => {});
        throw new Error(`${label}: expected JSON (maximum ${maxDocument} bytes).`);
      }
      chunks.push(value);
    }
    return Buffer.concat(chunks, size);
  } finally { reader.releaseLock(); }
}

function jsonProperties(text, kind, invalidKeys, label) {
  const stack = [];
  const tokens = /"(?:\\.|[^"\\])*"|[{}\[\],:]|[^\s{}\[\],:]+/g;
  for (const [token] of text.matchAll(tokens)) {
    const frame = stack.at(-1);
    if (token === "{" || token === "[") {
      const root = stack.length === 0;
      const keys = token === "[" && frame?.kind === "root" && frame.property === "keys" && kind === "jwks";
      const key = token === "{" && frame?.kind === "keys";
      const error = token === "{" && frame?.kind === "root" && frame.property === "error" && kind === "rpc";
      stack.push({ token, kind: root && token === "{" ? "root" : keys ? "keys" : key ? "key" : error ? "error" : "",
        property: undefined, expectKey: token === "{", index: 0, names: new Set(), keyIndex: key ? frame.index : undefined });
      if (stack.length > maxDepth) throw new Error(`${label}: expected JSON (maximum depth ${maxDepth}).`);
    } else if (token === "}" || token === "]") {
      stack.pop();
    } else if (token === ",") {
      if (frame?.token === "{") { frame.expectKey = true; frame.property = undefined; }
      else if (frame?.token === "[") frame.index++;
    } else if (frame?.expectKey && token.startsWith('"')) {
      const name = JSON.parse(token);
      frame.expectKey = false;
      frame.property = name;
      if ((frame.kind === "root" && ["discovery", "jwks", "rpc", "liveness"].includes(kind)) || ["key", "error"].includes(frame.kind)) {
        if (frame.names.has(name)) {
          if (frame.kind === "root" || frame.kind === "error") throw new Error(`${label}: expected JSON without duplicate property names.`);
          invalidKeys.add(frame.keyIndex);
        }
        frame.names.add(name);
      }
    }
  }
}

async function json(response, label, kind, invalidKeys = new Set()) {
  let bytes;
  try { bytes = await documentBytes(response, label); }
  catch (error) {
    if (error.message === `${label}: expected JSON (maximum ${maxDocument} bytes).`) throw error;
    throw new Error(`${label}: expected JSON.`);
  }
  let text;
  try { text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes); }
  catch { throw new Error(`${label}: expected JSON (invalid UTF-8).`); }
  try {
    jsonProperties(text, kind, invalidKeys, label);
    return JSON.parse(text);
  } catch (error) {
    if (error.message === `${label}: expected JSON (maximum depth ${maxDepth}).` ||
      error.message === `${label}: expected JSON without duplicate property names.`) throw error;
    throw new Error(`${label}: expected JSON.`);
  }
}

async function discovery(fetchImpl, config, call = request) {
  const paths = config.discoveryUrl ? [config.discoveryUrl] : [...new Set(discoveryPaths(config.issuer))];
  let lastError;
  for (const path of paths) {
    try {
      const response = await call(fetchImpl, path, "Issuer discovery", { headers: { Accept: "application/json" } });
      if (response.status === 404) continue;
      if (response.status !== 200) throw new Error(`Issuer discovery: expected HTTP 200, got ${response.status}.`);
      const document = await json(response, "Issuer discovery", "discovery");
      same(document?.issuer, config.issuer, "Issuer discovery: issuer");
      if (!safeUrl(document.jwks_uri)) throw new Error("Issuer discovery: jwks_uri must be HTTPS without credentials, query or fragment.");
      if (config.jwksUri) same(document.jwks_uri, config.jwksUri, "Issuer discovery: jwks_uri");
      else if (new URL(document.jwks_uri).origin !== new URL(config.issuer).origin)
        throw new Error("Issuer discovery: unpinned jwks_uri must be on the issuer origin.");
      for (const key of ["authorization_endpoint", "token_endpoint"]) {
        if (document[key] !== undefined && !safeUrl(document[key], { allowQuery: true })) throw new Error(`Issuer discovery: ${key} must be safe HTTPS.`);
      }
      return document.jwks_uri;
    } catch (error) {
      if (config.discoveryUrl) throw error;
      lastError = error;
    }
  }
  if (lastError) throw lastError;
  if (config.discoveryUrl) throw new Error("Issuer discovery: explicit endpoint returned HTTP 404.");
  throw new Error("Issuer discovery: no configured or standard endpoint returned 200.");
}

async function issuerKeys(config, fetchImpl, { forbidOrigin } = {}) {
  const call = async (caller, target, label, options = {}) => {
    if (forbidOrigin && safeUrl(target)?.origin === forbidOrigin)
      throw new Error(`${label}: issuer-only verification must not request the Travel origin.`);
    return request(caller, target, label, options);
  };
  const jwks = await discovery(fetchImpl, config, call);
  const keysResponse = await call(fetchImpl, jwks, "Issuer JWKS", { headers: { Accept: "application/json" } });
  if (keysResponse.status !== 200) throw new Error(`Issuer JWKS: expected HTTP 200, got ${keysResponse.status}.`);
  const invalidKeys = new Set();
  const document = await json(keysResponse, "Issuer JWKS", "jwks", invalidKeys);
  const allowed = config.algorithms ?? ["RS256"];
  const matching = new Map();
  if (Array.isArray(document?.keys) && document.keys.length <= 100) {
    for (const [index, key] of document.keys.entries()) {
      if (invalidKeys.has(index)) continue;
      for (const algorithm of signingKey(key, allowed)) {
        const id = JSON.stringify([key.kid, algorithm]);
        const group = matching.get(id);
        if (group) group.count++;
        else matching.set(id, { key, algorithm, count: 1 });
      }
    }
  }
  if (![...matching.values()].some(group => group.count === 1 && importSigningKey(group.key, group.algorithm)))
    throw new Error("Issuer JWKS: expected at least one usable approved signing key with a unique key ID and algorithm pair." +
      (invalidKeys.size ? " Duplicate signing-key property names are not usable." : ""));
  return jwks;
}

function result(config, jwks) {
  return { resource: config.audience, issuer: config.issuer, jwksUri: jwks, tokenAudience: config.tokenAudience ?? null };
}

export async function verifyMcpOAuthIssuer(configuration, { fetchImpl = fetch } = {}) {
  const config = validateMcpOAuthConfiguration(configuration);
  return result(config, await issuerKeys(config, fetchImpl, { forbidOrigin: config.publicOrigin }));
}

export async function verifyMcpOAuth(configuration, { fetchImpl = fetch, buildId } = {}) {
  const config = validateMcpOAuthConfiguration(configuration);
  if (buildId !== undefined && (typeof buildId !== "string" || !buildPattern.test(buildId)))
    throw new Error("buildId must be a full 64-character hexadecimal release revision.");
  const paths = resourcePaths(config.audience);
  const root = config.publicOrigin;
  if (buildId !== undefined) {
    const live = await request(fetchImpl, `${root}/api/live`, "Public liveness", { headers: { Accept: "application/json" } });
    if (live.status !== 200) throw new Error(`Public liveness: expected HTTP 200, got ${live.status}.`);
    const body = await json(live, "Public liveness", "liveness");
    if (body?.status !== "alive") throw new Error("Public liveness: status must be alive.");
    if (typeof body.buildId !== "string" || !buildPattern.test(body.buildId) || body.buildId.toLowerCase() !== buildId.toLowerCase())
      throw new Error("Public liveness: buildId does not match the expected release revision.");
  }
  const endpoint = await request(fetchImpl, `${root}${paths.endpoint}`, "Anonymous MCP", {
    method: "POST", headers: { Accept: "application/json", "Content-Type": "application/json" },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2025-11-25",
      capabilities: {}, clientInfo: { name: "travel-mcp-verifier", version: "1.0.0" } } }),
  });
  if (endpoint.status !== 401) throw new Error(`Anonymous MCP: expected HTTP 401, got ${endpoint.status}.`);
  const challenge = endpoint.headers.get("www-authenticate");
  const advertised = typeof challenge === "string" &&
    challenge.match(/^Bearer(?:\s|$)/i)?.[0] && challenge.match(/(?:^|[\s,])resource_metadata="([^"]+)"/i)?.[1];
  if (!advertised) {
    if (challenge === null) throw new Error("Anonymous MCP: WWW-Authenticate header is missing; bearer challenge must advertise resource_metadata.");
    if (/^Bearer\s*$/i.test(challenge)) throw new Error("Anonymous MCP: bearer challenge must advertise resource_metadata (observed bare Bearer).");
    throw new Error("Anonymous MCP: bearer challenge must advertise resource_metadata.");
  }
  same(advertised, `${root}${paths.advertised}`, "Anonymous MCP: resource_metadata");
  const failure = await json(endpoint, "Anonymous MCP", "rpc");
  if (failure?.jsonrpc !== "2.0" || failure.id !== 1 || failure.error?.code !== -32001 ||
    typeof failure.error.message !== "string" || failure.error.message.length === 0 || Object.hasOwn(failure, "result"))
    throw new Error("Anonymous MCP: expected JSON-RPC 2.0 error -32001 for request ID 1.");
  const resource = await request(fetchImpl, advertised, "Advertised resource metadata", { headers: { Accept: "application/json" } });
  if (resource.status !== 200) throw new Error(`Advertised resource metadata: expected HTTP 200, got ${resource.status}.`);
  metadata(await json(resource, "Advertised resource metadata"), config, "Advertised resource metadata");
  const canonical = await request(fetchImpl, `${root}${paths.canonical}`, "Canonical resource metadata", { headers: { Accept: "application/json" } });
  if (canonical.status === 200) metadata(await json(canonical, "Canonical resource metadata"), config, "Canonical resource metadata");
  else if (paths.managed && canonical.status === 302) {
    const location = canonical.headers.get("location");
    if (!location || ![paths.managed, `${root}${paths.managed}`].includes(location))
      throw new Error("Canonical resource metadata: redirect must target the managed Functions route.");
    const managed = await request(fetchImpl, `${root}${paths.managed}`, "Managed resource metadata", { headers: { Accept: "application/json" } });
    if (managed.status !== 200) throw new Error(`Managed resource metadata: expected HTTP 200, got ${managed.status}.`);
    metadata(await json(managed, "Managed resource metadata"), config, "Managed resource metadata");
  } else throw new Error(`Canonical resource metadata: expected HTTP 200${paths.managed ? " or managed 302" : ""}, got ${canonical.status}.`);
  return { ...result(config, await issuerKeys(config, fetchImpl)),
    ...(buildId !== undefined ? { livenessBuildId: buildId.toLowerCase() } : {}) };
}

export async function runMcpOAuthCli(args, { fetchImpl = fetch, read = readFile, log = console.log } = {}) {
  if (args.includes("--help")) {
    log("node infra/azure/verify-mcp-oauth.mjs [configuration.json] [--origin <HTTPS origin>] [--audience <canonical resource>] [--discovery-url <approved HTTPS URL>] [--issuer-only] [--build-id <64 hexadecimal release revision>]");
  } else {
    let file = fileURLToPath(defaults);
    let fileArgument = false;
    let issuerOnly = false;
    let buildId;
    const overrides = {};
    for (let index = 0; index < args.length; index++) {
      const arg = args[index];
      if (arg === "--issuer-only") {
        if (issuerOnly) throw new Error("Duplicate --issuer-only; use it only once.");
        issuerOnly = true;
      } else if (arg === "--build-id") {
        if (!args[index + 1] || args[index + 1].startsWith("--")) throw new Error(`${arg} requires a value.`);
        if (buildId !== undefined) throw new Error("--build-id can only be supplied once.");
        buildId = args[++index];
      } else if (["--origin", "--audience", "--discovery-url"].includes(arg)) {
        if (!args[index + 1] || args[index + 1].startsWith("--")) throw new Error(`${arg} requires a value.`);
        overrides[{ "--origin": "publicOrigin", "--audience": "audience", "--discovery-url": "discoveryUrl" }[arg]] = args[++index];
      } else if (!fileArgument && !arg.startsWith("--")) { file = resolve(arg); fileArgument = true; }
      else throw new Error("Unknown argument; use --help.");
    }
    const text = await read(file, "utf8");
    let config;
    try { config = JSON.parse(text); } catch { throw new Error("OAuth configuration file must contain valid JSON."); }
    if (issuerOnly && buildId !== undefined) throw new Error("--build-id requires public MCP verification; do not combine it with --issuer-only.");
    const result = await (issuerOnly ? verifyMcpOAuthIssuer : verifyMcpOAuth)({ ...config, ...overrides }, { fetchImpl, buildId });
    log(JSON.stringify({ ...result, resourceMetadataVerified: !issuerOnly, tokenClaimVerified: false, chatgptConnectionVerified: false }));
  }
}

if (import.meta.main)
  await runMcpOAuthCli(process.argv.slice(2));
