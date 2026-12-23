import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { validateMcpOAuthConfiguration, verifyMcpOAuth } from "../../azure/verify-mcp-oauth.mjs";
import { readFile } from "node:fs/promises";

const script = fileURLToPath(new URL("../../azure/configure-mcp-oauth.ps1", import.meta.url));
const manifest = fileURLToPath(new URL("../../azure/mcp-oauth.json", import.meta.url));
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

function invoke(args = "", current = {}, supplied = true) {
  const mock = `
$global:LASTEXITCODE = 0
$global:calls = @()
$global:deleted = @()
$global:written = @()
function az {
  $global:calls += $args[2]
  if ($args -contains 'list') { return ${quote(JSON.stringify({ properties: current }))} }
  if ($args -contains 'delete') { $global:deleted = @($args | Where-Object { $_ -like 'Travel__*' }) }
  if ($args -contains 'set') { $global:written = @($args | Where-Object { $_ -like 'Travel__*' }) }
}
& ${quote(script)} ${supplied ? `-PublicOrigin 'https://travel.test' -Audience 'https://travel.test/api/mcp' -Issuer 'https://issuer.test/tenant' -JwksUri 'https://keys.test/' -TokenAudience '49b3e142-2061-4918-8928-4ca4d638957e' -Scopes @('api://49b3e142-2061-4918-8928-4ca4d638957e/read') -ScopeGrants @{'api://49b3e142-2061-4918-8928-4ca4d638957e/read'='read'}` : ""} ${args}
@{calls=$global:calls;deleted=$global:deleted;written=$global:written} | ConvertTo-Json -Depth 4 -Compress
`;
  return spawnSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8" });
}

function run(args = "", current = {}, supplied = true) {
  const result = invoke(args, current, supplied);
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return JSON.parse(result.stdout.trim().split("\n").at(-1));
}

test("Azure MCP configuration preserves unrelated secrets and replaces only stale indexed settings", () => {
  const result = run("", { Travel__BootstrapSecret: "keep-secret", Travel__McpOAuthScopes__9: "stale", Unrelated: "keep" });
  assert.deepEqual(result.deleted, ["Travel__McpOAuthScopes__9"]);
  assert.ok(result.written.includes("Travel__McpPublicOrigin=https://travel.test"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__TokenAudience=49b3e142-2061-4918-8928-4ca4d638957e"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Scope=api://49b3e142-2061-4918-8928-4ca4d638957e/read"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Grant=read"));
  assert.equal(result.written.some(value => value.includes("BootstrapSecret")), false);
});

test("Azure MCP configuration clears omitted optional values and stale indexes without touching unrelated issuer settings", () => {
  const result = run("-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant", {
    Travel__McpOAuthIssuers__0__JwksUri: "https://old.test/keys",
    Travel__McpOAuthIssuers__0__TokenAudience: "old",
    Travel__McpOAuthIssuers__0__Algorithms__8: "ES256",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope: "stale",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant: "read",
    Travel__McpOAuthIssuers__1__JwksUri: "https://other.test/keys",
    Travel__McpOAuthIssuers__0__ScopeMappings__other: "unrelated",
    Travel__BootstrapSecret: "keep-secret",
  }, false);
  assert.deepEqual(new Set(result.deleted), new Set(["Travel__McpOAuthIssuers__0__JwksUri", "Travel__McpOAuthIssuers__0__TokenAudience",
    "Travel__McpOAuthIssuers__0__Algorithms__8", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant"]));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__Algorithms__0=RS256"));
  assert.equal(result.written.some(value => value.includes("JwksUri") || value.includes("TokenAudience")), false);
  assert.deepEqual(result.calls, ["list", "delete", "set"]);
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
  assert.deepEqual(settings.calls, ["list", "set"]);
  const dryRun = invoke(`-ConfigurationFile ${quote(manifest)} -WhatIf`, {}, false);
  assert.ifError(dryRun.error);
  assert.equal(dryRun.status, 0, dryRun.stdout + dryRun.stderr);
  assert.match(dryRun.stdout, /Azure was not contacted/);
  assert.deepEqual(JSON.parse(dryRun.stdout.trim().split("\n").at(-1)).calls, []);
  const mixed = invoke(`-ConfigurationFile ${quote(manifest)} -Issuer 'https://override.test'`, {}, false);
  assert.equal(mixed.status, 1);
  assert.match(mixed.stderr, /Do not combine ConfigurationFile/);
  assert.equal(mixed.stdout.trim(), "");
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
    ["-PublicOrigin https://travel.test/ -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant", /exact canonical origin/],
  ]) {
    const invalid = invoke(args, {}, false);
    assert.equal(invalid.status, 1, args);
    assert.match(invalid.stderr, error);
    assert.equal(invalid.stdout.trim(), "");
  }
});

const publicKey = { kty: "RSA", kid: "synthetic", alg: "RS256", use: "sig", n: Buffer.alloc(256, 1).toString("base64url"), e: "AQAB" };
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
});
