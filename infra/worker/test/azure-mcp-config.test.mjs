import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { generateKeyPairSync } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { runMcpOAuthCli, validateMcpOAuthConfiguration, verifyMcpOAuth } from "../../azure/verify-mcp-oauth.mjs";
import { readFile } from "node:fs/promises";

const script = fileURLToPath(new URL("../../azure/configure-mcp-oauth.ps1", import.meta.url));
const manifest = fileURLToPath(new URL("../../azure/mcp-oauth.json", import.meta.url));
const verifier = fileURLToPath(new URL("../../azure/verify-mcp-oauth.mjs", import.meta.url));
const quote = value => `'${value.replaceAll("'", "''")}'`;
const issuer = "https://issuer.test/tenant";
const origin = "https://travel.test";
const audience = `${origin}/api/mcp`;
const jwks = "https://keys.test/jwks";
const issuerKey = "https://issuer.test/keys";
const discovery = "https://issuer.test/.well-known/oauth-authorization-server/tenant";
const oidc = `${issuer}/.well-known/openid-configuration`;
const configuration = { publicOrigin: origin, audience, issuer, jwksUri: jwks, tokenAudience: "11111111-2222-4333-8444-555555555555",
  algorithms: ["RS256"], scopes: ["travel:read", "custom.read"], scopeGrants: { "custom.read": "read" } };

function invoke(args = "", current = {}, supplied = true, input, failure = "") {
  const mock = `
$global:LASTEXITCODE = 0
$global:calls = @()
$global:deleted = @()
$global:written = @()
function az {
  if ($args[0] -eq 'cloud') { $global:calls += 'cloud'; if (${quote(failure)} -eq 'cloud-fail') { $global:LASTEXITCODE=1; return 'synthetic-sensitive-value' }; if (${quote(failure)} -eq 'cloud-empty') { return '' }; return 'https://management.azure.com' }
  if ($args[0] -eq 'account') { $global:calls += 'token'; if (${quote(failure)} -eq 'token-fail') { $global:LASTEXITCODE=1; return 'synthetic-sensitive-value' }; if (${quote(failure)} -eq 'token-empty') { return '' }; return 'synthetic-access-token' }
  $global:calls += $args[2]
  if ($args[1] -eq 'show') { $global:calls[-1] = 'show'; if (${quote(failure)} -eq 'show-fail') { $global:LASTEXITCODE=1; return 'synthetic-sensitive-value' }; if (${quote(failure)} -eq 'show-empty') { return '' }; return '/subscriptions/synthetic/resourceGroups/rg-travel/providers/Microsoft.Web/staticSites/travel-web' }
}
function Invoke-WebRequest {
  param($Method,$Uri,$Headers,$ErrorAction,$Verbose,$Debug)
  $global:calls += 'list'
  $global:listUri=$Uri
  $global:listHeaders=$Headers
  $responseHeaders=@{}
  if (${quote(failure)} -ne 'etag') { $responseHeaders.ETag='synthetic-etag' }
  if (${quote(failure)} -eq 'list-fail') { throw 'synthetic-sensitive-value' }
  $responseContent=${quote(JSON.stringify({ properties: current }))}
  if (${quote(failure)} -eq 'json') { $responseContent='{' }
  if (${quote(failure)} -eq 'array') { $responseContent='[]' }
  if (${quote(failure)} -eq 'properties') { $responseContent='{"properties":[]}' }
  if (${quote(failure)} -eq 'value') { $responseContent='{"properties":{"Secret":123}}' }
  if (${quote(failure)} -eq 'unwrapped') { $responseContent=${quote(JSON.stringify(current))} }
  return [pscustomobject]@{ Content=$responseContent; Headers=$responseHeaders }
}
function Invoke-RestMethod {
  param($Method,$Uri,$Headers,$ContentType,$Body,$ErrorAction,$Verbose,$Debug)
  $global:calls += 'rest'
  $global:bodyUri=$Uri
  $global:bodyHeaders=@{}; foreach ($entry in $Headers.GetEnumerator()) { $global:bodyHeaders[$entry.Key]=$entry.Value }
  $global:rawBody=$Body
  $global:payload=$Body | ConvertFrom-Json -AsHashtable -DateKind String
  $global:written=@($global:payload.properties.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })
  if (${quote(failure)} -eq 'rest') { throw 'synthetic private failure' }
}
try {
  & ${quote(script)} ${supplied ? `-PublicOrigin 'https://travel.test' -Audience 'https://travel.test/api/mcp' -Issuer 'https://issuer.test/tenant' -JwksUri 'https://keys.test/' -TokenAudience '49b3e142-2061-4918-8928-4ca4d638957e' -Scopes @('api://49b3e142-2061-4918-8928-4ca4d638957e/read') -ScopeGrants @{'api://49b3e142-2061-4918-8928-4ca4d638957e/read'='read'}` : ""} ${args}
} finally {
  $summary = @{calls=$global:calls;deleted=$global:deleted;written=$global:written}
  if (${quote(failure)} -eq 'rest') { $summary.written=@() }
  if ($global:payload) { if (${quote(failure)} -ne 'rest') { $summary.payload=$global:payload; $summary.rawBody=$global:rawBody }; $summary.bodyUri=$global:bodyUri; $summary.bodyHeaders=$global:bodyHeaders }
  if ($global:listHeaders) { $summary.listHeaders=$global:listHeaders; $summary.listUri=$global:listUri }
  $summary | ConvertTo-Json -Depth 5 -Compress
}
`;
  return spawnSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8", input });
}

function run(args = "", current = {}, supplied = true) {
  const result = invoke(args, current, supplied);
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return JSON.parse(result.stdout.trim().split("\n").at(-1));
}

test("Azure MCP configuration preserves unrelated secrets and replaces only stale indexed settings", () => {
  const result = run("", { Travel__BootstrapSecret: "keep-secret", Travel__McpOAuthScopes__9: "stale", Unrelated: "keep",
    UnrelatedTimestamp: "2026-06-01T12:00:00+05:30" });
  assert.deepEqual(result.deleted, []);
  assert.equal(Object.hasOwn(result.payload.properties, "Travel__McpOAuthScopes__9"), false);
  assert.equal(result.payload.properties.Travel__BootstrapSecret, "keep-secret");
  assert.equal(result.payload.properties.Unrelated, "keep");
  assert.equal(JSON.parse(result.rawBody).properties.UnrelatedTimestamp, "2026-06-01T12:00:00+05:30");
  assert.equal(Object.hasOwn(result, "bodyPath"), false);
  assert.equal(result.bodyUri, "https://management.azure.com/subscriptions/synthetic/resourceGroups/rg-travel/providers/Microsoft.Web/staticSites/travel-web/config/appsettings?api-version=2024-11-01");
  assert.equal(result.bodyHeaders["If-Match"], "synthetic-etag");
  assert.equal(result.bodyHeaders.Authorization, "Bearer synthetic-access-token");
  assert.ok(result.written.includes("Travel__McpPublicOrigin=https://travel.test"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__TokenAudience=49b3e142-2061-4918-8928-4ca4d638957e"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Scope=api://49b3e142-2061-4918-8928-4ca4d638957e/read"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Grant=read"));
  assert.equal(result.written.some(value => value.includes("BootstrapSecret")), true);
});

test("Azure MCP configuration clears omitted optional values and stale indexes without touching unrelated issuer settings", () => {
  const result = run("-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant", {
    Travel__McpOAuthIssuers__0__JwksUri: "https://old.test/keys",
    Travel__McpOAuthIssuers__0__TokenAudience: "old",
    Travel__McpOAuthIssuers__0__Algorithms__8: "ES256",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope: "stale",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant: "read",
    Travel__McpOAuthIssuers__1__JwksUri: "https://other.test/keys",
    Travel__McpOAuthIssuers__0__ScopeMappings__other__Scope: "stale",
    Travel__McpOAuthIssuers__0__ScopeMappings__other__Grant: "write",
    "Travel__McpOAuthIssuers__0__ScopeGrants__legacy.write": "write",
    Travel__BootstrapSecret: "keep-secret",
  }, false);
  assert.deepEqual(result.deleted, []);
  for (const name of ["Travel__McpOAuthIssuers__0__JwksUri", "Travel__McpOAuthIssuers__0__TokenAudience",
    "Travel__McpOAuthIssuers__0__Algorithms__8", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant"])
    assert.equal(Object.hasOwn(result.payload.properties, name), false);
  assert.equal(result.payload.properties.Travel__McpOAuthIssuers__1__JwksUri, "https://other.test/keys");
  assert.equal(Object.hasOwn(result.payload.properties, "Travel__McpOAuthIssuers__0__ScopeMappings__other__Scope"), false);
  assert.equal(Object.hasOwn(result.payload.properties, "Travel__McpOAuthIssuers__0__ScopeMappings__other__Grant"), false);
  assert.equal(Object.hasOwn(result.payload.properties, "Travel__McpOAuthIssuers__0__ScopeGrants__legacy.write"), false);
  assert.equal(result.payload.properties.Travel__BootstrapSecret, "keep-secret");
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__Algorithms__0=RS256"));
  assert.equal(result.written.some(value => value.startsWith("Travel__McpOAuthIssuers__0__JwksUri=") ||
    value.startsWith("Travel__McpOAuthIssuers__0__TokenAudience=")), false);
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "rest"]);
});

test("Azure MCP manifest is public, reproducible and WhatIf never contacts Azure", () => {
  const settings = run(`-ConfigurationFile ${quote(manifest)}`, {}, false);
  assert.ok(settings.written.includes("Travel__McpPublicOrigin=https://travel.jamula.net"));
  assert.ok(settings.written.includes("Travel__McpOAuthAudience=https://travel.jamula.net/api/mcp"));
  assert.ok(settings.written.includes("Travel__McpOAuthIssuers__0__Issuer=https://06b3fa70-2f4e-4e65-87fe-bad522ac2705.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/v2.0"));
  assert.ok(settings.written.includes("Travel__McpOAuthIssuers__0__JwksUri=https://traveljamula.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/discovery/v2.0/keys"));
  assert.ok(settings.written.includes("Travel__McpOAuthIssuers__0__TokenAudience=49b3e142-2061-4918-8928-4ca4d638957e"));
  assert.ok(settings.written.includes("Travel__McpOAuthScopes__1=api://49b3e142-2061-4918-8928-4ca4d638957e/write"));
  assert.ok(settings.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__1__Grant=write"));
  assert.deepEqual(settings.calls, ["show", "cloud", "token", "list", "rest"]);
  const dryRun = invoke(`-ConfigurationFile ${quote(manifest)} -WhatIf`, {}, false);
  assert.ifError(dryRun.error);
  assert.equal(dryRun.status, 0, dryRun.stdout + dryRun.stderr);
  assert.match(dryRun.stdout, /Azure was not contacted/);
  assert.deepEqual(JSON.parse(dryRun.stdout.trim().split("\n").at(-1)).calls, []);
  const mixed = invoke(`-ConfigurationFile ${quote(manifest)} -Issuer 'https://override.test'`, {}, false);
  assert.equal(mixed.status, 1);
  assert.match(mixed.stderr, /Do not combine ConfigurationFile/);
  assert.deepEqual(JSON.parse(mixed.stdout.trim()).calls, []);
});

test("Azure MCP parameters reject non-exact and duplicate public values before contacting Azure", () => {
  const base = "-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant";
  for (const [args, error] of [
    [`${base} -TokenAudience '{11111111-2222-4333-8444-555555555555}'`, /exact GUID/],
    [`${base} -Scopes @('read','read')`, /distinct valid/],
    [`${base} -Algorithms @('RS256','RS256')`, /distinct values/],
    [`${base} -ScopeGrants @{'read'='write'}`, /Built-in scope/],
    [`${base} -JwksUri 'https://keys.test/?'`, /JwksUri must/],
    [`${base} -DiscoveryUrl 'https://other.test/metadata' -JwksUri https://keys.test/jwks`, /issuer or pinned/],
    [`${base} -DiscoveryUrl 'https://issuer.test/metadata'`, /requires an explicit JwksUri pin/],
    ["-PublicOrigin https://travel.test/ -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant", /exact canonical origin/],
    ["-PublicOrigin https://TRAVEL.test -Audience https://TRAVEL.test/api/mcp -Issuer https://issuer.test/tenant", /exact canonical origin/],
    [`${base} -Scopes @('custom.Read') -ScopeGrants @{'custom.read'='read'}`, /exact case/],
    [`${base} -Scopes @('READ')`, /exact case/],
    ["-PublicOrigin https://travel.test -Audience https://TRAVEL.test/api/mcp -Issuer https://issuer.test/tenant", /Audience must/],
    ["-PublicOrigin https://travel.test -Audience https://travel.test/API/MCP -Issuer https://issuer.test/tenant", /Audience must/],
    ["-PublicOrigin https://travel.test -Audience https://travel.test/MCP -Issuer https://issuer.test/tenant", /Audience must/],
  ]) {
    const invalid = invoke(args, {}, false);
    assert.equal(invalid.status, 1, args);
    assert.match(invalid.stderr, error);
    assert.deepEqual(JSON.parse(invalid.stdout.trim()).calls, []);
  }
  const matching = run(`${base} -Scopes @('custom.Read') -ScopeGrants @{'custom.Read'='read'}`, {}, false);
  assert.ok(matching.written.includes("Travel__McpOAuthScopes__0=custom.Read"));
});

test("Azure MCP confirms cleanup and set together and declining skips both writes", () => {
  const base = "-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant";
  const current = { Travel__McpOAuthScopes__9: "old" };
  const declined = invoke(`${base} -Confirm`, current, false, "n\n");
  assert.ifError(declined.error);
  assert.equal(declined.status, 0, declined.stdout + declined.stderr);
  assert.deepEqual(JSON.parse(declined.stdout.trim().split("\n").at(-1)), { calls: [], deleted: [], written: [] });
  assert.equal(declined.stdout.includes("Configured public"), false);
  const accepted = invoke(`${base} -Confirm`, current, false, "y\n");
  assert.ifError(accepted.error);
  assert.equal(accepted.status, 0, accepted.stdout + accepted.stderr);
  const result = JSON.parse(accepted.stdout.trim().split("\n").at(-1));
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "rest"]);
  assert.deepEqual(result.deleted, []);
  assert.equal(Object.hasOwn(result.payload.properties, "Travel__McpOAuthScopes__9"), false);
});

test("Azure MCP replaces case variants atomically and leaves old settings intact when replacement fails", () => {
  const base = "-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant";
  const current = { travel__mcpoauthissuers__0__tokenaudience: "old-token", "TRAVEL__MCPOAUTHISSUERS__0__JWKSURI": "https://old.test/keys",
    travel__mcpoauthscopes__9: "old-scope", "TRAVEL__MCPOAUTHISSUERS__0__ALGORITHMS__8": "ES256",
    "TRAVEL__MCPOAUTHISSUERS__0__SCOPEMAPPINGS__8__SCOPE": "old", Travel__BootstrapSecret: "synthetic-secret" };
  const result = run(base, current, false);
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "rest"]);
  assert.equal(Object.keys(result.payload.properties).some(key => key.toLowerCase().includes("tokenaudience") || key.toLowerCase().includes("jwksuri") ||
    key.toLowerCase().includes("scopes__9") || key.toLowerCase().includes("algorithms__8") || key.toLowerCase().includes("scopemappings__8")), false);
  assert.equal(result.payload.properties.Travel__BootstrapSecret, "synthetic-secret");
  const failed = invoke(base, current, false, undefined, "rest");
  assert.equal(failed.status, 1);
  assert.match(failed.stderr, /MCP OAuth settings could not be updated/);
  assert.equal(failed.stderr.includes("synthetic-secret"), false);
  assert.equal(failed.stdout.includes("synthetic-secret"), false);
  const summary = JSON.parse(failed.stdout.trim().split("\n").at(-1));
  assert.deepEqual(summary.calls, ["show", "cloud", "token", "list", "rest"]);
  assert.equal(Object.hasOwn(summary, "bodyPath"), false);
  const noVersion = invoke(base, current, false, undefined, "etag");
  assert.equal(noVersion.status, 1);
  assert.match(noVersion.stderr, /ETag/);
  assert.deepEqual(JSON.parse(noVersion.stdout.trim()).calls, ["show", "cloud", "token", "list"]);
});

test("Azure MCP lookup and payload failures never PUT or expose setting values", () => {
  const base = "-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant";
  const current = { Unrelated: "synthetic-sensitive-value" };
  for (const [failure, expected, calls] of [
    ["show-fail", /static site could not be identified/, ["show"]],
    ["show-empty", /static site could not be identified/, ["show"]],
    ["cloud-fail", /Resource Manager could not be resolved/, ["show", "cloud"]],
    ["cloud-empty", /Resource Manager could not be resolved/, ["show", "cloud"]],
    ["token-fail", /access token could not be resolved/, ["show", "cloud", "token"]],
    ["token-empty", /access token could not be resolved/, ["show", "cloud", "token"]],
    ["list-fail", /app settings could not be read/, ["show", "cloud", "token", "list"]],
    ["json", /app settings could not be read/, ["show", "cloud", "token", "list"]],
    ["array", /app settings could not be read/, ["show", "cloud", "token", "list"]],
    ["properties", /app settings could not be read/, ["show", "cloud", "token", "list"]],
    ["value", /app settings could not be read/, ["show", "cloud", "token", "list"]],
  ]) {
    const result = invoke(base, current, false, undefined, failure);
    assert.equal(result.status, 1, failure);
    assert.match(result.stderr, expected, failure);
    assert.equal(result.stderr.includes("synthetic-sensitive-value"), false, failure);
    assert.equal(result.stdout.includes("synthetic-sensitive-value"), false, failure);
    const summary = JSON.parse(result.stdout.trim().split("\n").at(-1));
    assert.deepEqual(summary.calls, calls, failure);
    assert.deepEqual(summary.written, [], failure);
  }
  const unwrapped = invoke(base, current, false, undefined, "unwrapped");
  assert.equal(unwrapped.status, 0, unwrapped.stderr);
  const summary = JSON.parse(unwrapped.stdout.trim().split("\n").at(-1));
  assert.deepEqual(summary.calls, ["show", "cloud", "token", "list", "rest"]);
  assert.equal(JSON.parse(summary.rawBody).properties.Unrelated, "synthetic-sensitive-value");
});

test("Azure MCP rejects malformed manifest fields without writing settings", t => {
  const dir = mkdtempSync(join(tmpdir(), "travel-mcp-config-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const path = join(dir, "manifest.json");
  for (const [value, error] of [
    [[], /public OAuth settings object/], [{ ...configuration, secret: "never" }, /unsupported setting/],
    [{ ...configuration, publicOrigin: 1 }, /publicOrigin must be a string/],
    [{ ...configuration, scopes: "read" }, /scopes must be an array/],
    [{ ...configuration, scopes: [1] }, /scopes must contain strings/],
    [{ ...configuration, scopes: ["custom.read\n"] }, /distinct valid/],
    [{ ...configuration, scopes: ["custom.read\n"], scopeGrants: { "custom.read\n": "read" } }, /distinct valid/],
    [{ ...configuration, tokenAudience: "11111111-2222-4333-8444-555555555555\n" }, /exact GUID/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0001" }, /exact GUID/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0080" }, /exact GUID/],
    [{ ...configuration, scopeGrants: [] }, /scopeGrants must be an object/],
    [{ ...configuration, algorithms: "RS256" }, /algorithms must be an array/],
    [{ ...configuration, algorithms: [1] }, /algorithms must contain strings/],
  ]) {
    writeFileSync(path, JSON.stringify(value));
    const result = invoke(`-ConfigurationFile ${quote(path)} -WhatIf`, {}, false);
    assert.ifError(result.error);
    assert.equal(result.status, 1);
    assert.match(result.stderr, error);
    assert.deepEqual(JSON.parse(result.stdout.trim()).calls, []);
  }
});

const publicKey = { kty: "RSA", kid: "synthetic", alg: "RS256", use: "sig", n: Buffer.alloc(256, 1).toString("base64url"), e: "AQAB" };
const ecPublic = generateKeyPairSync("ec", { namedCurve: "prime256v1" }).publicKey.export({ format: "jwk" });
const resource = { resource: audience, authorization_servers: [issuer], bearer_methods_supported: ["header"], scopes_supported: configuration.scopes };

function fixture(overrides = {}) {
  const requests = [];
  const responses = {
    [audience]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="${audience}/.well-known/oauth-protected-resource"` } },
    [`${audience}/.well-known/oauth-protected-resource`]: { body: resource },
    [`${origin}/.well-known/oauth-protected-resource/api/mcp`]: { status: 302, headers: { location: "/api/.well-known/oauth-protected-resource/api/mcp" } },
    [`${origin}/api/.well-known/oauth-protected-resource/api/mcp`]: { body: resource },
    [discovery]: { status: 404 },
    [oidc]: { body: { issuer, jwks_uri: jwks, authorization_endpoint: "https://issuer.test/auth", token_endpoint: "https://issuer.test/token" } },
    [jwks]: { body: { keys: [publicKey] } },
    ...overrides,
  };
  const fetchImpl = async (url, options) => {
    requests.push([url, options]);
    const result = responses[url];
    if (!result) throw new Error(`Unexpected mock URL ${url}`);
    if (result.networkError) throw new Error("Mock network failure");
    if (result.stream) return new Response(result.stream, { status: result.status ?? 200, headers: result.headers });
    if (result.raw !== undefined) return new Response(result.raw, { status: result.status ?? 200, headers: result.headers });
    return new Response(result.body === undefined ? null : JSON.stringify(result.body), { status: result.status ?? 200, headers: result.headers });
  };
  return { requests, fetchImpl };
}

test("owner manifest and read-only public verification agree on exact issuer, JWKS, audience and scopes", async () => {
  const approved = JSON.parse(await readFile(manifest, "utf8"));
  assert.equal(approved.audience, "https://travel.jamula.net/api/mcp");
  assert.equal(validateMcpOAuthConfiguration(approved), approved);
  assert.ok(Object.keys(approved).every(key => !["secret", "credential", "token"].some(value => key.toLowerCase().includes(value)) || key === "tokenAudience"));
  const { requests, fetchImpl } = fixture();
  assert.deepEqual(await verifyMcpOAuth(configuration, { fetchImpl }), { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience });
  assert.deepEqual(requests.map(([url]) => url), [audience, `${audience}/.well-known/oauth-protected-resource`,
    `${origin}/.well-known/oauth-protected-resource/api/mcp`, `${origin}/api/.well-known/oauth-protected-resource/api/mcp`, discovery, oidc, jwks]);
  for (const [, options] of requests) {
    assert.equal(options.redirect, "manual");
    assert.equal(options.headers.Authorization, undefined);
    assert.equal(options.headers.Cookie, undefined);
  }
  assert.equal(requests[0][1].method, "POST");
  assert.equal(JSON.parse(requests[0][1].body).method, "initialize");
  assert.ok(requests.slice(1).every(([, options]) => options.method === undefined));
});

test("public verification rejects mismatched resource, scopes, discovery issuer and JWKS without any token or mutation", async () => {
  for (const [overrides, error] of [
    [{ [audience]: { status: 401, headers: { "www-authenticate": "Bearer" } } }, /advertise resource_metadata/],
    [{ [`${audience}/.well-known/oauth-protected-resource`]: { body: { ...resource, resource: "https://other.test/api/mcp" } } }, /resource does not match/],
    [{ [`${audience}/.well-known/oauth-protected-resource`]: { body: { ...resource, scopes_supported: ["travel:read"] } } }, /scopes_supported/],
    [{ [`${origin}/.well-known/oauth-protected-resource/api/mcp`]: { status: 302, headers: { location: "https://other.test/redirect" } } }, /managed Functions route/],
    [{ [oidc]: { body: { issuer: "https://other.test", jwks_uri: jwks } } }, /issuer does not match/],
    [{ [oidc]: { body: { issuer, jwks_uri: "https://other.test/keys" } } }, /jwks_uri does not match/],
    [{ [jwks]: { body: { keys: [{ ...publicKey, use: "enc" }] } } }, /usable approved signing key/],
    [{ [jwks]: { body: { keys: [{ ...publicKey, n: "YWJj" }] } } }, /usable approved signing key/],
    [{ [jwks]: { body: { keys: [{ ...publicKey, alg: "ES256" }] } } }, /usable approved signing key/],
    [{ [jwks]: { body: { keys: [{ ...publicKey, key_ops: ["verify", 1] }] } } }, /usable approved signing key/],
  ]) {
    const mock = fixture(overrides);
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error);
  }
  const custom = "https://keys.test/approved-discovery";
  const explicit = fixture({ [custom]: { body: { issuer, jwks_uri: jwks } } });
  await verifyMcpOAuth({ ...configuration, discoveryUrl: custom }, { fetchImpl: explicit.fetchImpl });
  assert.equal(explicit.requests.some(([url]) => url === discovery || url === oidc), false);
  await assert.rejects(verifyMcpOAuth({ ...configuration, discoveryUrl: "https://other.test/discovery" }, { fetchImpl: explicit.fetchImpl }), /issuer or pinned/);
  const unpinned = fixture({ [oidc]: { body: { issuer, jwks_uri: issuerKey } }, [issuerKey]: { body: { keys: [publicKey] } } });
  assert.equal((await verifyMcpOAuth({ ...configuration, jwksUri: undefined }, { fetchImpl: unpinned.fetchImpl })).jwksUri, issuerKey);
  const cross = fixture({ [oidc]: { body: { issuer, jwks_uri: jwks } } });
  await assert.rejects(verifyMcpOAuth({ ...configuration, jwksUri: undefined }, { fetchImpl: cross.fetchImpl }), /unpinned jwks_uri/);
});

test("manifest validation rejects table-driven unsafe shapes and values before any request", () => {
  const cases = [
    [null, /only supported/], [[], /only supported/], ["text", /only supported/], [{ ...configuration, secret: "no" }, /only supported/],
    [{ ...configuration, publicOrigin: "https://TRAVEL.test" }, /exact canonical/],
    [{ ...configuration, publicOrigin: "http://travel.test" }, /exact canonical/],
    [{ ...configuration, publicOrigin: "https://travel.test/" }, /exact canonical/],
    [{ ...configuration, publicOrigin: "https://user@travel.test" }, /exact canonical/],
    [{ ...configuration, audience: "https://travel.test/API/MCP" }, /audience must/],
    [{ ...configuration, issuer: "https://issuer.test/tenant?" }, /issuer must/],
    [{ ...configuration, issuer: "https://issuer.test/tenant?tenant=synthetic" }, /issuer must/],
    [{ ...configuration, issuer: "https://issuer.test/tenant#fragment" }, /issuer must/],
    [{ ...configuration, issuer: "not a url" }, /issuer must/],
    [{ ...configuration, jwksUri: "http://keys.test/jwks" }, /jwksUri must/],
    [{ ...configuration, jwksUri: "https://keys.test/jwks?tenant=synthetic" }, /jwksUri must/],
    [{ ...configuration, jwksUri: "https://keys.test/jwks#fragment" }, /jwksUri must/],
    [{ ...configuration, tokenAudience: "*" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "https://user@keys.test" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0001" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0080" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "plain" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "a".repeat(2049) }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "https://keys.test/#" }, /tokenAudience/],
    [{ ...configuration, discoveryUrl: "https://issuer.test/metadata", jwksUri: undefined }, /explicit jwksUri pin/],
    [{ ...configuration, discoveryUrl: "http://issuer.test/metadata" }, /issuer or pinned/],
    [{ ...configuration, discoveryUrl: "https://other.test/metadata" }, /issuer or pinned/],
    [{ ...configuration, algorithms: [] }, /algorithms must/],
    [{ ...configuration, algorithms: "RS256" }, /algorithms must/],
    [{ ...configuration, algorithms: ["RS256", "RS256"] }, /algorithms must/],
    [{ ...configuration, algorithms: ["HS256"] }, /algorithms must/],
    [{ ...configuration, scopes: "read" }, /scopes must/],
    [{ ...configuration, scopes: ["read", "read"] }, /scopes must/],
    [{ ...configuration, scopes: ["bad scope"] }, /scopes must/],
    [{ ...configuration, scopes: Array.from({ length: 65 }, (_, index) => `scope${index}`) }, /scopes must/],
    [{ ...configuration, scopeGrants: [] }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: null }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: { "bad scope": "read" } }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: { read: "write" } }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: { "custom.read": "admin" } }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: Object.fromEntries(Array.from({ length: 65 }, (_, index) => [`scope${index}`, "read"])) }, /scopeGrants must/],
    [{ ...configuration, scopeGrants: { "custom.Read": "read" } }, /explicitly mapped/],
  ];
  for (const [value, error] of cases) assert.throws(() => validateMcpOAuthConfiguration(value), error);
  for (const tokenAudience of ["api://synthetic/resource", "urn:travel:api", "https://keys.test/resource"])
    assert.equal(validateMcpOAuthConfiguration({ ...configuration, tokenAudience }).tokenAudience, tokenAudience);
  assert.equal(validateMcpOAuthConfiguration({ ...configuration, scopes: undefined, scopeGrants: undefined }).issuer, issuer);
});

test("standard discovery falls back on non-404, network and malformed failures but explicit discovery fails fast", async () => {
  const valid = { issuer, jwks_uri: jwks };
  for (const first of [
    { status: 503 }, { status: 401 }, { networkError: true }, { raw: "{" }, { body: null },
    { body: { ...valid, issuer: "https://other.test" } }, { body: { ...valid, jwks_uri: "http://keys.test" } },
    { body: { ...valid, jwks_uri: "https://other.test/keys" } }, { body: { ...valid, authorization_endpoint: "http://issuer.test/auth" } },
    { body: { ...valid, token_endpoint: "https://user@issuer.test/token" } },
  ]) {
    const mock = fixture({ [discovery]: first, [oidc]: { body: valid } });
    assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl })).jwksUri, jwks);
    assert.ok(mock.requests.some(([url]) => url === oidc));
  }
  for (const [overrides, error] of [
    [{ [discovery]: { status: 404 }, [oidc]: { status: 404 } }, /no configured or standard endpoint/],
    [{ [discovery]: { status: 503 }, [oidc]: { status: 404 } }, /expected HTTP 200, got 503/],
    [{ [oidc]: { raw: "{" } }, /expected JSON/],
    [{ [oidc]: { body: { ...valid, jwks_uri: "https://keys.test/?query" } } }, /jwks_uri must/],
    [{ [oidc]: { body: { ...valid, token_endpoint: "http://issuer.test/token" } } }, /token_endpoint must/],
  ]) {
    const mock = fixture(overrides);
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error);
  }
  const custom = "https://keys.test/approved-discovery";
  for (const [first, error] of [[{ status: 404 }, /explicit endpoint returned HTTP 404/], [{ status: 503 }, /got 503/],
    [{ raw: "{" }, /expected JSON/], [{ body: { ...valid, issuer: "https://other.test" } }, /issuer does not match/]]) {
    const mock = fixture({ [custom]: first });
    await assert.rejects(verifyMcpOAuth({ ...configuration, discoveryUrl: custom }, { fetchImpl: mock.fetchImpl }), error);
    assert.equal(mock.requests.some(([url]) => url === oidc || url === discovery), false);
  }
});

test("discovery allows endpoint queries but still rejects HTTP, credentials and fragments", async () => {
  const valid = { issuer, jwks_uri: jwks };
  const endpoints = {
    authorization_endpoint: "https://issuer.test/auth?tenant=synthetic&redirect=%2Fcallback%3Fx%3D1",
    token_endpoint: "https://issuer.test/token?tenant=synthetic&scope=read%20write",
  };
  for (const document of [valid, { ...valid, authorization_endpoint: endpoints.authorization_endpoint },
    { ...valid, token_endpoint: endpoints.token_endpoint }, { ...valid, ...endpoints }]) {
    const mock = fixture({ [oidc]: { body: document } });
    assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl })).jwksUri, jwks);
  }
  for (const key of Object.keys(endpoints)) {
    for (const value of ["http://issuer.test/path?tenant=synthetic", "https://user@issuer.test/path?tenant=synthetic",
      "https://user:pass@issuer.test/path?tenant=synthetic", "https://:pass@issuer.test/path?tenant=synthetic",
      "https://issuer.test/path#fragment", "https://issuer.test/path?tenant=synthetic#fragment",
      "https://issuer.test/path?tenant=synthetic#", "https://issuer.test/path?tenant=synthetic value", "not a URL"]) {
      const mock = fixture({ [oidc]: { body: { ...valid, [key]: value } } });
      await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }),
        new RegExp(`Issuer discovery: ${key} must be HTTPS without credentials or fragment`));
      assert.equal(mock.requests.some(([url]) => url === jwks), false);
    }
  }
  for (const value of ["https://keys.test/jwks?tenant=synthetic", "https://keys.test/jwks#fragment"]) {
    const mock = fixture({ [oidc]: { body: { issuer, jwks_uri: value } } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), /jwks_uri must/);
  }
});

test("issuer documents reject duplicate properties and enforce the API byte and depth limits", async () => {
  const valid = JSON.stringify({ issuer, jwks_uri: jwks });
  const key = JSON.stringify(publicKey);
  const keyDuplicate = `{"keys":[${key.replace('"kid":"synthetic"', '"kid":"synthetic","k\\u0069d":"other"')}]}`;
  const rootDuplicate = `{"keys":[${key}],"keys":[${key}]}`;
  for (const [target, raw, message] of [
    [oidc, valid.replace('"issuer":', '"issuer":"https://other.test","issuer":'), /duplicate JSON properties/],
    [jwks, rootDuplicate, /duplicate JSON properties/],
    [jwks, `{"keys":[],"x":${"[".repeat(17)}0${"]".repeat(17)}}`, /maximum depth/],
  ]) {
    const mock = fixture({ [target]: { raw } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), message);
  }
  const jwksBody = JSON.stringify({ keys: [publicKey] });
  const bom = fixture({ [jwks]: { raw: Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from(jwksBody)]) } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: bom.fetchImpl }), /UTF-8 BOM/);
  const badKey = keyDuplicate.slice(9, -2);
  const withBadKey = fixture({ [jwks]: { raw: `{"keys":[null,${badKey},${key}]}` } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: withBadKey.fetchImpl })).jwksUri, jwks);
  const onlyBadKey = fixture({ [jwks]: { raw: keyDuplicate } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: onlyBadKey.fetchImpl }), /unique key ID/);
  const nested = fixture({ [jwks]: { raw: `{"keys":[${key.replace(/}$/, ',"nested":{"a":1,"a":2}}')}]}` } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: nested.fetchImpl })).jwksUri, jwks);
  const exact = jwksBody + " ".repeat(262144 - Buffer.byteLength(jwksBody));
  const within = fixture({ [jwks]: { raw: exact } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: within.fetchImpl })).jwksUri, jwks);
  const announced = fixture({ [jwks]: { raw: jwksBody, headers: { "content-length": "262145" } } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: announced.fetchImpl }), /document exceeds 262144 bytes/);
  const oversized = fixture({ [jwks]: { raw: exact + " " } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: oversized.fetchImpl }), /document exceeds 262144 bytes/);
  const streamed = fixture({ [jwks]: { stream: new ReadableStream({ start(controller) {
    controller.enqueue(new TextEncoder().encode(jwksBody)); controller.enqueue(new Uint8Array(262145 - Buffer.byteLength(jwksBody))); controller.close();
  } }) } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: streamed.fetchImpl }), /document exceeds 262144 bytes/);
  const explicit = "https://keys.test/custom";
  const custom = fixture({ [explicit]: { raw: valid.replace('"issuer":', '"issuer":"https://other.test","issuer":') } });
  await assert.rejects(verifyMcpOAuth({ ...configuration, discoveryUrl: explicit }, { fetchImpl: custom.fetchImpl }), /duplicate JSON properties/);
  assert.equal(custom.requests.some(([url]) => url === oidc), false);
});

test("verifier defaults to RS256 and accounts for unique expanded RSA and EC algorithm pairs", async () => {
  const rsa = { ...publicKey, alg: undefined };
  const ec = { ...ecPublic, kid: "ec" };
  const invalidEc = { ...ec, x: Buffer.alloc(32, 1).toString("base64url"), y: Buffer.alloc(32, 2).toString("base64url") };
  const cases = [
    [[rsa, publicKey], undefined, false],
    [[rsa, { ...publicKey, kid: "another" }], undefined, true],
    [[publicKey, publicKey], undefined, false],
    [[publicKey, publicKey, { ...publicKey, kid: "another" }], undefined, true],
    [[rsa, { ...publicKey, alg: "PS256" }], undefined, true],
    [[rsa, { ...publicKey, alg: "PS256" }], ["RS256", "PS256"], true],
    [[rsa, publicKey], ["RS256", "PS256"], true],
    [[rsa, publicKey, { ...publicKey, alg: "PS256" }], ["RS256", "PS256"], false],
    [[{ ...publicKey, alg: "PS256" }], undefined, false],
    [[{ ...publicKey, alg: "PS256" }], ["PS256"], true],
    [[ec], undefined, false],
    [[invalidEc], ["ES256"], false],
    [[ec, invalidEc], ["ES256"], false],
    [[invalidEc, ec], ["ES256"], false],
    [[ec, { ...invalidEc, kid: "other" }], ["ES256"], true],
    [[ec, { ...ec, alg: "ES256" }], ["ES256"], false],
    [[ec, { ...ec, kid: "another" }], ["ES256"], true],
    [[{ ...publicKey, kid: "same" }, { ...ec, kid: "same" }], ["RS256", "ES256"], true],
    [[{ ...publicKey, kid: "same" }, { ...publicKey, kid: "same" }, { ...ec, kid: "same" }], ["RS256", "ES256"], true],
    [[{ ...publicKey, kid: "same" }, { ...publicKey, kid: "same" }, { ...ec, kid: "same" }], ["RS256"], false],
  ];
  for (const [keys, algorithms, passes] of cases) {
    const mock = fixture({ [jwks]: { body: { keys } } });
    const value = verifyMcpOAuth({ ...configuration, algorithms }, { fetchImpl: mock.fetchImpl });
    if (passes) assert.equal((await value).jwksUri, jwks);
    else await assert.rejects(value, /unique key ID and algorithm pair/);
  }
});

test("public request and response failures are explicit and never leak the response or credentials", async () => {
  const resourceUrl = `${audience}/.well-known/oauth-protected-resource`;
  const canonical = `${origin}/.well-known/oauth-protected-resource/api/mcp`;
  const managed = `${origin}/api/.well-known/oauth-protected-resource/api/mcp`;
  for (const [overrides, error] of [
    [{ [audience]: { networkError: true } }, /Anonymous MCP: request failed/],
    [{ [audience]: { status: 200 } }, /expected HTTP 401, got 200/],
    [{ [audience]: { status: 401, headers: { "www-authenticate": "Basic ignored" } } }, /advertise resource_metadata/],
    [{ [audience]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="https://other.test/metadata"` } } }, /resource_metadata does not match/],
    [{ [resourceUrl]: { networkError: true } }, /Advertised resource metadata: request failed/],
    [{ [resourceUrl]: { status: 404 } }, /expected HTTP 200, got 404/],
    [{ [resourceUrl]: { raw: "{" } }, /expected JSON/],
    [{ [resourceUrl]: { body: [] } }, /expected a JSON object/],
    [{ [resourceUrl]: { body: { ...resource, authorization_servers: [issuer, issuer] } } }, /authorization_servers must/],
    [{ [resourceUrl]: { body: { ...resource, authorization_servers: [issuer, "http://other.test"] } } }, /authorization_servers must/],
    [{ [resourceUrl]: { body: { ...resource, bearer_methods_supported: [] } } }, /bearer_methods_supported/],
    [{ [resourceUrl]: { body: { ...resource, scopes_supported: ["travel:read", "travel:read"] } } }, /scopes_supported/],
    [{ [canonical]: { status: 500 } }, /expected HTTP 200 or managed 302, got 500/],
    [{ [canonical]: { status: 302 } }, /managed Functions route/],
    [{ [managed]: { status: 503 } }, /Managed resource metadata: expected HTTP 200, got 503/],
    [{ [managed]: { raw: "{" } }, /Managed resource metadata: expected JSON/],
    [{ [jwks]: { networkError: true } }, /Issuer JWKS: request failed/],
    [{ [jwks]: { status: 403 } }, /Issuer JWKS: expected HTTP 200, got 403/],
    [{ [jwks]: { raw: "{" } }, /Issuer JWKS: expected JSON/],
    [{ [jwks]: { body: { keys: Array.from({ length: 101 }, () => publicKey) } } }, /unique key ID and algorithm pair/],
    [{ [jwks]: { body: null } }, /unique key ID and algorithm pair/],
  ]) {
    const mock = fixture(overrides);
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error);
  }
  for (const scopes_supported of ["not-array", ["unexpected"]]) {
    const mock = fixture({ [resourceUrl]: { body: { ...resource, scopes_supported } } });
    await assert.rejects(verifyMcpOAuth({ ...configuration, scopes: undefined }, { fetchImpl: mock.fetchImpl }), /scopes were not configured/);
  }
  const empty = fixture({ [resourceUrl]: { body: { ...resource, scopes_supported: [] } },
    [canonical]: { status: 302, headers: { location: "/api/.well-known/oauth-protected-resource/api/mcp" } },
    [managed]: { body: { ...resource, scopes_supported: [] } } });
  await verifyMcpOAuth({ ...configuration, scopes: undefined }, { fetchImpl: empty.fetchImpl });
});

test("JWKS validates key type, metadata and encoded key material before matching algorithms", async () => {
  const ec = { ...ecPublic, kid: "ec" };
  const invalid = [null, [], {}, { ...publicKey, kid: 1 }, { ...publicKey, kid: "" }, { ...publicKey, kid: "x".repeat(257) },
    { ...publicKey, kid: "bad\nkey" }, { ...publicKey, use: "enc" }, { ...publicKey, key_ops: "verify" },
    { ...publicKey, key_ops: ["sign"] }, { ...publicKey, kty: "oct" }, { ...publicKey, n: "YWJj" },
    { ...publicKey, n: "!" }, { ...publicKey, n: "AB" }, { ...publicKey, e: "AQA" },
    { ...publicKey, e: "AQAA" }, { ...publicKey, alg: "HS256" },
    { ...ec, crv: "P-384" }, { ...ec, x: "AA" }, { ...ec, y: "!" }, { ...ec, alg: "RS256" }];
  for (const key of invalid) {
    const mock = fixture({ [jwks]: { body: { keys: [key] } } });
    await assert.rejects(verifyMcpOAuth({ ...configuration, algorithms: ["RS256", "ES256", "PS256"] }, { fetchImpl: mock.fetchImpl }), /unique key ID and algorithm pair/);
  }
  const valid = fixture({ [jwks]: { body: { keys: [{ ...publicKey, key_ops: ["verify"], use: undefined, alg: undefined }, { ...ec, use: undefined, alg: undefined }] } } });
  await verifyMcpOAuth({ ...configuration, algorithms: ["RS256", "ES256"] }, { fetchImpl: valid.fetchImpl });
});

test("CLI handles help, overrides, success output and failures without exposing credentials", async () => {
  const output = [];
  const log = line => output.push(line);
  const mock = fixture();
  await runMcpOAuthCli(["--help"], { log });
  assert.match(output[0], /verify-mcp-oauth\.mjs/);
  for (const args of [["--origin"], ["--audience", "--origin"], ["--unknown"], ["file.json", "another.json"]])
    await assert.rejects(runMcpOAuthCli(args, { log }), args[0] === "--unknown" || args[1] === "another.json" ? /Unknown argument/ : /requires a value/);
  const read = async () => JSON.stringify(configuration);
  await runMcpOAuthCli(["fixture.json", "--origin", origin, "--audience", audience], { fetchImpl: mock.fetchImpl, read, log });
  assert.deepEqual(JSON.parse(output[1]), { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience,
    tokenClaimVerified: false, chatgptConnectionVerified: false });
  const custom = "https://keys.test/custom";
  const explicit = fixture({ [custom]: { body: { issuer, jwks_uri: jwks } } });
  await runMcpOAuthCli(["--discovery-url", custom], { fetchImpl: explicit.fetchImpl, read, log });
  assert.equal(explicit.requests.some(([url]) => url === custom), true);
  await assert.rejects(runMcpOAuthCli([], { read: async () => "{", log }), SyntaxError);
  await assert.rejects(runMcpOAuthCli([], { read: async () => JSON.stringify({ ...configuration, issuer: "http://issuer.test" }), fetchImpl: mock.fetchImpl, log }), /issuer must/);
  const help = spawnSync(process.execPath, [verifier, "--help"], { encoding: "utf8" });
  assert.ifError(help.error);
  assert.equal(help.status, 0, help.stderr);
  assert.match(help.stdout, /--discovery-url/);
  const invalid = spawnSync(process.execPath, [verifier, "--unknown"], { encoding: "utf8" });
  assert.ifError(invalid.error);
  assert.equal(invalid.status, 1);
  assert.match(invalid.stderr, /Unknown argument/);
});

test("public verification supports direct canonical metadata and an origin-level approved audience", async () => {
  const canonical = `${origin}/.well-known/oauth-protected-resource/api/mcp`;
  const direct = fixture({ [canonical]: { body: resource } });
  await verifyMcpOAuth(configuration, { fetchImpl: direct.fetchImpl });
  assert.equal(direct.requests.some(([url]) => url === `${origin}/api/.well-known/oauth-protected-resource/api/mcp`), false);
  const root = fixture({
    [audience]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="${audience}/.well-known/oauth-protected-resource"` } },
    [`${audience}/.well-known/oauth-protected-resource`]: { body: { ...resource, resource: origin } },
    [`${origin}/.well-known/oauth-protected-resource`]: { body: { ...resource, resource: origin } },
  });
  assert.equal((await verifyMcpOAuth({ ...configuration, audience: origin }, { fetchImpl: root.fetchImpl })).resource, origin);
  const directResource = `${origin}/mcp`;
  const directMetadata = `${origin}/.well-known/oauth-protected-resource/mcp`;
  const local = fixture({
    [directResource]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="${directMetadata}"` } },
    [directMetadata]: { body: { ...resource, resource: directResource } },
  });
  assert.equal((await verifyMcpOAuth({ ...configuration, audience: directResource }, { fetchImpl: local.fetchImpl })).resource, directResource);
  assert.equal(local.requests.filter(([url]) => url === directMetadata).length, 2);
});
