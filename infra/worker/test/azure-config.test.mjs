import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import test from "node:test";

const harness = `
$ErrorActionPreference = 'Stop'
$global:azureCalls = [System.Collections.Generic.List[object]]::new()
$global:settings = ConvertFrom-Json -AsHashtable $env:AZURE_CONFIG_TEST_SETTINGS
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
    'staticwebapp/show/--name' { if ($site -eq 'travel-web' -or $site -eq 'custom-web') { 'production.azure.test' } else { 'preview.azure.test' } }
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
    'ad/app/list' { '["app-id"]' }
    'ad/sp/list' { '["principal-id"]' }
  }
}
$failure = $null
try { $null = & $env:AZURE_CONFIG_TEST_SCRIPT @parameters } catch { $failure = $_; [Console]::Error.WriteLine($_) }
@{ calls = $global:azureCalls.ToArray(); settings = $global:settings } | ConvertTo-Json -Depth 8 -Compress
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
  return { calls: data.calls, settings: data.settings, failure: result.status === 0 ? undefined : result.stderr };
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

test("service principal deploys the selected container and site parameters for each environment", () => {
  for (const [options, site, container, siteParameter, containerParameter, principalParameter] of [
    [{}, "travel-web", "data", "siteName", "cosmosContainerName", "cosmosPrincipalId"],
    [{ Preview: true }, "travel-web-preview", "preview-data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId"],
    [{ SiteName: "custom-web", Container: "custom-data" }, "custom-web", "custom-data", "siteName", "cosmosContainerName", "cosmosPrincipalId"],
    [{ Preview: true, SiteName: "custom-preview", Container: "custom-preview-data" }, "custom-preview", "custom-preview-data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId"],
    [{ Preview: true, SiteName: "travel-web", Container: "data" }, "travel-web", "data", "previewSiteName", "previewCosmosContainerName", "previewCosmosPrincipalId"]
  ]) {
    const { calls, failure } = run("configure-service-principal", { ResourceGroup: "custom-rg", CosmosAccountName: "cosmos", Database: "custom-db", ...options }, {
      [site]: {}
    });
    assert.equal(failure, undefined);
    const set = matching(calls, "staticwebapp/appsettings/set");
    assert.equal(set.length, 1);
    assert.equal(set[0][set[0].indexOf("--name") + 1], site);
    assert.ok(names(set[0]).some(value => value.startsWith("Travel__CosmosClientCertificate=")));
    const deployments = matching(calls, "deployment/group/create");
    assert.equal(deployments.length, 1);
    assert.equal(deployments[0][deployments[0].indexOf("--resource-group") + 1], "custom-rg");
    assert.match(deployments[0][deployments[0].indexOf("--template-file") + 1].replaceAll("\\", "/"), /\/main\.bicep$/);
    assert.deepEqual(parameters(deployments[0]), {
      cosmosAccountName: "cosmos", cosmosDatabaseName: "custom-db", [siteParameter]: site,
      [containerParameter]: container, [principalParameter]: "principal-id"
    });
  }
});
