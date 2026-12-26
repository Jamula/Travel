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
  const sameId = (value, expected, label) => check(value?.toLowerCase() === expected.toLowerCase(), `${label}: unexpected identifier`);
  const sameSettings = (value, expected, label) => {
    for (const key of ["budget", "currency", "timeZone", "preferences"])
      check(JSON.stringify(value?.[key] ?? null) === JSON.stringify(expected?.[key] ?? null), `${label}: ${key} changed`);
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
  const noTripSettings = (data, label) => {
    check(data !== null && typeof data === "object" && tripSettings.every(field => !Object.hasOwn(data, field)),
      `${label}: trip settings leaked`);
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
  const archivePath = (target, action) => `${tripPath(target)}/archive${action ? `/${action}` : ""}`;
  const settings = (actor, target, revision, values, expected, label) =>
    request(actor, `${tripPath(target)}/settings`, expected, label, "PATCH", { revision, ...values });
  const lifecycle = (actor, target, action, revision, expected, label) =>
    request(actor, `${tripPath(target)}/${action}`, expected, label, "POST", { revision });
  const visible = (rows, target) => rows.some(row => row.id?.toLowerCase() === target.toLowerCase());
  const hidden = (rows, target, label) => check(!visible(rows, target), `${label}: inaccessible trip disclosed`);
  const shown = (rows, target, label) => check(visible(rows, target), `${label}: authorized trip missing`);
  const denial = (result, label) => {
    status(result, 404, label);
    check(result.data?.error?.code === "not_found", `${label}: expected generic not-found error`);
    return result.data.error;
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
  }
  check(sourceA.slug !== sourceB.slug, "The synthetic trip slugs must be distinct");
  const aList = await list(accountA, "A dashboard"); const bList = await list(accountB, "B dashboard");
  shown(aList, tripA, "A dashboard"); hidden(aList, tripB, "A dashboard");
  shown(bList, tripB, "B dashboard"); hidden(bList, tripA, "B dashboard");
  const deniedA = denial(await call(accountB, tripPath(tripA)), "B cannot read A");
  const deniedB = denial(await call(accountA, tripPath(tripB)), "A cannot read B");
  const unknown = denial(await call(accountB, tripPath(randomUUID())), "Unknown trip");
  check(JSON.stringify(deniedA) === JSON.stringify(deniedB) && JSON.stringify(deniedA) === JSON.stringify(unknown),
    "Cross-trip and unknown trips must have identical errors");
  record("cross-group dashboards and equivalent 404s");
  if (!mutate) return { mode: "read-only", revision: buildId.toLowerCase(), evidence };

  const run = randomUUID().replaceAll("-", "").slice(0, 12);
  const templateName = `M03 synthetic verification ${run}`;
  const snapshotName = `M03 synthetic snapshot ${run}`;
  const templates = new Map();
  const clones = new Map();
  let memberAdded = false;
  let cloneMemberAdded = false;
  let memberClone;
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
    noPrivateFields(source, "Template read"); expectedEntries(source.entries, "Template read");
    denial(await call(accountB, templatePath(templateId)), "B cannot read A template");
    const clone = async suffix => {
      const slug = `${prefix}${run}-${suffix}`;
      clones.set(slug, null);
      const data = await request(accountA, `${templatePath(templateId)}/trips`, 201, "Clone template", "POST",
        { title: "M03 synthetic clone", slug, startDate: "2099-06-10", endDate: "2099-06-12" });
      const cloneId = id(data?.id, "Clone template"); clones.set(slug, cloneId);
      sameId(data.id, cloneId, "Clone template"); return cloneId;
    };
    const first = await clone("one"); const second = await clone("two");
    const firstEntries = await entries(accountA, first, "First cloned entries");
    const secondEntries = await entries(accountA, second, "Second cloned entries");
    expectedEntries(firstEntries, "First cloned entries"); expectedEntries(secondEntries, "Second cloned entries");
    unique([templateId, first, second, ...source.entries.map(row => row.id), ...firstEntries.map(row => row.id),
      ...secondEntries.map(row => row.id)], "Template and trip entry IDs");
    const firstItinerary = await itinerary(accountA, first, "First itinerary");
    const secondItinerary = await itinerary(accountA, second, "Second itinerary");
    expectedItinerary(firstItinerary, "First itinerary"); expectedItinerary(secondItinerary, "Second itinerary");
    unique([firstItinerary[0].id, firstItinerary[1].id, secondItinerary[0].id, secondItinerary[1].id], "Itinerary IDs");
    unique([firstItinerary[0].sourceId, secondItinerary[0].sourceId], "Itinerary source IDs");
    check(firstItinerary[0].sourceId === firstItinerary[1].sourceId && secondItinerary[0].sourceId === secondItinerary[1].sourceId,
      "Itinerary source IDs: sibling entries must share their trip source");
    const original = await trip(accountA, first, "First clone");
    const changed = await settings(accountA, first, original.revision, { title: "M03 synthetic changed", budget: 125.50, currency: "USD",
      timeZone: "UTC", preferences: { dietary: "vegetarian" } }, 200, "Editor-safe settings");
    check(changed.title === "M03 synthetic changed" && changed.budget === 125.5 && changed.currency === "USD" &&
      changed.timeZone === "UTC" && changed.preferences?.dietary === "vegetarian" && changed.revision === original.revision + 1,
      "Editor-safe settings: update was not persisted");
    const unchanged = await trip(accountA, second, "Second clone");
    check(unchanged.title === "M03 synthetic clone" && unchanged.budget === null, "Second clone: sibling settings changed");
    memberClone = first;
    try {
      await request(accountA, `${tripPath(first)}/members`, 200, "Add B to clone as viewer", "POST", { userId: sessionB.userId, role: "viewer" });
      cloneMemberAdded = true;
    } catch (error) {
      if (!error.status || error.status >= 500) cloneMemberAdded = true;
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
    templates.set(snapshotName, null);
    const snapshot = await request(accountA, `${tripPath(second)}/template`, 201, "Snapshot clone", "POST", { name: snapshotName });
    const snapshotId = id(snapshot?.id, "Snapshot clone"); templates.set(snapshotName, snapshotId);
    const snapshotData = await template(accountA, snapshotId, "Snapshot read");
    expectedEntries(snapshotData.entries, "Snapshot read");
    unique([templateId, snapshotId, ...source.entries.map(row => row.id), ...firstEntries.map(row => row.id),
      ...secondEntries.map(row => row.id), ...snapshotData.entries.map(row => row.id)], "Snapshot template IDs");
    await request(accountA, templatePath(templateId), 200, "Update template", "PATCH",
      { name: "M03 synthetic updated", entries: [{ title: "Synthetic replacement", dayOffset: 0 }] });
    const afterUpdate = await entries(accountA, second, "Sibling after template update");
    check(JSON.stringify(afterUpdate) === JSON.stringify(secondEntries), "Sibling after template update: cloned data changed");
    record("independent template, trip, itinerary and source IDs; private sentinels excluded");

    const memberList = () => request(accountA, `${tripPath(tripA)}/members`, 200, "A member list");
    const role = async (value, label) => check(memberRole(await memberList(), sessionB.userId, label) === value, `${label}: unexpected role`);
    const currentA = await trip(accountA, tripA, "A before membership");
    try {
      await request(accountA, `${tripPath(tripA)}/members`, 200, "Add B as viewer", "POST", { userId: sessionB.userId, role: "viewer" });
      memberAdded = true;
    } catch (error) {
      if (!error.status || error.status >= 500) memberAdded = true;
      throw error;
    }
    await role("viewer", "Viewer membership");
    check((await trip(accountB, tripA, "B viewer reads A")).role === "viewer", "B viewer reads A: unexpected role");
    await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 403, "Viewer cannot edit");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Viewer cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await lifecycle(accountB, tripA, "archive", currentA.revision, 403, "Viewer cannot archive A");
    await lifecycle(accountB, second, "archive", unchanged.revision, 404, "Viewer cannot access sibling");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner removal", "DELETE");
    await request(accountA, memberPath(tripA, sessionA.userId), 409, "Last owner demotion", "PUT", { role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to editor", "PUT", { role: "editor" });
    await role("editor", "Editor membership");
    const editorEdit = await settings(accountB, tripA, currentA.revision, { title: currentA.title }, 200, "Editor edits A");
    check(editorEdit.revision === currentA.revision + 1, "Editor edits A: revision did not advance");
    await request(accountB, `${tripPath(tripA)}/members`, 403, "Editor cannot manage members", "POST", { userId: sessionA.userId, role: "viewer" });
    await request(accountA, memberPath(tripA, sessionB.userId), 200, "Promote B to owner", "PUT", { role: "owner" });
    await role("owner", "Owner membership");
    check(memberRole(await request(accountB, `${tripPath(tripA)}/members`, 200, "Promoted B can list members"), sessionA.userId,
      "Promoted B can list members") === "owner", "Promoted B can list members: original owner missing");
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
    denial(await call(accountB, `${tripPath(tripA)}/settings`, "PATCH", { revision: editorEdit.revision, budget: 1 }), "B revoked from A settings");
    denial(await call(accountB, `${tripPath(tripA)}/members`), "B revoked from A members");
    denial(await call(accountB, `${tripPath(tripA)}/archive`, "POST", { revision: editorEdit.revision }), "B revoked from A archive");
    check((await trip(accountB, tripB, "B still reads B")).role === "owner", "B still reads B: unexpected role");
    hidden(await list(accountB, "B dashboard after revocation"), tripA, "B dashboard after revocation");
    record("viewer/editor/owner changes, last-owner protection and next-request revocation");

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
    check(Array.isArray(sources?.sources) && sources.sources.some(row => row.key === "official" && typeof row.url === "string" && row.url.startsWith("https://")),
      "Seeded sources: private URL missing");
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
    await request(accountB, archivePath(first, "export"), 403, "Viewer cannot export archive");
    await request(accountB, archivePath(second, "export"), 404, "Cross-trip export denied");
    await lifecycle(accountB, first, "archive", edited.revision, 403, "Clone viewer cannot archive");
    await request(accountB, archivePath(first, "restore"), 403, "Clone viewer cannot restore", "POST", { revision: edited.revision });
    const archived = await lifecycle(accountA, first, "archive", edited.revision, 200, "Archive clone");
    await lifecycle(accountA, second, "archive", unchanged.revision, 200, "Archive sibling");
    noPrivateFields(archived, "Archive clone");
    check(archived.state === "archived" && archived.revision === edited.revision + 1 && archived.title === edited.title &&
      archived.budget === 87.25 && archived.timeZone === "America/New_York" && archived.preferences?.dietary === "vegan",
      "Archive clone: data or revision changed unexpectedly");
    await lifecycle(accountA, first, "archive", archived.revision, 409, "Repeated archive");
    const archivedDashboard = await request(accountA, "/api/v1/trips", 200, "Archived dashboard");
    check(Array.isArray(archivedDashboard?.archived), "Archived dashboard: missing archived list");
    shown(archivedDashboard.archived, first, "Archived dashboard");
    const viewerArchive = await request(accountB, archivePath(first), 200, "Viewer reads archive");
    noPrivateFields(viewerArchive, "Viewer reads archive");
    noTripSettings(viewerArchive, "Viewer reads archive");
    sameId(viewerArchive?.tripId, first, "Viewer reads archive");
    sameRecords(viewerArchive.memories, [memory], "Viewer reads archive memories");
    sameRecords(viewerArchive.lessons, [lesson], "Viewer reads archive lessons");
    sameItinerary(viewerArchive.itinerary, seededItinerary, "Viewer reads archive");
    const siblingArchive = await request(accountA, archivePath(second), 200, "Owner reads sibling archive");
    noPrivateFields(siblingArchive, "Owner reads sibling archive");
    noTripSettings(siblingArchive, "Owner reads sibling archive");
    sameRecords(siblingArchive.memories, [siblingMemory], "Owner reads sibling archive memories");
    await request(accountB, archivePath(first, "export"), 403, "Viewer cannot export archived clone");
    denial(await call(accountB, archivePath(second, "export")), "Cross-trip archived export denied");
    const exported = await request(accountA, archivePath(first, "export"), 200, "Owner exports selected archive");
    sameId(exported?.tripId, first, "Owner exports selected archive");
    check(exported.format === "travel-trip-archive" && exported.version === 1 && exported.slug === `${prefix}${run}-one` &&
      exported.title === edited.title && exported.startDate === "2099-06-10" && exported.endDate === "2099-06-12" &&
      typeof exported.archivedAt === "string" && Array.isArray(exported.reservations) && exported.reservations.length === 2 &&
      reservations.reservations.every(row => exported.reservations.some(saved => saved.id === row.id && saved.key === row.key &&
        saved.title === row.title && saved.category === row.category && saved.status === row.status && saved.sourceReference === row.sourceReference)) &&
      Array.isArray(exported.sources) && exported.sources.some(row => row.reference === "template") &&
      exported.sources.some(row => row.key === "official" && row.reference === "SG-TEST:official-entry") &&
      !JSON.stringify(exported).includes(second) && !JSON.stringify(exported).includes("M03 sibling-only"),
      "Owner exports selected archive: expected records or trip scope missing");
    sameRecords(exported.memories, [memory], "Owner exports selected archive memories");
    sameRecords(exported.lessons, [lesson], "Owner exports selected archive lessons");
    noPrivateFields(exported, "Owner exports selected archive");
    noTripSettings(exported, "Owner exports selected archive");
    sameItinerary(exported.itinerary, seededItinerary, "Owner exports selected archive");
    sameItinerary(exported.itinerary.filter(row => firstItinerary.some(original => original.id === row.id)),
      firstItinerary, "Owner exports selected archive template entries");
    check(JSON.stringify(exported.itinerary) === JSON.stringify(viewerArchive.itinerary), "Owner exports selected archive: viewer records differ");
    check(JSON.stringify(await itinerary(accountA, first, "Archived itinerary")) === JSON.stringify(seededItinerary),
      "Archived itinerary: data changed");
    await request(accountA, memberPath(first, sessionB.userId), 200, "Revoke B from clone", "DELETE");
    const cloneDenied = denial(await call(accountB, tripPath(first)), "B revoked from clone");
    check(JSON.stringify(cloneDenied) === JSON.stringify(unknown), "B revoked from clone: expected generic not-found error");
    hidden(await list(accountB, "B dashboard after clone revocation"), first, "B dashboard after clone revocation");
    denial(await call(accountB, archivePath(first)), "B revoked from clone archive");
    denial(await call(accountB, archivePath(first, "export")), "B revoked from clone export");
    denial(await call(accountB, `${tripPath(first)}/settings`, "PATCH", { revision: archived.revision, budget: 1 }), "B revoked from clone settings");
    cloneMemberAdded = false;
    const restored = await request(accountA, archivePath(first, "restore"), 200, "Restore clone", "POST", { revision: archived.revision });
    noPrivateFields(restored, "Restore clone");
    check(restored.state === "upcoming" && restored.revision === archived.revision + 1 && restored.title === changed.title &&
      restored.budget === 87.25 && restored.timeZone === "America/New_York" && restored.preferences?.dietary === "vegan",
      "Restore clone: data or revision changed unexpectedly");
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
    check((await trip(accountA, second, "Sibling after lifecycle")).title === unchanged.title, "Sibling after lifecycle: data changed");
    record(`archive/restore revisions ${edited.revision}->${archived.revision}->${restored.revision}; data retained; owner-only selected export`);
    record("editor budget/timezone/preferences, invalid states and sibling/account isolation");
  } catch (error) {
    failure = error;
  } finally {
    if (memberAdded) await clean("remove temporary A membership", () => removeMember(tripA, accountA, sessionB.userId, "Cleanup A membership"));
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
