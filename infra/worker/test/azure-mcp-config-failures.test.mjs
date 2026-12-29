import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { test } from "node:test";

const script = fileURLToPath(new URL("../../azure/configure-mcp-oauth.ps1", import.meta.url));
const quote = value => `'${value.replaceAll("'", "''")}'`;
const origin = "https://travel.test";
const issuer = "https://issuer.test/tenant";
const jwks = "https://keys.test/jwks";
const tokenAudience = "11111111-2222-4333-8444-555555555555";
const configuration = { publicOrigin: origin, audience: `${origin}/api/mcp`, issuer };
const parameters = `-PublicOrigin ${origin} -Audience ${configuration.audience} -Issuer ${issuer}`;
const current = { Travel__McpOAuthIssuers__0__JwksUri: jwks, Travel__McpOAuthIssuers__0__TokenAudience: tokenAudience };

function invoke(args, { manifest, failure = "", failureMessage = "" } = {}) {
  const mock = `
$global:LASTEXITCODE = 0
$global:calls = @()
$global:written = @{}
function az {
  if ($args[0] -eq 'cloud') { $global:calls += 'cloud'; return 'https://management.azure.com' }
  if ($args[0] -eq 'account') { $global:calls += 'token'; return 'synthetic-access-token' }
  $global:calls += 'show'
  return '/subscriptions/synthetic/resourceGroups/rg-travel/providers/Microsoft.Web/staticSites/travel-web'
}
function Get-Content {
  param($LiteralPath, [switch]$Raw)
  return ${quote(manifest === undefined ? "" : JSON.stringify(manifest))}
}
function Invoke-WebRequest {
  param($Method,$Uri,$Headers,$ErrorAction,$Verbose,$Debug)
  $global:calls += 'list'
  if (${quote(failure)} -eq 'list') { throw ${quote(failureMessage)} }
  $responseHeaders = @{}
  if (${quote(failure)} -ne 'etag') { $responseHeaders.ETag = 'synthetic-etag' }
  return [pscustomobject]@{ Content=${quote(JSON.stringify({ properties: current }))}; Headers=$responseHeaders }
}
function Invoke-RestMethod {
  param($Method,$Uri,$Headers,$ContentType,$Body,$ErrorAction,$Verbose,$Debug)
  $global:calls += 'rest'
  $global:written = ($Body | ConvertFrom-Json -AsHashtable).properties
}
$failed = $false
try { & ${quote(script)} ${args} } catch {
  # Report the actual exception without PowerShell's potentially truncated, colored source snippets.
  [Console]::Error.WriteLine($_.Exception.Message)
  $failed = $true
} finally {
  @{ calls=$global:calls; written=$global:written } | ConvertTo-Json -Depth 5 -Compress
}
if ($failed) { exit 1 }
`;
  const result = spawnSync("pwsh", ["-NoProfile", "-Command", mock], { encoding: "utf8" });
  assert.ifError(result.error);
  return { ...result, summary: JSON.parse(result.stdout.trim().split("\n").at(-1)) };
}

test("Azure MCP read failures containing ETag are sanitized but its own missing ETag is explicit", () => {
  for (const failureMessage of [
    "Azure ETag failure: synthetic-sensitive-value",
    "Azure did not return an ETag for app settings; refusing to overwrite a stale snapshot.",
  ]) {
    const result = invoke(parameters, { failure: "list", failureMessage });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Azure app settings could not be read for travel-web\./);
    assert.equal(result.stderr.trim(), "Azure app settings could not be read for travel-web.");
    assert.doesNotMatch(result.stderr, /ETag|synthetic-sensitive-value/);
    assert.doesNotMatch(result.stdout, /synthetic-sensitive-value/);
    assert.deepEqual(result.summary.calls, ["show", "cloud", "token", "list"]);
  }
  const missing = invoke(parameters, { failure: "etag" });
  assert.equal(missing.status, 1);
  assert.match(missing.stderr, /Azure did not return an ETag for app settings; refusing to overwrite a stale snapshot\./);
  assert.equal(missing.stderr.trim(), "Azure did not return an ETag for app settings; refusing to overwrite a stale snapshot.");
  assert.deepEqual(missing.summary.calls, ["show", "cloud", "token", "list"]);
  assert.deepEqual(missing.summary.written, {});
});

test("Azure MCP rejects present empty optional fields while omission removes existing pins and audience overrides", () => {
  for (const key of ["jwksUri", "tokenAudience", "discoveryUrl"]) {
    for (const value of ["", " "]) {
      const result = invoke("-ConfigurationFile synthetic-manifest.json", { manifest: { ...configuration, jwksUri: jwks, [key]: value } });
      assert.equal(result.status, 1, key);
      assert.match(result.stderr, new RegExp(`Configuration ${key} must not be empty when present`));
      assert.deepEqual(result.summary.calls, []);
      assert.deepEqual(result.summary.written, {});
    }
  }
  for (const key of ["JwksUri", "TokenAudience", "DiscoveryUrl"]) {
    const result = invoke(`${parameters} -${key} ''`);
    assert.equal(result.status, 1, key);
    assert.match(result.stderr, new RegExp(`${key} must not be empty when supplied`));
    assert.deepEqual(result.summary.calls, []);
  }
  const omitted = invoke("-ConfigurationFile synthetic-manifest.json", { manifest: configuration });
  assert.equal(omitted.status, 0, omitted.stderr);
  assert.deepEqual(omitted.summary.calls, ["show", "cloud", "token", "list", "rest"]);
  assert.equal(Object.hasOwn(omitted.summary.written, "Travel__McpOAuthIssuers__0__JwksUri"), false);
  assert.equal(Object.hasOwn(omitted.summary.written, "Travel__McpOAuthIssuers__0__TokenAudience"), false);
  const supplied = invoke("-ConfigurationFile synthetic-manifest.json", { manifest: { ...configuration, jwksUri: jwks, tokenAudience } });
  assert.equal(supplied.status, 0, supplied.stderr);
  assert.equal(supplied.summary.written.Travel__McpOAuthIssuers__0__JwksUri, jwks);
  assert.equal(supplied.summary.written.Travel__McpOAuthIssuers__0__TokenAudience, tokenAudience);
});
