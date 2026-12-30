import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const require = createRequire(import.meta.url);
const wrangler = join(dirname(require.resolve("wrangler/package.json")), "bin", "wrangler.js");
const cwd = fileURLToPath(new URL("..", import.meta.url));
const legacy = "0011_m08_tripit.sql";
const renamed = "0014_m08_tripit.sql";
const freshness = "0011_m07_freshness.sql";
const timestamp = "2026-01-01T00:00:00.000Z";

function d1(state, ...args) {
  const result = spawnSync(process.execPath, [wrangler, "d1", ...args, "--local", "--env", "preview", "--persist-to", state], {
    cwd,
    encoding: "utf8",
    timeout: 240_000,
    env: { ...process.env, CI: "true", WRANGLER_SEND_METRICS: "false" },
    windowsHide: true
  });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return result;
}

function apply(state) {
  const result = d1(state, "migrations", "apply", "travel-preview", "--force");
  return result.stdout + result.stderr;
}

function execute(state, ...args) {
  const result = d1(state, "execute", "travel-preview", ...args, "--json");
  return JSON.parse(result.stdout);
}

function verifyLegacyUpgrade(freshnessFirst, t) {
  const stateRoot = join(cwd, ".wrangler");
  mkdirSync(stateRoot, { recursive: true });
  const state = mkdtempSync(join(stateRoot, "travel-d1-"));
  t.after(() => rmSync(state, { recursive: true, force: true }));
  assert.match(apply(state), /0014_m08_tripit\.sql/);

  const seed = join(state, "legacy.sql");
  writeFileSync(seed, `
    UPDATE d1_migrations SET name='${legacy}' WHERE name='${renamed}';
    DELETE FROM schema_migrations WHERE version=14;
    UPDATE schema_migrations SET applied_at='${timestamp}' WHERE version IN (11,12);
    ${freshnessFirst ? "" : `
      DELETE FROM d1_migrations WHERE name='${freshness}';
      DROP TRIGGER m07_reminder_source_schedule;
      DROP TABLE m07_reminder_source_commands;
      DROP TABLE m07_reminder_sources;
      DELETE FROM schema_migrations WHERE version=11;
      INSERT INTO schema_migrations(version,applied_at) VALUES(11,'${timestamp}');
    `}
    INSERT INTO users(id,display_name,created_at) VALUES('owner','Synthetic owner','2026-01-01');
    INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES('trip','synthetic','Synthetic trip','2026-01-01','2026-01-01');
    INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation)
      VALUES('access','trip','owner','access','synthetic-token','synthetic-secret','2027-01-01','2026-01-01',3);
    INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation)
      VALUES('draft','trip','owner','synthetic-provider','{"id":"synthetic"}','2026-01-01','2026-01-01',3);
    INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES('trip','owner',3);
  `);
  assert.equal(execute(state, "--file", seed).every(result => result.success), true);
  const before = execute(state, "--command", `
    SELECT
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${freshness}') AS freshnessCount,
      (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='m07_reminder_sources') AS freshnessTable,
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${legacy}') AS legacyCount,
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${renamed}') AS renamedCount,
      (SELECT applied_at FROM schema_migrations WHERE version=11) AS freshnessAt,
      (SELECT COUNT(*) FROM schema_migrations WHERE version=14) AS renamedVersion
  `);
  assert.equal(before[0].success, true);
  assert.deepEqual(before[0].results, [{
    freshnessCount: Number(freshnessFirst),
    freshnessTable: Number(freshnessFirst),
    legacyCount: 1,
    renamedCount: 0,
    freshnessAt: timestamp,
    renamedVersion: 0
  }]);

  const pending = apply(state);
  assert.match(pending, /0014_m08_tripit\.sql/);
  assert.match(pending, freshnessFirst ? /applying 1 migration\(s\)/ : /applying 2 migration\(s\)/);
  if (freshnessFirst) {
    assert.doesNotMatch(pending, /0011_m07_freshness\.sql/);
  } else {
    assert.match(pending, /0011_m07_freshness\.sql/);
    assert.ok(pending.indexOf(freshness) < pending.indexOf(renamed));
  }
  assert.doesNotMatch(pending, /0012_m02_itinerary_editor\.sql/);
  assert.match(apply(state), /No migrations to apply/);

  const results = execute(state, "--command", `
    SELECT
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${legacy}') AS legacyCount,
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${renamed}') AS renamedCount,
      (SELECT COUNT(*) FROM d1_migrations WHERE name='${freshness}') AS freshnessCount,
      (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='m07_reminder_sources') AS freshnessTable,
      (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='m07_reminder_source_commands') AS freshnessCommands,
      (SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='m07_reminder_source_schedule') AS freshnessTrigger,
      (SELECT COUNT(*) FROM schema_migrations WHERE version IN (11,12,14)) AS versionCount,
      (SELECT applied_at FROM schema_migrations WHERE version=11) AS freshnessAt,
      (SELECT applied_at FROM schema_migrations WHERE version=12) AS itineraryAt,
      (SELECT token FROM tripit_state WHERE id='access') AS token,
      (SELECT secret FROM tripit_state WHERE id='access') AS secret,
      (SELECT generation FROM tripit_state WHERE id='access') AS stateGeneration,
      (SELECT payload FROM tripit_drafts WHERE id='draft') AS payload,
      (SELECT generation FROM tripit_generation WHERE trip_id='trip') AS generation
  `);
  assert.equal(results.length, 1);
  assert.equal(results[0].success, true);
  assert.deepEqual(results[0].results, [{
    legacyCount: 1,
    renamedCount: 1,
    freshnessCount: 1,
    freshnessTable: 1,
    freshnessCommands: 1,
    freshnessTrigger: 1,
    versionCount: 3,
    freshnessAt: timestamp,
    itineraryAt: timestamp,
    token: "synthetic-token",
    secret: "synthetic-secret",
    stateGeneration: 3,
    payload: '{"id":"synthetic"}',
    generation: 3
  }]);
}

test("Wrangler reapplies the renamed TripIt migration once when M07 is present", t => verifyLegacyUpgrade(true, t));
test("Wrangler reapplies the renamed TripIt migration once when M07 is absent", t => verifyLegacyUpgrade(false, t));
