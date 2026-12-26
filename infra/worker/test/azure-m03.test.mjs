import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { missingM03Configuration, verifyM03 } from "../../azure/verify-m03.mjs";

const origin = "https://travel.jamula.net";
const sha = "e".repeat(64);
const tripA = "a0000000-0000-4000-8000-00000000000a";
const tripB = "b0000000-0000-4000-8000-00000000000b";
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

function mock(fault) {
  const calls = [];
  const userA = randomUUID(); const userB = randomUUID();
  const sessions = new Map([[accountA.session, { userId: userA, sessionId: randomUUID(), csrfToken: accountA.csrf, isOwner: false }],
    [accountB.session, { userId: userB, sessionId: randomUUID(), csrfToken: accountB.csrf, isOwner: false }]]);
  const trip = (id, slug, title) => ({ id, slug, title, revision: 1, state: "upcoming", budget: null, currency: null,
    preferences: null, startDate: "2099-06-10", endDate: "2099-06-12", members: new Map(), entries: [], itinerary: [], memories: [], lessons: [],
    reservations: [], documents: [], sources: [], rawDocument: null });
  const a = trip(tripA, "m03-synthetic-a", "M03 synthetic A");
  const b = trip(tripB, "m03-synthetic-b", "M03 synthetic B");
  a.members.set(userA, "owner"); b.members.set(userB, "owner");
  const trips = new Map([[tripA, a], [tripB, b]]); const templates = new Map();
  let archiveFailed = false;
  const role = (item, user) => item?.members.get(user);
  const view = (item, user) => ({ id: item.id, slug: item.slug, title: item.title, revision: item.revision, role: role(item, user),
    state: item.state, budget: item.budget, currency: item.currency, timeZone: item.timeZone, preferences: item.preferences });
  const archive = item => ({ tripId: item.id, slug: item.slug, title: item.title, startDate: item.startDate, endDate: item.endDate,
    archivedAt: item.archivedAt, memories: item.memories, lessons: item.lessons, itinerary: item.itinerary.map(row => ({
      id: row.id, key: row.key, title: row.title, kind: row.kind, status: row.status, sourceReference: row.sourceReference, position: row.position,
      localDate: row.dateOnly ? row.day : null, startsAtUtc: row.startsAtUtc, endsAtUtc: row.endsAtUtc, timeZone: row.timeZone, dateOnly: row.dateOnly
    })), reservations: item.reservations.map(({ reference, ...row }) => row), sources: item.sources.map(({ url, ...row }) => row) });
  const entries = values => values.map(row => ({ id: randomUUID(), title: row.title, dayOffset: row.dayOffset ?? 0, sortOrder: row.sortOrder ?? 0 }));
  const itinerary = values => values.map((row, index) => ({ id: randomUUID(), key: `template-${index + 1}`, title: row.title, kind: "activity",
    day: row.dayOffset === 1 ? "2099-06-11" : "2099-06-10", sourceId: undefined, position: row.sortOrder,
    status: "optional", sourceReference: "template", dateOnly: true, reservationId: null, startsAtUtc: null, endsAtUtc: null, timeZone: null }));
  let readFailures = 0;
  let ambiguous = false;
  let cloneRevocationFault = false;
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
    else if (path === "/api/v1/trips" && method === "GET") {
      const visible = [...trips.values()].filter(item => role(item, user));
      if (fault === "cross-dashboard" && user === userA) visible.push(b);
      result = ok({ trips: visible.map(item => view(item, user)), archived: visible.filter(item => item.state === "archived").map(item => view(item, user)) });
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
        item.sources = [{ id: randomUUID(), key: "template", reference: "template" }];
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
      if (!access) result = fault === "cross-trip" && target === b && user === userA ? ok({ secret: privateValues[0] }) : notFound();
      else if (!pathParts[4] && method === "GET") result = ok(view(target, user));
      else if (pathParts[4] === "members" && !pathParts[5] && method === "GET") {
        result = access === "owner" ? ok({ members: [...target.members].map(([userId, role]) => ({ userId, role })) }) : forbidden();
      } else if (pathParts[4] === "members" && !pathParts[5] && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (target.members.has(data.userId)) result = conflict();
        else { target.members.set(data.userId, data.role); result = ok({ userId: data.userId, role: data.role }); }
      } else if (pathParts[4] === "members" && pathParts[5]) {
        const member = pathParts[5];
        if (access !== "owner") result = forbidden();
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
      else if (pathParts[4] === "itinerary" && method === "GET") result = ok({ itinerary: target.itinerary });
      else if (pathParts[4] === "import" && method === "POST") {
        if (target.itinerary.length === 2) {
          target.itinerary.push(...["arrival", "optional", "research"].map((key, index) => ({
            id: randomUUID(), key, title: `Imported ${key}`, kind: "activity", position: index + 1, day: "2027-04-02",
            localDate: null, startsAtUtc: "2027-04-02T01:30:00Z", endsAtUtc: null, timeZone: "Asia/Singapore",
            dateOnly: false, status: "optional", sourceReference: "SG-TEST:hotel", reservationId: null
          })));
          target.reservations = [{ id: randomUUID(), key: "hotel", title: "Hotel", category: "hotel", status: "confirmed",
            reference: "SG-TEST-R1", sourceReference: "SG-TEST:hotel" }, { id: randomUUID(), key: "flight", title: "Flight",
            category: "flight", status: "conflicted", reference: "SG-TEST-R2", sourceReference: "SG-TEST:flight" }];
          target.documents = [{ id: randomUUID(), key: "sg-test-itinerary", title: "Synthetic itinerary metadata", mediaType: "application/pdf",
            status: "unverified", sourceId: randomUUID(), sourceReference: "SG-TEST:hotel" }];
          target.sources.push({ id: randomUUID(), key: "official", reference: "SG-TEST:official-entry", url: "https://example.test/official" });
        }
        result = ok({ tripId: target.id, reservations: 2, documents: 1 }, 201);
      } else if (pathParts[4] === "reservations" && method === "GET") result = ok({ reservations: target.reservations });
      else if (pathParts[4] === "sources" && method === "GET") result = ok({ sources: target.sources });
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
            target[key].push(row); result = ok(row, 201);
          }
        } else result = ok({ [key]: target[key] });
      }
      else if (pathParts[4] === "template" && method === "POST") {
        const id = randomUUID();
        templates.set(id, { id, name: data.name, owner: user, entries: entries(target.itinerary.map(row => ({
          title: row.title, dayOffset: row.day === "2099-06-11" ? 1 : 0, sortOrder: row.position }))) });
        result = ok({ id, name: data.name }, 201);
      } else if (pathParts[4] === "archive" && pathParts[5] === "restore" && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (target.revision !== data.revision || target.state !== "archived") result = conflict();
        else {
          target.state = "upcoming"; target.revision++; target.archivedAt = null; result = ok(view(target, user));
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
        else if (pathParts[5] === "export") result = ok({ format: "travel-trip-archive", version: 1, ...archive(target) });
        else result = ok(archive(target));
      } else if (["archive", "restore"].includes(pathParts[4]) && method === "POST") {
        if (access !== "owner") result = forbidden();
        else if (fault === "archive-once" && !archiveFailed && pathParts[4] === "archive") { archiveFailed = true; result = { status: 503, body: { error: privateValues[0] } }; }
        else if (target.revision !== data.revision || (pathParts[4] === "archive" ? target.state === "archived" : target.state !== "archived")) result = conflict();
        else { target.state = pathParts[4] === "archive" ? "archived" : "upcoming"; target.archivedAt = target.state === "archived" ? "2099-06-10T00:00:00Z" : null; target.revision++; result = ok(view(target, user)); }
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
    if (fault?.startsWith("archive-settings-") && pathParts[4] === "archive" && method === "GET" && result?.status === 200) {
      const [, , actor, field] = fault.split("-");
      if (actor === "viewer" && !pathParts[5] || actor === "owner" && pathParts[5] === "export") result.body[field] = null;
    }
    if (fault === "changed-template-itinerary" && pathParts[4] === "itinerary" && method === "GET" && result?.status === 200 &&
      trips.get(pathParts[3])?.reservations.length) result.body.itinerary[0].kind = "changed";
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
    if (fault === "template-ambiguous" && path === "/api/v1/templates" && method === "POST" ||
      fault === "clone-ambiguous" && pathParts[2] === "templates" && pathParts[4] === "trips" && method === "POST" ||
      fault === "member-ambiguous" && path === `/api/v1/trips/${tripA}/members` && method === "POST" ||
      fault === "clone-member-ambiguous" && pathParts[2] === "trips" && pathParts[4] === "members" && pathParts[3] !== tripA && method === "POST") {
      if (!ambiguous) { ambiguous = true; result = { status: 503, body: { error: privateValues[0] } }; }
    }
    return new Response(JSON.stringify((result ?? notFound()).body), { status: (result ?? notFound()).status });
  };
  return { fetchImpl, calls, trips, templates };
}

test("M03 read-only verifies deployed revision, Cosmos readiness and distinct synthetic dashboards without mutations", async () => {
  const fixture = mock();
  const result = await verifyM03({ ...base, fetchImpl: fixture.fetchImpl });
  assert.equal(result.mode, "read-only");
  assert.equal(result.revision, sha);
  assert.deepEqual(result.evidence, ["deployed revision matches", "cross-group dashboards and equivalent 404s"]);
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
  assert.equal(result.evidence.length, 6);
  assert.match(result.evidence[4], /revisions 3->4->5; data retained; owner-only selected export/);
  assert.match(result.evidence[5], /editor budget\/timezone\/preferences, invalid states and sibling\/account isolation/);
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
  const template = fixture.calls.find(call => call.path === "/api/v1/templates" && call.method === "POST");
  assert.deepEqual([template.data.entries[0].bookingReference, template.data.entries[0].privateDocument, template.data.travelerName], privateValues);
  assert.doesNotMatch(JSON.stringify(result), new RegExp(privateValues.join("|")));
  assert.ok(fixture.calls.some(call => call.path === `/api/v1/trips/${tripA}/archive` && call.method === "POST" && call.headers["X-Travel-CSRF"] === accountB.csrf));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/archive/restore") && call.method === "POST" && call.headers["X-Travel-CSRF"] === accountA.csrf));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/archive/export") && call.headers.Cookie?.includes(accountB.session)));
  assert.ok(fixture.calls.some(call => call.path.endsWith("/settings") && call.data?.timeZone === "America/New_York" && call.headers["X-Travel-CSRF"] === accountB.csrf));
  const first = [...fixture.trips.values()].find(row => row.slug.endsWith("-one"));
  const restore = fixture.calls.findIndex(call => call.path === `/api/v1/trips/${first.id}/archive/restore` && call.method === "POST");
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

test("M03 rejects each root settings field in both viewer and owner archive snapshots", async () => {
  for (const field of archiveSettings) for (const actor of ["viewer", "owner"]) {
    const fixture = mock(`archive-settings-${actor}-${field}`);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl }),
      actor === "viewer" ? /Viewer reads archive: trip settings leaked/ : /Owner exports selected archive: trip settings leaked/);
    assert.equal(fixture.templates.size, 0);
  }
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
    ["member-ambiguous", /Add B as viewer: expected HTTP 200, got 503/],
    ["clone-member-ambiguous", /Add B to clone as viewer: expected HTTP 200, got 503/],
  ]) {
    const fixture = mock(fault);
    await assert.rejects(verifyM03({ ...base, mutate: true, fetchImpl: fixture.fetchImpl, sleep: noDelay }), label);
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
