import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { verifyCosmosIndex as verifyReal } from "../../azure/verify-cosmos-index.mjs";

const order = ["/type", "/tripId", "/collaborationActor", "/collaborationCreatedAt", "/collaborationId"];
const index = order.map(path => ({ path, order: "ascending" }));
const policy = { automatic: true, indexingMode: "consistent", compositeIndexes: [index] };
const config = { resourceGroup: "rg-travel", account: "travel-test", database: "travel", container: "preview-data" };
const logs = { log() {} };
async function verifyCosmosIndex(options) {
  const original = globalThis.fetch;
  if (options.fetchImpl) globalThis.fetch = options.fetchImpl;
  try { return await verifyReal(options); }
  finally { globalThis.fetch = original; }
}
const response = (progress, ok = true, status = 200) => ({
  ok, status, headers: new Headers(progress === null ? {} : { "x-ms-documentdb-collection-index-transformation-progress": progress }),
  json: async () => ({ Documents: [1] })
});

function fixture({ indexing = policy, progress = ["100"], queryStatus = 200 } = {}) {
  const calls = [];
  const requests = [];
  const sleeps = [];
  return {
    calls, requests, sleeps,
    options: {
      ...config, log: logs,
      az: args => {
        calls.push(args);
        if (args[0] === "cosmosdb") return JSON.stringify(indexing);
        assert.deepEqual(args, ["account", "get-access-token", "--resource", "https://cosmos.azure.com", "--query", "accessToken", "--output", "tsv"]);
        return "synthetic-token";
      },
      fetchImpl: async (url, options) => {
        requests.push({ url, options });
        if (options.method === "POST") return response(null, queryStatus === 200, queryStatus);
        const next = progress.shift();
        if (next instanceof Error) throw next;
        return typeof next === "number" ? response(null, false, next) : response(next);
      },
      sleep: async ms => { sleeps.push(ms); }
    }
  };
}

test("Azure Cosmos gate checks each environment's ARM policy and the exact non-mutating data-plane ORDER BY", async () => {
  const { options, calls, requests } = fixture();
  await verifyCosmosIndex(options);
  assert.deepEqual(calls[0], ["cosmosdb", "sql", "container", "show", "--resource-group", "rg-travel",
    "--account-name", "travel-test", "--database-name", "travel", "--name", "preview-data", "--query", "resource.indexingPolicy", "--output", "json"]);
  const [read, query] = requests;
  assert.equal(read.url, "https://travel-test.documents.azure.com/dbs/travel/colls/preview-data");
  assert.equal(read.options.headers["x-ms-documentdb-populatequotainfo"], "true");
  assert.equal(read.options.headers.Authorization, encodeURIComponent("type=aad&ver=1.0&sig=synthetic-token"));
  assert.equal(read.options.headers["x-ms-version"], "2018-12-31");
  assert.ok(read.options.headers["x-ms-date"]);
  assert.equal(query.url, `${read.url}/docs`);
  assert.equal(query.options.method, "POST");
  assert.equal(query.options.headers["x-ms-documentdb-isquery"], "true");
  assert.equal(query.options.headers["x-ms-documentdb-partitionkey"], '["travel"]');
  const body = JSON.parse(query.options.body);
  assert.equal(body.query, "SELECT TOP 1 VALUE 1 FROM c WHERE c.type = @type AND c.tripId = @trip AND c.collaborationActor = @actor " +
    "ORDER BY c.type ASC,c.tripId ASC,c.collaborationActor ASC,c.collaborationCreatedAt ASC,c.collaborationId ASC");
  assert.deepEqual(body.parameters, [
    { name: "@type", value: "collaboration" }, { name: "@trip", value: "00000000-0000-0000-0000-000000000000" },
    { name: "@actor", value: "00000000-0000-0000-0000-000000000000" }
  ]);
});

test("Azure Cosmos gate accepts account names starting with a digit and rejects invalid leading characters", async () => {
  for (const account of ["1travel-prod", "123"]) {
    const { options, calls, requests } = fixture();
    await verifyCosmosIndex({ ...options, account });
    assert.equal(calls[0][calls[0].indexOf("--account-name") + 1], account);
    assert.equal(requests[0].url, `https://${account}.documents.azure.com/dbs/travel/colls/preview-data`);
  }
  for (const account of ["2", "-travel", "_travel", "Travel-prod", "https://untrusted.test"]) {
    const { options, calls } = fixture();
    await assert.rejects(verifyCosmosIndex({ ...options, account }), /public-cloud Cosmos account name/);
    assert.equal(calls.length, 0);
  }
});

test("Azure Cosmos gate rejects missing, reversed, unordered or disabled indexing before data access", async () => {
  for (const indexing of [
    { ...policy, compositeIndexes: [] }, { ...policy, automatic: false }, { ...policy, indexingMode: "lazy" },
    { ...policy, compositeIndexes: [[...index].reverse()] },
    { ...policy, compositeIndexes: [index.map((entry, position) => position === 3 ? { ...entry, order: "descending" } : entry)] }
  ]) {
    const { options, calls, requests } = fixture({ indexing });
    await assert.rejects(verifyCosmosIndex(options), /apply the Bicep indexing policy/);
    assert.equal(calls.length, 1);
    assert.equal(requests.length, 0);
  }
});

test("Azure Cosmos gate waits for the transformation and fails closed on timeout or invalid progress", async () => {
  const pending = fixture({ progress: ["27", "100"] });
  await verifyCosmosIndex(pending.options);
  assert.deepEqual(pending.sleeps, [10000]);
  assert.equal(pending.requests.length, 3);
  for (const progress of ["0", "101", "invalid"]) {
    const fixtureCase = fixture({ progress: [progress] });
    await assert.rejects(verifyCosmosIndex({ ...fixtureCase.options, attempts: 1 }),
      progress === "0" ? /did not reach 100/ : /invalid index transformation progress/);
    assert.equal(fixtureCase.requests.length, 1);
  }
});

test("Azure Cosmos gate accepts absent progress only when Cosmos executes the ORDER BY and fails closed on access/query errors", async () => {
  const absent = fixture({ progress: [null] });
  await verifyCosmosIndex(absent.options);
  assert.equal(absent.requests.length, 2);
  const empty = fixture({ progress: [null] });
  const fetch = empty.options.fetchImpl;
  empty.options.fetchImpl = async (url, options) => {
    const response = await fetch(url, options);
    return options.method === "POST" ? { ...response, json: async () => ({ Documents: [] }) } : response;
  };
  await verifyCosmosIndex(empty.options);
  const denied = fixture({ progress: [403] });
  await assert.rejects(verifyCosmosIndex(denied.options), /container read failed: HTTP 403/);
  assert.equal(denied.requests.length, 1);
  for (const progress of [null, "100"]) {
    const failed = fixture({ progress: [progress], queryStatus: 400 });
    await assert.rejects(verifyCosmosIndex(failed.options), /ORDER BY probe failed/);
  }
  await assert.rejects(verifyCosmosIndex({ ...config, account: "https://untrusted.test" }), /public-cloud Cosmos account name/);
  await assert.rejects(verifyCosmosIndex({ ...config, resourceGroup: "" }), /AZURE_COSMOS_RESOURCE_GROUP is required/);
});

test("Azure releases require isolated Cosmos readiness before either upload and never deploy infrastructure", async () => {
  const workflow = (await readFile(new URL("../../../.github/workflows/azure-deploy.yml", import.meta.url), "utf8")).replaceAll("\r", "");
  const script = await readFile(new URL("../../azure/verify-cosmos-index.mjs", import.meta.url), "utf8");
  assert.doesNotMatch(script, /if \(import\.meta\.main\)/);
  assert.doesNotMatch(script, /process\.argv/);
  assert.match(workflow, /cp infra\/azure\/deploy\.sh infra\/azure\/verify-release\.mjs infra\/azure\/verify-cosmos-index\.mjs infra\/azure\/run-cosmos-index\.mjs artifacts\/azure\//);
  assert.equal([...workflow.matchAll(/azure\/login@a457da9ea143d694b1b9c7c869ebb04ebe844ef5/g)].length, 2);
  assert.equal([...workflow.matchAll(/id-token: write/g)].length, 2);
  for (const [environment, fallback] of [["preview", "preview-data"], ["production", "data"]]) {
    const job = workflow.split(`  ${environment}:\n`)[1].split("\n  production:")[0];
    assert.match(job, new RegExp(`Authenticate ${environment} Cosmos index readiness[\\s\\S]*?Verify ${environment} Cosmos collaboration index[\\s\\S]*?Deploy Azure ${environment}`));
    assert.match(job, /AZURE_COSMOS_RESOURCE_GROUP: \$\{\{ vars\.AZURE_COSMOS_RESOURCE_GROUP \}\}/);
    assert.match(job, /AZURE_COSMOS_ACCOUNT: \$\{\{ vars\.AZURE_COSMOS_ACCOUNT \}\}/);
    assert.match(job, /node artifacts\/azure\/run-cosmos-index\.mjs/);
    assert.ok(job.includes(`|| '${fallback}'`));
  }
  assert.doesNotMatch(workflow, /az deployment|bicep|cosmosdb sql container create|cosmosdb sql container update/);
});
