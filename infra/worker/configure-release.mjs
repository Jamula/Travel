import { appendFile, readFile, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { resolve } from "node:path";
import { parse } from "jsonc-parser";
import { canonicalOrigin } from "./src/core.mjs";

const source = new URL("./wrangler.jsonc", import.meta.url);
const output = new URL("./wrangler.release.json", import.meta.url);
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function configure(text, environment, databaseId, origin, telemetry, feedbackSiteKey) {
  if (environment !== "preview" && environment !== "production") throw new Error("Environment must be preview or production.");
  if (!uuid.test(databaseId ?? "") || databaseId === "00000000-0000-0000-0000-000000000000") throw new Error("A real Cloudflare D1 database ID is required.");
  const errors = [];
  const config = parse(text, errors, { allowTrailingComma: true });
  if (errors.length || !config.env?.[environment]) throw new Error("Invalid Wrangler configuration.");
  const selected = config.env[environment];
  selected.d1_databases[0].database_id = databaseId;
  if (!origin) throw new Error(`TRAVEL_${environment.toUpperCase()}_ORIGIN is required for ${environment} deployment.`);
  selected.vars.PUBLIC_ORIGIN = canonicalOrigin(origin);
  if (telemetry) {
    const url = new URL(telemetry);
    if (url.protocol !== "https:" || url.username || url.password || url.search || url.hash)
      throw new Error("OTEL endpoint must be HTTPS without credentials, query or fragment.");
    selected.vars.OTEL_ENDPOINT = telemetry;
  }
  if (feedbackSiteKey) {
    if (!/^[A-Za-z0-9_-]{10,100}$/.test(feedbackSiteKey)) throw new Error("Feedback Turnstile site key is invalid.");
    selected.vars.FEEDBACK_TURNSTILE_SITE_KEY = feedbackSiteKey;
  }
  return config;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  const environment = process.argv[2];
  const config = configure(await readFile(source, "utf8"), environment, process.env.TRAVEL_D1_ID,
    process.env.TRAVEL_PUBLIC_ORIGIN, process.env.TRAVEL_OTEL_ENDPOINT, process.env.TRAVEL_FEEDBACK_TURNSTILE_SITE_KEY);
  await writeFile(output, `${JSON.stringify(config, null, 2)}\n`);
  if (process.env.GITHUB_OUTPUT) await appendFile(process.env.GITHUB_OUTPUT, `origin=${config.env[environment].vars.PUBLIC_ORIGIN}\n`);
}
