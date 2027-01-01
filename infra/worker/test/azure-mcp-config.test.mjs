import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { requireMcpOAuthRuntime, runMcpOAuthCli, validateMcpOAuthConfiguration, verifyMcpOAuth, verifyMcpOAuthIssuer } from "../../azure/verify-mcp-oauth.mjs";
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

function invoke(args = "", current = {}, supplied = true, input, response) {
  const listResponse = typeof response === "string" ? response : JSON.stringify(response === undefined ? { properties: current } : response);
  const mock = `
$global:LASTEXITCODE = 0
$global:calls = @()
$global:deleted = @()
$global:written = @()
$global:preserved = @()
$global:secretPreserved = $false
$global:putUrl = $null
$global:authorized = $false
$global:contentType = $null
$global:rawPayload = $null
$initial = ConvertFrom-Json -AsHashtable -InputObject ${quote(JSON.stringify({ properties: current }))}
function az {
  if ($args[0] -eq 'staticwebapp' -and $args[1] -eq 'show') {
    $global:calls += 'show'
    return '/subscriptions/synthetic/resourceGroups/rg-travel/providers/Microsoft.Web/staticSites/travel-web'
  }
  if ($args[0] -eq 'cloud' -and $args[1] -eq 'show') { $global:calls += 'cloud'; return 'https://management.test/' }
  if ($args[0] -eq 'account' -and $args[1] -eq 'get-access-token') { $global:calls += 'token'; return 'synthetic-test-token' }
  throw 'Unexpected Azure CLI invocation.'
}
function Invoke-WebRequest {
  [CmdletBinding()]
  param([string]$Method, [string]$Uri, [hashtable]$Headers)
  $global:calls += 'list'
  return [pscustomobject]@{ Content=${quote(listResponse)}; Headers=@{ ETag='synthetic-etag' } }
}
function Invoke-RestMethod {
  [CmdletBinding()]
  param([string]$Method, [string]$Uri, [hashtable]$Headers, [string]$ContentType, [string]$Body)
  $global:calls += $Method.ToLowerInvariant()
  $global:putUrl = $Uri
  $global:authorized = $Headers.Authorization -ceq 'Bearer synthetic-test-token'
  if ($Headers['If-Match'] -cne 'synthetic-etag') { throw 'Missing exact ETag.' }
  $global:contentType = $ContentType
  $payload = ConvertFrom-Json -AsHashtable -InputObject $Body
  $global:rawPayload = $Body
  $global:deleted = @($initial.properties.psbase.Keys | Where-Object { $_ -notin $payload.properties.psbase.Keys })
  $global:written = @($payload.properties.psbase.Keys | Where-Object { $_ -like 'Travel__Mcp*' } | ForEach-Object { "$_=$($payload.properties[$_])" })
  $global:preserved = @($payload.properties.psbase.Keys | Where-Object { $_ -notlike 'Travel__Mcp*' })
  $global:secretPreserved = $payload.properties['Travel__BootstrapSecret'] -ceq 'keep-secret'
}
try {
& ${quote(script)} ${supplied ? `-PublicOrigin 'https://travel.test' -Audience 'https://travel.test/api/mcp' -Issuer 'https://issuer.test/tenant' -JwksUri 'https://keys.test/' -TokenAudience '49b3e142-2061-4918-8928-4ca4d638957e' -Scopes @('api://49b3e142-2061-4918-8928-4ca4d638957e/read') -ScopeGrants @{'api://49b3e142-2061-4918-8928-4ca4d638957e/read'='read'}` : ""} ${args}
} catch {
  if ($${response !== undefined}) { @{calls=$global:calls} | ConvertTo-Json -Compress }
  # Report the actual exception without PowerShell's potentially truncated, colored source snippets.
  [Console]::Error.WriteLine($_.Exception.Message)
  exit 1
}
@{calls=$global:calls;deleted=$global:deleted;written=$global:written;preserved=$global:preserved;secretPreserved=$global:secretPreserved;putUrl=$global:putUrl;authorized=$global:authorized;contentType=$global:contentType;rawPayload=$global:rawPayload} | ConvertTo-Json -Depth 4 -Compress
`;
  return spawnSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8", input });
}

function run(args = "", current = {}, supplied = true, response) {
  const result = invoke(args, current, supplied, undefined, response);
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
  assert.deepEqual(new Set(result.preserved), new Set(["Travel__BootstrapSecret", "Unrelated"]));
  assert.equal(result.secretPreserved, true);
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "put"]);
  assert.equal(result.putUrl, "https://management.test/subscriptions/synthetic/resourceGroups/rg-travel/providers/Microsoft.Web/staticSites/travel-web/config/appsettings?api-version=2024-11-01");
  assert.equal(result.authorized, true);
  assert.equal(result.contentType, "application/json");
});

test("Azure MCP rejects a non-object properties wrapper without a PUT", () => {
  const current = { Travel__BootstrapSecret: "keep-secret", Unrelated: "keep" };
  for (const response of [
    { properties: "unexpected" },
    { properties: "unexpected", Unrelated: "keep" },
    { properties: null },
    { properties: [] },
    { properties: false },
    '{"properties":{"Unrelated":"keep"},"properties":"unexpected"}',
  ]) {
    const result = invoke("", current, true, undefined, response);
    assert.ifError(result.error);
    assert.equal(result.status, 1, result.stdout + result.stderr);
    assert.match(result.stderr, /Azure app settings could not be read/);
    const calls = JSON.parse(result.stdout.trim()).calls;
    assert.deepEqual(calls, ["show", "cloud", "token", "list"]);
  }
});

test("Azure MCP accepts raw flat maps and only unwraps exact lowercase properties", () => {
  const current = { Travel__BootstrapSecret: "keep-secret", Unrelated: "keep", Properties: "upper", PROPERTIES: "all-upper", API_KEY: "upper-key", api_key: "lower-key" };
  for (const name of ["Properties", "PROPERTIES"]) {
    const flat = { Travel__BootstrapSecret: "keep-secret", Unrelated: "keep", [name]: current[name], API_KEY: "upper-key", api_key: "lower-key" };
    const raw = run("", current, true, flat);
    const properties = JSON.parse(raw.rawPayload).properties;
    assert.deepEqual(Object.fromEntries(Object.entries(properties).filter(([key]) => Object.hasOwn(flat, key))), flat);
    assert.equal(raw.secretPreserved, true);
    assert.deepEqual(raw.calls, ["show", "cloud", "token", "list", "put"]);
  }

  const wrapped = run("", current, true, { properties: { ...current, properties: "inner" }, ignored: "metadata" });
  const properties = JSON.parse(wrapped.rawPayload).properties;
  assert.deepEqual(Object.fromEntries(Object.entries(properties).filter(([key]) => Object.hasOwn(current, key) || key === "properties")), { ...current, properties: "inner" });
  assert.equal(Object.hasOwn(properties, "ignored"), false);
});

test("Azure MCP preserves ordinal setting names and dictionary property names in full replacement", () => {
  const unrelated = {
    API_KEY: "upper-secret", api_key: "lower-secret", Keys: "keep", Count: "count-secret",
    Values: "values-secret", Item: "item-secret", psbase: "base-secret", ContainsKey: "contains-secret",
    Travel__BootstrapSecret: "keep-secret",
  };
  const result = run("", {
    ...unrelated,
    Travel__McpOAuthScopes__0: "old-canonical",
    travel__mcpoauthscopes__0: "old-lower",
    Travel__McpOAuthIssuers__0__ScopeGrants__legacy: "read",
  });
  const properties = JSON.parse(result.rawPayload).properties;
  assert.deepEqual(Object.fromEntries(Object.entries(properties).filter(([key]) => Object.hasOwn(unrelated, key))), unrelated);
  assert.deepEqual(new Set(result.preserved), new Set(Object.keys(unrelated)));
  assert.equal(result.secretPreserved, true);
  assert.deepEqual(Object.keys(properties).filter(key => key.toLowerCase() === "travel__mcpoauthscopes__0"), ["Travel__McpOAuthScopes__0"]);
  assert.equal(properties.Travel__McpOAuthScopes__0, "api://49b3e142-2061-4918-8928-4ca4d638957e/read");
  assert.equal(Object.hasOwn(properties, "Travel__McpOAuthIssuers__0__ScopeGrants__legacy"), false);
});

test("Azure MCP configuration clears omitted optional values and stale indexes without touching unrelated issuer settings", () => {
  const result = run("-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant", {
    travel__mcpoauthissuers__0__jwksuri: "https://old.test/keys",
    tRaVeL__McPoAuThIsSuErS__0__ToKeNaUdIeNcE: "old",
    Travel__McpOAuthIssuers__0__Algorithms__8: "ES256",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope: "stale",
    Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant: "read",
    Travel__McpOAuthIssuers__0__ScopeMappings__other: "stale",
    travel__mcpoauthissuers__0__scopemappings__nonNumeric__Grant: "write",
    travel__mcpoauthissuers__0__scopegrants__legacy: "read",
    Travel__McpOAuthIssuers__0__ScopeGrants__another: "write",
    Travel__McpOAuthIssuers__0__ScopeGrants__nested__Grant: "read",
    travel__mcpoauthscopes__nonNumeric: "stale",
    travel__mcpoauthissuers__0__algorithms__other: "ES256",
    Travel__McpOAuthIssuers__1__JwksUri: "https://other.test/keys",
    Travel__McpOAuthIssuers__1__ScopeMappings__other: "unrelated",
    Travel__McpOAuthIssuers__1__ScopeGrants__legacy: "read",
    Travel__BootstrapSecret: "keep-secret",
  }, false);
  assert.deepEqual(new Set(result.deleted), new Set(["travel__mcpoauthissuers__0__jwksuri", "tRaVeL__McPoAuThIsSuErS__0__ToKeNaUdIeNcE",
    "Travel__McpOAuthIssuers__0__Algorithms__8", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Scope", "Travel__McpOAuthIssuers__0__ScopeMappings__8__Grant",
    "Travel__McpOAuthIssuers__0__ScopeMappings__other", "travel__mcpoauthissuers__0__scopemappings__nonNumeric__Grant",
    "travel__mcpoauthissuers__0__scopegrants__legacy", "Travel__McpOAuthIssuers__0__ScopeGrants__another",
    "Travel__McpOAuthIssuers__0__ScopeGrants__nested__Grant", "travel__mcpoauthscopes__nonNumeric", "travel__mcpoauthissuers__0__algorithms__other"]));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__Algorithms__0=RS256"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__1__JwksUri=https://other.test/keys"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__1__ScopeMappings__other=unrelated"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__1__ScopeGrants__legacy=read"));
  assert.equal(result.written.some(value => value.toLowerCase().includes("jwksuri") && value.includes("__0__")), false);
  assert.equal(result.written.some(value => value.toLowerCase().includes("tokenaudience") && value.includes("__0__")), false);
  assert.equal(result.secretPreserved, true);
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "put"]);
});

test("Azure MCP replaces case-insensitive managed names without changing scope case or duplicate entries", () => {
  const result = run("", {
    travel__mcpoauthissuers__0__jwksuri: "https://old.test/keys",
    travel__mcpoauthissuers__0__tokenaudience: "old",
    travel__mcpoauthscopes__0: "old",
    travel__mcpoauthissuers__0__scopemappings__0__scope: "old",
    travel__mcpoauthissuers__0__scopemappings__0__grant: "write",
    travel__mcpoauthissuers__0__scopegrants__legacy: "read",
  });
  assert.deepEqual(result.deleted, ["travel__mcpoauthissuers__0__scopegrants__legacy"]);
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__JwksUri=https://keys.test/"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__TokenAudience=49b3e142-2061-4918-8928-4ca4d638957e"));
  assert.ok(result.written.includes("Travel__McpOAuthScopes__0=api://49b3e142-2061-4918-8928-4ca4d638957e/read"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Scope=api://49b3e142-2061-4918-8928-4ca4d638957e/read"));
  assert.ok(result.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Grant=read"));
  assert.equal(result.written.some(value => value.startsWith("travel__")), false);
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
  assert.equal(settings.written.some(value => value.split("=", 1)[0].toLowerCase().includes("discovery")), false);
  assert.deepEqual(settings.calls, ["show", "cloud", "token", "list", "put"]);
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
    [`${base} -TokenAudience "11111111-2222-4333-8444-555555555555\`n"`, /exact GUID/],
    [`${base} -TokenAudience "11111111-2222-4333-8444-555555555555\`r\`n"`, /exact GUID/],
    [`${base} -TokenAudience "urn:travel:api\`0"`, /exact GUID/],
    [`${base} -TokenAudience "urn:travel:api\`u{0085}"`, /exact GUID/],
    [`${base} -TokenAudience ''`, /nonempty string/],
    [`${base} -JwksUri ''`, /nonempty string/],
    [`${base} -DiscoveryUrl ''`, /nonempty string/],
    [`${base} -Scopes @('read','read')`, /distinct valid/],
    [`${base} -Scopes @("read\`n")`, /distinct valid/],
    [`${base} -Scopes @("read\`r\`n")`, /distinct valid/],
    [`${base} -ScopeGrants @{"custom\`n"='read'}`, /valid scope tokens/],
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
    assert.doesNotMatch(invalid.stderr, /\x1b/);
    assert.equal(invalid.stdout.trim(), "");
  }
  const matching = run(`${base} -Scopes @('custom.Read') -ScopeGrants @{'custom.Read'='read'}`, {}, false);
  assert.ok(matching.written.includes("Travel__McpOAuthScopes__0=custom.Read"));
  assert.ok(matching.written.includes("Travel__McpOAuthIssuers__0__ScopeMappings__0__Scope=custom.Read"));
});

test("Azure MCP confirms one replacement and declining skips mutation", () => {
  const base = "-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant";
  const current = { Travel__McpOAuthScopes__9: "old" };
  const declined = invoke(`${base} -Confirm`, current, false, "n\n");
  assert.ifError(declined.error);
  assert.equal(declined.status, 0, declined.stdout + declined.stderr);
  assert.deepEqual(JSON.parse(declined.stdout.trim().split("\n").at(-1)), { calls: [], deleted: [], written: [], preserved: [],
    secretPreserved: false, putUrl: null, authorized: false, contentType: null, rawPayload: null });
  assert.equal(declined.stdout.includes("Configured public"), false);
  const accepted = invoke(`${base} -Confirm`, current, false, "y\n");
  assert.ifError(accepted.error);
  assert.equal(accepted.status, 0, accepted.stdout + accepted.stderr);
  const result = JSON.parse(accepted.stdout.trim().split("\n").at(-1));
  assert.deepEqual(result.calls, ["show", "cloud", "token", "list", "put"]);
  assert.deepEqual(result.deleted, ["Travel__McpOAuthScopes__9"]);
});

test("Azure MCP preserves date-like unrelated strings exactly and reads only after confirmation", () => {
  const result = run("", { Unrelated: "2026-12-27T00:00:00.000Z", Another: "2026-12-27" });
  const properties = JSON.parse(result.rawPayload).properties;
  assert.equal(properties.Unrelated, "2026-12-27T00:00:00.000Z");
  assert.equal(properties.Another, "2026-12-27");
  const declined = invoke("-PublicOrigin https://travel.test -Audience https://travel.test/api/mcp -Issuer https://issuer.test/tenant -Confirm", {}, false, "n\n");
  assert.equal(declined.status, 0, declined.stderr);
  assert.deepEqual(JSON.parse(declined.stdout.trim().split("\n").at(-1)).calls, []);
});

test("shared Azure app-settings lock protects same-site writers and validates a remote lease URL", () => {
  const helper = fileURLToPath(new URL("../../azure/app-settings-lock.ps1", import.meta.url));
  const mock = `
$global:LASTEXITCODE=0
$global:calls=@()
function az {
  $global:calls += ($args -join ' ')
  if ($args -contains 'acquire') { $global:proposed = $args[[Array]::IndexOf($args, '--proposed-lease-id') + 1] }
}
. ${quote(helper)}
Invoke-TravelAppSettingsLock -ResourceGroup rg -SiteName site -Action { $global:calls += 'local' }
Invoke-TravelAppSettingsLock -ResourceGroup rg -SiteName site -LockUri 'https://synthetic.blob.core.windows.net/locks/nested%2Fsite' -Action { $global:calls += 'remote' }
@{calls=$global:calls;proposed=$global:proposed} | ConvertTo-Json -Compress
`;
  const result = spawnSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8" });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stderr);
  const { calls, proposed } = JSON.parse(result.stdout);
  assert.equal(calls[0], "local");
  assert.match(calls[1], /lease acquire --account-name synthetic --container-name locks --blob-name nested\/site --lease-duration -1 --proposed-lease-id [0-9a-f-]+ --auth-mode login --output none/);
  assert.equal(calls[2], "remote");
  assert.ok(calls[3].includes(`--lease-id ${proposed}`));
  assert.match(calls[3], /lease release --account-name synthetic --container-name locks --blob-name nested\/site.*--auth-mode login/);
  const invalid = spawnSync("pwsh", ["-NoProfile", "-Command", `. ${quote(helper)}; Invoke-TravelAppSettingsLock -ResourceGroup rg -SiteName site -LockUri 'https://untrusted.test/lock' -Action {}`], { encoding: "utf8" });
  assert.equal(invalid.status, 1);
  assert.match(invalid.stderr, /HTTPS Azure Blob URL/);
});

test("Azure MCP rejects malformed manifest fields without writing settings", t => {
  const dir = mkdtempSync(fileURLToPath(new URL("./.travel-mcp-config-", import.meta.url)));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const path = join(dir, "manifest.json");
  for (const [value, error] of [
    [[], /public OAuth settings object/], [{ ...configuration, secret: "never" }, /unsupported setting/],
    [{ ...configuration, publicOrigin: 1 }, /publicOrigin must be a string/],
    [{ ...configuration, jwksUri: "" }, /jwksUri must not be empty when present/],
    [{ ...configuration, jwksUri: null }, /jwksUri must be a string/],
    [{ ...configuration, jwksUri: 1 }, /jwksUri must be a string/],
    [{ ...configuration, tokenAudience: "" }, /tokenAudience must not be empty when present/],
    [{ ...configuration, tokenAudience: null }, /tokenAudience must be a string/],
    [{ ...configuration, tokenAudience: 1 }, /tokenAudience must be a string/],
    [{ ...configuration, discoveryUrl: "" }, /discoveryUrl must not be empty when present/],
    [{ ...configuration, discoveryUrl: null }, /discoveryUrl must be a string/],
    [{ ...configuration, discoveryUrl: 1 }, /discoveryUrl must be a string/],
    [{ ...configuration, scopes: "read" }, /scopes must be an array/],
    [{ ...configuration, scopes: [1] }, /scopes must contain strings/],
    [{ ...configuration, scopeGrants: [] }, /scopeGrants must be an object/],
    [{ ...configuration, algorithms: "RS256" }, /algorithms must be an array/],
    [{ ...configuration, algorithms: [1] }, /algorithms must contain strings/],
  ]) {
    writeFileSync(path, JSON.stringify(value));
    const result = invoke(`-ConfigurationFile ${quote(path)} -WhatIf`, {}, false);
    assert.ifError(result.error);
    assert.equal(result.status, 1);
    assert.match(result.stderr, error);
    assert.equal(result.stdout.trim(), "");
  }
  const { jwksUri, tokenAudience, discoveryUrl, ...required } = configuration;
  writeFileSync(path, JSON.stringify(required));
  const omitted = run(`-ConfigurationFile ${quote(path)}`, {
    travel__mcpoauthissuers__0__jwksuri: jwks,
    travel__mcpoauthissuers__0__tokenaudience: tokenAudience,
  }, false);
  assert.deepEqual(new Set(omitted.deleted), new Set(["travel__mcpoauthissuers__0__jwksuri", "travel__mcpoauthissuers__0__tokenaudience"]));
  assert.equal(discoveryUrl, undefined);
});

const publicKey = { kty: "RSA", kid: "synthetic", alg: "RS256", use: "sig", n: Buffer.alloc(256, 1).toString("base64url"), e: "AQAB" };
const resource = { resource: audience, authorization_servers: [issuer], bearer_methods_supported: ["header"], scopes_supported: configuration.scopes };
const rpcError = { jsonrpc: "2.0", id: 1, error: { code: -32001, message: "A valid session or MCP authorization is required." } };
const revision = "0123456789abcdef".repeat(4);

function fixture(overrides = {}) {
  const requests = [];
  const responses = {
    [audience]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="${audience}/.well-known/oauth-protected-resource"` }, body: rpcError },
    [`${origin}/api/live`]: { body: { status: "alive", buildId: revision } },
    [`${audience}/.well-known/oauth-protected-resource`]: { body: resource },
    [`${origin}/.well-known/oauth-protected-resource/api/mcp`]: { status: 302, headers: { location: "/api/.well-known/oauth-protected-resource/api/mcp" } },
    [`${origin}/api/.well-known/oauth-protected-resource/api/mcp`]: { body: resource },
    [discovery]: { status: 404 },
    [oidc]: { body: { issuer, jwks_uri: jwks, authorization_endpoint: "https://issuer.test/auth", token_endpoint: "https://issuer.test/token" } },
    [jwks]: { body: { keys: [publicKey] } },
  };
  for (const [url, value] of Object.entries(overrides)) responses[url] = url === audience ? { ...responses[url], ...value } : value;
  const fetchImpl = async (url, options) => {
    requests.push([url, options]);
    const result = responses[url];
    if (!result) throw new Error(`Unexpected mock URL ${url}`);
    if (result.networkError) throw new Error("Mock network failure");
    if (result.raw !== undefined) return new Response(result.raw, { status: result.status ?? 200, headers: result.headers });
    return new Response(result.body === undefined ? null : JSON.stringify(result.body), { status: result.status ?? 200, headers: result.headers });
  };
  return { requests, fetchImpl };
}

test("owner manifest and read-only public verification agree on exact issuer, JWKS, audience and scopes", async () => {
  const approved = JSON.parse(await readFile(manifest, "utf8"));
  const isPublicSetting = key => key === "tokenAudience" || !/secret|credential|token/i.test(key);
  assert.equal(approved.audience, "https://travel.jamula.net/api/mcp");
  assert.equal(approved.discoveryUrl, "https://traveljamula.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/v2.0/.well-known/openid-configuration");
  assert.equal(new URL(approved.discoveryUrl).origin, new URL(approved.jwksUri).origin);
  assert.equal(validateMcpOAuthConfiguration(approved), approved);
  assert.ok(Object.keys(approved).every(isPublicSetting));
  for (const key of ["secret", "clientSecret", "secretHint", "credential", "clientCredential", "credentialHint", "token", "accessToken", "tokenHint"])
    assert.equal(isPublicSetting(key), false, key);
  for (const key of ["publicOrigin", "audience", "issuer", "jwksUri", "discoveryUrl", "algorithms", "scopes", "scopeGrants", "tokenAudience"])
    assert.equal(isPublicSetting(key), true, key);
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
  assert.deepEqual(JSON.parse(requests[0][1].body), { jsonrpc: "2.0", id: 1, method: "initialize",
    params: { protocolVersion: "2025-11-25", capabilities: {}, clientInfo: { name: "travel-mcp-verifier", version: "1.0.0" } } });
  assert.ok(requests.slice(1).every(([, options]) => options.method === undefined));
});

test("an owner-pinned JWKS origin can publish exact issuer metadata at its separate discovery URL", async () => {
  const custom = "https://keys.test/approved-discovery";
  const mock = fixture({
    [discovery]: { body: { issuer, jwks_uri: issuerKey } },
    [custom]: { body: { issuer, jwks_uri: jwks } },
  });
  assert.equal((await verifyMcpOAuthIssuer({ ...configuration, discoveryUrl: custom }, { fetchImpl: mock.fetchImpl })).jwksUri, jwks);
  assert.deepEqual(mock.requests.map(([url]) => url), [custom, jwks]);
  const invalid = fixture({ [custom]: { status: 404 } });
  await assert.rejects(verifyMcpOAuthIssuer({ ...configuration, discoveryUrl: custom }, { fetchImpl: invalid.fetchImpl }), /explicit endpoint returned HTTP 404/);
  assert.deepEqual(invalid.requests.map(([url]) => url), [custom]);
});

test("issuer-only verification checks the exact discovery and keys without depending on Travel metadata", async () => {
  const mock = fixture({ [audience]: { status: 401, headers: { "www-authenticate": "Bearer" } } });
  const expected = { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience };
  assert.deepEqual(await verifyMcpOAuthIssuer(configuration, { fetchImpl: mock.fetchImpl }), expected);
  assert.deepEqual(mock.requests.map(([url]) => url), [discovery, oidc, jwks]);
  assert.ok(mock.requests.every(([, options]) => options.redirect === "manual" && options.headers.Authorization === undefined &&
    options.headers.Cookie === undefined && options.method === undefined));
  const defaultMock = fixture({ [audience]: { status: 401, headers: { "www-authenticate": "Bearer" } } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: defaultMock.fetchImpl }), /advertise resource_metadata \(observed bare Bearer\)/);
  assert.deepEqual(defaultMock.requests.map(([url]) => url), [audience]);
  for (const [overrides, error] of [
    [{ [oidc]: { body: { issuer: "https://other.test", jwks_uri: jwks } } }, /issuer does not match/],
    [{ [oidc]: { body: { issuer, jwks_uri: "https://other.test/keys" } } }, /jwks_uri does not match/],
    [{ [jwks]: { body: { keys: [] } } }, /usable approved signing key/],
  ]) {
    const failed = fixture(overrides);
    await assert.rejects(verifyMcpOAuthIssuer(configuration, { fetchImpl: failed.fetchImpl }), error);
    assert.equal(failed.requests.some(([url]) => new URL(url).origin === origin), false);
  }
  const invalid = fixture();
  await assert.rejects(verifyMcpOAuthIssuer({ ...configuration, issuer: "http://issuer.test" }, { fetchImpl: invalid.fetchImpl }), /issuer must/);
  assert.deepEqual(invalid.requests, []);
  const unconfigured = fixture();
  assert.equal((await verifyMcpOAuthIssuer({ ...configuration, tokenAudience: undefined }, { fetchImpl: unconfigured.fetchImpl })).tokenAudience, null);
  const cohostedIssuer = `${origin}/issuer`;
  const cohostedDiscovery = `${origin}/.well-known/openid-configuration`;
  const cohosted = fixture({ [cohostedDiscovery]: { body: { issuer: cohostedIssuer, jwks_uri: `${origin}/keys` } } });
  await assert.rejects(verifyMcpOAuthIssuer({ ...configuration, issuer: cohostedIssuer }, { fetchImpl: cohosted.fetchImpl }),
    /Issuer discovery: issuer-only verification must not request the Travel origin/);
  assert.deepEqual(cohosted.requests, []);
  const lookalike = "https://travel.test.evil";
  const lookalikeDiscovery = `${lookalike}/.well-known/openid-configuration`;
  const lookalikeKeys = `${lookalike}/keys`;
  const adjacent = fixture({ [lookalikeDiscovery]: { body: { issuer: `${lookalike}/tenant`, jwks_uri: lookalikeKeys } },
    [lookalikeKeys]: { body: { keys: [publicKey] } } });
  assert.equal((await verifyMcpOAuthIssuer({ ...configuration, issuer: `${lookalike}/tenant`, jwksUri: lookalikeKeys,
    discoveryUrl: lookalikeDiscovery }, { fetchImpl: adjacent.fetchImpl })).jwksUri, lookalikeKeys);
  assert.deepEqual(adjacent.requests.map(([url]) => url), [lookalikeDiscovery, lookalikeKeys]);
  const offOriginDiscovery = "https://issuer.test/approved-discovery";
  const travelKeys = `${origin}/keys`;
  const cohostedJwks = fixture({ [offOriginDiscovery]: { body: { issuer, jwks_uri: travelKeys } } });
  await assert.rejects(verifyMcpOAuthIssuer({ ...configuration, discoveryUrl: offOriginDiscovery, jwksUri: travelKeys },
    { fetchImpl: cohostedJwks.fetchImpl }), /Issuer JWKS: issuer-only verification must not request the Travel origin/);
  assert.deepEqual(cohostedJwks.requests.map(([url]) => url), [offOriginDiscovery]);
});

test("anonymous MCP must return the exact JSON-RPC denial without leaking malformed content", async () => {
  for (const [body, error] of [
    [null, /JSON-RPC 2.0 error -32001/], [[], /JSON-RPC 2.0 error -32001/],
    [{ ...rpcError, jsonrpc: "1.0" }, /JSON-RPC 2.0 error -32001/], [{ ...rpcError, id: "1" }, /JSON-RPC 2.0 error -32001/],
    [{ ...rpcError, id: 2 }, /JSON-RPC 2.0 error -32001/], [{ ...rpcError, error: { code: -32003, message: "private-sentinel" } }, /JSON-RPC 2.0 error -32001/],
    [{ ...rpcError, error: { code: -32001 } }, /JSON-RPC 2.0 error -32001/],
    [{ ...rpcError, error: { code: -32001, message: "" } }, /JSON-RPC 2.0 error -32001/],
    [{ ...rpcError, result: "private-sentinel" }, /JSON-RPC 2.0 error -32001/],
  ]) {
    const mock = fixture({ [audience]: { body } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error);
    assert.deepEqual(mock.requests.map(([url]) => url), [audience]);
  }
  for (const raw of [
    String.raw`{"jsonrpc":"2.0","id":1,"i\u0064":2,"error":{"code":-32001,"message":"private-sentinel"}}`,
    String.raw`{"jsonrpc":"2.0","id":1,"error":{"code":-32001,"c\u006fde":-32001,"message":"private-sentinel"}}`,
  ]) {
    const mock = fixture({ [audience]: { raw } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), /duplicate property names/);
  }
  for (const raw of ["private-sentinel", "<html>private-sentinel</html>", ""]) {
    const mock = fixture({ [audience]: { raw } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error => {
      assert.equal(error.message, "Anonymous MCP: expected JSON.");
      assert.equal(error.message.includes("private-sentinel"), false);
      return true;
    });
  }
});

test("optional release revision verifies public liveness before MCP and never implies connector access", async () => {
  const live = `${origin}/api/live`;
  const matching = fixture({ [live]: { body: { status: "alive", buildId: revision.toUpperCase() } } });
  assert.deepEqual(await verifyMcpOAuth(configuration, { fetchImpl: matching.fetchImpl, buildId: revision }),
    { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience, livenessBuildId: revision });
  assert.equal(matching.requests[0][0], live);
  assert.equal(matching.requests[0][1].method, undefined);
  assert.equal(matching.requests[0][1].headers.Authorization, undefined);
  assert.equal(matching.requests[1][0], audience);
  const without = fixture();
  assert.equal(Object.hasOwn(await verifyMcpOAuth(configuration, { fetchImpl: without.fetchImpl }), "livenessBuildId"), false);
  assert.equal(without.requests.some(([url]) => url === live), false);
  for (const bad of ["a".repeat(40), "g".repeat(64), "a".repeat(65), "", null, 42]) {
    const mock = fixture();
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl, buildId: bad }), /64-character hexadecimal/);
    assert.deepEqual(mock.requests, []);
  }
  for (const [value, error] of [
    [{ status: 503 }, /expected HTTP 200, got 503/], [{ status: 404 }, /expected HTTP 200, got 404/],
    [{ networkError: true }, /request failed/], [{ raw: "private-sentinel" }, /expected JSON/],
    [{ body: null }, /status must be alive/], [{ body: { status: "private-sentinel", buildId: revision } }, /status must be alive/],
    [{ body: { status: "alive", buildId: "private-sentinel" } }, /buildId does not match/],
    [{ body: { status: "alive", buildId: "f".repeat(64) } }, /buildId does not match/],
    [{ body: { status: "alive" } }, /buildId does not match/],
    [{ raw: String.raw`{"status":"alive","buildId":"${revision}","buildI\u0064":"${revision}"}` }, /duplicate property names/],
  ]) {
    const mock = fixture({ [live]: value });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl, buildId: revision }), error);
    assert.deepEqual(mock.requests.map(([url]) => url), [live]);
  }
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
    [{ ...configuration, issuer: "not a url" }, /issuer must/],
    [{ ...configuration, jwksUri: "http://keys.test/jwks" }, /jwksUri must/],
    [{ ...configuration, tokenAudience: "*" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "https://user@keys.test" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "plain" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "a".repeat(2049) }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "https://keys.test/#" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0000" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u001f" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u007f" }, /tokenAudience/],
    [{ ...configuration, tokenAudience: "urn:travel:api\u0085" }, /tokenAudience/],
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

test("verifier defaults to RS256 and accounts for unique expanded RSA and EC algorithm pairs", async () => {
  const rsa = { ...publicKey, alg: undefined };
  const ec = { kty: "EC", kid: "ec", crv: "P-256", x: "axfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpY", y: "T-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU" };
  const cases = [
    [[rsa, publicKey], undefined, false],
    [[publicKey, { ...publicKey, n: Buffer.concat([Buffer.from([0]), Buffer.alloc(255, 1)]).toString("base64url") }], undefined, false],
    [[publicKey, { ...publicKey, e: Buffer.from([0, 1, 1]).toString("base64url") }], undefined, false],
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
    [{ [audience]: { status: 401, headers: {} } }, /WWW-Authenticate header is missing; bearer challenge must advertise resource_metadata/],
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
  const ec = { kty: "EC", kid: "ec", crv: "P-256", x: "axfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpY", y: "T-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU" };
  const invalid = [null, [], {}, { ...publicKey, kid: 1 }, { ...publicKey, kid: "" }, { ...publicKey, kid: "x".repeat(257) },
    { ...publicKey, kid: "bad\nkey" }, { ...publicKey, use: "enc" }, { ...publicKey, key_ops: "verify" },
    { ...publicKey, key_ops: ["sign"] }, { ...publicKey, kty: "oct" }, { ...publicKey, n: "YWJj" },
    { ...publicKey, n: "!" }, { ...publicKey, n: "AB" }, { ...publicKey, e: "AQA" },
    { ...publicKey, e: "AQAA" }, { ...publicKey, alg: "HS256" },
    { ...publicKey, n: Buffer.alloc(256).toString("base64url") },
    { ...publicKey, n: Buffer.concat([Buffer.from([0]), Buffer.alloc(255, 1)]).toString("base64url") },
    { ...publicKey, e: Buffer.from([0, 1, 1]).toString("base64url") },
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
  assert.match(output[0], /--issuer-only/);
  assert.match(output[0], /--build-id/);
  for (const args of [["--origin"], ["--audience", "--origin"], ["--build-id"], ["--build-id", "--origin"], ["--unknown"], ["file.json", "another.json"], ["--issuer-only", "--issuer-only"]])
    await assert.rejects(runMcpOAuthCli(args, { log }), args[0] === "--unknown" || args[1] === "another.json" ? /Unknown argument/ :
      args[1] === "--issuer-only" ? /Duplicate --issuer-only/ : /requires a value/);
  const read = async () => JSON.stringify(configuration);
  await runMcpOAuthCli(["fixture.json", "--origin", origin, "--audience", audience], { fetchImpl: mock.fetchImpl, read, log });
  assert.deepEqual(JSON.parse(output[1]), { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience,
    resourceMetadataVerified: true, tokenClaimVerified: false, chatgptConnectionVerified: false });
  const issuerOnly = fixture({ [audience]: { status: 401, headers: { "www-authenticate": "Bearer" } } });
  const paths = [];
  await runMcpOAuthCli(["--issuer-only", "fixture.json"], { fetchImpl: issuerOnly.fetchImpl, read: async (file, encoding) => {
    paths.push([file, encoding]); return read();
  }, log });
  assert.deepEqual(paths, [[join(process.cwd(), "fixture.json"), "utf8"]]);
  assert.deepEqual(JSON.parse(output[2]), { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience,
    resourceMetadataVerified: false, tokenClaimVerified: false, chatgptConnectionVerified: false });
  assert.deepEqual(issuerOnly.requests.map(([url]) => url), [discovery, oidc, jwks]);
  const revised = fixture();
  await runMcpOAuthCli(["--build-id", revision.toUpperCase()], { fetchImpl: revised.fetchImpl, read, log });
  assert.deepEqual(JSON.parse(output[3]), { resource: audience, issuer, jwksUri: jwks, tokenAudience: configuration.tokenAudience,
    livenessBuildId: revision, resourceMetadataVerified: true, tokenClaimVerified: false, chatgptConnectionVerified: false });
  assert.equal(revised.requests[0][0], `${origin}/api/live`);
  await assert.rejects(runMcpOAuthCli(["--build-id", revision, "--build-id", revision], { read, log }), /only be supplied once/);
  await assert.rejects(runMcpOAuthCli(["--issuer-only", "--build-id", revision], { read, log }), /do not combine/);
  const custom = "https://keys.test/custom";
  const explicit = fixture({ [custom]: { body: { issuer, jwks_uri: jwks } } });
  await runMcpOAuthCli(["--discovery-url", custom, "--issuer-only"], { fetchImpl: explicit.fetchImpl, read, log });
  assert.equal(explicit.requests.some(([url]) => url === custom), true);
  assert.equal(explicit.requests.some(([url]) => url === audience), false);
  await assert.rejects(runMcpOAuthCli([], { read: async () => "{private-sentinel", log }), error => {
    assert.equal(error.message, "OAuth configuration file must contain valid JSON.");
    assert.equal(error.message.includes("private-sentinel"), false);
    return true;
  });
  await assert.rejects(runMcpOAuthCli([], { read: async () => JSON.stringify({ ...configuration, issuer: "http://issuer.test" }), fetchImpl: mock.fetchImpl, log }), /issuer must/);
  const help = spawnSync(process.execPath, [verifier, "--help"], { encoding: "utf8" });
  assert.ifError(help.error);
  assert.equal(help.status, 0, help.stderr);
  assert.match(help.stdout, /--discovery-url/);
  assert.match(help.stdout, /--issuer-only/);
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
    [directResource]: { status: 401, headers: { "www-authenticate": `Bearer resource_metadata="${directMetadata}"` }, body: rpcError },
    [directMetadata]: { body: { ...resource, resource: directResource } },
  });
  assert.equal((await verifyMcpOAuth({ ...configuration, audience: directResource }, { fetchImpl: local.fetchImpl })).resource, directResource);
  assert.equal(local.requests.filter(([url]) => url === directMetadata).length, 2);
});

test("importing the verifier never runs the CLI even when argv names the verifier", () => {
  const module = new URL("../../azure/verify-mcp-oauth.mjs", import.meta.url).href;
  for (const argument of ["--help", "--unknown"]) {
    const code = `process.argv[1] = ${JSON.stringify(verifier)}; process.argv[2] = ${JSON.stringify(argument)};
      await import(${JSON.stringify(module)}); process.stdout.write("imported");`;
    const child = spawnSync(process.execPath, ["--input-type=module", "-e", code], { encoding: "utf8" });
    assert.ifError(child.error);
    assert.equal(child.status, 0, child.stderr);
    assert.equal(child.stdout, "imported");
    assert.equal(child.stderr, "");
  }
});

test("verifier rejects runtimes without import.meta.main instead of silently skipping CLI execution", () => {
  for (const [version, main] of [["22.0.0", null], ["22.17.1", null], ["23.11.0", null],
    ["24.1.0", null], ["22.18.0", null], ["26.0.0", null]]) {
    assert.throws(() => requireMcpOAuthRuntime(version, main), /requires Node 22\.18\+.*24\.2\+/);
  }
  for (const [version, main] of [["22.18.0", false], ["22.18.1", true], ["24.2.0", false], ["24.3.0", true], ["26.0.0", true]])
    assert.doesNotThrow(() => requireMcpOAuthRuntime(version, main));
  const module = new URL("../../azure/verify-mcp-oauth.mjs", import.meta.url).href;
  const code = `Object.defineProperty(process.versions, "node", { value: "22.17.0" });
    await import(${JSON.stringify(module)});`;
  const child = spawnSync(process.execPath, ["--input-type=module", "-e", code], { encoding: "utf8" });
  assert.ifError(child.error);
  assert.equal(child.status, 1);
  assert.match(child.stderr, /requires Node 22\.18\+.*24\.2\+/);
  assert.equal(child.stdout, "");
});

const p256 = { kty: "EC", kid: "ec", crv: "P-256", alg: "ES256",
  x: "axfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpY", y: "T-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU" };
const invalidP256 = { ...p256, x: Buffer.alloc(32, 1).toString("base64url"), y: Buffer.alloc(32, 2).toString("base64url") };
const maxJsonBytes = 262144;

function streamedResponse(chunks, headers = {}) {
  const state = { pulled: 0, cancelled: false };
  const response = new Response(new ReadableStream({
    pull(controller) {
      if (state.pulled < chunks.length) controller.enqueue(chunks[state.pulled++]);
      else controller.close();
    },
    cancel() { state.cancelled = true; },
  }, { highWaterMark: 0 }), { headers });
  return { response, state };
}

function responseFixture(url, response) {
  const mock = fixture();
  return { ...mock, fetchImpl: (target, options) => target === url ? response : mock.fetchImpl(target, options) };
}

function paddedJson(raw, size) {
  const bytes = Buffer.from(raw);
  assert.ok(bytes.length <= size);
  return Buffer.concat([bytes, Buffer.alloc(size - bytes.length, 0x20)]);
}

function nestedArrays(count) { return "[".repeat(count) + "0" + "]".repeat(count); }

test("discovery and JWKS reject decoded duplicate root names and preserve standard fallback", async () => {
  const rootDuplicates = [
    String.raw`{"issuer":"https://issuer.test/tenant","i\u0073suer":"https://issuer.test/tenant","jwks_uri":"https://keys.test/jwks"}`,
    String.raw`{"issuer":"https://issuer.test/tenant","jwks_uri":"https://keys.test/jwks","extra":1,"extr\u0061":2}`,
  ];
  for (const raw of rootDuplicates) {
    const fallback = fixture({ [discovery]: { raw }, [oidc]: { body: { issuer, jwks_uri: jwks } } });
    assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: fallback.fetchImpl })).jwksUri, jwks);
    assert.ok(fallback.requests.some(([url]) => url === oidc));
    const explicit = fixture({ [oidc]: { raw } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: explicit.fetchImpl }), /Issuer discovery: expected JSON without duplicate property names/);
    const custom = "https://keys.test/discovery";
    const customMock = fixture({ [custom]: { raw } });
    await assert.rejects(verifyMcpOAuth({ ...configuration, discoveryUrl: custom }, { fetchImpl: customMock.fetchImpl }), /duplicate property names/);
    assert.equal(customMock.requests.some(([url]) => url === oidc || url === discovery), false);
  }
  for (const raw of [
    String.raw`{"keys":[],"k\u0065ys":[${JSON.stringify(publicKey)}]}`,
    String.raw`{"keys":[${JSON.stringify(publicKey)}],"keys":[]}`,
    String.raw`{"keys":[${JSON.stringify(publicKey)}],"extra":1,"extr\u0061":2}`,
  ]) {
    const mock = fixture({ [jwks]: { raw } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), /Issuer JWKS: expected JSON without duplicate property names/);
  }
  const escaped = fixture({ [jwks]: { raw: String.raw`{"k\u0065ys":[${JSON.stringify(publicKey)}]}` } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: escaped.fetchImpl })).jwksUri, jwks);
});

test("JWKS skips duplicate decoded signing-key properties but permits duplicate names in arbitrary nested objects", async () => {
  for (const key of [
    String.raw`{"kty":"RSA","kid":"first","k\u0069d":"second","n":"${publicKey.n}","e":"${publicKey.e}"}`,
    String.raw`{"kty":"RSA","kid":"synthetic","n":"${publicKey.n}","e":"${publicKey.e}","a\u006cg":"RS256","alg":"RS256"}`,
  ]) {
    const alone = fixture({ [jwks]: { raw: `{"keys":[${key}]}` } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: alone.fetchImpl }), /unique key ID and algorithm pair.*Duplicate signing-key/);
    const mixed = fixture({ [jwks]: { raw: `{"keys":[null,${key},${JSON.stringify({ ...publicKey, kid: "valid" })}]}` } });
    assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: mixed.fetchImpl })).jwksUri, jwks);
  }
  const extra = String.raw`{"duplicate":1,"duplic\u0061te":2}`;
  const rawKey = JSON.stringify(p256).slice(0, -1) + `,"extra":${extra}}`;
  const jwksMock = fixture({ [jwks]: { raw: `{"keys":[${rawKey}],"extra":${extra}}` } });
  assert.equal((await verifyMcpOAuth({ ...configuration, algorithms: ["ES256"] }, { fetchImpl: jwksMock.fetchImpl })).jwksUri, jwks);
  const discoveryMock = fixture({ [discovery]: { raw: `{"issuer":${JSON.stringify(issuer)},"jwks_uri":${JSON.stringify(jwks)},"extra":${extra}}` } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: discoveryMock.fetchImpl })).jwksUri, jwks);
  assert.equal(discoveryMock.requests.some(([url]) => url === oidc), false);
});

test("discovery and JWKS enforce byte and depth limits, including arbitrary nested data", async () => {
  const documents = [
    [discovery, depth => `{"issuer":${JSON.stringify(issuer)},"jwks_uri":${JSON.stringify(jwks)},"extra":${nestedArrays(depth)}}`],
    [jwks, depth => `{"keys":[${JSON.stringify(publicKey)}],"extra":${nestedArrays(depth)}}`],
  ];
  for (const [url, raw] of documents) {
    const config = url === discovery ? { ...configuration, discoveryUrl: discovery } : configuration;
    for (const [depth, passes] of [[15, true], [16, false]]) {
      const mock = fixture({ [url]: { raw: raw(depth) } });
      const value = verifyMcpOAuth(config, { fetchImpl: mock.fetchImpl });
      if (passes) assert.equal((await value).jwksUri, jwks);
      else await assert.rejects(value, /expected JSON \(maximum depth 16\)/);
    }
    for (const [size, passes] of [[maxJsonBytes, true], [maxJsonBytes + 1, false]]) {
      const padded = paddedJson(raw(0), size);
      assert.equal(padded.length, size);
      const mock = fixture({ [url]: { raw: padded } });
      const value = verifyMcpOAuth(config, { fetchImpl: mock.fetchImpl });
      if (passes) assert.equal((await value).jwksUri, jwks);
      else await assert.rejects(value, /expected JSON \(maximum 262144 bytes\)/);
    }
  }
  const multibyte = `{"keys":[${JSON.stringify(publicKey)}],"extra":"é"}`;
  const exact = fixture({ [jwks]: { raw: paddedJson(multibyte, maxJsonBytes) } });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: exact.fetchImpl })).jwksUri, jwks);
  const large = fixture({ [jwks]: { raw: paddedJson(multibyte, maxJsonBytes + 1) } });
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: large.fetchImpl }), /maximum 262144 bytes/);
});

test("bounded response reading honors content length and stops oversized unknown streams without reading the remainder", async () => {
  const raw = `{"keys":[${JSON.stringify(publicKey)}]}`;
  const known = streamedResponse([Buffer.from(raw)], { "content-length": String(maxJsonBytes + 1) });
  const knownMock = responseFixture(jwks, known.response);
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: knownMock.fetchImpl }), /maximum 262144 bytes/);
  assert.equal(known.state.pulled, 0);
  assert.equal(known.state.cancelled, true);
  const exact = streamedResponse([paddedJson(raw, maxJsonBytes)], { "content-length": String(maxJsonBytes) });
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl: responseFixture(jwks, exact.response).fetchImpl })).jwksUri, jwks);
  for (const headers of [{}, { "content-length": "1" }]) {
    const oversized = streamedResponse([paddedJson(raw, maxJsonBytes), Buffer.from(" "), Buffer.from("unread")], headers);
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: responseFixture(jwks, oversized.response).fetchImpl }), /maximum 262144 bytes/);
    assert.equal(oversized.state.pulled, 2);
    assert.equal(oversized.state.cancelled, true);
  }
  const oversizedDiscovery = streamedResponse([Buffer.alloc(maxJsonBytes + 1, 0x20)]);
  const discoveryFallback = fixture({ [oidc]: { body: { issuer, jwks_uri: jwks } } });
  const fetchImpl = (url, options) => url === discovery ? oversizedDiscovery.response : discoveryFallback.fetchImpl(url, options);
  assert.equal((await verifyMcpOAuth(configuration, { fetchImpl })).jwksUri, jwks);
  assert.ok(discoveryFallback.requests.some(([url]) => url === oidc));
});

test("discovery and JWKS reject invalid UTF-8, BOM and malformed JSON without leaking content", async () => {
  const raw = `{"keys":[${JSON.stringify(publicKey)}]}`;
  const invalid = [
    [Buffer.from([0xef, 0xbb, 0xbf, ...Buffer.from(raw)]), /expected JSON/],
    [Buffer.concat([Buffer.from('{"extra":"'), Buffer.from([0xc3, 0x28]), Buffer.from('"}')]), /invalid UTF-8/],
    [Buffer.from("{"), /expected JSON/],
    [Buffer.alloc(0), /expected JSON/],
  ];
  for (const [bytes, error] of invalid) {
    const mock = fixture({ [jwks]: { raw: bytes } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: mock.fetchImpl }), error);
    const discoveryMock = fixture({ [oidc]: { raw: bytes } });
    await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: discoveryMock.fetchImpl }), error);
  }
  const empty = responseFixture(jwks, new Response(null));
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: empty.fetchImpl }), /Issuer JWKS: expected JSON\.$/);
  const broken = new Response(new ReadableStream({ start(controller) { controller.error(new Error("private response data")); } }));
  const brokenMock = responseFixture(jwks, broken);
  await assert.rejects(verifyMcpOAuth(configuration, { fetchImpl: brokenMock.fetchImpl }), /Issuer JWKS: expected JSON\.$/);
});

test("ES256 matching requires a unique structurally eligible key with a valid public P-256 point", async () => {
  const rsa = { ...publicKey, kid: "same" };
  const ec = { ...p256, kid: "same" };
  const invalid = { ...invalidP256, kid: "same" };
  const cases = [
    [[ec], ["ES256"], true],
    [[{ ...ec, alg: undefined }], ["ES256"], true],
    [[invalid], ["ES256"], false],
    [[{ ...invalid, kid: "another" }, ec], ["ES256"], true],
    [[ec, { ...invalid, alg: undefined }], ["ES256"], false],
    [[ec, { ...ec, alg: undefined }], ["ES256"], false],
    [[invalid, invalid], ["ES256"], false],
    [[{ ...ec, alg: "RS256" }], ["ES256"], false],
    [[{ ...ec, crv: "P-384" }], ["ES256"], false],
    [[rsa, ec], ["RS256", "ES256"], true],
    [[rsa, { ...invalid, alg: "RS256" }], ["RS256", "ES256"], true],
    [[{ ...rsa, alg: "PS256" }, ec], ["PS256", "ES256"], true],
    [[rsa, invalid], ["RS256", "ES256"], true],
    [[rsa, invalid], ["ES256"], false],
    [[{ ...rsa, alg: "PS256" }, { ...rsa, alg: "RS256" }], ["RS256", "PS256"], true],
  ];
  for (const [keys, algorithms, passes] of cases) {
    const mock = fixture({ [jwks]: { body: { keys } } });
    const value = verifyMcpOAuth({ ...configuration, algorithms }, { fetchImpl: mock.fetchImpl });
    if (passes) assert.equal((await value).jwksUri, jwks);
    else await assert.rejects(value, /unique key ID and algorithm pair/);
  }
});
