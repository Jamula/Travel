using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class MultiTripTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Session_memberships_expose_only_the_current_users_trip_ids_and_roles(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "private-synthetic-trip");
        var viewer = await host.User("Viewer", "viewer", owner, trip);
        var editor = await host.User("Editor", "editor", owner, trip);
        var other = await host.Create(owner, "another-private-trip");
        await host.Add(viewer, owner, other, "viewer");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/auth/session/trips")).StatusCode);
        var response = await host.Send("GET", "/api/v1/auth/session/trips", viewer);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await host.Body(response);
        CollectionAssert.AreEquivalent(new[] { "trips" }, body.EnumerateObject().Select(property => property.Name).ToArray());
        var rows = body.GetProperty("trips").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { trip, other }, rows.Select(row => row.GetProperty("id").GetString()).ToArray());
        foreach (var row in rows)
        {
            CollectionAssert.AreEquivalent(new[] { "id", "role" }, row.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.AreEqual("viewer", row.GetProperty("role").GetString());
        }
        Assert.IsFalse(body.GetRawText().Contains("private-synthetic-trip", StringComparison.Ordinal));
        var editorRows = (await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", editor)))
            .GetProperty("trips").EnumerateArray().ToArray();
        Assert.AreEqual(1, editorRows.Length);
        Assert.AreEqual(trip, editorRows[0].GetProperty("id").GetString());
        Assert.AreEqual("editor", editorRows[0].GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{trip}/members/{viewer.UserId}", owner)).StatusCode);
        var remaining = (await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", viewer)))
            .GetProperty("trips").EnumerateArray().ToArray();
        Assert.AreEqual(1, remaining.Length);
        Assert.AreEqual(other, remaining[0].GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{other}/members/{viewer.UserId}", owner)).StatusCode);
        var empty = await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", viewer));
        Assert.AreEqual(0, empty.GetProperty("trips").GetArrayLength());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dashboard_is_private_and_inclusive_at_fixed_boundaries(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var active = await host.Create(owner, "active", "2026-12-21", "2026-12-21");
        var upcoming = await host.Create(owner, "upcoming", "2026-12-22", "2026-12-24");
        var past = await host.Create(owner, "past", "2026-12-19", "2026-12-20");
        var unscheduled = await host.Create(owner, "unscheduled");
        var archived = await host.Create(owner, "archived", "2026-12-21", "2026-12-22");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{archived}/archive", owner, new { })).StatusCode);
        var dashboard = await host.Body(await host.Send("GET", "/api/v1/trips", owner));
        Assert.AreEqual(active, dashboard.GetProperty("active")[0].GetProperty("id").GetString());
        Assert.AreEqual(upcoming, dashboard.GetProperty("upcoming")[0].GetProperty("id").GetString());
        Assert.AreEqual(past, dashboard.GetProperty("past")[0].GetProperty("id").GetString());
        Assert.AreEqual(archived, dashboard.GetProperty("archived")[0].GetProperty("id").GetString());
        Assert.AreEqual(2, dashboard.GetProperty("unscheduled").GetArrayLength());
        Assert.IsTrue(dashboard.GetProperty("unscheduled").EnumerateArray().Any(row => row.GetProperty("id").GetString() == unscheduled));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/trips", owner,
            new { title = "Invalid", slug = "invalid", startDate = "2026-12-22", endDate = "2026-12-20" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/trips", owner,
            new { title = "Invalid", slug = "invalid", startDate = "2026-12-22" })).StatusCode);
        var outsider = await host.User("Other", "viewer", owner, active);
        var outsiderDashboard = await host.Body(await host.Send("GET", "/api/v1/trips/dashboard", outsider));
        Assert.AreEqual(1, outsiderDashboard.GetProperty("trips").GetArrayLength());
        Assert.AreEqual(active, outsiderDashboard.GetProperty("trips")[0].GetProperty("id").GetString());
        Assert.AreEqual("viewer", outsiderDashboard.GetProperty("trips")[0].GetProperty("role").GetString());
        Assert.IsTrue((await host.Body(await host.Send("GET", "/api/v1/auth/session", owner))).GetProperty("isOwner").GetBoolean());
        Assert.IsFalse((await host.Body(await host.Send("GET", "/api/v1/auth/session", outsider))).GetProperty("isOwner").GetBoolean());
        var unknown = Guid.NewGuid().ToString();
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{unknown}", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{upcoming}", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{active}/members/{outsider.UserId}", owner)).StatusCode);
        Assert.AreEqual(0, (await host.Body(await host.Send("GET", "/api/v1/trips/dashboard", outsider))).GetProperty("trips").GetArrayLength());
        var start = new DateOnly(2026, 12, 21);
        var end = new DateOnly(2026, 12, 22);
        Assert.AreEqual("upcoming", MultiTripService.State(start, end, null, null, new(2026, 12, 20, 23, 59, 0, TimeSpan.Zero)));
        Assert.AreEqual("active", MultiTripService.State(start, end, null, null, new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual("active", MultiTripService.State(start, end, null, null, new(2026, 12, 22, 23, 59, 0, TimeSpan.Zero)));
        Assert.AreEqual("past", MultiTripService.State(start, end, null, null, new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual("unscheduled", MultiTripService.State(null, null, null, null, new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Distinct_trip_owners_keep_dashboard_aliases_and_protected_summaries_isolated(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var setup = await host.Bootstrap();
        var tripA = await host.Create(setup, "m03-synthetic-a");
        var tripB = await host.Create(setup, "m03-synthetic-b");
        var ownerA = await host.User("Synthetic Owner A", "owner", setup, tripA);
        var ownerB = await host.User("Synthetic Owner B", "owner", setup, tripB);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{tripA}/members/{setup.UserId}", ownerA)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{tripB}/members/{setup.UserId}", ownerB)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{tripB}/archive", ownerB, new { revision = 1 })).StatusCode);
        var unknown = Guid.NewGuid().ToString();
        foreach (var (owner, target, foreign, group) in new[] {
            (ownerA, tripA, tripB, "unscheduled"), (ownerB, tripB, tripA, "archived") })
        {
            var path = $"/api/v1/trips/{target}";
            var detail = await host.Body(await host.Send("GET", path, owner));
            Assert.AreEqual(target, detail.GetProperty("id").GetString());
            Assert.AreEqual("owner", detail.GetProperty("role").GetString());
            Assert.AreEqual(group, detail.GetProperty("state").GetString());
            Assert.AreEqual(group, detail.GetProperty("status").GetString());
            var alias = await host.Body(await host.Send("GET", $"{path}/details", owner));
            CollectionAssert.AreEquivalent(detail.EnumerateObject().Select(property => property.Name).ToArray(),
                alias.EnumerateObject().Select(property => property.Name).ToArray());
            foreach (var property in detail.EnumerateObject())
                Assert.AreEqual(property.Value.ToString(), alias.GetProperty(property.Name).ToString(), property.Name);
            foreach (var dashboardPath in new[] { "/api/v1/trips", "/api/v1/trips/dashboard", "/api/v1/dashboard" })
            {
                var dashboard = await host.Body(await host.Send("GET", dashboardPath, owner));
                var listed = dashboard.GetProperty("trips").EnumerateArray().Single();
                Assert.AreEqual(target, listed.GetProperty("id").GetString());
                foreach (var property in detail.EnumerateObject())
                    Assert.AreEqual(property.Value.ToString(), listed.GetProperty(property.Name).ToString(), property.Name);
                foreach (var name in new[] { "upcoming", "active", "archived", "unscheduled", "past" })
                {
                    var rows = dashboard.GetProperty(name).EnumerateArray().ToArray();
                    if (name == group)
                        Assert.AreEqual(target, rows.Single().GetProperty("id").GetString());
                    else
                        Assert.AreEqual(0, rows.Length);
                }
                var raw = dashboard.GetRawText();
                Assert.IsFalse(raw.Contains(foreign, StringComparison.Ordinal));
                Assert.IsFalse(raw.Contains(foreign == tripA ? "m03-synthetic-a" : "m03-synthetic-b", StringComparison.Ordinal));
            }
            foreach (var suffix in new[] { "", "/details" })
                await AssertSameNotFound(await host.Send("GET", $"/api/v1/trips/{foreign}{suffix}", owner),
                    await host.Send("GET", $"/api/v1/trips/{unknown}{suffix}", owner));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dashboard_creation_archive_restore_and_empty_groups_do_not_disclose_another_account(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var outsider = await host.User("Other", "viewer", owner, owner.Trip);
        var trip = await host.Create(owner, "dashboard-private");
        var path = $"/api/v1/trips/{trip}";
        var unknown = $"/api/v1/trips/{Guid.NewGuid()}";

        async Task<JsonElement> Dashboard(Session session) => await host.Body(await host.Send("GET", "/api/v1/trips/dashboard", session));
        string[] Ids(JsonElement dashboard, string group) => dashboard.GetProperty(group).EnumerateArray().Select(row => row.GetProperty("id").GetString()!).ToArray();
        void AssertOnly(JsonElement dashboard, string group, params string[] ids)
        {
            foreach (var name in new[] { "upcoming", "active", "archived", "unscheduled", "past" })
                CollectionAssert.AreEquivalent(name == group ? ids : [], Ids(dashboard, name));
        }

        var initial = await Dashboard(outsider);
        CollectionAssert.AreEquivalent(new[] { owner.Trip }, Ids(initial, "trips"));
        AssertOnly(initial, "unscheduled", owner.Trip);
        Assert.IsFalse(initial.GetRawText().Contains("dashboard-private", StringComparison.Ordinal));
        await AssertSameNotFound(await host.Send("GET", path, outsider), await host.Send("GET", unknown, outsider));
        await AssertSameNotFound(await host.Send("GET", $"{path}/details", outsider), await host.Send("GET", $"{unknown}/details", outsider));
        var scheduled = await host.Create(owner, "dashboard-scheduled", "2026-12-22", "2026-12-23");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{path}/archive", owner, new { revision = 1 })).StatusCode);
        var ownerDashboard = await Dashboard(owner);
        CollectionAssert.AreEquivalent(new[] { owner.Trip, trip, scheduled }, Ids(ownerDashboard, "trips"));
        CollectionAssert.AreEquivalent(new[] { trip }, Ids(ownerDashboard, "archived"));
        CollectionAssert.AreEquivalent(new[] { scheduled }, Ids(ownerDashboard, "upcoming"));
        CollectionAssert.AreEquivalent(new[] { owner.Trip }, Ids(ownerDashboard, "unscheduled"));
        var outsiderDashboard = await Dashboard(outsider);
        CollectionAssert.AreEquivalent(new[] { owner.Trip }, Ids(outsiderDashboard, "trips"));
        AssertOnly(outsiderDashboard, "unscheduled", owner.Trip);
        Assert.IsFalse(outsiderDashboard.GetRawText().Contains("dashboard-private", StringComparison.Ordinal));
        Assert.IsFalse(outsiderDashboard.GetRawText().Contains("dashboard-scheduled", StringComparison.Ordinal));
        await AssertSameNotFound(await host.Send("GET", path, outsider), await host.Send("GET", unknown, outsider));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{path}/restore", owner, new { revision = 2 })).StatusCode);
        var restored = await Dashboard(owner);
        CollectionAssert.AreEquivalent(new[] { owner.Trip, trip }, Ids(restored, "unscheduled"));
        Assert.AreEqual(0, Ids(restored, "archived").Length);
        var restoredTrip = restored.GetProperty("trips").EnumerateArray().Single(row => row.GetProperty("id").GetString() == trip);
        Assert.AreEqual("unscheduled", restoredTrip.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, restoredTrip.GetProperty("startDate").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, restoredTrip.GetProperty("endDate").ValueKind);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{outsider.UserId}", owner)).StatusCode);
        var empty = await Dashboard(outsider);
        Assert.AreEqual(0, Ids(empty, "trips").Length);
        AssertOnly(empty, "");
        await AssertSameNotFound(await host.Send("GET", path, outsider), await host.Send("GET", unknown, outsider));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_memberships_expose_only_own_trip_ids_and_roles(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var dedicated = await host.Create(owner, "dedicated");
        var second = await host.Create(owner, "second", "2026-12-22", "2026-12-23");
        var viewer = await host.User("Viewer", "viewer", owner, dedicated);
        var outsider = await host.User("Outsider", "viewer", owner, owner.Trip);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/auth/session/trips")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{dedicated}/settings", owner,
            new { revision = 1, budget = 125.50m, currency = "USD", timeZone = "UTC", preferences = new { pace = "relaxed" } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{dedicated}/archive", owner)).StatusCode);
        var response = await host.Send("GET", "/api/v1/auth/session/trips", viewer);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
        var minimal = await host.Body(response);
        CollectionAssert.AreEqual(new[] { "trips" }, minimal.EnumerateObject().Select(property => property.Name).ToArray());
        var row = minimal.GetProperty("trips").EnumerateArray().Single();
        CollectionAssert.AreEquivalent(new[] { "id", "role" }, row.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(dedicated, row.GetProperty("id").GetString());
        Assert.AreEqual("viewer", row.GetProperty("role").GetString());
        var dashboard = await host.Body(await host.Send("GET", "/api/v1/trips", viewer));
        Assert.AreEqual("dedicated", dashboard.GetProperty("trips")[0].GetProperty("title").GetString());
        Assert.AreEqual(125.50m, dashboard.GetProperty("trips")[0].GetProperty("budget").GetDecimal());
        var other = await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", outsider));
        Assert.AreEqual(owner.Trip, other.GetProperty("trips").EnumerateArray().Single().GetProperty("id").GetString());

        await host.Add(viewer, owner, second, "editor");
        var multiple = await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", viewer));
        var rows = multiple.GetProperty("trips").EnumerateArray().ToArray();
        Assert.AreEqual(2, rows.Length);
        Assert.IsTrue(rows.All(item => item.EnumerateObject().Count() == 2));
        Assert.AreEqual("viewer", rows.Single(item => item.GetProperty("id").GetString() == dedicated).GetProperty("role").GetString());
        Assert.AreEqual("editor", rows.Single(item => item.GetProperty("id").GetString() == second).GetProperty("role").GetString());
        var ownerRows = (await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", owner))).GetProperty("trips").EnumerateArray();
        Assert.IsTrue(ownerRows.All(item => item.GetProperty("role").GetString() == "owner"));
        Assert.AreEqual(3, ownerRows.Count());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{dedicated}/members/{viewer.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{second}/members/{viewer.UserId}", owner)).StatusCode);
        var empty = await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", viewer));
        Assert.AreEqual(0, empty.GetProperty("trips").GetArrayLength());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Templates_exclude_sensitive_inputs_and_clone_independent_ids(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var created = await host.Body(await host.Send("POST", "/api/v1/templates", owner, new { name = "Reusable", travelerName = "PII sentinel",
            entries = new[] { new { title = "Museum", dayOffset = 1, sortOrder = 0, category = "culture", bookingReference = "BOOKING-SENTINEL", privateDocument = "DOC-SENTINEL" } } }));
        var template = created.GetProperty("id").GetString()!;
        var view = await host.Body(await host.Send("GET", $"/api/v1/templates/{template}", owner));
        var entry = view.GetProperty("entries")[0];
        var entryId = entry.GetProperty("id").GetString()!;
        Assert.AreEqual("Museum", entry.GetProperty("title").GetString());
        Assert.IsFalse(view.GetRawText().Contains("SENTINEL", StringComparison.Ordinal));
        Assert.IsFalse(view.GetRawText().Contains("culture", StringComparison.Ordinal));
        var one = await host.Clone(owner, template, "one");
        var two = await host.Clone(owner, template, "two");
        var first = await host.Body(await host.Send("GET", $"/api/v1/trips/{one}/template-entries", owner));
        var second = await host.Body(await host.Send("GET", $"/api/v1/trips/{two}/template-entries", owner));
        var firstId = first.GetProperty("entries")[0].GetProperty("id").GetString();
        var secondId = second.GetProperty("entries")[0].GetProperty("id").GetString();
        Assert.AreNotEqual(entryId, firstId);
        Assert.AreNotEqual(firstId, secondId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{one}/settings", owner,
            new { title = "Only this trip", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/templates/{template}", owner,
            new { name = "Updated", entries = new[] { new { title = "Park", dayOffset = 2 } } })).StatusCode);
        var unchanged = await host.Body(await host.Send("GET", $"/api/v1/trips/{two}/template-entries", owner));
        Assert.AreEqual("Museum", unchanged.GetProperty("entries")[0].GetProperty("title").GetString());
        Assert.AreEqual(secondId, unchanged.GetProperty("entries")[0].GetProperty("id").GetString());
        Assert.AreEqual("Only this trip", (await host.Body(await host.Send("GET", $"/api/v1/trips/{one}", owner))).GetProperty("title").GetString());
        var snapshot = await host.Body(await host.Send("POST", $"/api/v1/trips/{two}/template", owner, new { name = "From clone" }));
        var snapshotId = snapshot.GetProperty("id").GetString()!;
        var snapshotEntries = await host.Body(await host.Send("GET", $"/api/v1/templates/{snapshotId}", owner));
        Assert.AreEqual("Museum", snapshotEntries.GetProperty("entries")[0].GetProperty("title").GetString());
        Assert.AreNotEqual(secondId, snapshotEntries.GetProperty("entries")[0].GetProperty("id").GetString());
        var outsider = await host.User("Other", "viewer", owner, one);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/templates/{template}", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/templates/{template}/trips", outsider,
            new { title = "Denied", slug = "denied" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/templates/{template}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{two}", owner)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Template_clone_itinerary_edits_preserve_original_snapshot_and_sibling(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var template = await host.Body(await host.Send("POST", "/api/v1/templates", owner, new { name = "Reusable",
            entries = new[] { new { title = "Museum", dayOffset = 1, sortOrder = 1 } } }));
        var templateId = template.GetProperty("id").GetString()!;
        var original = await host.Body(await host.Send("GET", $"/api/v1/templates/{templateId}", owner));
        async Task<string> Clone(string slug)
        {
            var response = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
                new { title = slug, slug, startDate = "2099-06-10", endDate = "2099-06-12" });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await host.Body(response)).GetProperty("id").GetString()!;
        }
        async Task<JsonElement> Itinerary(string trip) =>
            (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner))).GetProperty("itinerary")[0];
        async Task<JsonElement> Entries(string trip) =>
            (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}/template-entries", owner))).GetProperty("entries")[0];
        var one = await Clone("one");
        var two = await Clone("two");
        var first = await Itinerary(one);
        var sibling = await Itinerary(two);
        var firstEntries = await Entries(one);
        var siblingEntries = await Entries(two);
        Assert.AreNotEqual(first.GetProperty("id").GetString(), sibling.GetProperty("id").GetString());
        Assert.AreNotEqual(first.GetProperty("sourceId").GetString(), sibling.GetProperty("sourceId").GetString());
        var snapshot = await host.Body(await host.Send("POST", $"/api/v1/trips/{two}/template", owner, new { name = "Snapshot" }));
        var snapshotId = snapshot.GetProperty("id").GetString()!;
        var snapshotBefore = await host.Body(await host.Send("GET", $"/api/v1/templates/{snapshotId}", owner));
        var response = await host.Send("PATCH", $"/api/v1/trips/{one}/itinerary/{first.GetProperty("id").GetString()}", owner,
            new { title = "Only this itinerary", revision = first.GetProperty("revision").GetInt64() });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var edited = await host.Body(response);
        Assert.AreEqual(first.GetProperty("id").GetString(), edited.GetProperty("id").GetString());
        Assert.AreEqual(first.GetProperty("revision").GetInt64() + 1, edited.GetProperty("revision").GetInt64());
        Assert.AreEqual("Only this itinerary", edited.GetProperty("title").GetString());
        var reread = await Itinerary(one);
        Assert.AreEqual(edited.GetRawText(), reread.GetRawText());
        Assert.AreEqual(sibling.GetRawText(), (await Itinerary(two)).GetRawText());
        Assert.AreEqual(firstEntries.GetRawText(), (await Entries(one)).GetRawText());
        Assert.AreEqual(siblingEntries.GetRawText(), (await Entries(two)).GetRawText());
        Assert.AreEqual(original.GetRawText(), (await host.Body(await host.Send("GET", $"/api/v1/templates/{templateId}", owner))).GetRawText());
        Assert.AreEqual(snapshotBefore.GetRawText(), (await host.Body(await host.Send("GET", $"/api/v1/templates/{snapshotId}", owner))).GetRawText());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Templates_from_M02_itinerary_clone_only_safe_fields(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner,
            new { fixture = "SG-TEST" })).StatusCode);
        var created = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/template", owner, new { name = "Singapore template" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var template = await host.Body(created);
        var templateId = template.GetProperty("id").GetString()!;
        var saved = await host.Body(await host.Send("GET", $"/api/v1/templates/{templateId}", owner));
        var snapshot = saved.GetProperty("entries").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "Synthetic arrival", "Synthetic optional activity", "Synthetic unverified planning" },
            snapshot.Select(entry => entry.GetProperty("title").GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 0 }, snapshot.Select(entry => entry.GetProperty("dayOffset").GetInt32()).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, snapshot.Select(entry => entry.GetProperty("sortOrder").GetInt32()).ToArray());
        var clone = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "New trip", slug = "new-trip", startDate = "2027-05-10", endDate = "2027-05-12" });
        Assert.AreEqual(HttpStatusCode.Created, clone.StatusCode, await clone.Content.ReadAsStringAsync());
        var trip = (await host.Body(clone)).GetProperty("id").GetString()!;
        var itinerary = await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner));
        var items = itinerary.GetProperty("itinerary").EnumerateArray().ToArray();
        Assert.AreEqual(3, items.Length);
        Assert.AreEqual("2027-05-10", items[0].GetProperty("day").GetString());
        Assert.AreEqual("2027-05-11", items[1].GetProperty("day").GetString());
        Assert.AreEqual("2027-05-10", items[2].GetProperty("day").GetString());
        Assert.AreEqual("activity", items[1].GetProperty("kind").GetString());
        Assert.AreEqual("optional", items[0].GetProperty("status").GetString());
        Assert.AreEqual("suggested", items[0].GetProperty("sourceStatus").GetString());
        Assert.IsTrue(items[0].GetProperty("dateOnly").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, items[0].GetProperty("startsAtUtc").ValueKind);
        var sources = await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}/sources", owner));
        var source = sources.GetProperty("sources").EnumerateArray().Single();
        Assert.AreEqual("template", source.GetProperty("key").GetString());
        Assert.AreEqual("template", source.GetProperty("reference").GetString());
        Assert.IsTrue(items.All(item => item.GetProperty("sourceId").GetString() == source.GetProperty("id").GetString()));
        Assert.IsFalse(itinerary.GetRawText().Contains("SG-TEST", StringComparison.Ordinal));
        Assert.IsFalse(itinerary.GetRawText().Contains("reservationId", StringComparison.OrdinalIgnoreCase) &&
            items.Any(item => item.GetProperty("reservationId").ValueKind != JsonValueKind.Null));
    }

    [TestMethod]
    public async Task Cosmos_template_adapter_falls_back_to_clone_and_rolls_back_failed_copies()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var template = await host.Body(await host.Send("POST", "/api/v1/templates", owner, new { name = "Reusable",
            entries = new[] { new { title = "Museum", dayOffset = 1, sortOrder = 2 }, new { title = "Park", dayOffset = 0, sortOrder = 1 } } }));
        var templateId = template.GetProperty("id").GetString()!;
        var unscheduled = await host.Clone(owner, templateId, "unscheduled");
        var empty = await host.Body(await host.Send("GET", $"/api/v1/trips/{unscheduled}/itinerary", owner));
        Assert.AreEqual(0, empty.GetProperty("itinerary").GetArrayLength());
        var snapshot = await host.Send("POST", $"/api/v1/trips/{unscheduled}/template", owner, new { name = "From clone" });
        Assert.AreEqual(HttpStatusCode.Created, snapshot.StatusCode, await snapshot.Content.ReadAsStringAsync());
        var snapshotId = (await host.Body(snapshot)).GetProperty("id").GetString()!;
        var snapshotEntries = (await host.Body(await host.Send("GET", $"/api/v1/templates/{snapshotId}", owner))).GetProperty("entries");
        CollectionAssert.AreEqual(new[] { "Park", "Museum" }, snapshotEntries.EnumerateArray().Select(row => row.GetProperty("title").GetString()).ToArray());
        host.Cosmos!.FailTemplateCopy = true;
        var failed = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "Retryable", slug = "retryable", startDate = "2027-05-10", endDate = "2027-05-11" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.IsFalse(host.Cosmos.Snapshot().Any(item => item.Type == "template-itinerary"));
        Assert.IsFalse(host.Cosmos.Snapshot().Any(item => item.Type == "trip" && item.Data.GetProperty("slug").GetString() == "retryable"));
        var retry = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "Retryable", slug = "retryable", startDate = "2027-05-10", endDate = "2027-05-11" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var trip = (await host.Body(retry)).GetProperty("id").GetString()!;
        var itinerary = (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner))).GetProperty("itinerary");
        CollectionAssert.AreEqual(new[] { "Park", "Museum" }, itinerary.EnumerateArray().Select(row => row.GetProperty("title").GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { "2027-05-10", "2027-05-11" }, itinerary.EnumerateArray().Select(row => row.GetProperty("day").GetString()).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Editor_settings_are_private_and_archive_restore_retains_data(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "managed");
        var editor = await host.User("Editor", "editor", owner, trip);
        var viewer = await host.User("Viewer", "viewer", owner, trip);
        var response = await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", editor, new { revision = 1, budget = 125.50m,
            currency = "USD", timeZone = "America/New_York", preferences = new { dietary = "vegetarian", pace = "relaxed" } });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var saved = await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", editor));
        Assert.AreEqual(125.50m, saved.GetProperty("budget").GetDecimal());
        Assert.AreEqual("America/New_York", saved.GetProperty("timeZone").GetString());
        Assert.AreEqual("vegetarian", saved.GetProperty("preferences").GetProperty("dietary").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", viewer,
            new { revision = 2, budget = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{trip}/archive", viewer, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", editor,
            new { revision = 2, preferences = new { email = "private@example.test" } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", editor,
            new { revision = 1, budget = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/restore", owner, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{trip}/archive", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/archive", owner, new { })).StatusCode);
        var archived = await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", owner));
        Assert.AreEqual("archived", archived.GetProperty("state").GetString());
        Assert.AreEqual(125.50m, archived.GetProperty("budget").GetDecimal());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{trip}/restore", owner, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", owner,
            new { revision = 4, startDate = "2026-12-22", endDate = "2026-12-23" })).StatusCode);
        Assert.AreEqual("upcoming", (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", owner))).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", owner,
            new { revision = 5, startDate = (string?)null, endDate = (string?)null })).StatusCode);
        Assert.AreEqual("unscheduled", (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", owner))).GetProperty("state").GetString());
        var outsider = await host.User("Outsider", "viewer", owner, owner.Trip);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{trip}", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", outsider, new { revision = 6 })).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Membership_add_change_remove_and_last_owner_are_trip_scoped(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var second = await host.Create(owner, "second");
        var member = await host.User("Member", "editor", owner, owner.Trip);
        await host.Add(member, owner, second, "viewer");
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{second}/members", owner, new { userId = member.UserId, role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{second}/settings", member, new { revision = 1, budget = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{second}/members/{member.UserId}", owner, new { role = "editor" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{second}/settings", member, new { revision = 1, budget = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("DELETE", $"/api/v1/trips/{second}/members/{owner.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PUT", $"/api/v1/trips/{second}/members/{owner.UserId}", owner, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{second}/members/{member.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second}", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Membership_nonowners_cannot_manage_and_inaccessible_trips_match_unknown(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "managed");
        var editor = await host.User("Editor", "editor", owner, trip);
        var viewer = await host.User("Viewer", "viewer", owner, trip);
        var candidate = await host.User("Candidate", "viewer", owner, owner.Trip);
        var members = $"/api/v1/trips/{trip}/members";

        foreach (var actor in new[] { editor, viewer })
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", members, actor,
                new { userId = candidate.UserId, role = "viewer" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PUT", $"{members}/{viewer.UserId}", actor,
                new { role = "owner" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", $"{members}/{viewer.UserId}", actor)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", members, actor)).StatusCode);
        }

        var unchanged = await host.Body(await host.Send("GET", members, owner));
        var roles = unchanged.GetProperty("members").EnumerateArray()
            .ToDictionary(row => row.GetProperty("userId").GetString()!, row => row.GetProperty("role").GetString());
        Assert.AreEqual("owner", roles[owner.UserId]);
        Assert.AreEqual("editor", roles[editor.UserId]);
        Assert.AreEqual("viewer", roles[viewer.UserId]);
        Assert.IsFalse(roles.ContainsKey(candidate.UserId));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{trip}", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", candidate)).StatusCode);

        var unknown = Guid.NewGuid().ToString();
        await AssertSameNotFound(await host.Send("GET", $"/api/v1/trips/{trip}", candidate),
            await host.Send("GET", $"/api/v1/trips/{unknown}", candidate));
        await AssertSameNotFound(await host.Send("GET", members, candidate),
            await host.Send("GET", $"/api/v1/trips/{unknown}/members", candidate));
        await AssertSameNotFound(await host.Send("PATCH", $"/api/v1/trips/{trip}/settings", candidate, new { revision = 1, budget = 1 }),
            await host.Send("PATCH", $"/api/v1/trips/{unknown}/settings", candidate, new { revision = 1, budget = 1 }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Membership_competing_owner_demotion_and_removal_leave_exactly_one_owner(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var ownerA = await host.Bootstrap();
        var trip = await host.Create(ownerA, "shared");
        var ownerB = await host.User("Owner B", "viewer", ownerA, ownerA.Trip);
        var members = $"/api/v1/trips/{trip}/members";
        await host.Add(ownerB, ownerA, trip, "owner");

        var initial = await host.Body(await host.Send("GET", members, ownerA));
        CollectionAssert.AreEquivalent(new[] { ownerA.UserId, ownerB.UserId }, initial.GetProperty("members").EnumerateArray()
            .Where(row => row.GetProperty("role").GetString() == "owner").Select(row => row.GetProperty("userId").GetString()).ToArray());

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptsAtBarrier = 0;
        string? coordinator = null;
        if (host.Cosmos is { } store)
            store.BeforeCommit = writes =>
            {
                if (writes.Any(write => write.Item.Type == "member" && write.Item.TripId == trip) &&
                    Interlocked.Increment(ref attemptsAtBarrier) <= 2)
                {
                    var current = writes.Single(write => write.Item.Type == "coordinator").Item.ETag;
                    if (Interlocked.CompareExchange(ref coordinator, current, null) is { } first) Assert.AreEqual(first, current);
                    if (Volatile.Read(ref attemptsAtBarrier) == 2) barrier.TrySetResult();
                    return barrier.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                return Task.CompletedTask;
            };
        var attempts = await Task.WhenAll(
            host.Send("PUT", $"{members}/{ownerA.UserId}", ownerA, new { role = "viewer" }),
            host.Send("DELETE", $"{members}/{ownerB.UserId}", ownerB));
        if (host.Cosmos is not null)
        {
            Assert.IsTrue(barrier.Task.IsCompletedSuccessfully);
            Assert.IsTrue(Volatile.Read(ref attemptsAtBarrier) >= 2);
            Assert.IsTrue(host.Cosmos.RejectedCommits > 0);
        }
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, attempts.Select(response => response.StatusCode).ToArray());
        var remaining = attempts[0].StatusCode == HttpStatusCode.Conflict ? ownerA : ownerB;
        var final = await host.Body(await host.Send("GET", members, remaining));
        CollectionAssert.AreEqual(new[] { remaining.UserId }, final.GetProperty("members").EnumerateArray()
            .Where(row => row.GetProperty("role").GetString() == "owner").Select(row => row.GetProperty("userId").GetString()).ToArray());

        if (attempts[0].StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual("viewer", (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", ownerA))).GetProperty("role").GetString());
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", members, ownerA)).StatusCode);
        }
        else
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{trip}", ownerB)).StatusCode);
        }

        Assert.AreEqual("viewer", (await host.Body(await host.Send("GET", $"/api/v1/trips/{ownerA.Trip}", ownerB))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PUT", $"{members}/{remaining.UserId}", remaining,
            new { role = "editor" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("DELETE", $"{members}/{remaining.UserId}", remaining)).StatusCode);
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", remaining))).GetProperty("role").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Distinct_trip_owners_keep_groups_private_through_membership_role_changes_and_revocation(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var ownerA = await host.Bootstrap();
        var tripA = await host.Create(ownerA, "group-a");
        var tripB = await host.Create(ownerA, "group-b");
        var ownerB = await host.User("Owner B", "viewer", ownerA, ownerA.Trip);
        var member = $"/api/v1/trips/{tripA}/members/{ownerB.UserId}";
        var pathA = $"/api/v1/trips/{tripA}";
        var pathB = $"/api/v1/trips/{tripB}";
        var unknown = $"/api/v1/trips/{Guid.NewGuid()}";
        async Task AssertSession(string? role)
        {
            var session = await host.Body(await host.Send("GET", "/api/v1/auth/session/trips", ownerB));
            CollectionAssert.AreEqual(new[] { "trips" }, session.EnumerateObject().Select(property => property.Name).ToArray());
            var rows = session.GetProperty("trips").EnumerateArray().ToArray();
            Assert.IsTrue(rows.All(row => row.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(new[] { "id", "role" })));
            Assert.AreEqual("owner", rows.Single(row => row.GetProperty("id").GetString() == tripB).GetProperty("role").GetString());
            var selected = rows.Where(row => row.GetProperty("id").GetString() == tripA).ToArray();
            if (role is null) Assert.AreEqual(0, selected.Length);
            else Assert.AreEqual(role, selected.Single().GetProperty("role").GetString());
        }

        await host.Add(ownerB, ownerA, tripB, "owner");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{tripB}/members/{ownerA.UserId}", ownerA)).StatusCode);
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", pathB, ownerB))).GetProperty("role").GetString());
        await AssertSameNotFound(await host.Send("GET", pathA, ownerB), await host.Send("GET", unknown, ownerB));
        await AssertSameNotFound(await host.Send("GET", pathB, ownerA), await host.Send("GET", unknown, ownerA));
        await AssertSession(null);
        var dashboardA = await host.Body(await host.Send("GET", "/api/v1/trips", ownerA));
        var dashboardB = await host.Body(await host.Send("GET", "/api/v1/trips", ownerB));
        var idsA = dashboardA.GetProperty("trips").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();
        var idsB = dashboardB.GetProperty("trips").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();
        Assert.Contains(tripA, idsA);
        Assert.DoesNotContain(tripB, idsA);
        Assert.Contains(tripB, idsB);
        Assert.DoesNotContain(tripA, idsB);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("DELETE", $"/api/v1/trips/{tripB}/members/{ownerB.UserId}", ownerB)).StatusCode);

        await host.Add(ownerB, ownerA, tripA, "viewer");
        var viewer = await host.Body(await host.Send("GET", pathA, ownerB));
        Assert.AreEqual("viewer", viewer.GetProperty("role").GetString());
        await AssertSession("viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"{pathA}/settings", ownerB,
            new { revision = 1, budget = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{pathA}/archive", ownerB, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"/api/v1/trips/{tripA}/members", ownerB)).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", member, ownerA, new { role = "editor" })).StatusCode);
        await AssertSession("editor");
        var edited = await host.Send("PATCH", $"{pathA}/settings", ownerB, new { revision = 1, budget = 15 });
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        Assert.AreEqual(15m, (await host.Body(edited)).GetProperty("budget").GetDecimal());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"/api/v1/trips/{tripA}/members", ownerB)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", member, ownerA, new { role = "owner" })).StatusCode);
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", pathA, ownerB))).GetProperty("role").GetString());
        await AssertSession("owner");
        var members = await host.Body(await host.Send("GET", $"/api/v1/trips/{tripA}/members", ownerB));
        Assert.AreEqual("owner", members.GetProperty("members").EnumerateArray().Single(row =>
            row.GetProperty("userId").GetString() == ownerB.UserId).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", member, ownerB, new { role = "editor" })).StatusCode);
        await AssertSession("editor");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PUT", $"{pathA}/members/{ownerA.UserId}", ownerB,
            new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", member, ownerA, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"{pathA}/settings", ownerB,
            new { revision = 2, budget = 20 })).StatusCode);
        Assert.AreEqual("viewer", (await host.Body(await host.Send("GET", pathA, ownerB))).GetProperty("role").GetString());
        await AssertSession("viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"{pathA}/members", ownerB)).StatusCode);
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", pathB, ownerB))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", member, ownerA)).StatusCode);
        await AssertSameNotFound(await host.Send("GET", pathA, ownerB), await host.Send("GET", unknown, ownerB));
        await AssertSameNotFound(await host.Send("GET", $"{pathA}/details", ownerB), await host.Send("GET", $"{unknown}/details", ownerB));
        await AssertSession(null);
        await AssertSameNotFound(await host.Send("PATCH", $"{pathA}/settings", ownerB, new { revision = 2, budget = 20 }),
            await host.Send("PATCH", $"{unknown}/settings", ownerB, new { revision = 2, budget = 20 }));
        await AssertSameNotFound(await host.Send("GET", $"{pathA}/members", ownerB), await host.Send("GET", $"{unknown}/members", ownerB));
        await AssertSameNotFound(await host.Send("PUT", $"{pathA}/members/{ownerA.UserId}", ownerB, new { role = "viewer" }),
            await host.Send("PUT", $"{unknown}/members/{ownerA.UserId}", ownerB, new { role = "viewer" }));
        await AssertSameNotFound(await host.Send("DELETE", $"{pathA}/members/{ownerA.UserId}", ownerB),
            await host.Send("DELETE", $"{unknown}/members/{ownerA.UserId}", ownerB));
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", pathB, ownerB))).GetProperty("role").GetString());
        await AssertSameNotFound(await host.Send("GET", pathB, ownerA), await host.Send("GET", unknown, ownerA));
        var after = await host.Body(await host.Send("GET", "/api/v1/trips", ownerB));
        var afterIds = after.GetProperty("trips").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();
        Assert.Contains(tripB, afterIds);
        Assert.DoesNotContain(tripA, afterIds);
        var remaining = await host.Body(await host.Send("GET", $"{pathA}/members", ownerA));
        Assert.AreEqual("owner", remaining.GetProperty("members").EnumerateArray().Single().GetProperty("role").GetString());
        Assert.AreEqual(ownerA.UserId, remaining.GetProperty("members")[0].GetProperty("userId").GetString());
        await host.Add(ownerB, ownerA, tripA, "viewer");
        Assert.AreEqual("viewer", (await host.Body(await host.Send("GET", pathA, ownerB))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", member, ownerA)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{pathA}/archive", ownerA, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{pathA}/restore", ownerA, new { })).StatusCode);
        var restored = await host.Body(await host.Send("GET", pathA, ownerA));
        Assert.AreEqual(15m, restored.GetProperty("budget").GetDecimal());
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", pathA, ownerB)).StatusCode);
    }

    private static async Task AssertSameNotFound(HttpResponseMessage inaccessible, HttpResponseMessage unknown)
    {
        var actual = await inaccessible.Content.ReadAsStringAsync();
        var expected = await unknown.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, inaccessible.StatusCode, actual);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode, expected);
        Assert.AreEqual(expected, actual);
        Assert.AreEqual("not_found", JsonSerializer.Deserialize<JsonElement>(actual).GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Readding_removed_member_issues_new_targeted_invitation_and_does_not_restore_access_immediately(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var member = await host.User("Member", "editor", owner, owner.Trip);
        var other = await host.Create(owner, "readd-other");
        var pending = await host.Send("POST", $"/api/v1/trips/{other}/members", owner, new { userId = member.UserId, role = "owner" });
        Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
        var token = (await host.Body(pending)).GetProperty("token").GetString()!;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{other}", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", "/api/v1/auth/accept-invite", member, new { token, consent = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{other}/members/{member.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{other}", member)).StatusCode);
        await host.Add(member, owner, other, "viewer");
        Assert.AreEqual("viewer", (await host.Body(await host.Send("GET", $"/api/v1/trips/{other}", member))).GetProperty("role").GetString());
        Assert.AreEqual("editor", (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member))).GetProperty("role").GetString());
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly TestGateway? sqlite;
        public CosmosGatewayTests.FakeCosmosStore? Cosmos { get; }
        public TestClock Clock { get; }
        private Host(WebApplication app, TestGateway? sqlite, CosmosGatewayTests.FakeCosmosStore? cosmos, TestClock clock)
        { this.app = app; client = app.GetTestClient(); this.sqlite = sqlite; Cosmos = cosmos; Clock = clock; }

        public static async Task<Host> Start(bool cosmos = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = "https://travel.test" });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            TestGateway? sqlite = cosmos ? null : new TestGateway();
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            if (sqlite is not null) await sqlite.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0003_m03.sql")), [], default);
            var clock = new TestClock();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(sqlite is not null ? sqlite : new CosmosGateway(store!));
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, sqlite, store, clock);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<string> Create(Session owner, string slug, string? start = null, string? end = null)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = slug, slug, startDate = start, endDate = end });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("id").GetString()!;
        }

        public async Task<string> Clone(Session owner, string template, string slug)
        {
            var response = await Send("POST", $"/api/v1/templates/{template}/trips", owner, new { title = slug, slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("id").GetString()!;
        }

        public async Task Add(Session target, Session owner, string trip, string role)
        {
            var pending = await Send("POST", $"/api/v1/trips/{trip}/members", owner, new { userId = target.UserId, role });
            Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
            var invitation = (await Body(pending)).GetProperty("token").GetString()!;
            Assert.AreEqual(HttpStatusCode.NotFound, (await Send("GET", $"/api/v1/trips/{trip}", target)).StatusCode);
            var accepted = await Send("POST", "/api/v1/auth/accept-invite", target, new { token = invitation, consent = true });
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!,
                cookie.Split(';')[0].Split('=', 2)[1], body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            sqlite?.Dispose();
        }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
