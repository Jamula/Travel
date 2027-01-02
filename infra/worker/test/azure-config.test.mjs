import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import test from "node:test";

const harness = `
$ErrorActionPreference = 'Stop'
$global:azureCalls = [System.Collections.Generic.List[object]]::new()
$global:azureHttpCalls = [System.Collections.Generic.List[object]]::new()
$global:settings = ConvertFrom-Json -AsHashtable $env:AZURE_CONFIG_TEST_SETTINGS
$global:protectedCertificate = $null
$global:certificateHasPrivateKey = $false
$parameters = ConvertFrom-Json -AsHashtable $env:AZURE_CONFIG_TEST_PARAMS
function global:az {
  $global:LASTEXITCODE = 0
  $values = [string[]]@($args)
  $global:azureCalls.Add($values)
  if ($env:AZURE_CONFIG_TEST_FAIL -eq "$($values[0])/$($values[1])/$($values[2])") { $global:LASTEXITCODE = 1; return }
  $nameIndex = [Array]::IndexOf($values, '--name')
  $site = if ($nameIndex -ge 0) { $values[$nameIndex + 1] } else { '' }
  switch -CaseSensitive ("$($values[0])/$($values[1])/$($values[2])") {
    'cosmosdb/show/--name' { 'https://cosmos.test/' }
    'staticwebapp/show/--name' {
      if ($values -contains 'id') { "/subscriptions/subscription-id/resourceGroups/custom-rg/providers/Microsoft.Web/staticSites/$site" }
      elseif ($site -eq 'travel-web' -or $site -eq 'custom-web') { 'production.azure.test' } else { 'preview.azure.test' }
    }
    'staticwebapp/appsettings/list' {
      if ($env:AZURE_CONFIG_TEST_MALFORMED -eq $site) { return 'not-json' }
      $current = $global:settings[$site]
      if ($env:AZURE_CONFIG_TEST_RAW -eq 'true') { $current | ConvertTo-Json -Depth 8 -Compress }
      else { @{ properties = $current } | ConvertTo-Json -Depth 8 -Compress }
    }
    'staticwebapp/appsettings/delete' {
      $start = [Array]::IndexOf($values, '--setting-names') + 1
      for ($i = $start; $i -lt $values.Count -and -not $values[$i].StartsWith('--'); $i++) { $global:settings[$site].Remove($values[$i]) }
    }
    'staticwebapp/appsettings/set' {
      $start = [Array]::IndexOf($values, '--setting-names') + 1
      for ($i = $start; $i -lt $values.Count -and -not $values[$i].StartsWith('--'); $i++) {
        $pair = $values[$i].Split('=', 2)
        $global:settings[$site][$pair[0]] = $pair[1]
      }
    }
    'account/show/--query' { 'tenant-id' }
    'account/get-access-token/--resource-type' { 'arm-token' }
    'cloud/show/--query' { 'https://management.azure.com/' }
    'ad/app/list' { '["app-id"]' }
    'ad/sp/list' { '["principal-id"]' }
  }
}
function global:Invoke-RestMethod {
  [CmdletBinding()]
  param([string]$Method, [string]$Uri, [hashtable]$Headers, [string]$ContentType, [string]$Body)
  $site = if ($Uri -match '/staticSites/([^/]+)/') { $Matches[1] } else { throw 'Unexpected ARM URL.' }
  $call = @{ method = $Method; uri = $Uri; authorization = $Headers.Authorization; contentType = $ContentType }
  $global:azureHttpCalls.Add($call)
  if ($env:AZURE_CONFIG_TEST_HTTP_FAIL -eq $Method) {
    if ($Method -eq 'Put') { $global:protectedCertificate = (ConvertFrom-Json -AsHashtable $Body).properties['Travel__CosmosClientCertificate'] }
    throw "mock HTTP failure $global:protectedCertificate"
  }
  if ($Method -eq 'Post') {
    if ($env:AZURE_CONFIG_TEST_MALFORMED -eq $site) { return 'not-json' }
    $current = [pscustomobject]$global:settings[$site]
    if ($env:AZURE_CONFIG_TEST_RAW -eq 'true') { return $current }
    return [pscustomobject]@{ properties = $current }
  }
  if ($Method -eq 'Put') {
    $payload = ConvertFrom-Json -AsHashtable $Body
    $global:protectedCertificate = $payload.properties['Travel__CosmosClientCertificate']
    $certificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new([Convert]::FromBase64String($global:protectedCertificate), $null, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    $privateKey = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
    # RSA.KeySize is write-only in PowerShell 7.4 on Linux; inspect the public modulus instead.
    $global:certificateHasPrivateKey = $certificate.HasPrivateKey -and $privateKey.ExportParameters($false).Modulus.Length -eq 256
    $privateKey.Dispose()
    $certificate.Dispose()
    $call.body = @{}
    foreach ($key in $payload.properties.Keys) {
      $value = $payload.properties[$key]
      if ($key -eq 'Travel__CosmosClientCertificate') { $value = '<PFX>' }
      $global:settings[$site][$key] = $value
      $call.body[$key] = $value
    }
    return @{ properties = @{ 'Travel__CosmosClientCertificate' = $global:protectedCertificate } }
  }
  throw 'Unexpected HTTP method.'
}
$failure = $null
$scriptOutput = @()
try { $scriptOutput = @(& $env:AZURE_CONFIG_TEST_SCRIPT @parameters) } catch { $failure = $_; [Console]::Error.WriteLine($_) }
$secretInArgs = $false
$secretInOutput = $false
if ($global:protectedCertificate) {
  foreach ($call in $global:azureCalls) { if (($call -join ' ').Contains($global:protectedCertificate)) { $secretInArgs = $true } }
  if (($scriptOutput -join ' ').Contains($global:protectedCertificate) -or ($failure -and $failure.ToString().Contains($global:protectedCertificate))) { $secretInOutput = $true }
}
@{ calls = $global:azureCalls.ToArray(); http = $global:azureHttpCalls.ToArray(); settings = $global:settings; scriptOutput = $scriptOutput; secretInArgs = $secretInArgs; secretInOutput = $secretInOutput; certificateHasPrivateKey = $global:certificateHasPrivateKey } | ConvertTo-Json -Depth 8 -Compress
if ($null -ne $failure) { exit 1 }
`;

const run = (script, parameters = {}, settings = {}, options = {}) => {
  const env = {
    ...process.env,
    AZURE_CONFIG_TEST_SCRIPT: fileURLToPath(new URL(`../../azure/${script}.ps1`, import.meta.url)),
    AZURE_CONFIG_TEST_PARAMS: JSON.stringify(parameters),
    AZURE_CONFIG_TEST_SETTINGS: JSON.stringify(settings),
    ...options
  };
  const result = spawnSync("pwsh", ["-NoProfile", "-NonInteractive", "-Command", harness], { encoding: "utf8", env });
  assert.equal(result.error, undefined);
  const data = JSON.parse(result.stdout);
  return { calls: data.calls, http: data.http, settings: data.settings, output: data.scriptOutput,
    secretInArgs: data.secretInArgs, secretInOutput: data.secretInOutput,
    certificateHasPrivateKey: data.certificateHasPrivateKey, failure: result.status === 0 ? undefined : result.stderr };
};

const matching = (calls, command) => calls.filter(args => args.slice(0, 3).join("/") === command);
const names = (call) => {
  const index = call.indexOf("--setting-names");
  const end = call.findIndex((value, i) => i > index && value.startsWith("--"));
  return call.slice(index + 1, end < 0 ? undefined : end);
};
const parameters = (call) => {
  const index = call.indexOf("--parameters");
  return Object.fromEntries(call.slice(index + 1, call.indexOf("--output")).map(value => value.split("=", 2)));
};
const app = (site, data = {}) => ({
  [site]: { "Travel__BootstrapSecret": "keep-secret", "Unrelated": "keep-setting", ...data }
});

test("app-settings lock uses the global name across processes and releases it for the next writer", () => {
  const hash = createHash("sha256").update("mutex-rg/mutex-site").digest("hex").toUpperCase();
  const probe = `
$ErrorActionPreference = 'Stop'
$mutex = [Threading.Mutex]::new($false, $env:AZURE_CONFIG_TEST_MUTEX)
$held = $mutex.WaitOne(200)
if ($held) { $mutex.ReleaseMutex() }
$mutex.Dispose()
$held
`;
  const holder = `
$ErrorActionPreference = 'Stop'
. $env:AZURE_CONFIG_TEST_LOCK_HELPER
$pwsh = (Get-Process -Id $PID).Path
Invoke-TravelAppSettingsLock -ResourceGroup mutex-rg -SiteName mutex-site -Action {
  $env:AZURE_CONFIG_TEST_MUTEX = 'Global\\TravelAzureSettings-' + $env:AZURE_CONFIG_TEST_MUTEX_HASH
  $held = & $pwsh -NoProfile -NonInteractive -Command $env:AZURE_CONFIG_TEST_MUTEX_PROBE
  if ($LASTEXITCODE -ne 0 -or $held -ne $false) { throw 'Global mutex did not block a separate process.' }
  $env:AZURE_CONFIG_TEST_MUTEX = 'TravelAzureSettings-' + $env:AZURE_CONFIG_TEST_MUTEX_HASH
  $held = & $pwsh -NoProfile -NonInteractive -Command $env:AZURE_CONFIG_TEST_MUTEX_PROBE
  if ($LASTEXITCODE -ne 0 -or $held -ne $true) { throw 'Unprefixed mutex unexpectedly blocked a separate process.' }
}
$env:AZURE_CONFIG_TEST_MUTEX = 'Global\\TravelAzureSettings-' + $env:AZURE_CONFIG_TEST_MUTEX_HASH
$held = & $pwsh -NoProfile -NonInteractive -Command $env:AZURE_CONFIG_TEST_MUTEX_PROBE
if ($LASTEXITCODE -ne 0 -or $held -ne $true) { throw 'Global mutex was not released.' }
`;
  const result = spawnSync("pwsh", ["-NoProfile", "-NonInteractive", "-Command", holder], {
    encoding: "utf8",
    env: {
      ...process.env,
      AZURE_CONFIG_TEST_LOCK_HELPER: fileURLToPath(new URL("../../azure/app-settings-lock.ps1", import.meta.url)),
      AZURE_CONFIG_TEST_MUTEX_HASH: hash,
      AZURE_CONFIG_TEST_MUTEX_PROBE: probe
    }
  });
  assert.equal(result.error, undefined);
  assert.equal(result.status, 0, result.stderr);
});

test("Cosmos configuration removes only obsolete numbered origins and preserves secrets and unrelated settings", () => {
  const { calls, settings, failure } = run("configure-cosmos", { CosmosAccountName: "cosmos", AllowedOrigins: [] }, {
    ...app("travel-web", {
      "Travel__AllowedOrigins__0": "https://old.test",
      "Travel__AllowedOrigins__1": "https://stale.test",
      "Travel__AllowedOrigins__9": "https://stale2.test",
      "Travel__AllowedOrigins__01": "https://noncanonical.test",
      "Travel__AllowedOrigins__metadata": "keep-nonnumeric",
      "Travel__AllowedOriginsExtra__2": "keep-unrelated"
    }),
    ...app("travel-web-preview", {
      "Travel__AllowedOrigins__0": "https://old-preview.test",
      "Travel__AllowedOrigins__2": "https://stale-preview.test"
    })
  });
  assert.equal(failure, undefined);
  for (const command of ["list", "delete", "set"]) {
    assert.deepEqual(matching(calls, `staticwebapp/appsettings/${command}`).map(call => call[call.indexOf("--name") + 1]),
      ["travel-web", "travel-web-preview"]);
  }
  const deletes = matching(calls, "staticwebapp/appsettings/delete");
  assert.deepEqual(names(deletes[0]).sort(), ["Travel__AllowedOrigins__01", "Travel__AllowedOrigins__1", "Travel__AllowedOrigins__9"]);
  assert.deepEqual(names(deletes[1]), ["Travel__AllowedOrigins__2"]);
  assert.deepEqual(settings["travel-web"], {
    "Travel__BootstrapSecret": "keep-secret", "Unrelated": "keep-setting",
    "Travel__AllowedOrigins__metadata": "keep-nonnumeric", "Travel__AllowedOriginsExtra__2": "keep-unrelated",
    "Travel__DataProvider": "cosmos", "Travel__CosmosEndpoint": "https://cosmos.test/",
    "Travel__CosmosDatabase": "travel", "Travel__CosmosContainer": "data",
    "Travel__AllowedOrigins__0": "https://production.azure.test"
  });
  assert.deepEqual(settings["travel-web-preview"], {
    "Travel__BootstrapSecret": "keep-secret", "Unrelated": "keep-setting",
    "Travel__DataProvider": "cosmos", "Travel__CosmosEndpoint": "https://cosmos.test/",
    "Travel__CosmosDatabase": "travel", "Travel__CosmosContainer": "preview-data",
    "Travel__AllowedOrigins__0": "https://preview.azure.test"
  });
});

test("Cosmos configuration supports raw app settings and skips deletion when all origins are current", () => {
  const { calls, settings, failure } = run("configure-cosmos", {
    CosmosAccountName: "cosmos", AllowedOrigins: ["https://custom.test"],
    SiteName: "custom-web", Container: "custom-data", PreviewSiteName: "custom-preview",
    PreviewContainer: "custom-preview-data", PreviewOrigin: "https://explicit-preview.test"
  }, {
    ...app("custom-web", { "Travel__AllowedOrigins__0": "https://old.test", "Travel__AllowedOrigins__1": "https://custom.test" }),
    "custom-preview": {}
  }, { AZURE_CONFIG_TEST_RAW: "true" });
  assert.equal(failure, undefined);
  assert.equal(matching(calls, "staticwebapp/appsettings/delete").length, 0);
  assert.equal(settings["custom-web"]["Travel__CosmosContainer"], "custom-data");
  assert.equal(settings["custom-web"]["Travel__AllowedOrigins__0"], "https://production.azure.test");
  assert.equal(settings["custom-web"]["Travel__AllowedOrigins__1"], "https://custom.test");
  assert.equal(settings["custom-preview"]["Travel__CosmosContainer"], "custom-preview-data");
  assert.equal(settings["custom-preview"]["Travel__AllowedOrigins__0"], "https://explicit-preview.test");
  assert.equal(settings["custom-preview"]["Travel__BootstrapSecret"], undefined);
});

test("Cosmos configuration stops before mutation when existing app settings cannot be read", () => {
  for (const options of [{ AZURE_CONFIG_TEST_FAIL: "staticwebapp/appsettings/list" },
    { AZURE_CONFIG_TEST_MALFORMED: "travel-web" }]) {
    const { failure, calls } = run("configure-cosmos", { CosmosAccountName: "cosmos" },
      { ...app("travel-web"), ...app("travel-web-preview") }, options);
    assert.match(failure, /Azure app settings could not be read for travel-web/);
    assert.equal(matching(calls, "staticwebapp/appsettings/set").length, 0);
    assert.equal(matching(calls, "staticwebapp/appsettings/delete").length, 0);
  }
});

test("service principal deploys only the selected container and site for each environment", () => {
  for (const [options, site, container, siteParameter, containerParameter, principalParameter, environment] of [
    [{}, "travel-web", "data", "siteName", "cosmosContainerName", "cosmosPrincipalId", "production"],
    [{ Preview: true }, "travel-web-preview", "preview-data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId", "preview"],
    [{ SiteName: "custom-web", Container: "custom-data" }, "custom-web", "custom-data", "siteName", "cosmosContainerName", "cosmosPrincipalId", "production"],
    [{ Preview: true, SiteName: "custom-preview", Container: "custom-preview-data" }, "custom-preview", "custom-preview-data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId", "preview"],
    [{ Preview: true, SiteName: "travel-web", Container: "data" }, "travel-web", "data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId", "preview"]
  ]) {
    const { calls, http, settings, failure, output, secretInArgs, secretInOutput, certificateHasPrivateKey } = run("configure-service-principal", { ResourceGroup: "custom-rg", CosmosAccountName: "cosmos", Database: "custom-db", ...options }, {
      ...app(site, { "AZURE_TENANT_ID": "old-tenant", "AZURE_CLIENT_ID": "old-client", "Travel__CosmosClientCertificate": "old-pfx" })
    });
    assert.equal(failure, undefined);
    assert.equal(matching(calls, "staticwebapp/appsettings/set").length, 0);
    assert.equal(http.length, 2);
    const siteUrl = `https://management.azure.com/subscriptions/subscription-id/resourceGroups/custom-rg/providers/Microsoft.Web/staticSites/${site}`;
    assert.equal(http[0].uri, `${siteUrl}/listAppSettings?api-version=2024-11-01`);
    assert.equal(http[0].method, "Post");
    assert.equal(http[1].uri, `${siteUrl}/config/appsettings?api-version=2024-11-01`);
    assert.equal(http[1].method, "Put");
    assert.equal(http[1].contentType, "application/json");
    assert.deepEqual(http.map(call => call.authorization), ["Bearer arm-token", "Bearer arm-token"]);
    assert.deepEqual(http[1].body, {
      "Travel__BootstrapSecret": "keep-secret", "Unrelated": "keep-setting", "AZURE_TENANT_ID": "tenant-id",
      "AZURE_CLIENT_ID": "app-id", "Travel__CosmosClientCertificate": "<PFX>"
    });
    assert.deepEqual(settings[site], http[1].body);
    assert.equal(secretInArgs, false);
    assert.equal(secretInOutput, false);
    assert.equal(certificateHasPrivateKey, true);
    assert.equal(output.length, 1);
    assert.match(output[0], /credential is stored only in Azure app settings/);
    const token = matching(calls, "account/get-access-token/--resource-type");
    assert.deepEqual(token[0].slice(3), ["arm", "--query", "accessToken", "-o", "tsv", "--only-show-errors"]);
    const registration = matching(calls, "ad/app/credential")[0];
    assert.ok(registration[registration.indexOf("--cert") + 1].length > 0);
    const deployments = matching(calls, "deployment/group/create");
    assert.equal(deployments.length, 1);
    assert.equal(deployments[0][deployments[0].indexOf("--resource-group") + 1], "custom-rg");
    assert.match(deployments[0][deployments[0].indexOf("--template-file") + 1].replaceAll("\\", "/"), /\/main\.bicep$/);
    assert.deepEqual(parameters(deployments[0]), {
      cosmosAccountName: "cosmos", cosmosDatabaseName: "custom-db", deploymentEnvironment: environment, [siteParameter]: site,
      [containerParameter]: container, [principalParameter]: "principal-id"
    });
  }
});

test("service principal acquires the shared lease before registering a certificate", () => {
  const uri = "https://synthetic.blob.core.windows.net/locks/site";
  const failed = run("configure-service-principal", { SettingsLockUri: uri }, {}, { AZURE_CONFIG_TEST_FAIL: "storage/blob/lease" });
  assert.match(failed.failure, /app-settings lock could not be acquired/);
  assert.equal(matching(failed.calls, "ad/app/credential").length, 0);
  assert.equal(failed.http.length, 0);
  const success = run("configure-service-principal", { SettingsLockUri: uri }, app("travel-web"));
  assert.equal(success.failure, undefined);
  const calls = success.calls.map(call => call.slice(0, 3).join("/"));
  const acquire = calls.indexOf("storage/blob/lease");
  const registration = calls.indexOf("ad/app/credential");
  assert.ok(acquire >= 0 && registration > acquire);
  assert.equal(success.calls[acquire][success.calls[acquire].indexOf("--account-name") + 1], "synthetic");
  assert.equal(success.calls[acquire][success.calls[acquire].indexOf("--container-name") + 1], "locks");
  assert.equal(success.calls[acquire][success.calls[acquire].indexOf("--blob-name") + 1], "site");
  assert.ok(success.calls.filter(call => call[3] === "release").length === 1);
});

test("Azure template defaults to both environments and guards unselected sites, containers and roles", async () => {
  const bicep = await readFile(new URL("../../azure/main.bicep", import.meta.url), "utf8");
  assert.match(bicep, /param siteName string = 'travel-web'/);
  assert.match(bicep, /param previewSiteName string = 'travel-web-preview'/);
  assert.match(bicep, /param cosmosContainerName string = 'data'/);
  assert.match(bicep, /param previewCosmosContainerName string = 'preview-data'/);
  assert.match(bicep, /@allowed\(\[\s*'both'\s*'production'\s*'preview'\s*\]\)\s*param deploymentEnvironment string = 'both'/);
  assert.match(bicep, /var deployProduction = deploymentEnvironment != 'preview'/);
  assert.match(bicep, /var deployPreview = deploymentEnvironment != 'production'/);
  assert.match(bicep, /resource site '[^']+' existing = \{\s*name: siteName/);
  assert.match(bicep, /resource previewSite '[^']+' = if \(deployPreview\)/);
  assert.match(bicep, /resource container '[^']+' = if \(deployProduction\)/);
  assert.match(bicep, /resource previewContainer '[^']+' = if \(deployPreview\)/);
  assert.match(bicep, /resource dataRole '[^']+' = if \(deployProduction && !empty\(cosmosPrincipalId\)\)/);
  assert.match(bicep, /resource previewDataRole '[^']+' = if \(deployPreview && !empty\(previewCosmosPrincipalId\)\)/);
  assert.match(bicep, /output defaultHostname string = deployProduction \? site\.properties\.defaultHostname : ''/);
  assert.match(bicep, /output previewHostname string = deployPreview \? previewSite!\.properties\.defaultHostname : ''/);
});

test("Azure hosting documents operator-first bootstrap and a separate invited release account", async () => {
  const docs = await readFile(new URL("../../../docs/azure-hosting.md", import.meta.url), "utf8");
  assert.match(docs, /production and preview apps now each have their own protected key/);
  assert.match(docs, /operator.*first performs `POST \/api\/v1\/auth\/bootstrap`/);
  assert.match(docs, /second call returns `409`/);
  assert.match(docs, /create a dedicated trip via `POST \/api\/v1\/trips`/);
  assert.match(docs, /`POST \/api\/v1\/auth\/invites` as the operator/);
  assert.match(docs, /`POST \/api\/v1\/auth\/accept-invite`/);
  assert.match(docs, /does not acquire global `is_owner=1` or recovery privileges/);
  assert.match(docs, /invited account's\*\* session\/CSRF values/);
  assert.match(docs, /From that same account's session, mint a `read` MCP token/);
  assert.match(docs, /no global-owner privilege and is a `viewer` of exactly the configured trip before minting/);
  assert.match(docs, /never use bootstrap to obtain a release session/);
});

test("M01 owner runbook keeps preview and production verification separate and bootstrap gated", async () => {
  const docs = await readFile(new URL("../../../docs/m01-owner-bootstrap.md", import.meta.url), "utf8");
  const hosting = await readFile(new URL("../../../docs/azure-hosting.md", import.meta.url), "utf8");
  assert.match(hosting, /\[M01 global-owner verification runbook\]\(m01-owner-bootstrap\.md\)/);
  assert.match(docs, /\[issue #49\]/);
  assert.match(docs, /Preview \(`travel-web-preview`, `preview-data`\).*Unverified/);
  assert.match(docs, /Production \(`travel-web`, `data`\).*Owner-reported setup only/);
  assert.match(docs, /A missing, non-numeric or out-of-range\s+`is_owner` value is inconclusive/);
  assert.match(docs, /reserved trip slug or another conflict can produce it/);
  assert.match(docs, /do not resend bootstrap/i);
  assert.match(docs, /save the one-time recovery token privately/i);
  assert.doesNotMatch(docs, /recoveryToken["']?\s*:\s*["'][A-Za-z0-9_-]{43}["']/);
});

test("service principal accepts raw settings and never sends an existing credential on failure", () => {
  for (const options of [{ AZURE_CONFIG_TEST_HTTP_FAIL: "Post" }, { AZURE_CONFIG_TEST_MALFORMED: "travel-web" }]) {
    const { calls, http, settings, failure, secretInOutput } = run("configure-service-principal", {}, {
      ...app("travel-web", { "Travel__CosmosClientCertificate": "old-pfx" })
    }, options);
    assert.match(failure, /Azure app settings could not be read; no credential settings were changed/);
    assert.equal(http.length, 1);
    assert.deepEqual(settings["travel-web"], { "Travel__BootstrapSecret": "keep-secret", "Unrelated": "keep-setting", "Travel__CosmosClientCertificate": "old-pfx" });
    assert.equal(matching(calls, "deployment/group/create").length, 0);
    assert.equal(secretInOutput, false);
  }

  const { calls, http, settings, failure } = run("configure-service-principal", {}, {
    ...app("travel-web")
  }, { AZURE_CONFIG_TEST_RAW: "true" });
  assert.equal(failure, undefined);
  assert.equal(http[1].body.Unrelated, "keep-setting");
  assert.equal(settings["travel-web"]["Travel__CosmosClientCertificate"], "<PFX>");
  assert.equal(matching(calls, "deployment/group/create").length, 1);

  const empty = run("configure-service-principal", {}, { "travel-web": {} });
  assert.equal(empty.failure, undefined);
  assert.deepEqual(empty.http[1].body, {
    "AZURE_TENANT_ID": "tenant-id", "AZURE_CLIENT_ID": "app-id", "Travel__CosmosClientCertificate": "<PFX>"
  });
});

test("service principal suppresses credential-bearing HTTP errors and stops before role assignment", () => {
  const { calls, http, settings, failure, secretInArgs, secretInOutput } = run("configure-service-principal", {}, {
    ...app("travel-web", { "Travel__CosmosClientCertificate": "old-pfx" })
  }, { AZURE_CONFIG_TEST_HTTP_FAIL: "Put" });
  assert.match(failure, /Protected Azure app settings could not be updated/);
  assert.doesNotMatch(failure, /mock HTTP failure/);
  assert.equal(http.length, 2);
  assert.equal(settings["travel-web"]["Travel__CosmosClientCertificate"], "old-pfx");
  assert.equal(matching(calls, "deployment/group/create").length, 0);
  assert.equal(secretInArgs, false);
  assert.equal(secretInOutput, false);
});
