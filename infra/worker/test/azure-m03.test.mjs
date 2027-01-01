import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { missingM03Configuration, verifyM03 } from "../../azure/verify-m03.mjs";

const origin = "https://travel.jamula.net";
const sha = "e".repeat(64);
const tripA = "a0000000-0000-4000-8000-00000000000a";
const tripB = "b0000000-0000-4000-8000-00000000000b";
const tripC = "00000000-0000-4000-8000-000000000003";
const accountA = { session: "a".repeat(43), csrf: "b".repeat(43) };
const accountB = { session: "c".repeat(43), csrf: "d".repeat(43) };
const base = { origin, buildId: sha, tripA, tripB, accountA, accountB };
const privateValues = ["M03-BOOKING-SENTINEL", "M03-DOCUMENT-SENTINEL", "M03-PII-SENTINEL"];
const archiveSettings = ["budget", "currency", "timeZone", "preferences", "travelerPreferences"];
const notFound = () => ({ status: 404, body: { error: { code: "not_found", message: "The resource was not found." } } });
const forbidden = () => ({ status: 403, body: { error: { code: "forbidden" } } });
const conflict = () => ({ status: 409, body: { error: { code: "conflict" } } });
const ok = (body, status = 200) => ({ status, body });
const noDelay = () => Promise.resolve();
const dashboardPaths = ["/api/v1/trips", "/api/v1/trips/dashboard", "/api/v1/dashboard"];

function mock(fault, { aState = "upcoming", bState = "upcoming" } = {}) {
  const calls = [];
  const userA = randomUUID(); const userB = randomUUID();
  const sessions = new Map([[accountA.session, { userId: userA, sessionId: randomUUID(), csrfToken: accountA.csrf, isOwner: false }],
    [accountB.session, { userId: userB, sessionId: randomUUID(), csrfToken: accountB.csrf, isOwner: false }]]);
  const trip = (id, slug, title) => ({ id, slug, title, revision: 1, state: "upcoming", budget: null, currency: null,
    preferences: null, startDate: "2099-06-10", endDate: "2099-06-12", members: new Map(), entries: [], itinerary: [], memories: [], lessons: [],
    reservations: [], documents: [], sources: [], rawDocument: null });
  const a = trip(tripA, "m03-synthetic-a", "M03 synthetic A");
  const b = trip(tripB, "m03-synthetic-b", "M03 synthetic B");
  a.state = aState; b.state = bState;
  if (fault === "cross-dashboard-own-state-missing-a") a.state = undefined;
  if (fault === "cross-dashboard-own-state-missing-b") b.state = undefined;
  if (fault === "cross-dashboard-title-collision") b.title = a.title;
  if (fault === "cross-dashboard-slug-prefix" || fault === "cross-dashboard-slug-prefix-leak") b.slug = `${a.slug}-b`;
  if (fault === "cross-dashboard-slug-prefix-reverse") a.slug = `${b.slug}-a`;
  if (fault === "cross-dashboard-title-prefix" || fault === "cross-dashboard-title-prefix-leak") b.title = `${a.title} extra`;
  if (fault === "cross-dashboard-title-prefix-reverse") a.title = `${b.title} extra`;
  if (["cross-dashboard-title-schema", "cross-dashboard-title-schema-leak", "cross-dashboard-title-nested-state-leak"].includes(fault)) b.title = "Archived";
  if (fault === "cross-dashboard-title-role-schema") b.title = "Owner";
  if (["cross-dashboard-short-title-leak", "cross-dashboard-short-title-boundary", "cross-dashboard-short-title-own",
    "cross-dashboard-short-title-own-leak", "cross-dashboard-short-title-field-leak", "summary-short-title-leak",
    "short-title-own-slug", "short-title-own-time-zone", "short-title-nested-slug", "short-title-nested-time-zone",
    "short-title-free-text", "short-title-unknown-slug", "short-title-unknown-time-zone", "short-title-foreign-slug",
    "short-title-foreign-id", "short-title-details-nested-time-zone", "short-title-details-free-text"].includes(fault)) b.title = "Rome";
  if (fault === "short-title-own-slug" || fault === "short-title-nested-slug" || fault === "short-title-free-text" ||
    fault === "short-title-foreign-slug") a.slug = "m03-synthetic-rome";
  if (fault === "short-title-own-time-zone" || fault === "short-title-nested-time-zone" || fault === "short-title-unknown-time-zone" ||
    fault === "short-title-foreign-slug" || fault === "short-title-foreign-id" || fault === "short-title-details-nested-time-zone" ||
    fault === "short-title-details-free-text")
    a.timeZone = fault === "short-title-unknown-time-zone" ? "UTC" : "Europe/Rome";
  if (fault === "short-title-reverse-slug" || fault === "short-title-reverse-time-zone") a.title = "Rome";
  if (fault === "short-title-reverse-slug") b.slug = "m03-synthetic-rome";
  if (fault === "short-title-reverse-time-zone") b.timeZone = "Europe/Rome";
  if (fault?.startsWith("currency-")) b.title = "USD";
  if (fault === "currency-own" || fault === "currency-nested" || fault === "currency-free-text" || fault === "currency-key") a.currency = "USD";
  if (fault === "currency-unknown" || fault === "currency-foreign") a.currency = "EUR";
  if (fault?.startsWith("multi-")) b.title = "Rome";
  if (fault === "property-schema") b.title = "Archived";
  if (fault?.startsWith("enum-")) b.title = fault === "enum-role" ? "Owner" : "Archived";
  if (fault?.startsWith("preference-")) b.title = "Dietary";
  if (["preference-own", "preference-value", "preference-metadata", "preference-deeper"].includes(fault))
    a.preferences = { dietary: "vegetarian" };
  if (["preference-alias", "preference-alias-value"].includes(fault)) a.preferences = { Dietary: "vegetarian" };
  if (fault?.startsWith("date-")) b.title = ["date-year", "date-archive", "date-archive-nested"].includes(fault) ? "2099" :
    fault === "date-end" ? "2099-06-12" : fault === "date-archive-full" ? "2099-06-10T10:00:00Z" : "2099-06-10";
  if (["date-archive", "date-archive-nested", "date-archive-full"].includes(fault)) {
    a.state = "archived"; a.archivedAt = "2099-06-10T10:00:00Z";
  }
  if (fault === "date-unknown") a.startDate = "2099-06-11";
  if (fault === "multi-own" || fault === "multi-nested" || fault === "multi-unknown" || fault === "multi-foreign" ||
    fault === "multi-denied" || fault === "multi-key" || fault === "multi-foreign-title" || fault === "multi-schema") a.timeZone = "UTC";
  if (fault === "cross-dashboard-short-title-own" || fault === "cross-dashboard-short-title-own-leak") a.title = "M03 Rome itinerary";
  a.members.set(userA, "owner"); b.members.set(userB, "owner");
  const trips = new Map([[tripA, a], [tripB, b]]); const templates = new Map();
  const invitations = new Map();
  const c = trip(tripC, "m03-synthetic-c", "M03 synthetic C");
  c.members.set(userA, "viewer");
  if (fault === "multi-title-shared") c.title = b.title;
  if (fault?.startsWith("multi-")) {
    c.timeZone = fault === "multi-unknown" ? "UTC" : "Europe/Rome";
    c.currency = "USD";
    trips.set(tripC, c);
  }
  let archiveFailed = false;
  const role = (item, user) => item?.members.get(user);
  const view = (item, user) => ({ id: item.id, slug: item.slug, title: item.title, revision: item.revision, role: role(item, user),
    state: item.state, status: item.state, startDate: item.startDate, endDate: item.endDate, archivedAt: item.archivedAt,
    budget: item.budget, currency: item.currency, timeZone: item.timeZone, preferences: item.preferences, travelerPreferences: item.preferences });
  const source = (key, reference, type, status, checkedAt = null, url = null) => ({
    id: randomUUID(), key, reference, type, status, checkedAt, url, freshness: status,
    confirmed: status === "confirmed", stale: false, lastVerifiedAt: checkedAt, officialLink: null,
  });
  const archive = item => ({ id: item.id, tripId: item.id, slug: item.slug, title: item.title, startDate: item.startDate, endDate: item.endDate,
    archivedAt: item.archivedAt, memories: item.memories, lessons: item.lessons, itinerary: item.itinerary.map(row => ({
      id: row.id, key: row.key, title: row.title, kind: row.kind, status: row.status, sourceReference: row.sourceReference, position: row.position,
      localDate: row.dateOnly ? row.day : null, startsAtUtc: row.startsAtUtc, endsAtUtc: row.endsAtUtc, timeZone: row.timeZone, dateOnly: row.dateOnly
    })), reservations: item.reservations.map(({ id, key, title, category, status, sourceReference, startsAtUtc, endsAtUtc, timeZone }) =>
      ({ id, key, title, category, status, sourceReference, startsAtUtc, endsAtUtc, timeZone })),
    sources: item.sources.map(({ id, key, reference, type, status, freshness, confirmed, stale, lastVerifiedAt, checkedAt, maxAgeSeconds }) =>
      ({ id, key, reference, type, status, freshness, confirmed, stale, lastVerifiedAt, checkedAt, maxAgeSeconds: maxAgeSeconds ?? null })) });
  const entries = values => values.map(row => ({ id: randomUUID(), title: row.title, dayOffset: row.dayOffset ?? 0, sortOrder: row.sortOrder ?? 0 }));
  const itinerary = values => values.map((row, index) => ({ id: randomUUID(), key: `template-${index + 1}`, title: row.title, kind: "activity",
    day: row.dayOffset === 1 ? "2099-06-11" : "2099-06-10", sourceId: undefined, position: row.sortOrder,
    status: "optional", sourceReference: "template", dateOnly: true, reservationId: null, startsAtUtc: null, endsAtUtc: null, timeZone: null, revision: 1 }));
  let readFailures = 0;
  let ambiguous = false;
  let cloneRevocationFault = false;
  let memberRevocationFault = false;
  const fetchImpl = async (url, options) => {
    const path = new URL(url).pathname; const method = options.method;
    if (fault === "slug" && path === `/api/v1/trips/${tripA}`) a.slug = "real-trip";
    const cookie = options.headers.Cookie?.split(";")[0].split("=")[1];
    const session = sessions.get(cookie); const user = session?.userId;
    const data = options.body === undefined ? undefined : options.headers["Content-Type"] === "application/octet-stream" ? options.body : JSON.parse(options.body);
    calls.push({ url, path, method, headers: options.headers, data, options });
    let result;
    const pathParts = path.split("/").filter(Boolean);
    if (fault === "read-transient" && path === "/api/v1/health" && readFailures++ < 2)
      return new Response(JSON.stringify({ error: privateValues[0] }), { status: readFailures === 1 ? 503 : 429 });
    if (fault === "read-network" && path === "/api/v1/health" && readFailures++ === 0) throw new Error(privateValues[0]);
    if (path === "/api/live") result = ok({ status: "alive", buildId: fault === "wrong-build" ? "b".repeat(64) : sha.toUpperCase() });
    else if (path === "/api/v1/health") result = fault === "health" ? { status: 503, body: { error: "private-diagnostic" } } : ok({ status: "ok" });
    else if (path === "/api/v1/auth/session") result = ok(session && fault === "global-owner" && user === userA ? { ...session, isOwner: true } : session);
    else if (path === "/api/v1/auth/session/trips") {
      const rows = [...trips.values()].filter(item => role(item, user) && !(fault === "multi-denied" && item.id === tripC))
        .map(item => ({ id: item.id, role: role(item, user) }));
      if (user === userB) {
        if (fault === "session-extra") rows.find(row => row.id === tripB).title = b.title;
        if (fault === "session-duplicate") rows.push({ ...rows.find(row => row.id === tripB) });
        if (fault === "session-foreign") rows.push({ id: tripA, role: "viewer" });
        if (fault === "session-unauthorized-extra") rows.push({ id: "00000000-0000-4000-8000-000000000999", role: "viewer" });
        if (fault === "session-stale-role" && a.members.get(userB) === "editor") rows.find(row => row.id === tripA).role = "viewer";
        if (fault === "session-stale-revocation" && !a.members.has(userB) && calls.some(call =>
          call.path === `/api/v1/trips/${tripA}/members/${userB}` && call.method === "DELETE")) rows.push({ id: tripA, role: "viewer" });
        if (fault === "session-other-role" && calls.some(call =>
          call.path === `/api/v1/trips/${tripA}/members/${userB}` && call.method === "DELETE")) rows.find(row => row.id === tripB).role = "editor";
      }
      result = ok(fault === "session-missing" ? {} : { trips: rows });
    }
    else if (path === "/api/v1/auth/accept-invite" && method === "POST") {
      const invitation = invitations.get(data.token);
      if (!invitation || user !== invitation.user || options.headers["X-Travel-CSRF"] !== accountB.csrf || data.consent !== true) result = forbidden();
      else {
        invitations.delete(data.token);
        invitation.trip.members.set(invitation.user, invitation.role);
        result = ok({ userId: invitation.user, tripId: invitation.trip.id, sessionId: session.sessionId, csrfToken: session.csrfToken });
      }
    }
    else if (dashboardPaths.includes(path) && method === "GET") {
      const visible = [...trips.values()].filter(item => role(item, user));
      if (fault === "cross-dashboard" && user === userA) visible.push(b);
      const groups = ["upcoming", "active", "archived", "unscheduled", "past"];
      const dashboard = { trips: visible.map(item => view(item, user)) };
      for (const group of groups) dashboard[group] = visible.filter(item => item.state === group).map(item => view(item, user));
      if (fault === "cross-dashboard-archived" && user === userA) dashboard.archived.push(view(b, user));
      if (fault === "cross-dashboard-unscheduled" && user === userB) dashboard.unscheduled.push(view(a, user));
      if (fault === "cross-dashboard-id" && user === userA) dashboard.upcoming[0].metadata = { relatedTripId: tripB.toUpperCase() };
      if (fault === "cross-dashboard-compact-id" && user === userA) dashboard.upcoming[0].metadata = { relatedTripId: tripB.replaceAll("-", "") };
      if (fault === "cross-dashboard-slug" && user === userA) dashboard.upcoming[0].metadata = { reference: b.slug };
      if (fault === "cross-dashboard-title" && user === userB) dashboard.upcoming[0].metadata = { reference: a.title };
      if (fault === "cross-dashboard-slug-prefix-leak" && user === userB) dashboard.upcoming[0].metadata = { reference: a.slug };
      if (fault === "cross-dashboard-title-prefix-leak" && user === userB) dashboard.upcoming[0].metadata = { reference: a.title };
      if (fault === "cross-dashboard-title-schema-leak" && user === userA) dashboard.upcoming[0].metadata = { reference: b.title };
      if (fault === "cross-dashboard-title-nested-state-leak" && user === userA) dashboard.upcoming[0].metadata = { state: b.title };
      if (fault === "cross-dashboard-short-title-leak" && user === userA) dashboard.upcoming[0].metadata = { reference: "Inaccessible trip: Rome" };
      if (fault === "cross-dashboard-short-title-boundary" && user === userA) dashboard.upcoming[0].metadata = { reference: "Romeo Rome2 Rome_trip" };
      if (fault === "cross-dashboard-short-title-own-leak" && user === userA) dashboard.upcoming[0].metadata = { reference: "Inaccessible trip: Rome" };
      if (fault === "cross-dashboard-short-title-field-leak" && user === userA) dashboard.upcoming[0].metadata = { title: b.title };
      if (fault === "short-title-nested-slug" && user === userA) dashboard.upcoming[0].metadata = { slug: a.slug };
      if (fault === "short-title-nested-time-zone" && user === userA) dashboard.upcoming[0].metadata = { timeZone: a.timeZone };
      if (fault === "short-title-free-text" && user === userA) dashboard.upcoming[0].reference = a.slug;
      if (fault === "short-title-unknown-slug" && user === userA) dashboard.upcoming[0].slug = "m03-synthetic-rome";
      if (fault === "short-title-unknown-time-zone" && user === userA) dashboard.upcoming[0].timeZone = "Europe/Rome";
      if (fault === "short-title-foreign-slug" && user === userA) dashboard.upcoming[0].timeZone = b.slug;
      if (fault === "short-title-foreign-id" && user === userA) dashboard.upcoming[0].timeZone = tripB;
      if (fault === "cross-dashboard-private" && user === userA) dashboard.upcoming[0].metadata = { private_document: privateValues[1] };
      if (fault === "cross-dashboard-private-value" && user === userB) dashboard.metadata = [privateValues[2]];
      if (fault === "cross-dashboard-missing-group" && user === userA) delete dashboard.unscheduled;
      if (fault === "cross-dashboard-own-missing" && user === userA) dashboard.upcoming = [];
      if (fault === "cross-dashboard-own-duplicate-group" && user === userA) dashboard.archived.push(view(a, user));
      if (fault === "cross-dashboard-own-duplicate-active" && user === userB) dashboard.active.push(view(b, user));
      if (fault === "cross-dashboard-own-wrong-group" && user === userA) {
        dashboard.upcoming = [];
        dashboard.archived.push(view(a, user));
      }
      if (fault === "cross-dashboard-own-duplicate-expected" && user === userA) dashboard.upcoming.push(view(a, user));
      if (fault === "cross-dashboard-own-duplicate-trips" && user === userA) dashboard.trips.push(view(a, user));
      if (fault === "alias-client-leak" && path === "/api/v1/trips/dashboard" && user === userA) dashboard.archived.push(view(b, user));
      if (fault === "alias-public-leak" && path === "/api/v1/dashboard" && user === userB) dashboard.unscheduled.push(view(a, user));
      if (fault === "alias-client-missing" && path === "/api/v1/trips/dashboard" && user === userA) delete dashboard.archived;
      if (fault === "alias-public-missing" && path === "/api/v1/dashboard" && user === userB) delete dashboard.unscheduled;
      if (fault === "alias-client-invalid" && path === "/api/v1/trips/dashboard" && user === userA) dashboard.upcoming.push({ id: "invalid" });
      if (fault === "currency-nested" && user === userA) dashboard.upcoming[0].metadata = { currency: "USD" };
      if (fault === "currency-free-text" && user === userA) dashboard.upcoming[0].metadata = { reference: "Foreign currency USD" };
      if (fault === "currency-key" && user === userA) dashboard.upcoming[0].metadata = { USD: true };
      if (fault === "currency-unknown" && user === userA) dashboard.upcoming[0].currency = "USD";
      if (fault === "currency-foreign" && user === userA) dashboard.upcoming[0].currency = b.slug;
      if (fault === "property-dashboard" && user === userA) dashboard.upcoming[0].metadata = { [b.title]: true };
      if (fault === "property-dashboard-root" && user === userA) dashboard[b.title] = true;
      if (fault === "enum-state" && user === userA) dashboard.upcoming[0].state = b.title;
      if (fault === "enum-status" && user === userA) dashboard.upcoming[0].status = b.title;
      if (fault === "enum-role" && user === userA) dashboard.upcoming[0].role = b.title;
      if (fault === "preference-metadata" && user === userA) dashboard.upcoming[0].metadata = { dietary: true };
      if (fault === "preference-deeper" && user === userA) dashboard.upcoming[0].preferences = { dietary: { dietary: true } };
      if (fault === "date-nested" && user === userA) dashboard.upcoming[0].metadata = { startDate: a.startDate };
      if (fault === "date-free-text" && user === userA) dashboard.upcoming[0].reference = a.startDate;
      if (fault === "date-unknown" && user === userA) dashboard.upcoming[0].startDate = "2099-06-10";
      if (fault === "date-archive-nested" && user === userA) dashboard[a.state][0].metadata = { archivedAt: a.archivedAt };
      if (fault === "consistency-optional-null" && user === userA) {
        dashboard.upcoming[0].budget = null; dashboard.upcoming[0].currency = null; dashboard.upcoming[0].timeZone = null;
      }
      if (fault === "consistency-canonical-title" && user === userA) dashboard.trips[0].title = "Different summary";
      if (fault === "consistency-group-title" && user === userA) dashboard.upcoming[0].title = "Different summary";
      if (fault === "consistency-alias-title" && path === "/api/v1/trips/dashboard" && user === userA)
        dashboard.upcoming[0].title = "Different summary";
      if (fault === "consistency-public-title" && path === "/api/v1/dashboard" && user === userA)
        dashboard.trips[0].title = "Different summary";
      if (fault === "consistency-revision" && user === userA) dashboard.upcoming[0].revision = 2;
      if (fault === "consistency-role" && user === userA) dashboard.upcoming[0].role = "viewer";
      if (fault === "consistency-status" && user === userA) dashboard.upcoming[0].status = "archived";
      if (fault === "consistency-state" && user === userA) dashboard.upcoming[0].state = "active";
      if (fault === "consistency-budget" && user === userA) dashboard.upcoming[0].budget = 10;
      if (fault === "consistency-preferences" && user === userA) dashboard.upcoming[0].preferences = { pace: "relaxed" };
      if (fault === "consistency-dates" && user === userA) dashboard.upcoming[0].startDate = "2099-06-11";
      if (fault?.startsWith("multi-") && user === userA) {
        const row = dashboard.upcoming.find(item => item.id === tripC);
        if (fault === "multi-nested") row.metadata = { timeZone: c.timeZone };
        if (fault === "multi-unknown") row.timeZone = "Europe/Rome";
        if (fault === "multi-foreign") row.timeZone = b.slug;
        if (fault === "multi-key") row.metadata = { Rome: true };
        if (fault === "multi-foreign-title") row.title = b.title;
        if (fault === "multi-consistency-title") row.title = "Different summary";
        if (fault === "multi-consistency-duplicate") dashboard.trips.push(view(c, user));
        if (fault === "multi-consistency-group-duplicate") dashboard.active.push(view(c, user));
        if (fault === "multi-consistency-group-missing") dashboard.upcoming = dashboard.upcoming.filter(item => item.id !== tripC);
        if (fault === "multi-consistency-canonical-missing") dashboard.trips = dashboard.trips.filter(item => item.id !== tripC);
        if (fault === "multi-membership-omitted" && path === "/api/v1/dashboard") {
          dashboard.trips = dashboard.trips.filter(item => item.id !== tripC);
          dashboard.upcoming = dashboard.upcoming.filter(item => item.id !== tripC);
        }
      }
      result = ok(dashboard);
    } else if (path === "/api/v1/templates" && method === "GET") {
      result = ok({ templates: [...templates.values()].filter(item => item.owner === user).map(item => ({ id: item.id, name: item.name })) });
    } else if (path === "/api/v1/templates" && method === "POST") {
      const id = randomUUID();
      templates.set(id, { id, name: data.name, owner: user, entries: entries(data.entries) });
      result = ok({ id, name: data.name }, 201);
    } else if (pathParts[2] === "templates" && pathParts[3]) {
      const target = templates.get(pathParts[3]);
      if (!target || target.owner !== user) result = notFound();
      else if (pathParts[4] === "trips" && method === "POST") {
        const id = randomUUID(); const item = trip(id, data.slug, data.title);
        item.members.set(user, "owner"); item.entries = entries(target.entries);
        item.itinerary = itinerary(target.entries);
        item.sources = [source("template", "template", "template", "suggested")];
        const sourceId = randomUUID();
        for (const row of item.itinerary) row.sourceId = sourceId;
        trips.set(id, item); result = ok(view(item, user), 201);
      } else if (method === "GET") {
        result = ok(target);
      } else if (method === "PATCH") {
        target.name = data.name;
        if (data.entries) target.entries = entries(data.entries);
        result = ok(target);
      } else if (method === "DELETE") {
        templates.delete(target.id); result = ok({ id: target.id, deleted: true });
      }
    } else if (pathParts[2] === "trips" && pathParts[3]) {
      const target = trips.get(pathParts[3]); const access = role(target, user);
      if (pathParts[4] === "invites" && pathParts[5] && method === "DELETE") {
        const invitation = [...invitations.values()].find(item => item.id === pathParts[5] && item.trip === target);
        if (access !== "owner") result = forbidden();
        else if (!invitation) result = notFound();
        else { invitations.delete(invitation.token); result = ok({ id: invitation.id, revoked: true }); }
      } else if (fault === "multi-denied" && target === c && user === userA && !pathParts[4]) {
        return new Response(JSON.stringify(notFound().body), { status: 404 });
      } else if (!access) {
        result = fault === "cross-trip" && target === b && user === userA ? ok({ secret: privateValues[0] }) : notFound();
        if (fault === "member-revoked-details" && target === a && user === userB && pathParts[4] === "details" &&
          calls.some(call => call.path === `/api/v1/trips/${tripA}/members/${userB}` && call.method === "DELETE"))
          result = ok(view(a, user));
        if (fault === "member-revoked-change" && target === a && user === userB && pathParts[4] === "members" && method === "PUT" &&
          calls.some(call => call.path === `/api/v1/trips/${tripA}/members/${userB}` && call.method === "DELETE"))
          result = forbidden();
        if (fault === "member-revoked-remove" && target === a && user === userB && pathParts[4] === "members" && method === "DELETE" &&
          calls.some(call => call.path === `/api/v1/trips/${tripA}/members/${userB}` && call.method === "DELETE" && call.headers.Cookie?.includes(accountA.session)))
          result = forbidden();
        if (fault === "denied-extra" && target === a && user === userB) result.body.trip = view(a, user);
        if (fault === "denied-unknown-extra" && !target && user === userB) result.body.details = { id: pathParts[3] };
        if (fault === "denied-message" && target === a && user === userB) result.body.error.message = "Synthetic account B cannot access this trip.";
        if (fault === "denied-error-extra" && target === b && user === userA) result.body.error.tripId = tripB;
        if (fault === "denied-private" && target === b && user === userA) result.body.bookingReference = privateValues[0];
        if (fault === "denied-alias" && target === a && user === userB && pathParts[4] === "details") result.body.trip = view(a, user);
      } else if ((!pathParts[4] || pathParts[4] === "details") && method === "GET") {
        const summary = view(target, user);
        if (fault === "summary-cross" && target === a && user === userA) summary.related = { id: tripB, slug: b.slug, title: b.title };
        if (fault === "summary-alias-cross" && target === a && user === userA && pathParts[4] === "details") summary.related = { id: tripB };
        if (fault === "summary-short-title-leak" && target === a && user === userA && pathParts[4] === "details")
          summary.metadata = { reference: "Inaccessible trip: Rome" };
        if (fault === "short-title-details-nested-time-zone" && target === a && user === userA && pathParts[4] === "details")
          summary.metadata = { timeZone: a.timeZone };
        if (fault === "short-title-details-free-text" && target === a && user === userA && pathParts[4] === "details")
          summary.reference = a.timeZone;
        if (fault === "consistency-details-title" && target === a && user === userA && pathParts[4] === "details")
          summary.title = "Different details";
        if (fault === "property-summary" && target === a && user === userA) summary.metadata = { [b.title]: true };
        if (fault === "property-summary-details" && target === a && user === userA && pathParts[4] === "details")
          summary.metadata = { [b.title]: true };
        if (fault === "preference-value" && target === a && user === userA) summary.preferences = { dietary: b.title };
        if (fault === "preference-alias-value" && target === a && user === userA) summary.travelerPreferences = { Dietary: b.title };
        if (fault === "date-details-free-text" && target === a && user === userA && pathParts[4] === "details")
          summary.reference = a.startDate;
        if (fault === "summary-private" && target === b && user === userB) summary.preferences = { bookingReference: privateValues[0] };
        result = ok(summary);
      }
      else if (pathParts[4] === "members" && !pathParts[5] && method === "GET") {
        result = access === "owner" ? ok({ members: [...target.members].map(([userId, role]) => ({ userId, role })) }) : forbidden();
      } else if (pathParts[4] === "members" && !pathParts[5] && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (target.members.has(data.userId)) result = conflict();
        else {
          const token = (target === a ? "i" : "j").repeat(43); const id = randomUUID();
          invitations.set(token, { id, token, trip: target, user: data.userId, role: data.role });
          result = ok({ id, token, tripId: target.id, role: data.role }, 202);
        }
      } else if (pathParts[4] === "members" && pathParts[5]) {
        const member = pathParts[5];
        if (access !== "owner") result = forbidden();
        else if (fault === "member-owner-self" && target === a && user === userB && member === userB &&
          method === "PUT" && data.role === "editor") result = forbidden();
        else if (member === userA && target.members.get(member) === "owner" &&
          (method === "DELETE" || data.role !== "owner")) result = conflict();
        else if (method === "PUT") { target.members.set(member, data.role); result = ok({ userId: member, role: data.role }); }
        else if (method === "DELETE") { target.members.delete(member); result = ok({ userId: member, removed: true }); }
      } else if (pathParts[4] === "settings" && method === "PATCH") {
        if (access === "viewer") result = forbidden();
        else if (target.revision !== data.revision) result = conflict();
        else if (data.timeZone === "Mars/Olympus" || data.budget < 0 || data.budget > 999999999999.99 ||
          Number.isFinite(data.budget) && data.budget * 100 !== Math.round(data.budget * 100) || data.preferences?.email) {
          result = fault === "invalid-settings" ? ok(view(target, user)) : { status: 400, body: { error: "invalid" } };
        }
        else {
          for (const key of ["title", "budget", "currency", "timeZone", "preferences"]) if (key in data) target[key] = data[key];
          target.revision++; result = ok(view(target, user));
        }
      } else if (pathParts[4] === "template-entries" && method === "GET") result = ok({ entries: target.entries });
      else if (pathParts[4] === "itinerary" && pathParts[5] && method === "PATCH") {
        const row = target.itinerary.find(item => item.id === pathParts[5]);
        if (access === "viewer") result = forbidden();
        else if (!row) result = notFound();
        else if (row.revision !== data.revision) result = conflict();
        else { row.title = data.title; row.revision++; result = ok({ ...row }); }
      }
      else if (pathParts[4] === "itinerary" && method === "GET") result = ok({ itinerary: target.itinerary });
      else if (pathParts[4] === "import" && method === "POST") {
        if (target.itinerary.length === 2) {
          target.itinerary.push(...["arrival", "optional", "research"].map((key, index) => ({
            id: randomUUID(), key, title: `Imported ${key}`, kind: "activity", position: index + 1, day: "2027-04-02",
            localDate: null, startsAtUtc: "2027-04-02T01:30:00Z", endsAtUtc: null, timeZone: "Asia/Singapore",
            dateOnly: false, status: "optional", sourceReference: "SG-TEST:hotel", reservationId: null, revision: 1
          })));
          target.reservations = [{ id: randomUUID(), key: "hotel", title: "Hotel", category: "hotel", status: "confirmed",
            reference: "SG-TEST-R1", sourceId: randomUUID(), sourceReference: "SG-TEST:hotel", sourceStatus: "confirmed",
            startsAtUtc: "2027-04-02T14:00:00Z", endsAtUtc: "2027-04-04T04:00:00Z", timeZone: "Asia/Singapore" },
            { id: randomUUID(), key: "flight", title: "Flight", category: "flight", status: "conflicted",
            reference: "SG-TEST-R2", sourceId: randomUUID(), sourceReference: "SG-TEST:flight", sourceStatus: "unverified",
            startsAtUtc: "2027-04-02T01:30:00Z", endsAtUtc: null, timeZone: "Asia/Singapore" }];
          target.documents = [{ id: randomUUID(), key: "sg-test-itinerary", title: "Synthetic itinerary metadata", mediaType: "application/pdf",
            status: "unverified", sourceId: randomUUID(), sourceReference: "SG-TEST:hotel" }];
          target.sources.push(...[
            ["hotel", "synthetic-confirmation", "confirmed"], ["flight", "synthetic-research", "unverified"],
            ["flight-conflict", "synthetic-conflict", "conflicted"], ["optional", "synthetic-suggestion", "suggested"],
            ["research", "synthetic-research", "unverified"], ["dietary", "synthetic-dietary-suggestion", "suggested"],
            ["official", "synthetic-official-link", "suggested"],
          ].map(([key, type, status]) => source(key, `SG-TEST:${key === "official" ? "official-entry" : key}`, type, status,
            "2026-12-21T00:00:00Z", key === "official" ? "https://example.test/official" : null)));
        }
        result = ok({ tripId: target.id, reservations: 2, documents: 1 }, 201);
      } else if (pathParts[4] === "reservations" && method === "GET") result = ok({ reservations: target.reservations });
      else if (pathParts[4] === "sources" && method === "GET") {
        result = ok({ sources: target.sources.map(row => ({ ...row })) });
        if (fault === "snapshot-source-baseline-age") result.body.sources.find(row => row.key === "official").maxAgeSeconds = 120;
      }
      else if (pathParts[4] === "documents" && !pathParts[5] && method === "GET") {
        const documents = target.documents.map(row => ({ ...row, contentAvailable: row.contentAvailable ?? target.rawDocument !== null }));
        calls.at(-1).documentAvailability = documents.map(row => row.contentAvailable);
        result = ok({ documents });
      }
      else if (pathParts[4] === "documents" && pathParts[5] === "sg-test-itinerary") {
        if (method === "PUT") {
          target.rawDocument = data;
          if (fault === "seed-document-availability") target.documents[0].contentAvailable = false;
          result = ok({ key: pathParts[5] });
        }
        else if (method === "GET") return target.rawDocument === null ? new Response(null, { status: 404 }) :
          new Response(target.rawDocument, { status: 200 });
      }
      else if (["memories", "lessons"].includes(pathParts[4])) {
        const key = pathParts[4];
        if (method === "POST") {
          if (access === "viewer") result = forbidden();
          else {
            const row = { id: randomUUID(), kind: key === "memories" ? "memory" : "lesson", title: data.title, body: data.body,
              createdAt: "2099-06-10T00:00:00Z", updatedAt: "2099-06-10T00:00:00Z" };
            if (fault === `entry-extra-${key}`) row.recoveryToken = "synthetic-extra-field";
            target[key].push(row); result = ok(row, 201);
          }
        } else result = ok({ [key]: target[key] });
      }
      else if (pathParts[4] === "template" && method === "POST") {
        const id = randomUUID();
        templates.set(id, { id, name: data.name, owner: user, entries: entries(target.itinerary.map(row => ({
          title: row.title, dayOffset: row.day === "2099-06-11" ? 1 : 0, sortOrder: row.position }))) });
        if (fault === "snapshot-template-itinerary-id-collision") {
          const collision = [...trips.values()].find(item => item.slug.endsWith("-one")).itinerary[0].id;
          const snapshot = templates.get(id); snapshot.id = collision; templates.delete(id); templates.set(collision, snapshot);
          result = ok({ id: collision, name: data.name }, 201);
        }
        if (fault === "snapshot-entry-trip-id-collision") templates.get(id).entries[0].id = tripA;
        if (fault === "snapshot-entry-source-id-collision")
          templates.get(id).entries[0].id = [...trips.values()].find(item => item.slug.endsWith("-two")).itinerary[0].sourceId;
        if (result === undefined) result = ok({ id, name: data.name }, 201);
      } else if (pathParts[4] === "archive" && pathParts[5] === "restore" && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (target.revision !== data.revision || target.state !== "archived") result = conflict();
        else {
          target.state = "upcoming"; target.revision++; target.archivedAt = null; result = ok(view(target, user));
          if (fault === "restore-settings-currency" || fault === "restore-settings-currency-pace") target.currency = null;
          if (fault === "restore-settings-pace" || fault === "restore-settings-currency-pace") target.preferences = { dietary: "vegan" };
          if (fault === "restore-settings-budget") target.budget = null;
          if (fault === "restore-settings-timeZone") target.timeZone = "UTC";
          if (fault === "restore-settings-dietary") target.preferences = { dietary: "vegetarian", pace: "relaxed" };
          if (fault === "restore-settings-preferences") target.preferences = null;
          if (fault === "restore-settings-reordered-preferences") target.preferences = { pace: "relaxed", dietary: "vegan" };
          if (fault?.startsWith("restore-settings-")) result = ok(view(target, user));
          if (fault === "restore-settings-travelerPreferences") result.body.travelerPreferences = { dietary: "vegan" };
          if (fault === "restore-reservations") target.reservations.shift();
          if (fault === "restore-reservation-reference") target.reservations[0].reference = "changed";
          if (fault === "restore-sources") target.sources = target.sources.filter(row => row.key !== "official");
          if (fault === "restore-source-url") target.sources.find(row => row.key === "official").url = "https://example.test/changed";
          if (fault === "restore-documents") target.documents = [];
          if (fault === "restore-document-metadata") target.documents[0].title = "Changed";
          if (fault === "restore-document-availability") target.documents[0].contentAvailable = false;
          if (fault === "restore-document-bytes") target.rawDocument = "changed";
          if (fault === "restore-document-missing") target.rawDocument = null;
          for (const key of ["memories", "lessons"]) {
            const singular = key === "memories" ? "memory" : "lesson";
            if (fault === `restore-${singular}-title`) target[key][0].title = "Changed";
            if (fault === `restore-${singular}-body`) target[key][0].body = "Changed";
            if (fault === `restore-${singular}-missing`) target[key] = [];
          }
        }
      } else if (pathParts[4] === "archive" && method === "GET") {
        if (pathParts[5] === "export" && access !== "owner") result = fault === "viewer-export" ? ok(archive(target)) : forbidden();
        else if (target.state !== "archived") result = conflict();
        else if (pathParts[5] === "export") {
          const { id, ...snapshot } = archive(target);
          result = ok({ format: "travel-trip-archive", version: 1, ...snapshot });
        }
        else result = ok(archive(target));
      } else if (["archive", "restore"].includes(pathParts[4]) && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (fault === "archive-once" && !archiveFailed && pathParts[4] === "archive") { archiveFailed = true; result = { status: 503, body: { error: privateValues[0] } }; }
        else if (target.revision !== data.revision || (pathParts[4] === "archive" ? target.state === "archived" : target.state !== "archived")) result = conflict();
        else {
          target.state = pathParts[4] === "archive" ? "archived" : "upcoming";
          target.archivedAt = target.state === "archived" ? "2099-06-10T00:00:00Z" : null;
          target.revision++;
          if (fault === "canonical-restore-state" && pathParts[4] === "restore" && target.slug.endsWith("-two")) target.state = "archived";
          if (fault === "canonical-restore-memory" && pathParts[4] === "restore" && target.slug.endsWith("-two")) target.memories = [];
          result = ok(view(target, user));
        }
      }
    }
    if (fault === "revoked-canonical" && pathParts[4] === "restore" && method === "POST" && user === userB &&
      trips.get(pathParts[3])?.slug.endsWith("-one") && !trips.get(pathParts[3]).members.has(user)) result = ok({});
    if (fault?.startsWith("archive-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200) {
      const [, actor, key, field] = fault.split("-");
      if (actor === "viewer" && !pathParts[5] && user === userB || actor === "owner" && pathParts[5] === "export" && user === userA) {
        if (key === "root" && field === "extra") result.body.credential = "private";
        if (key === "root" && field === "missing") delete result.body.slug;
        if (key === "root" && field === "id") result.body.id = actor === "viewer" ? randomUUID() : trips.get(pathParts[3]).id;
        if (key === "metadata" && field === "slug") result.body.slug = "changed";
        if (key === "metadata" && field === "title") result.body.title = "Changed";
        if (key === "metadata" && field === "start") result.body.startDate = "2099-06-11";
        if (key === "metadata" && field === "end") result.body.endDate = "2099-06-11";
        if (key === "metadata" && field === "archived") result.body.archivedAt = "2099-06-11T00:00:00Z";
        if (key === "metadata" && field === "foreign")
          result.body.memories[0].body = [...trips.values()].find(item => item.slug.endsWith("-two")).slug;
        if (key === "nested" && field === "itinerary") result.body.itinerary[0].reservationId = "private";
        if (key === "nested" && field === "reservations") result.body.reservations[0].sourceId = "private";
        if (key === "nested" && field === "sources") result.body.sources[0].officialLink = "private";
      }
    }
    if (fault === "unsafe-export" && pathParts[4] === "archive" && pathParts[5] === "export" && result?.status === 200) {
      result.body.itinerary[0].privateDocument = privateValues[1];
    }
    if (["unsafe-viewer-documents", "unsafe-viewer-object", "unsafe-viewer-source-url", "unsafe-viewer-reservation-reference",
      "unsafe-owner-documents", "unsafe-owner-object", "unsafe-owner-source-url", "unsafe-owner-reservation-reference"].includes(fault) &&
      pathParts[4] === "archive" && method === "GET" && result?.status === 200 &&
      (fault.includes("viewer") ? !pathParts[5] : pathParts[5] === "export")) {
      if (fault.endsWith("documents")) result.body.documents = [{ key: "private" }];
      if (fault.endsWith("object")) result.body.itinerary[0].object_key = "private";
      if (fault.endsWith("source-url")) result.body.sources[0].url = "https://example.test/private";
      if (fault.endsWith("reservation-reference")) result.body.reservations[0].reference = "private";
    }
    if (["missing-archive-itinerary", "empty-archive-itinerary", "wrong-archive-itinerary", "wrong-owner-itinerary"].includes(fault) &&
      pathParts[4] === "archive" && method === "GET" && result?.status === 200 &&
      (fault === "wrong-owner-itinerary" ? pathParts[5] === "export" : true)) {
      if (fault === "missing-archive-itinerary") delete result.body.itinerary;
      if (fault === "empty-archive-itinerary") result.body.itinerary = [];
      if (fault === "wrong-archive-itinerary" || fault === "wrong-owner-itinerary") result.body.itinerary[0].id = randomUUID();
    }
    if (fault?.startsWith("sibling-archive-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200 &&
      trips.get(pathParts[3])?.slug.endsWith("-two")) {
      const collection = fault.slice("sibling-archive-".length);
      if (collection === "foreign-itinerary") {
        const first = [...trips.values()].find(row => row.slug.endsWith("-one"));
        result.body.itinerary[0] = archive(first).itinerary[0];
      } else {
        result.body[collection] = [{}];
      }
    }
    if (fault?.startsWith("archive-settings-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200) {
      const [, , actor, field] = fault.split("-");
      if (actor === "viewer" && !pathParts[5] || actor === "owner" && pathParts[5] === "export") result.body[field] = null;
    }
    if (fault === "changed-template-itinerary" && pathParts[4] === "itinerary" && method === "GET" && result?.status === 200 &&
      trips.get(pathParts[3])?.reservations.length) result.body.itinerary[0].kind = "changed";
    if (fault?.startsWith("snapshot-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200 &&
      trips.get(pathParts[3])?.slug.endsWith("-one")) {
      const [, actor, collection, operation, field] = fault.split("-");
      if (actor === "viewer" && !pathParts[5] && user === userB || actor === "owner" && pathParts[5] === "export" && user === userA) {
        if (collection === "collections" && operation === "reordered") {
          result.body.reservations.reverse(); result.body.sources.reverse();
        } else if (collection === "reservations" || collection === "sources") {
          const rows = result.body[collection];
          if (operation === "missing") delete result.body[collection];
          if (operation === "empty") result.body[collection] = [];
          if (operation === "removed") result.body[collection] = rows.filter(row => row.key !== "hotel");
          if (operation === "extra") rows.push({ ...rows[0], id: randomUUID(), key: "extra" });
          if (operation === "duplicate") rows[1].id = rows[0].id;
          if (operation === "wrong" && field === "id") rows[0].id = randomUUID();
          if (operation === "field") {
            const row = collection === "sources" ? rows.find(row => row.key === "official") : rows[0];
            if (field === "id") row[field] = randomUUID();
            else if (field === "confirmed" || field === "stale") row[field] = !row[field];
            else if (field === "maxAgeSeconds") row[field] = 120;
            else if (field === "title") row[field] = null;
            else row[field] = "Changed";
          }
          if (operation === "absent") delete rows[0][field];
          if (operation === "null") rows[0][field] = null;
        }
      }
    }
    if (fault?.startsWith("archive-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200) {
      const [, actor, key, field] = fault.split("-");
      if (actor === "viewer" && !pathParts[5] || actor === "owner" && pathParts[5] === "export") {
        if (key === "memory" || key === "lesson") result.body[key === "memory" ? "memories" : "lessons"][0][field] = "Changed";
      }
    }
    if (fault === "clone-revocation" && pathParts[2] === "trips" && pathParts[4] === "members" && pathParts[3] !== tripA &&
      pathParts[5] === userB && user === userA && method === "DELETE" && !cloneRevocationFault) {
      cloneRevocationFault = true;
      const target = trips.get(pathParts[3]); if (target) target.members.set(pathParts[5], "viewer");
      result = ok({ removed: true });
    }
    if (fault === "member-revoked-next" && path === `/api/v1/trips/${tripA}/members/${userB}` &&
      user === userA && method === "DELETE" && !memberRevocationFault) {
      memberRevocationFault = true;
      a.members.set(userB, "viewer");
      result = ok({ removed: true });
    }
    if (fault === "cross-export" && pathParts[4] === "archive" && pathParts[5] === "export" && !trips.get(pathParts[3])?.members.has(user)) {
      result = ok(archive(trips.get(pathParts[3])));
    }
    if (fault === "settings-isolation" && pathParts[4] === "settings" && method === "PATCH" && data.currency === "EUR") {
      trips.get(tripB).budget = data.budget;
    }
    if (fault === "unsafe-template" && path === `/api/v1/templates/${[...templates.keys()][0]}` && method === "GET") {
      result.body.entries[0].bookingReference = privateValues[0];
    }
    if (fault === "unsafe-nested" && path === `/api/v1/templates/${[...templates.keys()][0]}` && method === "GET") {
      result.body.entries[0].metadata = { private_document: "not-the-sentinel" };
    }
    if (fault === "invalid-itinerary" && pathParts[4] === "itinerary" && method === "GET") {
      result.body.itinerary[0].reservationId = "unexpected";
    }
    if ((fault === "accept-fails" && data?.token === "i".repeat(43) ||
      fault === "clone-accept-fails" && data?.token === "j".repeat(43)) && path === "/api/v1/auth/accept-invite" && method === "POST")
      result = { status: 403, body: { error: privateValues[0] } };
    const cloneTrip = trips.get(pathParts[3]);
    const editedClone = () => calls.some(call => call.method === "PATCH" && call.path.endsWith("/settings") &&
      call.data.title === "M03 synthetic changed");
    const editedTemplate = () => calls.some(call => call.method === "PATCH" && call.path.startsWith("/api/v1/templates/") &&
      call.data.name === "M03 synthetic updated");
    const editedCloneItinerary = () => calls.some(call => call.method === "PATCH" && call.path.includes("/itinerary/") &&
      call.data.title === "Synthetic museum edited");
    if (pathParts[4] === "settings" && method === "PATCH" && cloneTrip?.slug.endsWith("-one") &&
      data.title === "M03 synthetic changed") {
      if (fault === "clone-template-mutation") [...templates.values()][0].entries[0].title = "Changed through clone";
      if (fault === "clone-sibling-mutation") [...trips.values()].find(item => item.slug.endsWith("-two")).preferences = { dietary: "changed" };
    }
    if (pathParts[4] === "itinerary" && pathParts[5] && method === "PATCH" && cloneTrip?.slug.endsWith("-one") &&
      data.title === "Synthetic museum edited") {
      if (fault === "clone-itinerary-template-mutation") [...templates.values()][0].entries[0].title = "Changed through itinerary";
      if (fault === "clone-itinerary-snapshot-mutation") [...templates.values()].find(item => item.name.startsWith("M03 synthetic snapshot"))
        .entries[0].title = "Changed through itinerary";
      if (fault === "clone-itinerary-sibling-mutation") [...trips.values()].find(item => item.slug.endsWith("-two")).itinerary[0].title = "Changed through itinerary";
      if (fault === "unsafe-clone-itinerary-edit") result.body.privateDocument = privateValues[1];
      if (fault === "clone-itinerary-edit-id") result.body.id = randomUUID();
      if (fault === "clone-itinerary-edit-revision") result.body.revision--;
    }
    if (pathParts[4] === "itinerary" && !pathParts[5] && method === "GET" && cloneTrip?.slug.endsWith("-one") && editedCloneItinerary()) {
      if (fault === "clone-itinerary-first-read-mutation") result.body.itinerary[0].title = "Changed on read";
      if (fault === "unsafe-clone-itinerary-read") result.body.itinerary[0].privateDocument = privateValues[1];
    }
    if (fault === "clone-first-read-mutation" && !pathParts[4] && method === "GET" &&
      cloneTrip?.slug.endsWith("-one") && editedClone()) result.body.title = "M03 synthetic clone";
    if (fault === "unsafe-clone" && pathParts[2] === "templates" && pathParts[4] === "trips" && method === "POST")
      result.body.bookingReference = privateValues[0];
    if (fault === "unsafe-clone-trip" && !pathParts[4] && method === "GET" &&
      cloneTrip?.slug.endsWith("-one") && editedClone()) result.body.privateDocument = privateValues[1];
    if (fault === "unsafe-clone-entries" && pathParts[4] === "template-entries" && method === "GET" &&
      cloneTrip?.slug.endsWith("-one")) result.body.metadata = { private_document: "not-the-sentinel" };
    if (fault === "unsafe-clone-itinerary" && pathParts[4] === "itinerary" && method === "GET" &&
      cloneTrip?.slug.endsWith("-one")) result.body.metadata = { booking_reference: "not-the-sentinel" };
    if (fault === "unsafe-snapshot" && pathParts[4] === "template" && method === "POST")
      result.body.travelerName = privateValues[2];
    if (fault === "unsafe-template-update" && pathParts[2] === "templates" && !pathParts[4] && method === "PATCH")
      result.body.entries[0].metadata = { private_document: "not-the-sentinel" };
    if (fault === "unsafe-sibling-after-template-update" && !pathParts[4] && method === "GET" &&
      cloneTrip?.slug.endsWith("-two") && editedTemplate()) result.body.bookingReference = privateValues[0];
    if (pathParts[2] === "templates" && !pathParts[4] && method === "PATCH") {
      if (fault === "template-update-first-entries") [...trips.values()].find(item => item.slug.endsWith("-one")).entries[0].title = "Changed through template";
      if (fault === "template-update-first-itinerary") [...trips.values()].find(item => item.slug.endsWith("-one")).itinerary[0].title = "Changed through template";
      if (fault === "template-update-sibling-itinerary") [...trips.values()].find(item => item.slug.endsWith("-two")).itinerary[0].title = "Changed through template";
      if (fault === "template-update-first-settings") [...trips.values()].find(item => item.slug.endsWith("-one")).budget = 1;
      if (fault === "template-update-sibling-budget") [...trips.values()].find(item => item.slug.endsWith("-two")).budget = 1;
      if (fault === "template-update-sibling-preferences") [...trips.values()].find(item => item.slug.endsWith("-two")).preferences = { dietary: "changed" };
    }
    if (fault === "duplicate-itinerary-trip" && pathParts[4] === "itinerary" && method === "GET" &&
      cloneTrip?.slug.endsWith("-two")) result.body.itinerary[0].id = cloneTrip.id;
    if (fault === "duplicate-itinerary-sibling" && pathParts[4] === "itinerary" && method === "GET" &&
      cloneTrip?.slug.endsWith("-two")) result.body.itinerary[0].id = [...trips.values()].find(item => item.slug.endsWith("-one")).itinerary[0].id;
    if (fault === "template-ambiguous" && path === "/api/v1/templates" && method === "POST" ||
      fault === "clone-ambiguous" && pathParts[2] === "templates" && pathParts[4] === "trips" && method === "POST" ||
      fault === "member-ambiguous" && path === `/api/v1/trips/${tripA}/members` && method === "POST" ||
      fault === "clone-member-ambiguous" && pathParts[2] === "trips" && pathParts[4] === "members" && pathParts[3] !== tripA && method === "POST") {
      if (!ambiguous) { ambiguous = true; result = { status: 503, body: { error: privateValues[0] } }; }
    }
    return new Response(JSON.stringify((result ?? notFound()).body), { status: (result ?? notFound()).status });
  };
  return { fetchImpl, calls, trips, templates, invitations, userB };
}

test("M03 read-only verifies deployed revision, Cosmos readiness and distinct synthetic dashboards without mutations", async () => {
  const fixture = mock();
  const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
  assert.equal(result.mode, "read-only");
  assert.equal(result.revision, sha);
  assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group session memberships, dashboards and equivalent 404s"]);
  assert.ok(fixture.calls.every(call => call.method === "GET"));
  assert.ok(fixture.calls.every(call => call.options.redirect === "manual" && call.options.signal instanceof AbortSignal));
  assert.equal(fixture.calls[0].headers.Cookie, undefined);
  assert.ok(fixture.calls.filter(call => call.path !== "/api/live").every(call =>
    call.headers.Cookie?.includes(accountA.session) || call.headers.Cookie?.includes(accountB.session)));
  assert.doesNotMatch(JSON.stringify(result), new RegExp(`${accountA.session}|${accountB.session}|${tripA}|${tripB}`));
});

test("M03 opt-in covers independent templates and itineraries, membership revocation and archive/restore with safe cleanup", async () => {
  const fixture = mock();
  const result = await verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl });
  assert.equal(result.mode, "synthetic-mutations");
  assert.equal(result.evidence.length, 7);
  assert.equal(result.evidence[3], "viewer/editor/owner changes, owner-only management, last-owner protection and next-request session revocation");
  assert.match(result.evidence[4], /revisions 3->4->5; data retained; owner-only selected export/);
  assert.match(result.evidence[5], /editor budget\/timezone\/preferences, invalid states and sibling\/account isolation/);
  assert.equal(result.evidence[6], "clone itinerary edit is isolated from original template, snapshot and sibling");
  assert.equal(fixture.templates.size, 0);
  assert.equal(fixture.trips.size, 4);
  const synthetic = [...fixture.trips.values()];
  assert.equal(synthetic.filter(row => row.slug !== "m03-synthetic-a" && row.slug !== "m03-synthetic-b" && row.state === "archived").length, 2);
  assert.equal(synthetic[0].members.size, 1);
  assert.equal(synthetic[1].members.size, 1);
  assert.ok(synthetic.slice(2).every(row => row.members.size === 1));
  assert.equal(synthetic[0].title, "M03 synthetic A");
  assert.equal(synthetic[0].budget, null);
  assert.equal(synthetic[1].budget, null);
  assert.ok(fixture.calls.filter(call => call.method !== "GET").every(call =>
    call.headers.Origin === origin && (call.headers["X-Travel-CSRF"] === accountA.csrf || call.headers["X-Travel-CSRF"] === accountB.csrf)));
  assert.ok(fixture.calls.every(call => call.options.redirect === "manual"));
  assert.ok(fixture.calls.every(call => !("Authorization" in call.headers)));
  const add = fixture.calls.find(call => call.path === `/api/v1/trips/${tripA}/members` && call.method === "POST");
  const accept = fixture.calls.find(call => call.path === "/api/v1/auth/accept-invite" && call.data.token === "i".repeat(43));
  const cloneAccept = fixture.calls.find(call => call.path === "/api/v1/auth/accept-invite" && call.data.token === "j".repeat(43));
  assert.deepEqual(cloneAccept.data, { token: "j".repeat(43), consent: true });
  assert.equal(cloneAccept.headers["X-Travel-CSRF"], accountB.csrf);
  assert.ok(cloneAccept.headers.Cookie.includes(accountB.session));
  assert.deepEqual(add.data, { userId: fixture.userB, role: "viewer" });
  assert.equal(add.headers["X-Travel-CSRF"], accountA.csrf);
  assert.deepEqual(accept.data, { token: "i".repeat(43), consent: true });
  assert.equal(accept.headers["X-Travel-CSRF"], accountB.csrf);
  assert.ok(accept.headers.Cookie.includes(accountB.session));
  assert.ok(fixture.calls.indexOf(add) < fixture.calls.indexOf(accept));
  assert.doesNotMatch(JSON.stringify(result), /i{43}/);
  const template = fixture.calls.find(call => call.path === "/api/v1/templates" && call.method === "POST");
  assert.deepEqual([template.data.entries[0].bookingReference, template.data.entries[0].privateDocument, template.data.travelerName], privateValues);
  assert.doesNotMatch(JSON.stringify(result), new RegExp(privateValues.join("|")));
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripA}/archive` && call.method === "POST" && call.headers["X-Travel-CSRF"] === accountB.csrf));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/archive/restore") && call.method === "POST" && call.headers["X-Travel-CSRF"] === accountA.csrf));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/archive/export") && call.headers.Cookie?.includes(accountB.session)));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/settings") && call.data?.timeZone === "America/New_York" && call.headers["X-Travel-CSRF"] === accountB.csrf));
  const first = [...fixture.trips.values()].find(row => row.slug.endsWith("-one"));
  const restore = fixture.calls.findIndex(call => call.path === `/api/v1/trips/${first.id}/archive/restore` && call.method === "POST");
  const sibling = [...fixture.trips.values()].find(row => row.slug.endsWith("-two"));
  const canonical = fixture.calls.findIndex(call => call.path === `/api/v1/trips/${sibling.id}/restore` && call.method === "POST" &&
    call.headers.Cookie?.includes(accountA.session));
  assert.ok(canonical > restore);
  assert.equal(fixture.calls[canonical].headers["X-Travel-CSRF"], accountA.csrf);
  assert.equal(fixture.calls[canonical].data.revision, 2);
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${sibling.id}/memories` && call.method === "GET"));
  assert.match(result.evidence[4], /both restore routes verified/);
  const upload = fixture.calls.findIndex(call => call.path === `/api/v1/trips/${first.id}/documents/sg-test-itinerary` && call.method === "PUT");
  const documentMetadata = fixture.calls.map((call, index) => ({ call, index }))
    .filter(({ call }) => call.path === `/api/v1/trips/${first.id}/documents` && call.method === "GET");
  assert.deepEqual(documentMetadata.map(({ index }) => index < upload ? "before" : index < restore ? "baseline" : "restored"),
    ["before", "baseline", "restored"]);
  assert.deepEqual(documentMetadata.map(({ call }) => call.documentAvailability), [[false], [true], [true]]);
  assert.equal(first.rawDocument, privateValues[1]);
  for (const path of ["reservations", "sources", "documents", "documents/sg-test-itinerary"])
    assert.equal(fixture.calls.slice(restore + 1).filter(call => call.path === `/api/v1/trips/${first.id}/${path}` && call.method === "GET").length, 1);
});

test("M03 checks minimal session membership and next-request owner authorization and revocation for B without affecting B's trip", async () => {
  for (const [fault, label] of [
    ["session-missing", /A session trips: expected only a trips array/],
    ["session-extra", /B session trips: expected distinct trip IDs and roles without extra data/],
    ["session-duplicate", /B session trips: expected distinct trip IDs and roles without extra data/],
    ["session-foreign", /B session trips foreign: unexpected session trip role/],
    ["session-unauthorized-extra", /B session trips: advertised membership is not authorized/],
    ["session-stale-role", /B editor session: unexpected session trip role/],
    ["session-stale-revocation", /B revoked session: unexpected session trip role/],
    ["session-other-role", /B revoked session other trip: unexpected session trip role/],
    ["member-owner-self", /B owner demotes self to editor: expected HTTP 200, got 403/],
    ["member-revoked-next", /B revoked from A: expected HTTP 404, got 200/],
    ["member-revoked-details", /B revoked from A details: expected HTTP 404, got 200/],
    ["member-revoked-change", /B revoked cannot change A roles: expected HTTP 404, got 403/],
    ["member-revoked-remove", /B revoked cannot remove A: expected HTTP 404, got 403/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
      assert.match(error.message, label);
      assert.doesNotMatch(error.message, new RegExp(`${accountA.session}|${accountB.session}|${tripA}|${tripB}|${privateValues.join("|")}`));
      return true;
    });
    assert.equal(fixture.trips.get(tripA).members.has(fixture.userB), false);
    assert.equal(fixture.trips.get(tripB).members.get(fixture.userB), "owner");
    if (fault === "member-revoked-next") {
      assert.equal(fixture.calls.filter(call => call.path === `/api/v1/trips/${tripA}/members/${fixture.userB}` &&
        call.method === "DELETE" && call.headers.Cookie?.includes(accountA.session)).length, 2);
    }
  }
});

test("M03 re-reads the template and both clones around clone-specific and template edits", async () => {
  const fixture = mock();
  const result = await verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl });
  assert.ok(result.evidence.includes("independent template, trip, itinerary and source IDs; clone and template edits isolated; private sentinels excluded"));
  const clone = suffix => [...fixture.trips.values()].find(item => item.slug.endsWith(`-${suffix}`)).id;
  const first = clone("one"); const second = clone("two");
  const templateRead = fixture.calls.find(call => call.path.startsWith("/api/v1/templates/") &&
    call.path.split("/").length === 5 && call.method === "GET");
  const at = (path, method = "GET", actor = accountA) => fixture.calls.findIndex(call => call.path === path &&
    call.method === method && call.headers.Cookie?.includes(actor.session));
  const last = (path, method = "GET") => fixture.calls.findLastIndex(call => call.path === path && call.method === method);
  const between = (path, start, end) => fixture.calls.some((call, index) => index > start && index < end &&
    call.path === path && call.method === "GET" && call.headers.Cookie?.includes(accountA.session));
  const templatePath = templateRead.path;
  const edit = at(`/api/v1/trips/${first}/settings`, "PATCH");
  const templateUpdate = at(templatePath, "PATCH");
  const archive = at(`/api/v1/trips/${first}/archive`, "POST");
  assert.ok(at(templatePath) < edit);
  assert.ok(between(templatePath, edit, templateUpdate));
  assert.ok(last(templatePath) > templateUpdate);
  assert.equal(fixture.calls.filter(call => call.path === templatePath && call.method === "GET" &&
    call.headers.Cookie?.includes(accountA.session)).length, 4);
  assert.ok(between(`/api/v1/trips/${first}`, edit, templateUpdate));
  assert.ok(at(`/api/v1/trips/${second}`) < edit);
  assert.ok(between(`/api/v1/trips/${second}`, edit, templateUpdate));
  for (const id of [first, second]) {
    assert.equal(fixture.calls.filter(call => call.path === `/api/v1/trips/${id}/template-entries`).length, 4);
    assert.ok(fixture.calls.filter(call => call.path === `/api/v1/trips/${id}/itinerary`).length >= 3);
    assert.ok(between(`/api/v1/trips/${id}/template-entries`, edit, templateUpdate));
    assert.ok(between(`/api/v1/trips/${id}/itinerary`, edit, templateUpdate));
    assert.ok(between(`/api/v1/trips/${id}/template-entries`, templateUpdate, archive));
    assert.ok(between(`/api/v1/trips/${id}/itinerary`, templateUpdate, archive));
    assert.ok(between(`/api/v1/trips/${id}`, templateUpdate, archive));
  }
  assert.equal(fixture.trips.get(first).title, "M03 synthetic changed");
  assert.equal(fixture.trips.get(second).title, "M03 synthetic clone");
});

test("M03 edits a template-created itinerary entry and re-reads it, the original template, snapshot and sibling independently", async () => {
  const fixture = mock();
  const result = await verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl });
  assert.ok(result.evidence.includes("clone itinerary edit is isolated from original template, snapshot and sibling"));
  const first = [...fixture.trips.values()].find(row => row.slug.endsWith("-one"));
  const second = [...fixture.trips.values()].find(row => row.slug.endsWith("-two"));
  const templateRead = fixture.calls.find(call => call.path.startsWith("/api/v1/templates/") && call.path.split("/").length === 5 && call.method === "GET");
  const snapshotRead = fixture.calls.find(call => call.path.startsWith("/api/v1/templates/") && call.path.split("/").length === 5 &&
    call.path !== templateRead.path && call.method === "GET");
  const editIndex = fixture.calls.findIndex(call => call.path === `/api/v1/trips/${first.id}/itinerary/${first.itinerary[0].id}` && call.method === "PATCH");
  assert.ok(editIndex >= 0);
  assert.deepEqual(fixture.calls[editIndex].data, { title: "Synthetic museum edited", revision: 1 });
  assert.ok(fixture.calls.slice(editIndex + 1).some(call => call.path === `/api/v1/trips/${first.id}/itinerary` && call.method === "GET"));
  assert.ok(fixture.calls.slice(editIndex + 1).some(call => call.path === `/api/v1/trips/${first.id}/template-entries` && call.method === "GET"));
  assert.ok(fixture.calls.slice(editIndex + 1).some(call => call.path === `/api/v1/trips/${second.id}/itinerary` && call.method === "GET"));
  assert.ok(fixture.calls.slice(editIndex + 1).some(call => call.path === `/api/v1/trips/${second.id}/template-entries` && call.method === "GET"));
  for (const read of [templateRead, snapshotRead])
    assert.ok(fixture.calls.slice(editIndex + 1).some(call => call.path === read.path && call.method === "GET"));
  assert.equal(first.itinerary[0].title, "Synthetic museum edited");
  assert.equal(first.itinerary[0].revision, 2);
  assert.equal(first.entries[0].title, "Synthetic museum");
  assert.equal(second.itinerary[0].title, "Synthetic museum");
  assert.equal(second.entries[0].title, "Synthetic museum");
  assert.equal(fixture.templates.size, 0);
});

test("M03 rejects clone and template mutations that leak into each other or expose private fields", async () => {
  for (const [fault, message] of [
    ["clone-template-mutation", /Template after clone edit: original template changed/],
    ["clone-sibling-mutation", /Second clone: sibling settings changed/],
    ["clone-first-read-mutation", /First clone after edit: settings did not persist/],
    ["template-update-first-entries", /First clone after template update: cloned entries changed/],
    ["template-update-first-itinerary", /First clone after template update: itinerary changed/],
    ["template-update-sibling-itinerary", /Sibling after template update: itinerary changed/],
    ["template-update-first-settings", /First clone after template update: trip settings changed/],
    ["template-update-sibling-budget", /Sibling after template update: trip settings changed/],
    ["template-update-sibling-preferences", /Sibling after template update: trip settings changed/],
    ["unsafe-clone", /Clone template: private sentinel leaked/],
    ["unsafe-clone-trip", /First clone after edit: private sentinel leaked/],
    ["unsafe-clone-entries", /First cloned entries: private sentinel leaked/],
    ["unsafe-clone-itinerary", /First itinerary: private sentinel leaked/],
    ["unsafe-snapshot", /Snapshot clone: private sentinel leaked/],
    ["unsafe-template-update", /Update template: private sentinel leaked/],
    ["unsafe-sibling-after-template-update", /Sibling after template update: private sentinel leaked/],
    ["snapshot-template-itinerary-id-collision", /Snapshot template IDs: expected distinct UUIDs/],
    ["snapshot-entry-trip-id-collision", /Snapshot template IDs: expected distinct UUIDs/],
    ["snapshot-entry-source-id-collision", /Snapshot template IDs: expected distinct UUIDs/],
    ["duplicate-itinerary-trip", /Template, trip, entry, itinerary and source IDs: expected distinct UUIDs/],
    ["duplicate-itinerary-sibling", /Itinerary IDs: expected distinct UUIDs/],
    ["clone-itinerary-template-mutation", /Template after clone itinerary edit: original template changed/],
    ["clone-itinerary-snapshot-mutation", /Snapshot after clone itinerary edit: snapshot changed/],
    ["clone-itinerary-sibling-mutation", /Sibling after clone itinerary edit: itinerary changed/],
    ["clone-itinerary-first-read-mutation", /First clone after itinerary edit: records changed/],
    ["unsafe-clone-itinerary-edit", /Clone itinerary edit: private sentinel leaked/],
    ["unsafe-clone-itinerary-read", /First clone after itinerary edit: private sentinel leaked/],
    ["clone-itinerary-edit-id", /Clone itinerary edit: unexpected identifier/],
    ["clone-itinerary-edit-revision", /Clone itinerary edit: title or revision did not advance/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
      assert.match(error.message, message);
      assert.doesNotMatch(error.message, new RegExp(privateValues.join("|")));
      return true;
    });
    assert.equal(fixture.templates.size, 0);
    const clones = [...fixture.trips.values()].filter(row => row.slug.endsWith("-one") || row.slug.endsWith("-two"));
    assert.equal(clones.length, fault === "unsafe-clone" ? 1 : 2);
    assert.ok(clones.every(row => row.state === "archived"));
  }
});

test("M03 fails closed for unsafe configuration and never calls the network for invalid input", async () => {
  for (const [change, message] of [
    [{ origin: "http://azure.test" }, /HTTPS/],
    [{ origin: "not a URL containing a secret" }, /HTTPS/],
    [{ origin: "https://user:secret@azure.test" }, /without credentials/],
    [{ origin: "https://azure.test/api" }, /without credentials, path/],
    [{ origin: "https://attacker.test" }, /approved Travel production or preview origin/],
    [{ origin: "https://travel.jamula.net:444" }, /without credentials, path/],
    [{ origin: "https://travel.jamula.net.attacker.test" }, /approved Travel production or preview origin/],
    [{ origin: "https://attacker.azurestaticapps.net" }, /approved Travel production or preview origin/],
    [{ buildId: "short" }, /64-character/],
    [{ tripA: "../../attacker" }, /must be a UUID/],
    [{ tripB: "https://attacker.test" }, /must be a UUID/],
    [{ tripB: tripA }, /distinct/],
    [{ accountB: accountA }, /distinct credentials/],
    [{ accountA: { session: "short", csrf: accountA.csrf } }, /protected session and CSRF/],
    [{ mutate: "true" }, /boolean/],
  ]) {
    const fixture = mock();
    await assert.rejects(verifyM03({ ...base, ...change, fetchImpl: fixture.fetchImpl }), message);
    assert.equal(fixture.calls.length, 0);
  }
});

test("M03 only forwards protected credentials to approved Travel origins", async () => {
  for (const origin of ["https://travel.jamula.net", "https://blue-flower-061bd8910.5.azurestaticapps.net",
    "https://lively-beach-0225d8e10.6.azurestaticapps.net"]) {
    const fixture = mock();
    await verifyM03({ ...base, origin, fetchImpl: fixture.fetchImpl });
    assert.ok(fixture.calls.every(call => call.options.redirect === "manual" && (call.headers.Cookie === undefined ||
      call.headers.Cookie?.includes(accountA.session) || call.headers.Cookie?.includes(accountB.session))));
    assert.ok(fixture.calls.every(call => call.url.startsWith(origin + "/")));
  }
});

test("M03 canonicalizes protected trip IDs before building request paths", async () => {
  const fixture = mock();
  assert.notEqual(tripA.toUpperCase(), tripA);
  assert.notEqual(tripB.toUpperCase(), tripB);
  await verifyM03({ ...base, tripA: tripA.toUpperCase(), tripB: tripB.toUpperCase(), fetchImpl: fixture.fetchImpl });
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripA}`));
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripB}`));
});

test("M03 reports all missing configuration names without printing protected values", async () => {
  const fixture = mock();
  assert.deepEqual(missingM03Configuration({}), [
    "M03_PUBLIC_ORIGIN", "M03_BUILD_ID", "M03_A_TRIP_ID", "M03_B_TRIP_ID",
    "M03_A_SESSION", "M03_A_CSRF", "M03_B_SESSION", "M03_B_CSRF",
  ]);
  assert.deepEqual(missingM03Configuration({ ...base, accountA: { session: accountA.session, csrf: " " }, accountB: undefined }),
    ["M03_A_CSRF", "M03_B_SESSION", "M03_B_CSRF"]);
  assert.deepEqual(missingM03Configuration(base), []);
  await assert.rejects(verifyM03({ ...base, accountA: { session: accountA.session, csrf: "" }, accountB: undefined, fetchImpl: fixture.fetchImpl }), error => {
    assert.equal(error.message, "Missing M03 configuration: M03_A_CSRF, M03_B_SESSION, M03_B_CSRF");
    assert.doesNotMatch(error.message, new RegExp(accountA.session));
    return true;
  });
  assert.equal(fixture.calls.length, 0);
});

test("M03 retries only transient or network GET failures and never exposes their diagnostics", async () => {
  for (const fault of ["read-transient", "read-network"]) {
    const fixture = mock(fault);
    const delays = [];
    await verifyM03({ ...base, fetchImpl: fixture.fetchImpl, sleep: delay => { delays.push(delay); return Promise.resolve(); } });
    assert.deepEqual(delays, fault === "read-transient" ? [1000, 1000] : [1000]);
    assert.equal(fixture.calls.filter(call => call.path === "/api/v1/health").length, fault === "read-transient" ? 3 : 2);
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
  const fixture = mock("health");
  const delays = [];
  await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl, sleep: delay => { delays.push(delay); return Promise.resolve(); } }), error => {
    assert.match(error.message, /Persistence readiness: expected HTTP 200, got 503/);
    assert.doesNotMatch(error.message, /private-diagnostic/);
    return true;
  });
  assert.deepEqual(delays, [1000, 1000]);
  assert.equal(fixture.calls.filter(call => call.path === "/api/v1/health").length, 3);
  const mutation = mock();
  let attempts = 0;
  const fetchImpl = (url, options) => {
    if (new URL(url).pathname === "/api/v1/templates" && options.method === "POST" && ++attempts) {
      return Promise.resolve(new Response(JSON.stringify({ error: privateValues[0] }), { status: 503 }));
    }
    return mutation.fetchImpl(url, options);
  };
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl, sleep: noDelay }), /Create template: expected HTTP 201, got 503/);
  assert.equal(attempts, 1);
});

test("M03 refuses stale builds, global-owner credentials, real slugs and cross-trip leaks without exposing secrets", async () => {
  for (const [fault, message] of [
    ["wrong-build", /deployed revision/], ["health", /Persistence readiness/], ["global-owner", /global operator/],
    ["slug", /dedicated m03-synthetic- slug/], ["cross-dashboard", /inaccessible trip disclosed/],
    ["cross-trip", /expected HTTP 404/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl, sleep: noDelay }), error => {
      assert.match(error.message, message);
      assert.doesNotMatch(error.message, new RegExp(`${accountA.session}|${accountB.session}|${privateValues[0]}`));
      return true;
    });
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
});

test("M03 read-only isolates archived and unscheduled dashboard summaries and compares complete denied bodies", async () => {
  for (const states of [{ aState: "archived", bState: "unscheduled" }, { aState: "unscheduled", bState: "archived" }]) {
    const fixture = mock(undefined, states);
    const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
    assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group session memberships, dashboards and equivalent 404s"]);
    assert.ok(fixture.calls.every(call => call.method === "GET"));
    const unknown = fixture.calls.filter(call => /^\/api\/v1\/trips\/[0-9a-f-]{36}$/.test(call.path) &&
      ![tripA, tripB, tripC].some(id => call.path.endsWith(id)));
    assert.equal(unknown.length, 2);
    assert.equal(unknown[0].path, unknown[1].path);
    assert.deepEqual(unknown.map(call => call.headers.Cookie.split(";")[0].split("=")[1]), [accountA.session, accountB.session]);
    for (const call of unknown) assert.ok(fixture.calls.some(item => item.path === `${call.path}/details` &&
      item.headers.Cookie === call.headers.Cookie));
    for (const [id, session] of [[tripA, accountB.session], [tripB, accountA.session]]) {
      assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${id}/details` && call.headers.Cookie.includes(session)));
    }
    for (const [id, session] of [[tripA, accountA.session], [tripB, accountB.session]]) {
      assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${id}/details` && call.headers.Cookie.includes(session)));
    }
    for (const path of dashboardPaths) for (const session of [accountA.session, accountB.session]) {
      assert.ok(fixture.calls.some(call => call.path === path && call.headers.Cookie.includes(session)));
    }
    assert.doesNotMatch(JSON.stringify(result), new RegExp(`${tripA}|${tripB}|${accountA.session}|${accountB.session}`));
  }
  const sharedTitle = mock("cross-dashboard-title-collision");
  await verifyM03({ ...base, fetchImpl: sharedTitle.fetchImpl });
  for (const fault of ["cross-dashboard-slug-prefix", "cross-dashboard-slug-prefix-reverse",
    "cross-dashboard-title-prefix", "cross-dashboard-title-prefix-reverse", "cross-dashboard-title-role-schema",
    "cross-dashboard-short-title-boundary", "cross-dashboard-short-title-own"]) {
    const fixture = mock(fault);
    const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
    assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group session memberships, dashboards and equivalent 404s"]);
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
  for (const aState of ["upcoming", "archived"]) {
    const fixture = mock("cross-dashboard-title-schema", { aState });
    const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
    assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group session memberships, dashboards and equivalent 404s"]);
  }
});

test("M03 rejects inaccessible IDs, slugs and titles anywhere in dashboard summaries, including archived and unscheduled", async () => {
  for (const [fault, states, label] of [
    ["cross-dashboard-archived", { bState: "archived" }, "A dashboard"],
    ["cross-dashboard-unscheduled", { aState: "unscheduled" }, "B dashboard"],
    ["cross-dashboard-id", {}, "A dashboard"],
    ["cross-dashboard-compact-id", {}, "A dashboard"],
    ["cross-dashboard-slug", {}, "A dashboard"],
    ["cross-dashboard-title", {}, "B dashboard"],
    ["cross-dashboard-slug-prefix-leak", {}, "B dashboard"],
    ["cross-dashboard-title-prefix-leak", {}, "B dashboard"],
    ["cross-dashboard-title-schema-leak", {}, "A dashboard"],
    ["cross-dashboard-title-nested-state-leak", {}, "A dashboard"],
    ["cross-dashboard-short-title-leak", {}, "A dashboard"],
    ["cross-dashboard-short-title-own-leak", {}, "A dashboard"],
    ["cross-dashboard-short-title-field-leak", {}, "A dashboard"],
  ]) {
    const fixture = mock(fault, states);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, `${label}: inaccessible trip disclosed`);
      assert.doesNotMatch(error.message, new RegExp(`${tripA}|${tripB}|m03-synthetic|M03 synthetic`));
      return true;
    });
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
});

test("M03 exempts only known authorized slug and time zone values at actual summary paths when they collide with a foreign title", async () => {
  for (const fault of ["short-title-own-slug", "short-title-own-time-zone", "short-title-reverse-slug", "short-title-reverse-time-zone"]) {
    const fixture = mock(fault);
    const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
    assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group session memberships, dashboards and equivalent 404s"]);
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
  for (const [fault, label] of [
    ["short-title-nested-slug", "A dashboard"], ["short-title-nested-time-zone", "A dashboard"],
    ["short-title-free-text", "A dashboard"], ["short-title-unknown-slug", "A dashboard"],
    ["short-title-unknown-time-zone", "A dashboard"], ["short-title-foreign-slug", "A dashboard"],
    ["short-title-foreign-id", "A dashboard"], ["short-title-details-nested-time-zone", "Synthetic trip A details"],
    ["short-title-details-free-text", "Synthetic trip A details"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, `${label}: inaccessible trip disclosed`);
      return true;
    });
  }
});

test("M03 verifies the client-facing dashboard and public alias independently for both accounts", async () => {
  for (const [fault, label] of [
    ["alias-client-leak", "A dashboard /api/v1/trips/dashboard: inaccessible trip disclosed"],
    ["alias-public-leak", "B dashboard /api/v1/dashboard: inaccessible trip disclosed"],
    ["alias-client-missing", "A dashboard /api/v1/trips/dashboard: missing archived list"],
    ["alias-public-missing", "B dashboard /api/v1/dashboard: missing unscheduled list"],
    ["alias-client-invalid", "A dashboard /api/v1/trips/dashboard: dashboard trip: expected a UUID"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, label);
      return true;
    });
    const path = fault.startsWith("alias-client") ? "/api/v1/trips/dashboard" : "/api/v1/dashboard";
    assert.ok(fixture.calls.some(call => call.path === path));
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
});

test("M03 distinguishes authorized currency and schema keys from foreign titles in arbitrary property names", async () => {
  for (const fault of ["currency-own", "property-schema"]) {
    const fixture = mock(fault);
    await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
  }
  for (const [fault, label] of [
    ["currency-nested", "A dashboard"], ["currency-free-text", "A dashboard"], ["currency-key", "A dashboard"],
    ["currency-unknown", "A dashboard"], ["currency-foreign", "A dashboard"],
    ["property-dashboard", "A dashboard"], ["property-dashboard-root", "A dashboard"],
    ["property-summary", "Synthetic trip A"], ["property-summary-details", "Synthetic trip A details"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, `${label}: inaccessible trip disclosed`);
      return true;
    });
  }
});

test("M03 authorizes and applies per-trip summary exemptions without hiding leaks from additional dashboard trips", async () => {
  const fixture = mock("multi-own");
  await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
  // One read authorizes the advertised session membership and one the dashboard row.
  assert.equal(fixture.calls.filter(call => call.path === `/api/v1/trips/${tripC}` && call.method === "GET").length, 2);
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripC}` && call.headers.Cookie.includes(accountA.session)));
  await verifyM03({ ...base, fetchImpl: mock("multi-title-shared").fetchImpl });
  for (const [fault, label] of [
    ["multi-nested", "A dashboard: inaccessible trip disclosed"],
    ["multi-unknown", "A dashboard: inaccessible trip disclosed"],
    ["multi-foreign", "A dashboard: inaccessible trip disclosed"],
    ["multi-key", "A dashboard: inaccessible trip disclosed"],
    ["multi-foreign-title", "A dashboard: inaccessible trip disclosed"],
    ["multi-denied", "A dashboard: dashboard trip is not authorized"],
    ["multi-membership-omitted", "A dashboard /api/v1/dashboard: dashboard trips do not match session memberships"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, label);
      return true;
    });
  }
});

test("M03 binds dashboard summaries and both protected trip routes to the same authorized data", async () => {
  await verifyM03({ ...base, fetchImpl: mock("consistency-optional-null").fetchImpl });
  for (const [fault, label] of [
    ["consistency-canonical-title", "A dashboard: summary title differs from protected trip"],
    ["consistency-group-title", "A dashboard: summary title differs from protected trip"],
    ["consistency-alias-title", "A dashboard /api/v1/trips/dashboard: summary title differs from protected trip"],
    ["consistency-public-title", "A dashboard /api/v1/dashboard: summary title differs from protected trip"],
    ["consistency-details-title", "Synthetic trip A details: summary title differs from protected trip"],
    ["consistency-revision", "A dashboard: summary revision differs from protected trip"],
    ["consistency-role", "A dashboard: summary role differs from protected trip"],
    ["consistency-status", "A dashboard: summary status differs from protected trip"],
    ["consistency-state", "A dashboard: summary state differs from protected trip"],
    ["consistency-budget", "A dashboard: summary budget differs from protected trip"],
    ["consistency-preferences", "A dashboard: summary preferences differs from protected trip"],
    ["consistency-dates", "A dashboard: summary startDate differs from protected trip"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), { message: label });
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
  for (const [fault, label] of [
    ["multi-consistency-title", "A dashboard: summary title differs from protected trip"],
    ["multi-consistency-duplicate", "A dashboard: dashboard trip duplicated in trips"],
    ["multi-consistency-group-duplicate", "A dashboard: dashboard trip missing or duplicated in group active"],
    ["multi-consistency-group-missing", "A dashboard: dashboard trip missing or duplicated in group upcoming"],
    ["multi-consistency-canonical-missing", "A dashboard: dashboard trip missing from trips"],
  ]) {
    await assert.rejects(verifyM03({ ...base, fetchImpl: mock(fault).fetchImpl }), { message: label });
  }
});

test("M03 preserves exact enum casing, preference schema keys and trusted trip dates without hiding disclosures", async () => {
  for (const fault of ["preference-own", "preference-alias", "date-start", "date-year", "date-end", "date-archive", "date-archive-full"]) {
    const fixture = mock(fault);
    await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
  }
  for (const [fault, label] of [
    ["enum-state", "A dashboard"], ["enum-status", "A dashboard"], ["enum-role", "A dashboard"],
    ["preference-value", "Synthetic trip A"], ["preference-alias-value", "Synthetic trip A"],
    ["preference-metadata", "A dashboard"], ["preference-deeper", "A dashboard"],
    ["date-nested", "A dashboard"], ["date-free-text", "A dashboard"], ["date-unknown", "A dashboard"],
    ["date-archive-nested", "A dashboard"], ["date-details-free-text", "Synthetic trip A details"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, `${label}: inaccessible trip disclosed`);
      return true;
    }, fault);
  }
});

test("M03 rejects missing or invalid authorized states even when trips is present and all dashboard groups are empty", async () => {
  for (const [fault, options, actor, target, label] of [
    ["cross-dashboard-own-state-missing-a", {}, accountA, tripA, "A dashboard"],
    ["cross-dashboard-own-state-missing-b", {}, accountB, tripB, "B dashboard"],
    [undefined, { aState: null }, accountA, tripA, "A dashboard"],
    [undefined, { bState: "invalid" }, accountB, tripB, "B dashboard"],
  ]) {
    const fixture = mock(fault, options);
    const response = await fixture.fetchImpl(`${origin}/api/v1/trips`, {
      method: "GET", headers: { Cookie: `__Host-travel_session=${actor.session}` },
    });
    const data = await response.json();
    assert.ok(data.trips.some(row => row.id === target));
    for (const group of ["upcoming", "active", "archived", "unscheduled", "past"]) assert.deepEqual(data[group], []);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }),
      { message: `${label}: invalid or missing authorized trip state` });
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
});

test("M03 rejects authorized trip duplicates across dashboard groups and in canonical or expected lists", async () => {
  for (const [fault, message] of [
    ["cross-dashboard-own-duplicate-group", "A dashboard: authorized trip duplicated in unexpected group archived"],
    ["cross-dashboard-own-duplicate-active", "B dashboard: authorized trip duplicated in unexpected group active"],
    ["cross-dashboard-own-wrong-group", "A dashboard: authorized trip missing"],
    ["cross-dashboard-own-duplicate-expected", "A dashboard group upcoming: authorized trip duplicated"],
    ["cross-dashboard-own-duplicate-trips", "A dashboard trips: authorized trip duplicated"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), { message });
  }
});

test("M03 fails closed for missing dashboard groups, missing own summaries and private summary data", async () => {
  for (const [fault, message] of [
    ["cross-dashboard-missing-group", /A dashboard: missing unscheduled list/],
    ["cross-dashboard-own-missing", /A dashboard: authorized trip missing/],
    ["cross-dashboard-private", /A dashboard: private sentinel leaked/],
    ["cross-dashboard-private-value", /B dashboard: private sentinel leaked/],
    ["summary-cross", /Synthetic trip A: inaccessible trip disclosed/],
    ["summary-alias-cross", /Synthetic trip A details: inaccessible trip disclosed/],
    ["summary-short-title-leak", /Synthetic trip A details: inaccessible trip disclosed/],
    ["summary-private", /Synthetic trip B: private sentinel leaked/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.match(error.message, message);
      assert.doesNotMatch(error.message, new RegExp(`${tripA}|${tripB}|${privateValues.join("|")}`));
      return true;
    });
  }
});

test("M03 rejects any extra data or changed message in inaccessible and unknown trip responses, including details", async () => {
  for (const [fault, label] of [
    ["denied-extra", "B cannot read A"],
    ["denied-unknown-extra", "B unknown trip"],
    ["denied-message", "B cannot read A"],
    ["denied-error-extra", "A cannot read B"],
    ["denied-private", "A cannot read B"],
    ["denied-alias", "B cannot read A details"],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, fetchImpl: fixture.fetchImpl }), error => {
      assert.equal(error.message, `${label}: expected generic not-found error without extra data`);
      assert.doesNotMatch(error.message, new RegExp(`${tripA}|${tripB}|${privateValues.join("|")}`));
      return true;
    });
    assert.ok(fixture.calls.every(call => call.method === "GET"));
  }
});

test("M03 detects a private sentinel and cleans up disposable clones and templates after failure", async () => {
  for (const fault of ["unsafe-template", "unsafe-nested"]) {
    const unsafe = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: unsafe.fetchImpl }), /private sentinel leaked/);
    assert.equal(unsafe.templates.size, 0);
    assert.equal(unsafe.calls.filter(call => call.method === "DELETE").length, 1);
  }
  const itinerary = mock("invalid-itinerary");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: itinerary.fetchImpl }), /First itinerary: unexpected itinerary/);
  assert.equal(itinerary.templates.size, 0);
  assert.equal([...itinerary.trips.values()].filter(row => row.state === "archived").length, 2);
  const failed = mock("archive-once");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: failed.fetchImpl }), error => {
    assert.match(error.message, /Archive clone: expected HTTP 200, got 503/);
    assert.doesNotMatch(error.message, new RegExp(privateValues.join("|")));
    return true;
  });
  assert.equal(failed.templates.size, 0);
  assert.equal([...failed.trips.values()].filter(row => row.state === "archived").length, 2);
  assert.equal(failed.trips.get(tripA).members.size, 1);
});

test("M03 rejects unsafe exports, cross-trip export access, and invalid or leaking editor settings", async () => {
  for (const [fault, label] of [
    ["unsafe-export", /Owner exports selected archive: private sentinel leaked/],
    ["viewer-export", /Viewer cannot export archive: expected HTTP 403, got 200/],
    ["cross-export", /Cross-trip export denied: expected HTTP 404, got 200/],
    ["invalid-settings", /Invalid timezone: expected HTTP 400, got 200/],
    ["settings-isolation", /B settings: budget changed/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
      assert.match(error.message, label);
      assert.doesNotMatch(error.message, new RegExp(privateValues.join("|")));
      return true;
    });
    assert.equal(fixture.templates.size, 0);
    assert.equal(fixture.trips.get(tripA).members.size, 1);
    assert.ok([...fixture.trips.values()].filter(row => row.slug !== "m03-synthetic-a" && row.slug !== "m03-synthetic-b")
      .every(row => row.members.size === 1));
  }
});

test("M03 rejects missing or altered archive itineraries and private fields in viewer and owner snapshots", async () => {
  for (const [fault, label] of [
    ["missing-archive-itinerary", /Viewer reads archive: itinerary IDs or retained fields changed/],
    ["empty-archive-itinerary", /Viewer reads archive: itinerary IDs or retained fields changed/],
    ["wrong-archive-itinerary", /Viewer reads archive: itinerary IDs or retained fields changed/],
    ["wrong-owner-itinerary", /Owner exports selected archive: itinerary IDs or retained fields changed/],
    ...["documents", "object", "source-url", "reservation-reference"].flatMap(field => [
      [`unsafe-viewer-${field}`, /Viewer reads archive: private sentinel leaked/],
      [`unsafe-owner-${field}`, /Owner exports selected archive: private sentinel leaked/],
    ]),
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), label);
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 rejects incomplete sibling archive rows and itinerary records from the other clone", async () => {
  for (const [fault, label] of [
    ["itinerary", /Owner reads sibling archive itinerary: missing fields/],
    ["reservations", /Owner reads sibling archive reservations: missing fields/],
    ["sources", /Owner reads sibling archive sources: missing fields/],
    ["foreign-itinerary", /Owner reads sibling archive: itinerary IDs or retained fields changed/],
  ]) {
    const fixture = mock(`sibling-archive-${fault}`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), label);
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 compares complete reservation and source sets and safe fields in both archive snapshots", async () => {
  for (const actor of ["viewer", "owner"]) for (const collection of ["reservations", "sources"]) {
    const fields = collection === "reservations" ? ["id", "key", "title", "category", "status", "sourceReference", "startsAtUtc", "endsAtUtc", "timeZone"] :
      ["id", "key", "reference", "type", "status", "freshness", "confirmed", "stale", "lastVerifiedAt", "checkedAt"];
    for (const fault of ["missing", "empty", "removed", "extra", "duplicate", "wrong-id",
      ...fields.map(field => `field-${field}`), "absent-key", "absent-timeZone", "absent-maxAgeSeconds"]) {
      if (collection === "reservations" && fault === "absent-maxAgeSeconds" ||
        collection === "sources" && fault === "absent-timeZone") continue;
      const fixture = mock(`snapshot-${actor}-${collection}-${fault}`);
      const label = `${actor === "viewer" ? "Viewer reads archive" : "Owner exports selected archive"} ${collection}`;
      await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
        new RegExp(`${label}: ${fault.startsWith("absent-") ? "missing fields" : "IDs or (?:record count|retained fields) changed"}`),
        `${actor} ${collection} ${fault}`);
      assert.equal(fixture.templates.size, 0);
    }
  }
  const reordered = mock("snapshot-owner-collections-reordered");
  await verifyM03({ ...base, mutate: true, fetchImpl: reordered.fetchImpl });
  assert.equal(reordered.templates.size, 0);
});

test("M03 compares source freshness age when available and between viewer and owner snapshots", async () => {
  const baseline = mock("snapshot-source-baseline-age");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: baseline.fetchImpl }),
    /Viewer reads archive sources: IDs or retained fields changed/);
  assert.equal(baseline.templates.size, 0);
  for (const actor of ["viewer", "owner"]) {
    const fixture = mock(`snapshot-${actor}-sources-field-maxAgeSeconds`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      /Owner exports selected archive viewer sources: IDs or retained fields changed/);
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 rejects each root settings field in both viewer and owner archive snapshots", async () => {
  for (const field of archiveSettings) for (const actor of ["viewer", "owner"]) {
    const fixture = mock(`archive-settings-${actor}-${field}`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      actor === "viewer" ? /Viewer reads archive: trip settings leaked/ : /Owner exports selected archive: trip settings leaked/);
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 rejects restored settings changes including currency and the non-dietary pace preference", async () => {
  for (const [fault, field] of [
    ["currency", "currency"], ["pace", "preferences"], ["currency-pace", "currency"], ["budget", "budget"],
    ["timeZone", "timeZone"], ["dietary", "preferences"], ["preferences", "preferences"], ["travelerPreferences", "travelerPreferences"],
  ]) {
    const fixture = mock(`restore-settings-${fault}`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      new RegExp(`Restore clone: ${field} changed`));
    assert.equal(fixture.templates.size, 0);
    assert.equal(fixture.trips.get(tripA).members.size, 1);
  }
  const reordered = mock("restore-settings-reordered-preferences");
  await verifyM03({ ...base, mutate: true, fetchImpl: reordered.fetchImpl });
  assert.equal(reordered.templates.size, 0);
});

test("M03 rejects seeded template itinerary field changes before archive snapshots are compared", async () => {
  const fixture = mock("changed-template-itinerary");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
    /Seeded itinerary: template itinerary retained fields changed/);
  assert.equal(fixture.templates.size, 0);
});

test("M03 requires document availability after uploading and verifying the bytes before capturing the baseline", async () => {
  const fixture = mock("seed-document-availability");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
    /Seeded documents after upload: private document availability missing/);
  assert.equal(fixture.templates.size, 0);
});

test("M03 rejects restored reservation, source, document metadata and raw document loss or changes", async () => {
  for (const [fault, label] of [
    ["restore-reservations", /Restored reservations: records changed/],
    ["restore-reservation-reference", /Restored reservations: records changed/],
    ["restore-sources", /Restored sources: records changed/],
    ["restore-source-url", /Restored sources: records changed/],
    ["restore-documents", /Restored documents: records changed/],
    ["restore-document-metadata", /Restored documents: records changed/],
    ["restore-document-availability", /Restored documents: records changed/],
    ["restore-document-bytes", /Restored document bytes: data changed/],
    ["restore-document-missing", /Restored document bytes: expected HTTP 200, got 404/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
      assert.match(error.message, label);
      assert.doesNotMatch(error.message, new RegExp(privateValues.join("|")));
      return true;
    });
    assert.equal(fixture.templates.size, 0);
    assert.equal(fixture.trips.get(tripA).members.size, 1);
  }
});

test("M03 rejects lost or changed restored memory and lesson content against the creation responses", async () => {
  for (const key of ["memory", "lesson"]) for (const field of ["title", "body", "missing"]) {
    const fixture = mock(`restore-${key}-${field}`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      new RegExp(`Restored ${key === "memory" ? "memories" : "lessons"}: records changed`));
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 rejects changed memory and lesson content in viewer and owner archive snapshots", async () => {
  for (const actor of ["viewer", "owner"]) for (const key of ["memory", "lesson"]) for (const field of ["title", "body"]) {
    const fixture = mock(`archive-${actor}-${key}-${field}`);
    const label = actor === "viewer" ? "Viewer reads archive" : "Owner exports selected archive";
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      new RegExp(`${label} ${key === "memory" ? "memories" : "lessons"}: records changed`));
    assert.equal(fixture.templates.size, 0);
  }
});

test("M03 rejects unknown memory and lesson fields even when creation and snapshots agree", async () => {
  for (const key of ["memories", "lessons"])
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: mock(`entry-extra-${key}`).fetchImpl }),
      new RegExp(`Viewer reads archive ${key}: unexpected fields`));
});

test("M03 enforces archive allowlists and selected-trip metadata in viewer and owner snapshots", async () => {
  for (const actor of ["viewer", "owner"]) {
    const label = actor === "viewer" ? "Viewer reads archive" : "Owner exports selected archive";
    for (const [fault, expected] of [
      ["root-extra", /unexpected fields/], ["root-missing", /missing fields/], ["root-id", actor === "viewer" ? /unexpected identifier/ : /unexpected fields/],
      ["metadata-slug", /slug changed/], ["metadata-title", /title changed/], ["metadata-start", /startDate changed/],
      ["metadata-end", /endDate changed/], ["metadata-archived", /archivedAt changed/],
      ["metadata-foreign", /inaccessible trip disclosed/],
      ["nested-itinerary", /itinerary: unexpected fields/], ["nested-reservations", /reservations: unexpected fields/],
      ["nested-sources", /sources: unexpected fields/],
    ]) {
      const fixture = mock(`archive-${actor}-${fault}`);
      await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
        assert.ok(error.message.startsWith(label), error.message);
        assert.match(error.message, expected);
        assert.doesNotMatch(error.message, new RegExp(`${tripA}|${tripB}|${privateValues.join("|")}`));
        return true;
      }, `${actor} ${fault}`);
      assert.equal(fixture.templates.size, 0);
    }
  }
});

test("M03 verifies canonical sibling restore state and memory independently without affecting the first clone", async () => {
  for (const [fault, label] of [
    ["canonical-restore-state", /Canonical sibling restore: state, title or revision changed unexpectedly/],
    ["canonical-restore-memory", /Canonical sibling restored memories: records changed/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), label);
    assert.equal(fixture.templates.size, 0);
    assert.equal([...fixture.trips.values()].filter(row => row.state === "archived").length, 2);
  }
  const revoked = mock("revoked-canonical");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: revoked.fetchImpl }),
    /B revoked from clone canonical restore: expected HTTP 404, got 200/);
  assert.equal(revoked.templates.size, 0);
});

test("M03 verifies the revoked clone viewer loses populated trip, archive and settings access", async () => {
  const fixture = mock("clone-revocation");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), /B revoked from clone: expected HTTP 404, got 200/);
  assert.ok(fixture.calls.some(call => call.path.endsWith("/members") && call.method === "GET" && call.headers.Cookie?.includes(accountA.session)));
  assert.equal(fixture.templates.size, 0);
  assert.ok([...fixture.trips.values()].filter(row => row.slug !== "m03-synthetic-a" && row.slug !== "m03-synthetic-b")
    .every(row => row.members.size === 1));
});

test("M03 recovers only its own synthetic writes when a mutation result is ambiguous", async () => {
  for (const [fault, label] of [
    ["template-ambiguous", /Create template: expected HTTP 201, got 503/],
    ["clone-ambiguous", /Clone template: expected HTTP 201, got 503/],
    ["member-ambiguous", /Add B as viewer: expected HTTP 202, got 503/],
    ["clone-member-ambiguous", /Add B to clone as viewer: expected HTTP 202, got 503/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl, sleep: noDelay }), error => {
      assert.match(error.message, label);
      if (fault === "member-ambiguous") assert.match(error.message, /unresolved pending B invitation/);
      if (fault === "clone-member-ambiguous") assert.match(error.message, /unresolved pending B clone invitation/);
      return true;
    });
    assert.equal(fixture.templates.size, 0);
    assert.equal(fixture.trips.get(tripA).members.size, 1);
    if (fault === "clone-ambiguous" || fault === "member-ambiguous")
      assert.equal([...fixture.trips.values()].filter(row => row.state === "archived").length, fault === "clone-ambiguous" ? 1 : 2);
    if (fault === "template-ambiguous") assert.ok(fixture.calls.some(call => call.path === "/api/v1/templates" && call.method === "GET"));
    if (fault === "member-ambiguous") assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripA}/members` && call.method === "GET"));
    if (fault === "clone-member-ambiguous") assert.ok([...fixture.trips.values()].filter(row => row.slug !== "m03-synthetic-a" && row.slug !== "m03-synthetic-b")
      .every(row => row.members.size === 1));
  }
});

test("M03 cancels a known pending invitation when B acceptance fails without exposing tokens", async () => {
  const fixture = mock("accept-fails");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
    assert.match(error.message, /B accepts viewer invitation/);
    assert.doesNotMatch(error.message, /i{43}/);
    return true;
  });
  const cancel = fixture.calls.find(call => call.path.includes("/invites/") && call.method === "DELETE");
  assert.ok(cancel);
  assert.equal(cancel.headers["X-Travel-CSRF"], accountA.csrf);
  assert.equal(fixture.invitations.size, 0);
  assert.equal(fixture.trips.get(tripA).members.size, 1);
});

test("M03 cancels a known clone invitation when B acceptance fails without exposing tokens", async () => {
  const fixture = mock("clone-accept-fails");
  await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }), error => {
    assert.match(error.message, /B accepts clone viewer invitation/);
    assert.doesNotMatch(error.message, /j{43}/);
    return true;
  });
  const cancel = fixture.calls.find(call => call.path.includes("/invites/") && call.method === "DELETE");
  assert.ok(cancel);
  assert.equal(cancel.headers["X-Travel-CSRF"], accountA.csrf);
  assert.equal(fixture.invitations.size, 0);
  assert.ok([...fixture.trips.values()].filter(row => row.slug.endsWith("-one")).every(row => row.members.size === 1));
});
