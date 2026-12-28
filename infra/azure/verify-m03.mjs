import { randomUUID } from "node:crypto";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { isDeepStrictEqual } from "node:util";

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const token = /^[A-Za-z0-9_-]{43}$/;
const build = /^[0-9a-f]{64}$/i;
const prefix = "m03-synthetic-";
const privateFields = ["bookingReference", "privateDocument", "travelerName"];
const privateValues = ["M03-BOOKING-SENTINEL", "M03-DOCUMENT-SENTINEL", "M03-PII-SENTINEL"];
const privateKeys = new Set(privateFields.map(field => field.toLowerCase()));
const dashboardGroups = ["upcoming", "active", "archived", "unscheduled", "past"];
const dashboardPaths = ["/api/v1/trips", "/api/v1/trips/dashboard", "/api/v1/dashboard"];
const dashboardKeys = new Set(["trips", ...dashboardGroups]);
const summaryKeys = new Set(["id", "slug", "title", "revision", "role", "startDate", "endDate", "archivedAt", "state", "status",
  "budget", "currency", "timeZone", "preferences", "travelerPreferences"]);
const preferenceKeys = new Set(["dietary", "dietarypreferences", "accessibility", "pace", "interests", "transport",
  "transportation", "seating", "activity", "activities", "language", "notes"]);
const configuration = [
  ["M03_PUBLIC_ORIGIN", "origin"], ["M03_BUILD_ID", "buildId"], ["M03_A_TRIP_ID", "tripA"], ["M03_B_TRIP_ID", "tripB"],
  ["M03_A_SESSION", "accountA", "session"], ["M03_A_CSRF", "accountA", "csrf"],
  ["M03_B_SESSION", "accountB", "session"], ["M03_B_CSRF", "accountB", "csrf"],
];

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
  check(url.protocol === "https:" && !url.username && !url.password && url.pathname === "/" && !url.search && !url.hash,
    "M03_PUBLIC_ORIGIN must be an HTTPS origin without credentials, path, query or fragment");
  check(typeof buildId === "string" && build.test(buildId), "M03_BUILD_ID must be the 64-character deployed revision");
  for (const [name, id] of [["M03_A_TRIP_ID", tripA], ["M03_B_TRIP_ID", tripB]])
    check(typeof id === "string" && uuid.test(id), `${name} must be a UUID`);
  check(tripA.toLowerCase() !== tripB.toLowerCase(), "The synthetic trips must be distinct");
  accountA = account(accountA, "M03_A"); accountB = account(accountB, "M03_B");
  check(accountA.session !== accountB.session && accountA.csrf !== accountB.csrf, "The synthetic accounts must have distinct credentials");
  check(typeof mutate === "boolean", "M03 mutation mode must be boolean");
  check(typeof sleep === "function", "M03 retry sleep must be a function");

  const root = url.origin;
  const call = async (actor, path, method = "GET", body) => {
    const headers = { Accept: "application/json" };
    if (actor) headers.Cookie = `__Host-travel_session=${actor.session}; __Host-travel_csrf=${actor.csrf}`;
    if (method !== "GET") {
      headers.Origin = root;
      headers["X-Travel-CSRF"] = actor.csrf;
      if (body !== undefined) headers["Content-Type"] = "application/json";
    }
    for (let attempt = 0; attempt < 3; attempt++) {
      let response;
      try { response = await fetchImpl(`${root}${path}`, { method, headers, ...(body === undefined ? {} : { body: JSON.stringify(body) }),
        redirect: "manual", signal: AbortSignal.timeout(10000) }); }
      catch {
        if (method === "GET" && attempt < 2) { await sleep(1000); continue; }
        throw new Error("M03 request failed");
      }
      if (method === "GET" && (response.status === 429 || response.status === 503) && attempt < 2) {
        await sleep(1000); continue;
      }
      let data;
      try { data = await response.json(); } catch { data = null; }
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
  const request = async (actor, path, expected, label, method = "GET", body) => {
    const result = await call(actor, path, method, body);
    status(result, expected, label);
    return result.data;
  };
  const validId = value => typeof value === "string" && uuid.test(value);
  const id = (value, label) => { check(validId(value), `${label}: expected a UUID`); return value; };
  const tripPath = trip => `/api/v1/trips/${trip}`;
  const templatePath = template => `/api/v1/templates/${template}`;
  const sameId = (value, expected, label) => check(typeof value === "string" && value.toLowerCase() === expected.toLowerCase(), `${label}: unexpected identifier`);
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
    const unsafe = value => {
      if (Array.isArray(value)) return value.some(unsafe);
      if (value !== null && typeof value === "object")
        return Object.entries(value).some(([key, child]) => privateKeys.has(key.toLowerCase().replaceAll("_", "")) || unsafe(child));
      return typeof value === "string" && privateValues.some(sentinel => value.includes(sentinel));
    };
    check(!unsafe(data), `${label}: private sentinel leaked`);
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
  const crossDashboard = async (actor, own, target, foreign, otherTarget, label) => {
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
      for (const rows of [data.trips, ...dashboardGroups.map(group => data[group])]) for (const row of rows) {
        id(row?.id, `${routeLabel}: dashboard trip`);
        if (trusted.has(row.id.toLowerCase())) continue;
        const key = row.id.toLowerCase();
        const result = await call(actor, tripPath(row.id));
        check(result.status === 200, `${routeLabel}: dashboard trip is not authorized`);
        sameId(result.data?.id, row.id, `${routeLabel}: dashboard trip`);
        check(["owner", "editor", "viewer"].includes(result.data.role), `${routeLabel}: dashboard trip role is invalid`);
        noPrivateFields(result.data, routeLabel);
        crossTrip(result.data, foreign, otherTarget, result.data, routeLabel);
        trusted.set(key, result.data);
      }
      crossTrip(data, foreign, otherTarget, own, routeLabel, true, trusted);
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
  const memberRole = (data, userId, label) => {
    const member = roles(data, label).find(row => row.userId?.toLowerCase() === userId.toLowerCase());
    check(member, `${label}: member missing`);
    return member.role;
  };
  const memberPath = (target, userId) => `${tripPath(target)}/members/${userId}`;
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
  for (const [source, target, label] of [[sourceA, tripA, "A"], [sourceB, tripB, "B"]]) {
    sameId(source?.id, target, `Synthetic trip ${label}`);
    check(typeof source.slug === "string" && source.slug.startsWith(prefix) && source.slug.length > prefix.length &&
      source.role === "owner", `Synthetic trip ${label}: dedicated m03-synthetic- slug and owner role required`);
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
  }
  await crossDashboard(accountA, sourceA, tripA, sourceB, tripB, "A dashboard");
  await crossDashboard(accountB, sourceB, tripB, sourceA, tripA, "B dashboard");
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
  record("cross-group dashboards and equivalent 404s");
  if (!mutate) return { mode: "read-only", revision: buildId.toLowerCase(), evidence };

  const run = randomUUID().replaceAll("-", "").slice(0, 12);
  const templateName = `M03 synthetic verification ${run}`;
  const snapshotName = `M03 synthetic snapshot ${run}`;
  const templates = new Map();
  const clones = new Map();
  let memberAdded = false;
  let pendingInvitation;
  let invitationResponseLost = false;
  let failure;
  const cleanupFailures = [];
  const clean = async (label, action) => { try { await action(); } catch { cleanupFailures.push(label); } };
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

    const memberList = () => request(accountA, `${tripPath(tripA)}/members`, 200, "A member list");
    const role = async (value, label) => check(memberRole(await memberList(), sessionB.userId, label) === value, `${label}: unexpected role`);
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
      const accepted = await request(accountB, "/api/v1/auth/accept-invite", 200, "B accepts viewer invitation", "POST",
        { token: pending.token, consent: true });
      sameId(accepted?.userId, sessionB.userId, "B accepts viewer invitation");
      sameId(accepted?.tripId, tripA, "B accepts viewer invitation");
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
    await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 403, "Viewer cannot edit");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Viewer cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await lifecycle(accountB, tripA, "archive", currentA.revision, 403, "Viewer cannot archive A");
    await lifecycle(accountB, first, "archive", changed.revision, 404, "Viewer cannot access sibling");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner removal", "DELETE");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner demotion", "PUT", { role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to editor", "PUT", { role: "editor" });
    await role("editor", "Editor membership");
    const editorEdit = await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 200, "Editor edits A");
    check(editorEdit.revision === currentA.revision + 1, "Editor edits A: revision did not advance");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Editor cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to owner", "PUT", { role: "owner" });
    await role("owner", "Owner membership");
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Demote B to editor", "PUT", { role: "editor" });
    await role("editor", "Owner demotion");
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Demote B to viewer", "PUT", { role: "viewer" });
    await role("viewer", "Viewer demotion");
    await settings(accountB, tripA, editorEdit.revision, { title: currentA.title }, 403, "Demoted viewer cannot edit");
    check((await trip(accountB, tripB, "B still owns B")).role === "owner", "B still owns B: unexpected role");
    denial(await call(accountA, tripPath(tripB)), "A remains denied B");
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Revoke B membership", "DELETE");
    memberAdded = false;
    denial(await call(accountB, tripPath(tripA)), "B revoked from A");
    check((await trip(accountB, tripB, "B still reads B")).role === "owner", "B still reads B: unexpected role");
    hidden(await list(accountB, "B dashboard after revocation"), tripA, "B dashboard after revocation");
    record("viewer/editor/owner changes, last-owner protection and next-request revocation");

    const archived = await lifecycle(accountA, first, "archive", changed.revision, 200, "Archive clone");
    noPrivateFields(archived, "Archive clone");
    check(archived.state === "archived" && archived.revision === changed.revision + 1 && archived.title === changed.title &&
      archived.budget === 125.5 && archived.timeZone === "UTC" && archived.preferences?.dietary === "vegetarian",
      "Archive clone: data or revision changed unexpectedly");
    await lifecycle(accountA, first, "archive", archived.revision, 409, "Repeated archive");
    const archivedDashboard = await request(accountA, "/api/v1/trips", 200, "Archived dashboard");
    check(Array.isArray(archivedDashboard?.archived), "Archived dashboard: missing archived list");
    shown(archivedDashboard.archived, first, "Archived dashboard");
    check(JSON.stringify(await itinerary(accountA, first, "Archived itinerary")) === JSON.stringify(firstItinerary),
      "Archived itinerary: data changed");
    const restored = await lifecycle(accountA, first, "restore", archived.revision, 200, "Restore clone");
    noPrivateFields(restored, "Restore clone");
    check(restored.state === "upcoming" && restored.revision === archived.revision + 1 && restored.title === changed.title &&
      restored.budget === 125.5 && restored.timeZone === "UTC", "Restore clone: data or revision changed unexpectedly");
    await lifecycle(accountA, first, "restore", restored.revision, 409, "Repeated restore");
    check(JSON.stringify(await itinerary(accountA, first, "Restored itinerary")) === JSON.stringify(firstItinerary),
      "Restored itinerary: data changed");
    check((await trip(accountA, second, "Sibling after lifecycle")).title === unchanged.title, "Sibling after lifecycle: data changed");
    record(`archive/restore revisions ${changed.revision}->${archived.revision}->${restored.revision}; data retained`);
  } catch (error) {
    failure = error;
  } finally {
    if (pendingInvitation) await clean("cancel pending B invitation", () =>
      request(accountA, `${tripPath(tripA)}/invites/${pendingInvitation}`, 200, "Cancel pending B invitation", "DELETE"));
    if (invitationResponseLost) cleanupFailures.push("unresolved pending B invitation: add response lost; expires automatically");
    if (memberAdded) await clean("remove temporary A membership", async () => {
      const current = await request(accountA, `${tripPath(tripA)}/members`, 200, "Cleanup member list");
      if (roles(current, "Cleanup member list").some(row => row.userId?.toLowerCase() === sessionB.userId.toLowerCase()))
        await request(accountA, memberPath(tripA, sessionB.userId), 200, "Cleanup membership", "DELETE");
    });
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
