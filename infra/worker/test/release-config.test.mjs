import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { configure } from "../configure-release.mjs";

const config = await readFile(new URL("../wrangler.jsonc", import.meta.url), "utf8");
const id = "11111111-2222-4333-8444-555555555555";

test("release config selects only the requested D1 binding and validates origins", () => {
  const preview = configure(config, "preview", id, "https://travel-preview.example.workers.dev", "https://otel.example.test", "synthetic_site_key");
  assert.equal(preview.env.preview.d1_databases[0].database_id, id);
  assert.equal(preview.env.production.d1_databases[0].database_id, "00000000-0000-0000-0000-000000000000");
  assert.equal(preview.env.preview.vars.PUBLIC_ORIGIN, "https://travel-preview.example.workers.dev");
  assert.equal(preview.env.preview.vars.OTEL_ENDPOINT, "https://otel.example.test");
  assert.equal(preview.env.preview.vars.FEEDBACK_TURNSTILE_SITE_KEY, "synthetic_site_key");
  assert.equal(preview.env.production.vars.FEEDBACK_TURNSTILE_SITE_KEY, undefined);
  assert.throws(() => configure(config, "preview", id), /TRAVEL_PREVIEW_ORIGIN/);
  assert.throws(() => configure(config, "production", "00000000-0000-0000-0000-000000000000"), /real Cloudflare D1/);
  assert.throws(() => configure(config, "production", id, "http://travel.jamula.net"), /HTTPS/);
  assert.throws(() => configure(config, "production", id, null, null, "bad key"), /site key/);
});

test("production uses the custom domain and preview remains independently addressable", () => {
  const production = configure(config, "production", id);
  assert.deepEqual(production.env.production.routes, [{ pattern: "travel.jamula.net", custom_domain: true }]);
  assert.equal(production.env.production.workers_dev, false);
  assert.equal(production.env.preview.workers_dev, true);
  assert.equal(production.exports.DataGateway.type, "worker");
  assert.equal(production.env.production.exports.DataGateway.type, "worker");
  assert.equal(production.env.production.exports.TravelApiContainer.container, "travel-api");
  assert.equal(production.env.production.containers[0].name, "travel-api");
  assert.equal(production.env.production.exports.FeedbackGateway.type, "worker");
});
