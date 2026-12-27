import { execFileSync } from "node:child_process";
import assert from "node:assert/strict";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";

const progressHeader = "x-ms-documentdb-collection-index-transformation-progress";
const order = ["/type", "/tripId", "/collaborationActor", "/collaborationCreatedAt", "/collaborationId"];
const synthetic = "00000000-0000-0000-0000-000000000000";
const query = "SELECT TOP 1 VALUE 1 FROM c WHERE c.type = @type AND c.tripId = @trip AND c.collaborationActor = @actor " +
  "ORDER BY c.type ASC,c.tripId ASC,c.collaborationActor ASC,c.collaborationCreatedAt ASC,c.collaborationId ASC";
const headers = token => ({
  Authorization: encodeURIComponent(`type=aad&ver=1.0&sig=${token}`),
  "x-ms-version": "2018-12-31",
  "x-ms-date": new Date().toUTCString()
});

function required(value, name) {
  if (typeof value !== "string" || !value.trim()) throw new Error(`${name} is required`);
  return value;
}

function policyReady(policy) {
  if (policy?.automatic !== true || String(policy.indexingMode).toLowerCase() !== "consistent") return false;
  return Array.isArray(policy.compositeIndexes) && policy.compositeIndexes.some(index =>
    Array.isArray(index) && index.length === order.length && index.every((path, position) =>
      path?.path === order[position] && String(path.order).toLowerCase() === "ascending"));
}

function azure(args) {
  return execFileSync("az", args, { encoding: "utf8", timeout: 20000, stdio: ["ignore", "pipe", "pipe"] }).trim();
}

export async function verifyCosmosIndex({
  resourceGroup, account, database, container, az = azure, attempts = 12,
  sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), log = console
}) {
  resourceGroup = required(resourceGroup, "AZURE_COSMOS_RESOURCE_GROUP");
  account = required(account, "AZURE_COSMOS_ACCOUNT");
  database = required(database, "AZURE_COSMOS_DATABASE");
  container = required(container, "AZURE_COSMOS_CONTAINER");
  if (!/^[a-z][a-z0-9-]{2,43}$/.test(account)) throw new Error("AZURE_COSMOS_ACCOUNT must be an Azure public-cloud Cosmos account name");
  if (!Number.isInteger(attempts) || attempts < 1) throw new Error("At least one readiness attempt is required");
  const policy = JSON.parse(az(["cosmosdb", "sql", "container", "show", "--resource-group", resourceGroup,
    "--account-name", account, "--database-name", database, "--name", container, "--query", "resource.indexingPolicy", "--output", "json"]));
  if (!policyReady(policy))
    throw new Error("Cosmos collaboration composite index is missing or not consistent; apply the Bicep indexing policy to this container before release");

  const token = required(az(["account", "get-access-token", "--resource", "https://cosmos.azure.com", "--query", "accessToken", "--output", "tsv"]),
    "Cosmos data-plane access token");
  const root = `https://${account}.documents.azure.com/dbs/${encodeURIComponent(database)}/colls/${encodeURIComponent(container)}`;
  for (let attempt = 1; attempt <= attempts; attempt++) {
    const response = await fetch(root, {
      headers: { ...headers(token), "x-ms-documentdb-populatequotainfo": "true" }, signal: AbortSignal.timeout(15000)
    });
    if (!response.ok) throw new Error(`Cosmos data-plane container read failed: HTTP ${response.status}`);
    const progress = response.headers.get(progressHeader);
    if (progress !== null && !/^\d+$/.test(progress)) throw new Error("Cosmos returned an invalid index transformation progress value");
    if (progress !== null && Number(progress) > 100) throw new Error("Cosmos returned an invalid index transformation progress value");
    if (progress !== null && Number(progress) < 100) {
      log.log(`Cosmos index transformation: ${progress}% (attempt ${attempt}/${attempts})`);
      if (attempt === attempts) throw new Error("Cosmos index transformation did not reach 100%; rerun after it completes");
      await sleep(10000);
      continue;
    }
    // A missing header is only accepted when Cosmos itself executes the exact production ORDER BY.
    const probe = await fetch(`${root}/docs`, {
      method: "POST", headers: { ...headers(token), "Content-Type": "application/query+json", "x-ms-documentdb-isquery": "true",
        "x-ms-documentdb-partitionkey": '["travel"]' }, signal: AbortSignal.timeout(15000),
      body: JSON.stringify({ query, parameters: [
        { name: "@type", value: "collaboration" }, { name: "@trip", value: synthetic }, { name: "@actor", value: synthetic }
      ] })
    });
    assert.equal(probe.status, 200, "Cosmos collaboration ORDER BY probe failed");
    const result = await probe.json();
    assert.deepEqual(result.Documents, [1], "Cosmos collaboration ORDER BY probe returned an invalid result");
    log.log("Cosmos collaboration composite index and ORDER BY are ready");
    return;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await verifyCosmosIndex({
    resourceGroup: process.env.AZURE_COSMOS_RESOURCE_GROUP, account: process.env.AZURE_COSMOS_ACCOUNT,
    database: process.env.AZURE_COSMOS_DATABASE || "travel", container: process.env.AZURE_COSMOS_CONTAINER
  });
}
