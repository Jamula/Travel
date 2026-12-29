import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";

const source = path => readFile(new URL(path, import.meta.url), "utf8");

test("both Cosmos containers share exact ascending reminder and collaboration indexes with the API and emulator", async () => {
  const bicep = await source("../../azure/main.bicep");
  const policy = bicep.match(/var cosmosIndexingPolicy = \{([\s\S]*?)\n\}/)[1];
  assert.equal([...bicep.matchAll(/indexingPolicy: cosmosIndexingPolicy/g)].length, 2);
  assert.match(policy, /automatic: true/);
  assert.match(policy, /indexingMode: 'consistent'/);
  assert.match(policy, /includedPaths:\s*\[\s*\{\s*path: '\/\*'/);
  assert.match(policy, /excludedPaths:\s*\[\s*\{\s*path: '\/data\/\?'/);
  const indexes = [...policy.matchAll(/\[\s*(\{ path:[^\]]+)\]/g)].map(match =>
    [...match[1].matchAll(/\{ path: '([^']+)', order: '([^']+)' \}/g)].map(path => [path[1], path[2]]));
  assert.deepEqual(indexes, [
    ["/type", "/reminderState", "/reminderDueAt", "/reminderId"],
    ["/type", "/reminderState", "/reminderClaimedAt", "/reminderId"],
    ["/type", "/tripId", "/reminderState", "/reminderDueAt", "/reminderId"],
    ["/type", "/tripId", "/reminderState", "/reminderClaimedAt", "/reminderId"],
    ["/type", "/tripId", "/collaborationActor", "/collaborationCreatedAt", "/collaborationId"],
  ].map(index => index.map(path => [path, "ascending"])));

  const api = await source("../../../src/Travel.Api/Data/CosmosGateway.cs");
  assert.match(api, /ORDER BY c\.type ASC," \+ \(tripId is null \? "" : "c\.tripId ASC,"\) \+ "c\.reminderState ASC,c\."\s*\+ field \+ " ASC,c\.reminderId ASC"/);
  assert.match(api, /var field = interrupted \? "reminderClaimedAt" : "reminderDueAt"/);
  assert.match(api, /ORDER BY c\.type ASC,c\.tripId ASC,c\.collaborationActor ASC,c\.collaborationCreatedAt ASC,c\.collaborationId ASC/);
  const local = await source("../../../src/Travel.Api/Data/CosmosIndexing.cs");
  for (const field of ["/type", "/tripId", "/reminderState", "/reminderDueAt", "/reminderClaimedAt", "/reminderId",
    "/collaborationActor", "/collaborationCreatedAt", "/collaborationId"])
    assert.ok(local.includes(`"${field}"`), field);
});

test("Aspire applies matching indexes to new and retained containers before the API can start", async () => {
  const app = await source("../../../src/Travel.AppHost/Program.cs");
  const local = await source("../../../src/Travel.Api/Data/CosmosIndexing.cs");
  assert.match(app, /RunAsEmulator\(emulator => emulator\.WithDataVolume\("travel-cosmos"\)\)/);
  assert.match(app, /database\.AddContainer\("data", "\/partitionKey"\)/);
  assert.match(app, /data\.Resource\.ContainerProperties\.IndexingPolicy = CosmosIndexing\.CreatePolicy\(\)/);
  assert.match(app, /if \(builder\.ExecutionContext\.IsRunMode\)/);
  assert.match(app, /cosmos\.OnResourceReady\(async[\s\S]*?CosmosIndexing\.EnsureContainerAsync\(client, database\.Resource\.DatabaseName, data\.Resource\.ContainerProperties, token\)/);
  assert.match(app, /\.WithReference\(cosmos\)\s*\.WaitFor\(cosmos\)/);
  assert.match(local, /CreateContainerIfNotExistsAsync\(desired/);
  assert.match(local, /if \(Apply\(response\.Resource\)\)\s*await container\.ReplaceContainerAsync\(response\.Resource/);
  assert.match(local, /x-ms-documentdb-collection-index-transformation-progress/);
  assert.match(local, /PopulateQuotaInfo = true/);
});
