import { randomUUID } from "node:crypto";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { isDeepStrictEqual } from "node:util";

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const token = /^[A-Za-z0-9_-]{43}$/;
const build = /^[0-9a-f]{64}$/i;
const prefix = "m03-synthetic-";
const privateFields = ["bookingReference", "privateDocument", "travelerName", "documents", "objectKey", "url", "sourceUrl", "documentUrl"];
const privateValues = ["M03-BOOKING-SENTINEL", "M03-DOCUMENT-SENTINEL", "M03-PII-SENTINEL", "SG-TEST-R1", "SG-TEST-R2"];
const privateKeys = new Set(privateFields.map(field => field.toLowerCase()));
const tripSettings = ["budget", "currency", "timeZone", "preferences", "travelerPreferences"];
const archiveFields = ["tripId", "slug", "title", "startDate", "endDate", "archivedAt", "memories", "lessons", "itinerary", "reservations", "sources"];
const archiveEntryFields = ["id", "kind", "title", "body", "createdAt", "updatedAt"];
const archiveItineraryFields = ["id", "key", "title", "kind", "status", "sourceReference", "localDate", "startsAtUtc", "endsAtUtc", "timeZone", "dateOnly", "position"];
const reservationFields = ["id", "key", "title", "category", "status", "sourceReference", "startsAtUtc", "endsAtUtc", "timeZone"];
const sourceFields = ["id", "key", "reference", "type", "status", "freshness", "confirmed", "stale", "lastVerifiedAt", "checkedAt"];
const archiveSourceFields = [...sourceFields, "maxAgeSeconds"];
const dashboardGroups = ["upcoming", "active", "archived", "unscheduled", "past"];
const dashboardPaths = ["/api/v1/trips", "/api/v1/trips/dashboard", "/api/v1/dashboard"];
const dashboardKeys = new Set(["trips", ...dashboardGroups]);
const summaryKeys = new Set(["id", "slug", "title", "revision", "role", "startDate", "endDate", "archivedAt", "state", "status",
  "budget", "currency", "timeZone", "preferences", "travelerPreferences"]);
const requiredSummaryFields = ["slug", "title", "revision", "role", "state", "status"];
const optionalSummaryFields = ["startDate", "endDate", "archivedAt", "budget", "currency", "timeZone", "preferences", "travelerPreferences"];
const preferenceKeys = new Set(["dietary", "dietarypreferences", "accessibility", "pace", "interests", "transport",
  "transportation", "seating", "activity", "activities", "language", "notes"]);
const configuration = [
  ["M03_PUBLIC_ORIGIN", "origin"], ["M03_BUILD_ID", "buildId"], ["M03_A_TRIP_ID", "tripA"], ["M03_B_TRIP_ID", "tripB"],
  ["M03_A_SESSION", "accountA", "session"], ["M03_A_CSRF", "accountA", "csrf"],
  ["M03_B_SESSION", "accountB", "session"], ["M03_B_CSRF", "accountB", "csrf"],
];

function canonicalUuid(value) {
  if (typeof value !== "string" || !uuid.test(value)) throw new Error("A UUID is required");
  let canonical = "";
  for (const character of value) {
    switch (character) {
      case "0": canonical += "0"; break; case "1": canonical += "1"; break; case "2": canonical += "2"; break; case "3": canonical += "3"; break;
      case "4": canonical += "4"; break; case "5": canonical += "5"; break; case "6": canonical += "6"; break; case "7": canonical += "7"; break;
      case "8": canonical += "8"; break; case "9": canonical += "9"; break; case "a": case "A": canonical += "a"; break; case "b": case "B": canonical += "b"; break;
      case "c": case "C": canonical += "c"; break; case "d": case "D": canonical += "d"; break; case "e": case "E": canonical += "e"; break;
      case "f": case "F": canonical += "f"; break; case "-": canonical += "-"; break; default: throw new Error("A UUID is required");
    }
  }
  return canonical;
}

export function missingM03Configuration(options) {
  return configuration.filter(([, ...keys]) => {
    const value = keys.reduce((current, key) => current?.[key], options);
    return typeof value !== "string" || value.trim() === "";
  }).map(([name]) => name);
}

export async function verifyM03({
  origin, buildId, tripA, tripB, accountA, accountB, mutate = false, fetchImpl = fetch,
  sleep = ms => new Promise(resolve => setTimeout(resolve, ms)),
}) {
  const check = (value, message) => { if (!value) throw new Error(message); };
  const missing = missingM03Configuration({ origin, buildId, tripA, tripB, accountA, accountB });
  check(missing.length === 0, `Missing M03 configuration: ${missing.join(", ")}`);
  const account = (value, name) => {
    check(value && typeof value.session === "string" && token.test(value.session) &&
      typeof value.csrf === "string" && token.test(value.csrf), `${name}: valid protected session and CSRF are required`);
    return value;
  };
  check(typeof origin === "string" && origin.length > 0, "M03_PUBLIC_ORIGIN is required");
  let url;
  try { url = new URL(origin); } catch { throw new Error("M03_PUBLIC_ORIGIN must be an HTTPS origin"); }
  check(url.protocol === "https:" && !url.username && !url.password && url.pathname === "/" && !url.search && !url.hash && !url.port,
    "M03_PUBLIC_ORIGIN must be an HTTPS origin without credentials, path, query or fragment");
  let root;
  switch (url.hostname) {
    case "travel.jamula.net": root = "https://travel.jamula.net"; break;
    case "blue-flower-061bd8910.5.azurestaticapps.net": root = "https://blue-flower-061bd8910.5.azurestaticapps.net"; break;
    case "lively-beach-0225d8e10.6.azurestaticapps.net": root = "https://lively-beach-0225d8e10.6.azurestaticapps.net"; break;
    default: throw new Error("M03_PUBLIC_ORIGIN must be an approved Travel production or preview origin");
  }
  check(typeof buildId === "string" && build.test(buildId), "M03_BUILD_ID must be the 64-character deployed revision");
  for (const [name, id] of [["M03_A_TRIP_ID", tripA], ["M03_B_TRIP_ID", tripB]])
    check(typeof id === "string" && uuid.test(id), `${name} must be a UUID`);
  tripA = canonicalUuid(tripA); tripB = canonicalUuid(tripB);
  check(tripA.toLowerCase() !== tripB.toLowerCase(), "The synthetic trips must be distinct");
  accountA = account(accountA, "M03_A"); accountB = account(accountB, "M03_B");
  check(accountA.session !== accountB.session && accountA.csrf !== accountB.csrf, "The synthetic accounts must have distinct credentials");
  check(typeof mutate === "boolean", "M03 mutation mode must be boolean");
  check(typeof sleep === "function", "M03 retry sleep must be a function");

  const call = async (actor, path, method = "GET", body, raw = false) => {
    const headers = { Accept: "application/json" };
    if (actor) headers.Cookie = `__Host-travel_session=${actor.session}; __Host-travel_csrf=${actor.csrf}`;
    if (method !== "GET") {
      headers.Origin = root;
      headers["X-Travel-CSRF"] = actor.csrf;
      if (body !== undefined) headers["Content-Type"] = typeof body === "string" ? "application/octet-stream" : "application/json";
    }
    for (let attempt = 0; attempt < 3; attempt++) {
      let response;
      try { response = await fetchImpl(`${root}${path}`, { method, headers, ...(body === undefined ? {} : { body: typeof body === "string" ? body : JSON.stringify(body) }),
        redirect: "manual", signal: AbortSignal.timeout(10000) }); }
      catch {
        if (method === "GET" && attempt < 2) { await sleep(1000); continue; }
        throw new Error("M03 request failed");
      }
      if (method === "GET" && (response.status === 429 || response.status === 503) && attempt < 2) {
        await sleep(1000); continue;
      }
      let data;
      try { data = raw ? await response.text() : await response.json(); } catch { data = null; }
      return { status: response.status, data };
    }
  };
  const status = (result, expected, label) => {
    if (result.status !== expected) {
      const error = new Error(`${label}: expected HTTP ${expected}, got ${result.status}`);
      error.status = result.status;
      throw error;
    }
  };
  const request = async (actor, path, expected, label, method = "GET", body, raw = false) => {
    const result = await call(actor, path, method, body, raw);
    status(result, expected, label);
    return result.data;
  };
  const validId = value => typeof value === "string" && uuid.test(value);
  const id = (value, label) => { check(validId(value), `${label}: expected a UUID`); return value; };
  const tripPath = trip => `/api/v1/trips/${trip}`;
  const templatePath = template => `/api/v1/templates/${template}`;
  const sameId = (value, expected, label) => check(typeof value === "string" && value.toLowerCase() === expected.toLowerCase(), `${label}: unexpected identifier`);
  const sameSummary = (value, expected, label) => {
    check(value !== null && typeof value === "object" && !Array.isArray(value), `${label}: invalid trip summary`);
    id(value.id, `${label}: trip summary`);
    sameId(value.id, expected.id, `${label}: trip summary`);
    check(typeof expected.title === "string" && expected.title.trim().length > 0 &&
      typeof expected.slug === "string" && expected.slug.trim().length > 0 &&
      Number.isInteger(expected.revision) && expected.revision > 0 && ["owner", "editor", "viewer"].includes(expected.role) &&
      dashboardGroups.includes(expected.state) && expected.status === expected.state, `${label}: invalid protected trip summary`);
    for (const field of requiredSummaryFields)
      check(Object.hasOwn(value, field) && isDeepStrictEqual(value[field], expected[field]), `${label}: summary ${field} differs from protected trip`);
    for (const field of optionalSummaryFields)
      check(isDeepStrictEqual(value[field] ?? null, expected[field] ?? null), `${label}: summary ${field} differs from protected trip`);
  };
  const sameSettings = (value, expected, label) => {
    for (const key of tripSettings)
      check(isDeepStrictEqual(value?.[key] ?? null, expected?.[key] ?? null), `${label}: ${key} changed`);
  };
  const list = async (actor, label) => {
    const data = await request(actor, "/api/v1/trips", 200, label);
    check(Array.isArray(data?.trips), `${label}: missing trips`);
    return data.trips;
  };
  const trip = async (actor, target, label) => request(actor, tripPath(target), 200, label);
  const entries = async (actor, target, label) => {
    const data = await request(actor, `${tripPath(target)}/template-entries`, 200, label);
    check(Array.isArray(data?.entries), `${label}: missing entries`);
    return data.entries;
  };
  const itinerary = async (actor, target, label) => {
    const data = await request(actor, `${tripPath(target)}/itinerary`, 200, label);
    check(Array.isArray(data?.itinerary), `${label}: missing itinerary`);
    return data.itinerary;
  };
  const template = async (actor, target, label) => {
    const data = await request(actor, templatePath(target), 200, label);
    check(Array.isArray(data?.entries), `${label}: missing entries`);
    return data;
  };
  const noPrivateFields = (data, label) => {
    const unsafe = (value, parent) => {
      if (Array.isArray(value)) return value.some(child => unsafe(child, parent));
      if (value !== null && typeof value === "object")
        return Object.entries(value).some(([key, child]) => {
          const normalized = key.toLowerCase().replaceAll("_", "");
          return privateKeys.has(normalized) || parent === "reservations" && normalized === "reference" || unsafe(child, normalized);
        });
      return typeof value === "string" && privateValues.some(sentinel => value.includes(sentinel));
    };
    check(!unsafe(data), `${label}: private sentinel leaked`);
  };
  const sameItinerary = (rows, expected, label) => {
    check(Array.isArray(rows) && rows.length === expected.length && rows.every((row, index) => {
      const original = expected[index];
      return row && ["id", "key", "title", "kind", "status", "sourceReference", "position", "localDate", "startsAtUtc", "endsAtUtc",
        "timeZone", "dateOnly"].every(field => Object.hasOwn(row, field)) &&
        row.id === original.id && row.key === original.key && row.title === original.title && row.kind === original.kind &&
        row.status === original.status && row.sourceReference === original.sourceReference && row.position === original.position &&
        row.localDate === (original.dateOnly ? original.day : null) && row.startsAtUtc === original.startsAtUtc && row.endsAtUtc === original.endsAtUtc &&
        row.timeZone === original.timeZone && row.dateOnly === original.dateOnly;
    }), `${label}: itinerary IDs or retained fields changed`);
  };
  const sameTemplateItinerary = (rows, expected, label) => {
    check(Array.isArray(rows) && rows.length === expected.length && rows.every((row, index) =>
      row?.id === expected[index].id), `${label}: template itinerary IDs changed`);
    const fields = ["id", "key", "title", "kind", "status", "sourceId", "sourceReference", "reservationId", "position",
      "day", "startsAtUtc", "endsAtUtc", "timeZone", "dateOnly"];
    check(rows.every((row, index) => fields.every(field => Object.hasOwn(row, field) && Object.hasOwn(expected[index], field) &&
      row[field] === expected[index][field])),
      `${label}: template itinerary retained fields changed`);
  };
  const sameRecords = (rows, expected, label) => {
    check(Array.isArray(rows) && isDeepStrictEqual(rows, expected), `${label}: records changed`);
  };
  const sameRetainedRows = (rows, expected, fields, label, optionalFields = []) => {
    check(Array.isArray(rows) && Array.isArray(expected) && rows.length === expected.length &&
      rows.every(row => row && typeof row.id === "string") && new Set(rows.map(row => row.id)).size === rows.length &&
      expected.every(original => original && typeof original.id === "string") &&
      new Set(expected.map(row => row.id)).size === expected.length, `${label}: IDs or record count changed`);
    const byId = new Map(expected.map(row => [row.id, row]));
    for (const row of rows) {
      const original = byId.get(row.id);
      check(original && fields.every(field => Object.hasOwn(row, field) &&
        (!Object.hasOwn(original, field) ? optionalFields.includes(field) : isDeepStrictEqual(row[field], original[field]))),
        `${label}: IDs or retained fields changed`);
    }
  };
  const sameReservations = (rows, expected, label) => sameRetainedRows(rows, expected, reservationFields, label);
  // The import source list omits maxAgeSeconds; require it in snapshots and compare it across them.
  const sameSources = (rows, expected, label) => sameRetainedRows(rows, expected, archiveSourceFields, label, ["maxAgeSeconds"]);
  const noTripSettings = (data, label) => {
    check(data !== null && typeof data === "object" && tripSettings.every(field => !Object.hasOwn(data, field)),
      `${label}: trip settings leaked`);
  };
  const fields = (data, expected, label) => {
    check(data !== null && typeof data === "object" && !Array.isArray(data) &&
      Object.keys(data).every(field => expected.includes(field)), `${label}: unexpected fields`);
    check(expected.every(field => Object.hasOwn(data, field)), `${label}: missing fields`);
  };
  const archiveShape = (data, label, exported = false, requireCollections = false) => {
    noPrivateFields(data, label);
    noTripSettings(data, label);
    const expected = exported ? [...archiveFields, "format", "version"] :
      Object.hasOwn(data ?? {}, "id") ? [...archiveFields, "id"] : archiveFields;
    fields(data, requireCollections ? expected : expected.filter(field =>
      !["itinerary", "reservations", "sources"].includes(field) || Object.hasOwn(data ?? {}, field)), label);
    if (Object.hasOwn(data, "id")) sameId(data.id, data.tripId, label);
    for (const key of ["memories", "lessons"]) {
      check(Array.isArray(data[key]), `${label}: missing ${key}`);
      for (const row of data[key]) fields(row, archiveEntryFields, `${label} ${key}`);
    }
    for (const [key, allowed] of [["itinerary", archiveItineraryFields], ["reservations", reservationFields], ["sources", archiveSourceFields]]) {
      if (!Object.hasOwn(data, key)) continue;
      check(Array.isArray(data[key]), `${label}: missing ${key}`);
      for (const row of data[key]) fields(row, allowed, `${label} ${key}`);
    }
  };
  const archiveMetadata = (data, target, label) => {
    sameId(data.tripId, target.id, label);
    for (const field of ["slug", "title", "startDate", "endDate", "archivedAt"])
      check(Object.hasOwn(target, field) && isDeepStrictEqual(data[field], target[field]), `${label}: ${field} changed`);
    check(typeof data.archivedAt === "string" && data.archivedAt.length > 0, `${label}: archive timestamp missing`);
  };
  const crossTrip = (data, foreign, target, own, label, dashboard = false, trusted = new Map()) => {
    const escape = value => value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    const ids = [target, target.replaceAll("-", "")].map(marker =>
      new RegExp(`(?<![0-9a-f])${escape(marker)}(?![0-9a-f])`, "i"));
    const slug = new RegExp(`(?<![a-z0-9-])${escape(foreign.slug)}(?![a-z0-9-])`, "i");
    const title = typeof foreign.title === "string" && foreign.title.trim().length > 0 ? foreign.title.trim() : null;
    const titleMarker = title?.toLowerCase();
    const titlePattern = titleMarker && new RegExp(`(?<![\\p{L}\\p{N}\\p{M}_])${escape(titleMarker)}(?![\\p{L}\\p{N}\\p{M}_])`, "iu");
    const summary = path => dashboard ? path.length === 2 && dashboardKeys.has(path[0]) && typeof path[1] === "number" : path.length === 0;
    const ownFor = path => dashboard && summary(path) && validId(data[path[0]]?.[path[1]]?.id) ?
      trusted.get(data[path[0]][path[1]].id.toLowerCase()) ?? {} : own;
    const schemaKey = (key, path) => dashboard && path.length === 1 && dashboardKeys.has(key) ||
      summary(path.slice(0, -1)) && summaryKeys.has(key) ||
      ["preferences", "travelerPreferences"].includes(path.at(-2)) && summary(path.slice(0, -2)) &&
      preferenceKeys.has(key.toLowerCase());
    const enumValue = (key, value) => (key === "state" || key === "status") && dashboardGroups.includes(value) ||
      key === "role" && ["owner", "editor", "viewer"].includes(value);
    const authorizedSummaryValue = (key, value, owner) => {
      if (typeof owner?.[key] !== "string") return false;
      if (["slug", "timeZone"].includes(key)) return value.toLowerCase() === owner[key].toLowerCase();
      return ["currency", "startDate", "endDate", "archivedAt"].includes(key) && value === owner[key];
    };
    const matches = (value, key, path) => {
      if (typeof value !== "string") return false;
      const text = value.toLowerCase();
      if (ids.some(marker => marker.test(text)) || slug.test(text)) return true;
      if (titleMarker === undefined || key && schemaKey(value, path)) return false;
      const parent = path.slice(0, -1);
      const owner = ownFor(parent);
      const ownTitle = typeof owner?.title === "string" ? owner.title.trim().toLowerCase() : null;
      return titleMarker !== ownTitle && (key || text.trim() !== ownTitle) &&
        (key || !summary(parent) || !enumValue(path.at(-1), value) && !authorizedSummaryValue(path.at(-1), value, owner)) &&
        titlePattern.test(text);
    };
    const unsafe = (value, path = []) => {
      if (Array.isArray(value)) return value.some((child, index) => unsafe(child, [...path, index]));
      if (value !== null && typeof value === "object")
        return Object.entries(value).some(([key, child]) => matches(key, true, [...path, key]) || unsafe(child, [...path, key]));
      return matches(value, false, path);
    };
    check(!unsafe(data), `${label}: inaccessible trip disclosed`);
  };
  const dashboard = async (actor, path, label) => {
    const data = await request(actor, path, 200, label);
    check(Array.isArray(data?.trips), `${label}: missing trips`);
    for (const group of dashboardGroups) check(Array.isArray(data[group]), `${label}: missing ${group} list`);
    noPrivateFields(data, label);
    return data;
  };
  const crossDashboard = async (actor, own, target, foreign, otherTarget, memberships, label) => {
    check(dashboardGroups.includes(own?.state), `${label}: invalid or missing authorized trip state`);
    const trusted = new Map([[target.toLowerCase(), own]]);
    for (const path of dashboardPaths) {
      const routeLabel = path === dashboardPaths[0] ? label : `${label} ${path}`;
      const data = await dashboard(actor, path, routeLabel);
      shownOnce(data.trips, target, `${routeLabel} trips`, routeLabel);
      hidden(data.trips, otherTarget, routeLabel);
      for (const group of dashboardGroups) {
        if (group === own.state) shownOnce(data[group], target, `${routeLabel} group ${group}`, routeLabel);
        else check(!visible(data[group], target), `${routeLabel}: authorized trip duplicated in unexpected group ${group}`);
        hidden(data[group], otherTarget, routeLabel);
      }
      const canonical = new Map();
      for (const rows of [data.trips, ...dashboardGroups.map(group => data[group])]) for (const row of rows) {
        id(row?.id, `${routeLabel}: dashboard trip`);
        const key = row.id.toLowerCase();
        if (!trusted.has(key)) {
          const result = await call(actor, tripPath(row.id));
          check(result.status === 200, `${routeLabel}: dashboard trip is not authorized`);
          sameId(result.data?.id, row.id, `${routeLabel}: dashboard trip`);
          check(["owner", "editor", "viewer"].includes(result.data?.role), `${routeLabel}: dashboard trip role is invalid`);
          noPrivateFields(result.data, routeLabel);
          crossTrip(result.data, foreign, otherTarget, result.data, routeLabel);
          trusted.set(key, result.data);
        }
        if (rows === data.trips) {
          check(!canonical.has(key), `${routeLabel}: dashboard trip duplicated in trips`);
          canonical.set(key, row);
        }
      }
      crossTrip(data, foreign, otherTarget, own, routeLabel, true, trusted);
      for (const rows of [data.trips, ...dashboardGroups.map(group => data[group])]) for (const row of rows)
        sameSummary(row, trusted.get(row.id.toLowerCase()), routeLabel);
      for (const [key, row] of canonical) {
        if (key === target.toLowerCase()) continue;
        for (const group of dashboardGroups) {
          const matches = data[group].filter(item => item.id.toLowerCase() === key).length;
          check(matches === (group === row.state ? 1 : 0), `${routeLabel}: dashboard trip missing or duplicated in group ${group}`);
        }
      }
      for (const group of dashboardGroups) for (const row of data[group])
        check(canonical.has(row.id.toLowerCase()), `${routeLabel}: dashboard trip missing from trips`);
      check(canonical.size === memberships.length && memberships.every(row => canonical.get(row.id.toLowerCase())?.role === row.role),
        `${routeLabel}: dashboard trips do not match session memberships`);
    }
  };
  const unique = (values, label) => {
    check(values.every(validId) && new Set(values.map(value => value.toLowerCase())).size === values.length, `${label}: expected distinct UUIDs`);
  };
  const expectedEntries = (rows, label) => {
    check(rows.length === 2 && rows[0]?.title === "Synthetic museum" && rows[0]?.dayOffset === 1 &&
      rows[0]?.sortOrder === 1 && rows[1]?.title === "Synthetic park" && rows[1]?.dayOffset === 0 && rows[1]?.sortOrder === 2,
      `${label}: unexpected entries`);
    for (const row of rows) noPrivateFields(row, label);
  };
  const expectedItinerary = (rows, label) => {
    check(rows.length === 2 && rows[0]?.title === "Synthetic museum" && rows[0]?.day === "2099-06-11" &&
      rows[1]?.title === "Synthetic park" && rows[1]?.day === "2099-06-10" &&
      rows.every((row, index) => row.position === index + 1 && row.dateOnly === true && row.status === "optional" &&
        row.sourceReference === "template" && row.reservationId === null), `${label}: unexpected itinerary`);
    for (const row of rows) noPrivateFields(row, label);
  };
  const roles = (data, label) => {
    check(Array.isArray(data?.members), `${label}: missing members`);
    return data.members;
  };
  const sessionTrips = async (actor, label) => {
    const data = await request(actor, "/api/v1/auth/session/trips", 200, label);
    check(data !== null && typeof data === "object" && Object.keys(data).length === 1 && Array.isArray(data.trips),
      `${label}: expected only a trips array`);
    const rows = data.trips;
    check(rows.every(row => row !== null && typeof row === "object" && Object.keys(row).length === 2 &&
      Object.hasOwn(row, "id") && Object.hasOwn(row, "role") && validId(row.id) &&
      ["owner", "editor", "viewer"].includes(row.role)) && new Set(rows.map(row => row.id.toLowerCase())).size === rows.length,
      `${label}: expected distinct trip IDs and roles without extra data`);
    // Configured trips have dedicated role checks; any other advertised membership must be authorized here.
    for (const row of rows.filter(row => ![tripA, tripB].some(target => target.toLowerCase() === row.id.toLowerCase()))) {
      const result = await call(actor, tripPath(row.id));
      check(result.status === 200 && validId(result.data?.id) && result.data.id.toLowerCase() === row.id.toLowerCase() &&
        result.data.role === row.role,
        `${label}: advertised membership is not authorized`);
    }
    return rows;
  };
  const sessionRole = (rows, target) => rows.find(row => row.id.toLowerCase() === target.toLowerCase())?.role;
  const sessionAccess = (rows, target, expected, label) =>
    check(sessionRole(rows, target) === expected, `${label}: unexpected session trip role`);
  const memberRole = (data, userId, label) => {
    const member = roles(data, label).find(row => row.userId?.toLowerCase() === userId.toLowerCase());
    check(member, `${label}: member missing`);
    return member.role;
  };
  const memberPath = (target, userId) => `${tripPath(target)}/members/${userId}`;
  const archivePath = (target, action) => `${tripPath(target)}/archive${action ? `/${action}` : ""}`;
  const settings = (actor, target, revision, values, expected, label) =>
    request(actor, `${tripPath(target)}/settings`, expected, label, "PATCH", { revision, ...values });
  const lifecycle = (actor, target, action, revision, expected, label) =>
    request(actor, `${tripPath(target)}/${action}`, expected, label, "POST", { revision });
  const visible = (rows, target) => rows.some(row => typeof row?.id === "string" && row.id.toLowerCase() === target.toLowerCase());
  const hidden = (rows, target, label) => check(!visible(rows, target), `${label}: inaccessible trip disclosed`);
  const shown = (rows, target, label) => check(visible(rows, target), `${label}: authorized trip missing`);
  const shownOnce = (rows, target, location, label) => {
    shown(rows, target, label);
    check(rows.filter(row => typeof row?.id === "string" && row.id.toLowerCase() === target.toLowerCase()).length === 1,
      `${location}: authorized trip duplicated`);
  };
  const denial = (result, label) => {
    status(result, 404, label);
    check(isDeepStrictEqual(result.data, { error: { code: "not_found", message: "The resource was not found." } }),
      `${label}: expected generic not-found error without extra data`);
    return result.data;
  };
  const archive = async (target, label) => {
    const current = await trip(accountA, target, label);
    if (current.state === "archived") return;
    await lifecycle(accountA, target, "archive", current.revision, 200, label);
  };
  const evidence = [];
  const record = label => { evidence.push(label); };

  const live = await request(null, "/api/live", 200, "Azure liveness");
  check(live?.status === "alive" && typeof live.buildId === "string" && live.buildId.toLowerCase() === buildId.toLowerCase(),
    "Azure liveness: deployed revision does not match M03_BUILD_ID");
  record("deployed revision matches");
  const health = await request(accountA, "/api/v1/health", 200, "Persistence readiness");
  check(health?.status === "ok", "Persistence readiness: expected status ok");
  const sessionA = await request(accountA, "/api/v1/auth/session", 200, "Synthetic account A session");
  const sessionB = await request(accountB, "/api/v1/auth/session", 200, "Synthetic account B session");
  for (const [session, actor, label] of [[sessionA, accountA, "A"], [sessionB, accountB, "B"]]) {
    id(session?.userId, `Synthetic account ${label}`); id(session?.sessionId, `Synthetic account ${label} session`);
    check(session.csrfToken === actor.csrf, `Synthetic account ${label}: CSRF does not match`);
    check(session.isOwner === false, `Synthetic account ${label}: global operator sessions are not permitted`);
  }
  check(sessionA.userId.toLowerCase() !== sessionB.userId.toLowerCase(), "The synthetic accounts must be distinct");
  const sourceA = await trip(accountA, tripA, "Synthetic trip A");
  const sourceB = await trip(accountB, tripB, "Synthetic trip B");
  const initialMembershipsA = await sessionTrips(accountA, "A session trips");
  const initialMembershipsB = await sessionTrips(accountB, "B session trips");
  sessionAccess(initialMembershipsA, tripA, "owner", "A session trips");
  sessionAccess(initialMembershipsA, tripB, undefined, "A session trips foreign");
  sessionAccess(initialMembershipsB, tripB, "owner", "B session trips");
  sessionAccess(initialMembershipsB, tripA, undefined, "B session trips foreign");
  for (const [source, target, label] of [[sourceA, tripA, "A"], [sourceB, tripB, "B"]]) {
    sameId(source?.id, target, `Synthetic trip ${label}`);
    check(typeof source.slug === "string" && source.slug.startsWith(prefix) && source.slug.length > prefix.length &&
      source.role === "owner", `Synthetic trip ${label}: dedicated m03-synthetic- slug and owner role required`);
    check(dashboardGroups.includes(source.state), `${label} dashboard: invalid or missing authorized trip state`);
    noPrivateFields(source, `Synthetic trip ${label}`);
  }
  check(sourceA.slug !== sourceB.slug, "The synthetic trip slugs must be distinct");
  crossTrip(sourceA, sourceB, tripB, sourceA, "Synthetic trip A");
  crossTrip(sourceB, sourceA, tripA, sourceB, "Synthetic trip B");
  for (const [actor, source, target, foreign, otherTarget, label] of [
    [accountA, sourceA, tripA, sourceB, tripB, "A"], [accountB, sourceB, tripB, sourceA, tripA, "B"],
  ]) {
    const details = await request(actor, `${tripPath(target)}/details`, 200, `Synthetic trip ${label} details`);
    sameId(details?.id, target, `Synthetic trip ${label} details`);
    check(details.role === "owner", `Synthetic trip ${label} details: owner role required`);
    noPrivateFields(details, `Synthetic trip ${label} details`);
    crossTrip(details, foreign, otherTarget, source, `Synthetic trip ${label} details`);
    sameSummary(details, source, `Synthetic trip ${label} details`);
  }
  await crossDashboard(accountA, sourceA, tripA, sourceB, tripB, initialMembershipsA, "A dashboard");
  await crossDashboard(accountB, sourceB, tripB, sourceA, tripA, initialMembershipsB, "B dashboard");
  let unknownId;
  do { unknownId = randomUUID(); } while ([tripA, tripB].some(target => target.toLowerCase() === unknownId));
  const denials = [];
  for (const [actor, target, label] of [
    [accountB, tripA, "B cannot read A"], [accountA, tripB, "A cannot read B"],
    [accountA, unknownId, "A unknown trip"], [accountB, unknownId, "B unknown trip"],
  ]) {
    denials.push(denial(await call(actor, tripPath(target)), label));
    denials.push(denial(await call(actor, `${tripPath(target)}/details`), `${label} details`));
  }
  check(denials.every(data => isDeepStrictEqual(data, denials[0])), "Cross-trip and unknown trips must have identical errors");
  record("cross-group session memberships, dashboards and equivalent 404s");
  if (!mutate) return { mode: "read-only", revision: buildId.toLowerCase(), evidence };

  const run = randomUUID().replaceAll("-", "").slice(0, 12);
  const templateName = `M03 synthetic verification ${run}`;
  const snapshotName = `M03 synthetic snapshot ${run}`;
  const templates = new Map();
  const clones = new Map();
  let memberAdded = false;
  let pendingInvitation;
  let invitationResponseLost = false;
  let cloneMemberAdded = false;
  let memberClone;
  let pendingCloneInvitation;
  let cloneInvitationResponseLost = false;
  let failure;
  const cleanupFailures = [];
  const clean = async (label, action) => { try { await action(); } catch { cleanupFailures.push(label); } };
  const removeMember = async (target, actor, userId, label) => {
    const current = await request(actor, `${tripPath(target)}/members`, 200, label);
    if (roles(current, label).some(row => row.userId?.toLowerCase() === userId.toLowerCase()))
      await request(actor, memberPath(target, userId), 200, label, "DELETE");
  };
  try {
    templates.set(templateName, null);
    const created = await request(accountA, "/api/v1/templates", 201, "Create template", "POST", {
      name: templateName, travelerName: privateValues[2],
      entries: [
        { title: "Synthetic museum", dayOffset: 1, sortOrder: 1, bookingReference: privateValues[0], privateDocument: privateValues[1] },
        { title: "Synthetic park", dayOffset: 0, sortOrder: 2 },
      ],
    });
    const templateId = id(created?.id, "Create template");
    templates.set(templateName, templateId);
    noPrivateFields(created, "Create template");
    const source = await template(accountA, templateId, "Template read");
    sameId(source.id, templateId, "Template read");
    check(source.name === templateName, "Template read: unexpected template name");
    noPrivateFields(source, "Template read"); expectedEntries(source.entries, "Template read");
    denial(await call(accountB, templatePath(templateId)), "B cannot read A template");
    const clone = async suffix => {
      const slug = `${prefix}${run}-${suffix}`;
      clones.set(slug, null);
      const data = await request(accountA, `${templatePath(templateId)}/trips`, 201, "Clone template", "POST",
        { title: "M03 synthetic clone", slug, startDate: "2099-06-10", endDate: "2099-06-12" });
      const cloneId = id(data?.id, "Clone template"); clones.set(slug, cloneId);
      noPrivateFields(data, "Clone template");
      sameId(data.id, cloneId, "Clone template"); return cloneId;
    };
    const first = await clone("one"); const second = await clone("two");
    const cloneCollection = async (target, path, key, label) => {
      const data = await request(accountA, `${tripPath(target)}/${path}`, 200, label);
      noPrivateFields(data, label);
      check(Array.isArray(data?.[key]), `${label}: missing ${key}`);
      return data[key];
    };
    const firstEntries = await cloneCollection(first, "template-entries", "entries", "First cloned entries");
    const secondEntries = await cloneCollection(second, "template-entries", "entries", "Second cloned entries");
    expectedEntries(firstEntries, "First cloned entries"); expectedEntries(secondEntries, "Second cloned entries");
    unique([tripA, tripB, templateId, first, second, ...source.entries.map(row => row.id), ...firstEntries.map(row => row.id),
      ...secondEntries.map(row => row.id)], "Template and trip entry IDs");
    const firstItinerary = await cloneCollection(first, "itinerary", "itinerary", "First itinerary");
    const secondItinerary = await cloneCollection(second, "itinerary", "itinerary", "Second itinerary");
    expectedItinerary(firstItinerary, "First itinerary"); expectedItinerary(secondItinerary, "Second itinerary");
    unique([firstItinerary[0].id, firstItinerary[1].id, secondItinerary[0].id, secondItinerary[1].id], "Itinerary IDs");
    unique([firstItinerary[0].sourceId, secondItinerary[0].sourceId], "Itinerary source IDs");
    check(firstItinerary[0].sourceId === firstItinerary[1].sourceId && secondItinerary[0].sourceId === secondItinerary[1].sourceId,
      "Itinerary source IDs: sibling entries must share their trip source");
    const observedIds = [tripA, tripB, templateId, first, second, ...source.entries.map(row => row.id),
      ...firstEntries.map(row => row.id), ...secondEntries.map(row => row.id),
      ...firstItinerary.map(row => row.id), ...secondItinerary.map(row => row.id),
      firstItinerary[0].sourceId, secondItinerary[0].sourceId];
    unique(observedIds, "Template, trip, entry, itinerary and source IDs");
    const sameCloneData = async (target, initialEntries, initialItinerary, label) => {
      const currentEntries = await cloneCollection(target, "template-entries", "entries", `${label} entries`);
      const currentItinerary = await cloneCollection(target, "itinerary", "itinerary", `${label} itinerary`);
      check(JSON.stringify(currentEntries) === JSON.stringify(initialEntries), `${label}: cloned entries changed`);
      check(JSON.stringify(currentItinerary) === JSON.stringify(initialItinerary), `${label}: itinerary changed`);
    };
    const original = await trip(accountA, first, "First clone");
    const sibling = await trip(accountA, second, "Second clone before edit");
    noPrivateFields(original, "First clone"); noPrivateFields(sibling, "Second clone before edit");
    sameId(original.id, first, "First clone"); sameId(sibling.id, second, "Second clone before edit");
    check(original.title === "M03 synthetic clone" && sibling.title === original.title && original.budget === null &&
      sibling.budget === null, "Clones: unexpected initial settings");
    const changed = await settings(accountA, first, original.revision, { title: "M03 synthetic changed", budget: 125.50, currency: "USD",
      timeZone: "UTC", preferences: { dietary: "vegetarian" } }, 200, "Editor-safe settings");
    noPrivateFields(changed, "Editor-safe settings");
    check(changed.title === "M03 synthetic changed" && changed.budget === 125.5 && changed.currency === "USD" &&
      changed.timeZone === "UTC" && changed.preferences?.dietary === "vegetarian" && changed.revision === original.revision + 1,
      "Editor-safe settings: update was not persisted");
    const persisted = await trip(accountA, first, "First clone after edit");
    noPrivateFields(persisted, "First clone after edit");
    check(JSON.stringify(persisted) === JSON.stringify(changed), "First clone after edit: settings did not persist");
    const unchanged = await trip(accountA, second, "Second clone");
    check(unchanged.title === "M03 synthetic clone" && unchanged.budget === null, "Second clone: sibling settings changed");
    noPrivateFields(unchanged, "Second clone");
    check(JSON.stringify(unchanged) === JSON.stringify(sibling), "Second clone: sibling settings changed");
    const templateAfterCloneEdit = await template(accountA, templateId, "Template after clone edit");
    noPrivateFields(templateAfterCloneEdit, "Template after clone edit");
    check(JSON.stringify(templateAfterCloneEdit) === JSON.stringify(source), "Template after clone edit: original template changed");
    await sameCloneData(first, firstEntries, firstItinerary, "First clone after edit");
    await sameCloneData(second, secondEntries, secondItinerary, "Second clone after sibling edit");
    templates.set(snapshotName, null);
    const snapshot = await request(accountA, `${tripPath(second)}/template`, 201, "Snapshot clone", "POST", { name: snapshotName });
    const snapshotId = id(snapshot?.id, "Snapshot clone"); templates.set(snapshotName, snapshotId);
    noPrivateFields(snapshot, "Snapshot clone");
    const snapshotData = await template(accountA, snapshotId, "Snapshot read");
    sameId(snapshotData.id, snapshotId, "Snapshot read"); noPrivateFields(snapshotData, "Snapshot read");
    expectedEntries(snapshotData.entries, "Snapshot read");
    const snapshotIds = [snapshotId, ...snapshotData.entries.map(row => row.id)];
    unique([...observedIds, ...snapshotIds], "Snapshot template IDs");
    const update = await request(accountA, templatePath(templateId), 200, "Update template", "PATCH",
      { name: "M03 synthetic updated", entries: [{ title: "Synthetic replacement", dayOffset: 0 }] });
    noPrivateFields(update, "Update template");
    const updatedTemplate = await template(accountA, templateId, "Template after update");
    noPrivateFields(updatedTemplate, "Template after update");
    sameId(updatedTemplate.id, templateId, "Template after update");
    check(updatedTemplate.name === "M03 synthetic updated" && updatedTemplate.entries.length === 1 &&
      updatedTemplate.entries[0]?.title === "Synthetic replacement" && updatedTemplate.entries[0]?.dayOffset === 0 &&
      JSON.stringify(updatedTemplate) === JSON.stringify(update), "Template after update: replacement did not persist");
    unique([...observedIds, ...snapshotIds, ...updatedTemplate.entries.map(row => row.id)],
      "Updated template entry IDs");
    await sameCloneData(first, firstEntries, firstItinerary, "First clone after template update");
    await sameCloneData(second, secondEntries, secondItinerary, "Sibling after template update");
    for (const [target, baseline, label] of [[first, persisted, "First clone after template update"],
      [second, sibling, "Sibling after template update"]]) {
      const current = await trip(accountA, target, label);
      noPrivateFields(current, label);
      sameId(current.id, target, label);
      check(JSON.stringify(current) === JSON.stringify(baseline), `${label}: trip settings changed`);
    }
    record("independent template, trip, itinerary and source IDs; clone and template edits isolated; private sentinels excluded");

    memberClone = first;
    try {
      const pending = await request(accountA, `${tripPath(first)}/members`, 202, "Add B to clone as viewer", "POST", { userId: sessionB.userId, role: "viewer" });
      cloneMemberAdded = true;
      if (validId(pending?.id)) pendingCloneInvitation = pending.id;
      check(typeof pending?.token === "string" && token.test(pending.token) && pending.tripId?.toLowerCase() === first.toLowerCase() &&
        pending.role === "viewer" && pendingCloneInvitation, "Add B to clone as viewer: invalid targeted invitation");
      denial(await call(accountB, tripPath(first)), "B cannot read clone before invitation acceptance");
      const accepted = await request(accountB, "/api/v1/auth/accept-invite", 200, "B accepts clone viewer invitation", "POST",
        { token: pending.token, consent: true });
      sameId(accepted?.userId, sessionB.userId, "B accepts clone viewer invitation");
      sameId(accepted?.tripId, first, "B accepts clone viewer invitation");
      sameId(accepted?.sessionId, sessionB.sessionId, "B accepts clone viewer invitation");
      check(accepted?.csrfToken === accountB.csrf, "B accepts clone viewer invitation: existing CSRF changed");
      pendingCloneInvitation = undefined;
    } catch (error) {
      if (!error.status || error.status >= 500) {
        cloneMemberAdded = true;
        if (!pendingCloneInvitation) cloneInvitationResponseLost = true;
      }
      throw error;
    }
    check(memberRole(await request(accountA, `${tripPath(first)}/members`, 200, "Clone member list"), sessionB.userId, "Clone member list") === "viewer",
      "Clone member list: unexpected role");
    check((await trip(accountB, first, "B viewer reads clone")).role === "viewer", "B viewer reads clone: unexpected role");
    hidden(await list(accountB, "B clone dashboard"), second, "B clone dashboard");
    denial(await call(accountB, tripPath(second)), "B cannot read sibling clone");
    await settings(accountB, first, changed.revision, { budget: 1 }, 403, "Clone viewer cannot edit settings");
    await request(accountB, `${tripPath(first)}/members`, 403, "Clone viewer cannot list members");
    await request(accountB, memberPath(first, sessionA.userId), 403, "Clone viewer cannot change roles", "PUT", { role: "viewer" });
    await request(accountB, memberPath(first, sessionA.userId), 403, "Clone viewer cannot revoke members", "DELETE");
    await request(accountA, memberPath(first, sessionB.userId), 200, "Promote B to clone editor", "PUT", { role: "editor" });
    await request(accountB, `${tripPath(first)}/members`, 403, "Clone editor cannot list members");
    await request(accountB, memberPath(first, sessionA.userId), 403, "Clone editor cannot change roles", "PUT", { role: "viewer" });
    await request(accountB, memberPath(first, sessionA.userId), 403, "Clone editor cannot revoke members", "DELETE");
    const edited = await settings(accountB, first, changed.revision, { budget: 87.25, currency: "EUR",
      timeZone: "America/New_York", preferences: { dietary: "vegan", pace: "relaxed" } }, 200, "Clone editor settings");
    check(edited.revision === changed.revision + 1 && edited.budget === 87.25 && edited.currency === "EUR" &&
      edited.timeZone === "America/New_York" && edited.preferences?.dietary === "vegan" && edited.preferences?.pace === "relaxed",
      "Clone editor settings: update was not persisted");
    for (const [values, label] of [[{ timeZone: "Mars/Olympus" }, "Invalid timezone"], [{ budget: -1 }, "Negative budget"],
      [{ budget: 1.001 }, "Fractional budget"], [{ budget: 1000000000000 }, "Excessive budget"],
      [{ preferences: { email: "synthetic@example.test" } }, "Disallowed preference"]])
      await settings(accountB, first, edited.revision, values, 400, label);
    sameSettings(await trip(accountA, first, "Settings after invalid edits"), edited, "Settings after invalid edits");
    sameSettings(await trip(accountA, second, "Sibling settings"), unchanged, "Sibling settings");
    sameSettings(await trip(accountB, tripB, "B settings"), sourceB, "B settings");
    await request(accountA, memberPath(first, sessionB.userId), 200, "Demote clone B to viewer", "PUT", { role: "viewer" });
    await settings(accountB, first, edited.revision, { budget: 1 }, 403, "Demoted clone viewer cannot edit");

    const memberList = () => request(accountA, `${tripPath(tripA)}/members`, 200, "A member list");
    const role = async (value, label) => check(memberRole(await memberList(), sessionB.userId, label) === value, `${label}: unexpected role`);
    const bSession = async (value, label) => {
      const rows = await sessionTrips(accountB, label);
      sessionAccess(rows, tripA, value, label);
      sessionAccess(rows, tripB, "owner", `${label} other trip`);
    };
    const currentA = await trip(accountA, tripA, "A before membership");
    try {
      const pending = await request(accountA, `${tripPath(tripA)}/members`, 202, "Add B as viewer", "POST", { userId: sessionB.userId, role: "viewer" });
      memberAdded = true;
      if (validId(pending?.id)) pendingInvitation = pending.id;
      check(typeof pending?.token === "string" && token.test(pending.token) && pending.tripId?.toLowerCase() === tripA.toLowerCase() &&
        pending.role === "viewer" && pendingInvitation, "Add B as viewer: invalid targeted invitation");
      denial(await call(accountB, tripPath(tripA)), "B cannot read A before invitation acceptance");
      check(!roles(await memberList(), "A member list before acceptance").some(row => row.userId?.toLowerCase() === sessionB.userId.toLowerCase()),
        "Add B as viewer: membership granted before acceptance");
      await bSession(undefined, "B session before invitation acceptance");
      const accepted = await request(accountB, "/api/v1/auth/accept-invite", 200, "B accepts viewer invitation", "POST",
        { token: pending.token, consent: true });
      sameId(accepted?.userId, sessionB.userId, "B accepts viewer invitation");
      sameId(accepted?.tripId, tripA, "B accepts viewer invitation");
      sameId(accepted?.sessionId, sessionB.sessionId, "B accepts viewer invitation");
      check(accepted?.csrfToken === accountB.csrf, "B accepts viewer invitation: existing CSRF changed");
      pendingInvitation = undefined;
    } catch (error) {
      if (!error.status || error.status >= 500) {
        memberAdded = true;
        if (!pendingInvitation) invitationResponseLost = true;
      }
      throw error;
    }
    await role("viewer", "Viewer membership");
    check((await trip(accountB, tripA, "B viewer reads A")).role === "viewer", "B viewer reads A: unexpected role");
    await bSession("viewer", "B viewer session");
    await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 403, "Viewer cannot edit");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Viewer cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await lifecycle(accountB, tripA, "archive", currentA.revision, 403, "Viewer cannot archive A");
    await lifecycle(accountB, second, "archive", unchanged.revision, 404, "Viewer cannot access sibling");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner removal", "DELETE");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner demotion", "PUT", { role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to editor", "PUT", { role: "editor" });
    await role("editor", "Editor membership");
    await bSession("editor", "B editor session");
    const editorEdit = await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 200, "Editor edits A");
    check(editorEdit.revision === currentA.revision + 1, "Editor edits A: revision did not advance");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Editor cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to owner", "PUT", { role: "owner" });
    await role("owner", "Owner membership");
    await bSession("owner", "B owner session");
    check(memberRole(await request(accountB, `${tripPath(tripA)}/members`, 200, "Promoted B can list members"), sessionA.userId,
      "Promoted B can list members") === "owner", "Promoted B can list members: original owner missing");
    await request(accountB, memberPath(tripA, sessionB.userId), 200, "B owner demotes self to editor", "PUT", { role: "editor" });
    await role("editor", "Owner demotion");
    await bSession("editor", "B demoted editor session");
    await request(accountB, memberPath(tripA, sessionA.userId), 403, "Demoted editor cannot change roles", "PUT", { role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Demote B to viewer", "PUT", { role: "viewer" });
    await role("viewer", "Viewer demotion");
    await bSession("viewer", "B demoted viewer session");
    await settings(accountB, tripA, editorEdit.revision, { title: currentA.title }, 403, "Demoted viewer cannot edit");
    check((await trip(accountB, tripB, "B still owns B")).role === "owner", "B still owns B: unexpected role");
    denial(await call(accountA, tripPath(tripB)), "A remains denied B");
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Revoke B membership", "DELETE");
    denial(await call(accountB, tripPath(tripA)), "B revoked from A");
    denial(await call(accountB, `${tripPath(tripA)}/details`), "B revoked from A details");
    await bSession(undefined, "B revoked session");
    denial(await call(accountB, `${tripPath(tripA)}/settings`, "PATCH", { revision: editorEdit.revision, budget: 1 }), "B revoked from A settings");
    denial(await call(accountB, `${tripPath(tripA)}/members`), "B revoked from A members");
    denial(await call(accountB, memberPath(tripA, sessionA.userId), "PUT", { role: "viewer" }), "B revoked cannot change A roles");
    denial(await call(accountB, memberPath(tripA, sessionA.userId), "DELETE"), "B revoked cannot remove A");
    denial(await call(accountB, `${tripPath(tripA)}/archive`, "POST", { revision: editorEdit.revision }), "B revoked from A archive");
    check((await trip(accountB, tripB, "B still reads B")).role === "owner", "B still reads B: unexpected role");
    hidden(await list(accountB, "B dashboard after revocation"), tripA, "B dashboard after revocation");
    memberAdded = false;
    record("viewer/editor/owner changes, owner-only management, last-owner protection and next-request session revocation");

    const imported = await request(accountA, `${tripPath(first)}/import`, 201, "Seed clone private records", "POST", { fixture: "SG-TEST" });
    check(imported?.tripId === first && imported.reservations === 2 && imported.documents === 1, "Seed clone private records: missing records");
    const reservations = await request(accountA, `${tripPath(first)}/reservations`, 200, "Seeded reservations");
    check(Array.isArray(reservations?.reservations) && reservations.reservations.length === 2 &&
      reservations.reservations.some(row => row.key === "hotel" && row.reference === "SG-TEST-R1") &&
      reservations.reservations.some(row => row.key === "flight" && row.reference === "SG-TEST-R2"), "Seeded reservations: private references missing");
    const seededDocuments = await request(accountA, `${tripPath(first)}/documents`, 200, "Seeded documents");
    check(Array.isArray(seededDocuments?.documents) && seededDocuments.documents.length === 1 &&
      seededDocuments.documents[0].key === "sg-test-itinerary" && seededDocuments.documents[0].contentAvailable === false,
      "Seeded documents: private document missing or already available");
    const sources = await request(accountA, `${tripPath(first)}/sources`, 200, "Seeded sources");
    check(Array.isArray(sources?.sources) && sources.sources.some(row => row.key === "template" && row.reference === "template") &&
      sources.sources.some(row => row.key === "official" && row.reference === "SG-TEST:official-entry" &&
        typeof row.url === "string" && row.url.startsWith("https://")), "Seeded sources: template or private URL missing");
    const document = await request(accountA, `${tripPath(first)}/documents/sg-test-itinerary`, 200, "Seed private document bytes", "PUT", privateValues[1]);
    check(document?.key === "sg-test-itinerary", "Seed private document bytes: document missing");
    check(await request(accountA, `${tripPath(first)}/documents/sg-test-itinerary`, 200, "Read private document bytes", "GET", undefined, true) === privateValues[1],
      "Read private document bytes: synthetic sentinel missing");
    const documents = await request(accountA, `${tripPath(first)}/documents`, 200, "Seeded documents after upload");
    check(Array.isArray(documents?.documents) && documents.documents.length === 1 &&
      documents.documents[0].key === "sg-test-itinerary" && documents.documents[0].contentAvailable === true,
      "Seeded documents after upload: private document availability missing");
    const seededItinerary = await itinerary(accountA, first, "Seeded itinerary");
    check(seededItinerary.length === firstItinerary.length + 3,
      "Seeded itinerary: template entries were not retained");
    sameTemplateItinerary(seededItinerary.filter(row => firstItinerary.some(original => original.id === row?.id)),
      firstItinerary, "Seeded itinerary");
    noPrivateFields(seededItinerary, "Seeded itinerary");
    const memory = await request(accountA, `${tripPath(first)}/memories`, 201, "Create clone memory", "POST",
      { title: "M03 synthetic memory", body: "M03 authorized memory" });
    const siblingMemory = await request(accountA, `${tripPath(second)}/memories`, 201, "Create sibling memory", "POST",
      { title: "M03 sibling-only memory", body: "M03 sibling-only body" });
    const lesson = await request(accountA, `${tripPath(first)}/lessons`, 201, "Create clone lesson", "POST",
      { title: "M03 synthetic lesson", body: "M03 authorized lesson" });
    for (const [row, label] of [[memory, "Clone memory"], [siblingMemory, "Sibling memory"], [lesson, "Clone lesson"]]) id(row?.id, label);
    await request(accountA, archivePath(first), 409, "Owner cannot read unarchived clone");
    await request(accountA, archivePath(first, "export"), 409, "Owner cannot export unarchived clone");
    await request(accountB, archivePath(first), 409, "Viewer cannot read unarchived clone");
    await request(accountB, archivePath(first, "export"), 403, "Viewer cannot export archive");
    denial(await call(accountB, archivePath(second, "export")), "Cross-trip export denied");
    await lifecycle(accountB, first, "archive", edited.revision, 403, "Clone viewer cannot archive");
    await request(accountB, archivePath(first, "restore"), 403, "Clone viewer cannot restore", "POST", { revision: edited.revision });
    await lifecycle(accountB, first, "restore", edited.revision, 403, "Clone viewer cannot restore canonical alias");
    denial(await call(accountB, archivePath(second, "restore"), "POST", { revision: unchanged.revision }), "Cross-trip archive restore denied");
    denial(await call(accountB, `${tripPath(second)}/restore`, "POST", { revision: unchanged.revision }), "Cross-trip canonical restore denied");
    const archived = await lifecycle(accountA, first, "archive", edited.revision, 200, "Archive clone");
    const archivedSibling = await lifecycle(accountA, second, "archive", unchanged.revision, 200, "Archive sibling");
    noPrivateFields(archived, "Archive clone");
    check(archived.state === "archived" && archived.revision === edited.revision + 1 && archived.title === edited.title,
      "Archive clone: data or revision changed unexpectedly");
    check(archivedSibling.state === "archived" && archivedSibling.revision === unchanged.revision + 1,
      "Archive sibling: state or revision changed unexpectedly");
    sameSettings(archived, edited, "Archive clone");
    await lifecycle(accountA, first, "archive", archived.revision, 409, "Repeated archive");
    const archivedDashboard = await request(accountA, "/api/v1/trips", 200, "Archived dashboard");
    check(Array.isArray(archivedDashboard?.archived), "Archived dashboard: missing archived list");
    shown(archivedDashboard.archived, first, "Archived dashboard");
    const viewerArchive = await request(accountB, archivePath(first), 200, "Viewer reads archive");
    archiveShape(viewerArchive, "Viewer reads archive");
    archiveMetadata(viewerArchive, archived, "Viewer reads archive");
    crossTrip(viewerArchive, archivedSibling, second, archived, "Viewer reads archive");
    sameRecords(viewerArchive.memories, [memory], "Viewer reads archive memories");
    sameRecords(viewerArchive.lessons, [lesson], "Viewer reads archive lessons");
    sameItinerary(viewerArchive.itinerary, seededItinerary, "Viewer reads archive");
    sameReservations(viewerArchive.reservations, reservations.reservations, "Viewer reads archive reservations");
    sameSources(viewerArchive.sources, sources.sources, "Viewer reads archive sources");
    const siblingArchive = await request(accountA, archivePath(second), 200, "Owner reads sibling archive");
    archiveShape(siblingArchive, "Owner reads sibling archive", false, true);
    archiveMetadata(siblingArchive, archivedSibling, "Owner reads sibling archive");
    crossTrip(siblingArchive, archived, first, archivedSibling, "Owner reads sibling archive");
    sameItinerary(siblingArchive.itinerary, secondItinerary, "Owner reads sibling archive");
    sameRecords(siblingArchive.memories, [siblingMemory], "Owner reads sibling archive memories");
    denial(await call(accountB, archivePath(second)), "Cross-trip archived snapshot denied");
    await request(accountB, archivePath(first, "export"), 403, "Viewer cannot export archived clone");
    await request(accountB, archivePath(first, "restore"), 403, "Viewer cannot restore archived clone", "POST", { revision: archived.revision });
    await lifecycle(accountB, first, "restore", archived.revision, 403, "Viewer cannot restore archived clone canonical alias");
    denial(await call(accountB, archivePath(second, "export")), "Cross-trip archived export denied");
    const exported = await request(accountA, archivePath(first, "export"), 200, "Owner exports selected archive");
    archiveShape(exported, "Owner exports selected archive", true);
    archiveMetadata(exported, archived, "Owner exports selected archive");
    crossTrip(exported, archivedSibling, second, archived, "Owner exports selected archive");
    check(exported.format === "travel-trip-archive" && exported.version === 1 && exported.slug === `${prefix}${run}-one` &&
      exported.title === edited.title && exported.startDate === "2099-06-10" && exported.endDate === "2099-06-12" &&
      typeof exported.archivedAt === "string" &&
      !JSON.stringify(exported).includes(second) && !JSON.stringify(exported).includes("M03 sibling-only"),
      "Owner exports selected archive: expected records or trip scope missing");
    sameRecords(exported.memories, [memory], "Owner exports selected archive memories");
    sameRecords(exported.lessons, [lesson], "Owner exports selected archive lessons");
    sameReservations(exported.reservations, reservations.reservations, "Owner exports selected archive reservations");
    sameSources(exported.sources, sources.sources, "Owner exports selected archive sources");
    sameReservations(exported.reservations, viewerArchive.reservations, "Owner exports selected archive viewer reservations");
    sameSources(exported.sources, viewerArchive.sources, "Owner exports selected archive viewer sources");
    sameItinerary(exported.itinerary, seededItinerary, "Owner exports selected archive");
    sameItinerary(exported.itinerary.filter(row => firstItinerary.some(original => original.id === row.id)),
      firstItinerary, "Owner exports selected archive template entries");
    check(JSON.stringify(exported.itinerary) === JSON.stringify(viewerArchive.itinerary), "Owner exports selected archive: viewer records differ");
    check(JSON.stringify(await itinerary(accountA, first, "Archived itinerary")) === JSON.stringify(seededItinerary),
      "Archived itinerary: data changed");
    await request(accountA, memberPath(first, sessionB.userId), 200, "Revoke B from clone", "DELETE");
    const cloneDenied = denial(await call(accountB, tripPath(first)), "B revoked from clone");
    check(isDeepStrictEqual(cloneDenied, denials[0]), "B revoked from clone: expected generic not-found error");
    hidden(await list(accountB, "B dashboard after clone revocation"), first, "B dashboard after clone revocation");
    denial(await call(accountB, archivePath(first)), "B revoked from clone archive");
    denial(await call(accountB, archivePath(first, "export")), "B revoked from clone export");
    denial(await call(accountB, archivePath(first, "restore"), "POST", { revision: archived.revision }), "B revoked from clone archive restore");
    denial(await call(accountB, `${tripPath(first)}/restore`, "POST", { revision: archived.revision }), "B revoked from clone canonical restore");
    denial(await call(accountB, `${tripPath(first)}/settings`, "PATCH", { revision: archived.revision, budget: 1 }), "B revoked from clone settings");
    cloneMemberAdded = false;
    const restored = await request(accountA, archivePath(first, "restore"), 200, "Restore clone", "POST", { revision: archived.revision });
    noPrivateFields(restored, "Restore clone");
    check(restored.state === "upcoming" && restored.revision === archived.revision + 1 && restored.title === changed.title,
      "Restore clone: data or revision changed unexpectedly");
    sameSettings(restored, edited, "Restore clone");
    await lifecycle(accountA, first, "restore", restored.revision, 409, "Repeated restore");
    check(JSON.stringify(await itinerary(accountA, first, "Restored itinerary")) === JSON.stringify(seededItinerary),
      "Restored itinerary: data changed");
    for (const [key, expected] of [["memories", [memory]], ["lessons", [lesson]]]) {
      const label = `Restored ${key}`;
      const restoredRecords = await request(accountA, `${tripPath(first)}/${key}`, 200, label);
      sameRecords(restoredRecords?.[key], expected, label);
    }
    check(await request(accountA, `${tripPath(first)}/documents/sg-test-itinerary`, 200, "Restored document bytes", "GET", undefined, true) === privateValues[1],
      "Restored document bytes: data changed");
    for (const [key, expected] of [["reservations", reservations.reservations], ["sources", sources.sources], ["documents", documents.documents]]) {
      const label = `Restored ${key}`;
      const restoredRecords = await request(accountA, `${tripPath(first)}/${key}`, 200, label);
      sameRecords(restoredRecords?.[key], expected, label);
    }
    const stillArchived = await trip(accountA, second, "Sibling after lifecycle");
    check(stillArchived.title === unchanged.title && stillArchived.state === "archived" && stillArchived.revision === archivedSibling.revision,
      "Sibling after lifecycle: data or archive state changed");
    const siblingRestored = await lifecycle(accountA, second, "restore", archivedSibling.revision, 200, "Canonical sibling restore");
    check(siblingRestored.state === "upcoming" && siblingRestored.revision === archivedSibling.revision + 1 &&
      siblingRestored.title === unchanged.title && siblingRestored.archivedAt === null,
      "Canonical sibling restore: state, title or revision changed unexpectedly");
    sameSettings(siblingRestored, unchanged, "Canonical sibling restore");
    sameRecords((await request(accountA, `${tripPath(second)}/memories`, 200, "Canonical sibling restored memories"))?.memories,
      [siblingMemory], "Canonical sibling restored memories");
    await request(accountA, archivePath(second), 409, "Canonical sibling archive unavailable after restore");
    await lifecycle(accountA, second, "restore", siblingRestored.revision, 409, "Repeated canonical sibling restore");
    const firstAfterSibling = await trip(accountA, first, "First clone after sibling restore");
    check(firstAfterSibling.state === "upcoming" && firstAfterSibling.revision === restored.revision,
      "First clone after sibling restore: state or revision changed");
    sameSettings(firstAfterSibling, restored, "First clone after sibling restore");
    const itineraryRow = seededItinerary.find(row => row.id === firstItinerary[0].id);
    check(Number.isInteger(itineraryRow?.revision) && itineraryRow.revision >= 1, "Clone itinerary edit: expected a current revision");
    const itineraryEdit = await request(accountA, `${tripPath(first)}/itinerary/${itineraryRow.id}`, 200, "Clone itinerary edit", "PATCH",
      { title: "Synthetic museum edited", revision: itineraryRow.revision });
    noPrivateFields(itineraryEdit, "Clone itinerary edit");
    sameId(itineraryEdit?.id, itineraryRow.id, "Clone itinerary edit");
    check(itineraryEdit.title === "Synthetic museum edited" && itineraryEdit.revision === itineraryRow.revision + 1,
      "Clone itinerary edit: title or revision did not advance");
    const firstAfterItineraryEdit = await cloneCollection(first, "itinerary", "itinerary", "First clone after itinerary edit");
    const editedItinerary = seededItinerary.map(row => row.id === itineraryRow.id ? { ...row, title: itineraryEdit.title, revision: itineraryEdit.revision } : row);
    sameRecords(firstAfterItineraryEdit, editedItinerary, "First clone after itinerary edit");
    sameRecords(await cloneCollection(first, "template-entries", "entries", "First clone entries after itinerary edit"), firstEntries,
      "First clone entries after itinerary edit");
    await sameCloneData(second, secondEntries, secondItinerary, "Sibling after clone itinerary edit");
    const templateAfterItineraryEdit = await template(accountA, templateId, "Template after clone itinerary edit");
    noPrivateFields(templateAfterItineraryEdit, "Template after clone itinerary edit");
    check(isDeepStrictEqual(templateAfterItineraryEdit, updatedTemplate), "Template after clone itinerary edit: original template changed");
    const snapshotAfterItineraryEdit = await template(accountA, snapshotId, "Snapshot after clone itinerary edit");
    noPrivateFields(snapshotAfterItineraryEdit, "Snapshot after clone itinerary edit");
    check(isDeepStrictEqual(snapshotAfterItineraryEdit, snapshotData), "Snapshot after clone itinerary edit: snapshot changed");
    record(`archive/restore revisions ${edited.revision}->${archived.revision}->${restored.revision}; data retained; owner-only selected export; both restore routes verified`);
    record("editor budget/timezone/preferences, invalid states and sibling/account isolation");
    record("clone itinerary edit is isolated from original template, snapshot and sibling");
  } catch (error) {
    failure = error;
  } finally {
    if (pendingInvitation) await clean("cancel pending B invitation", () =>
      request(accountA, `${tripPath(tripA)}/invites/${pendingInvitation}`, 200, "Cancel pending B invitation", "DELETE"));
    if (invitationResponseLost) cleanupFailures.push("unresolved pending B invitation: add response lost; expires automatically");
    if (memberAdded) await clean("remove temporary A membership", () => removeMember(tripA, accountA, sessionB.userId, "Cleanup A membership"));
    if (pendingCloneInvitation && memberClone) await clean("cancel pending B clone invitation", () =>
      request(accountA, `${tripPath(memberClone)}/invites/${pendingCloneInvitation}`, 200, "Cancel pending B clone invitation", "DELETE"));
    if (cloneInvitationResponseLost) cleanupFailures.push("unresolved pending B clone invitation: add response lost; expires automatically");
    if (cloneMemberAdded && memberClone) await clean("remove temporary clone membership", () =>
      removeMember(memberClone, accountA, sessionB.userId, "Cleanup clone membership"));
    if ([...clones.values()].some(value => !value)) await clean("discover disposable clones", async () => {
      const current = await list(accountA, "Cleanup clone list");
      for (const [slug, known] of clones) if (!known) {
        const found = current.find(row => row.slug === slug && row.title === "M03 synthetic clone");
        if (found) clones.set(slug, id(found.id, "Cleanup clone list"));
      }
    });
    for (const clone of new Set([...clones.values()].filter(Boolean))) await clean("archive disposable clone", () => archive(clone, "Cleanup clone"));
    if ([...templates.values()].some(value => !value)) await clean("discover disposable templates", async () => {
      const current = await request(accountA, "/api/v1/templates", 200, "Cleanup template list");
      check(Array.isArray(current?.templates), "Cleanup template list: missing templates");
      for (const [name, known] of templates) if (!known) {
        const found = current.templates.find(row => row.name === name);
        if (found) templates.set(name, id(found.id, "Cleanup template list"));
      }
    });
    for (const templateId of new Set([...templates.values()].filter(Boolean))) await clean("delete disposable template", () =>
      request(accountA, templatePath(templateId), 200, "Cleanup template", "DELETE"));
  }
  if (failure && cleanupFailures.length) throw new Error(`${failure.message}; synthetic cleanup failed: ${cleanupFailures.join(", ")}`);
  if (failure) throw failure;
  check(cleanupFailures.length === 0, `Synthetic cleanup failed: ${cleanupFailures.join(", ")}`);
  return { mode: "synthetic-mutations", revision: buildId.toLowerCase(), evidence };
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const args = process.argv.slice(2);
  if (args.includes("--help")) {
    console.log("node infra/azure/verify-m03.mjs [--read-only|--mutate-synthetic]");
    console.log("Requires M03_PUBLIC_ORIGIN, M03_BUILD_ID, M03_A_TRIP_ID, M03_B_TRIP_ID, M03_A_SESSION, M03_A_CSRF, M03_B_SESSION and M03_B_CSRF.");
    console.log("Provide two distinct synthetic trip-owner accounts and dedicated trips; do not provide operator sessions or recovery tokens.");
  } else if (args.some(arg => arg !== "--read-only" && arg !== "--mutate-synthetic") ||
    args.includes("--read-only") && args.includes("--mutate-synthetic")) {
    console.error("Use --read-only (default) or --mutate-synthetic, not both.");
    process.exitCode = 1;
  } else {
    await verifyM03({
      origin: process.env.M03_PUBLIC_ORIGIN, buildId: process.env.M03_BUILD_ID,
      tripA: process.env.M03_A_TRIP_ID, tripB: process.env.M03_B_TRIP_ID,
      accountA: { session: process.env.M03_A_SESSION, csrf: process.env.M03_A_CSRF },
      accountB: { session: process.env.M03_B_SESSION, csrf: process.env.M03_B_CSRF },
      mutate: args.includes("--mutate-synthetic"),
    }).then(result => {
      console.log(`M03 ${result.mode} passed; deployed revision ${result.revision}`);
      for (const item of result.evidence) console.log(`- ${item}`);
    }).catch(error => { console.error(error.message); process.exitCode = 1; });
  }
}
