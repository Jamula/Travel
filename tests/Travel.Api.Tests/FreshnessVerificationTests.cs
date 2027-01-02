using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
public sealed class FreshnessVerificationTests
{
    private const string OfficialUrl = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Official_link_and_linked_reminder_share_readiness_freshness_at_the_exact_age(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("suggested", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("suggested", readiness.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryStatus").GetString());
        AssertLink(readiness, "unverified", "official-domain", OfficialUrl);

        var linked = await host.Schedule(owner, "linked", "official");
        var reminderId = linked.GetProperty("id").GetString()!;
        Assert.AreEqual("official", linked.GetProperty("sourceKey").GetString());
        Assert.AreEqual("suggested", linked.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", linked.GetProperty("officialLink").GetProperty("status").GetString());
        Assert.AreEqual("official", linked.GetProperty("sourceFreshness").GetProperty("key").GetString());
        var replay = await host.Schedule(owner, "linked", "official");
        Assert.AreEqual(reminderId, replay.GetProperty("id").GetString());
        Assert.AreEqual(linked.GetProperty("idempotencyKey").GetString(), replay.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/reminders", owner,
            new { key = "linked", kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = "hotel" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{trip}/reminders", owner,
            new { key = "missing", kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = "missing" })).StatusCode);
        var legacy = await host.Schedule(owner, "legacy", null);
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("sourceKey").ValueKind);
        Assert.AreEqual("unverified", legacy.GetProperty("sourceStatus").GetString());
        AssertLink(legacy, "unverified", "unverified", null);

        await host.SetOfficial(trip, "confirmed", OfficialUrl, "2026-12-21T00:00:00Z");
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("entryEligibility").GetString());
        var verified = await host.Patch(owner, new { checkedAt = "2026-12-21T11:59:01Z", maxAgeSeconds = 60 });
        Assert.AreEqual("confirmed", verified.GetProperty("status").GetString());
        AssertLink(verified, "confirmed", "official-domain", OfficialUrl);
        Assert.AreEqual("2026-12-21T11:59:01.0000000Z", (await host.Get(trip, "readiness", owner)).GetProperty("checkedAt").GetString());
        var listed = (await host.Get(trip, "freshness", owner)).GetProperty("sources").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "official");
        AssertLink(listed, "confirmed", "official-domain", OfficialUrl);
        var detail = await host.Get(trip, $"reminders/{reminderId}", owner);
        Assert.AreEqual("confirmed", detail.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("confirmed", detail.GetProperty("sourceFreshness").GetProperty("status").GetString());
        AssertLink(detail, "confirmed", "official-domain", OfficialUrl);
        var reminders = (await host.Get(trip, "reminders", owner)).GetProperty("reminders").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "linked");
        AssertLink(reminders, "confirmed", "official-domain", OfficialUrl);
        var dispatched = (await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner));
        Assert.AreEqual(HttpStatusCode.OK, dispatched.StatusCode);
        var delivered = (await Host.Body(dispatched)).GetProperty("reminders").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "linked");
        Assert.AreEqual("accepted", delivered.GetProperty("state").GetString());
        AssertLink(delivered, "confirmed", "official-domain", OfficialUrl);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual("stale", source.GetProperty("status").GetString());
        Assert.IsFalse(source.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual("2026-12-21T11:59:01.0000000Z", source.GetProperty("lastVerifiedAt").GetString());
        AssertLink(source, "stale", "official-domain", OfficialUrl);
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("stale", readiness.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryEligibility").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryStatus").GetString());
        AssertLink(readiness, "stale", "official-domain", OfficialUrl);
        detail = await host.Get(trip, $"reminders/{reminderId}", owner);
        Assert.AreEqual("stale", detail.GetProperty("sourceStatus").GetString());
        Assert.IsFalse(detail.GetProperty("sourceFreshness").GetProperty("confirmed").GetBoolean());
        AssertLink(detail, "stale", "official-domain", OfficialUrl);
        var restored = await host.Patch(owner, new { checkedAt = "2026-12-21T12:00:01Z" });
        Assert.AreEqual("confirmed", restored.GetProperty("status").GetString());
        AssertLink(restored, "confirmed", "official-domain", OfficialUrl);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Missing_future_and_unrecognized_link_evidence_never_confirms(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        await host.Schedule(owner, "official", "official");
        await host.SetOfficial(trip, "confirmed", OfficialUrl, null);
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("unverified", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("unverified", readiness.GetProperty("entryEligibility").GetString());
        AssertLink(readiness, "unverified", "official-domain", OfficialUrl);
        var linked = (await host.Get(trip, "reminders", owner)).GetProperty("reminders")[0];
        AssertLink(linked, "unverified", "official-domain", OfficialUrl);

        await host.SetOfficial(trip, "confirmed", OfficialUrl, "2026-12-21T12:00:01Z");
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual("unverified", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var bad = await host.Send("PATCH", $"/api/v1/trips/{trip}/freshness/official", owner, new { checkedAt = "2026-12-21T12:00:02Z" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        await host.SetOfficial(trip, "confirmed", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore", "2026-12-21T12:00:00Z");
        source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("confirmed", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "unverified", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore");
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("sourceStatus").GetString());
        AssertLink(readiness, "unverified", "unverified", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore");
        await host.SetOfficial(trip, "confirmed", "https://user:synthetic@example.test/path?token=synthetic#private", "2026-12-21T12:00:00Z");
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual(JsonValueKind.Null, source.GetProperty("url").ValueKind);
        AssertLink(source, "unverified", "unverified", null);
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("sourceUrl").ValueKind);
        AssertLink(readiness, "unverified", "unverified", null);
        linked = (await host.Get(trip, "reminders", owner)).GetProperty("reminders")[0];
        AssertLink(linked, "unverified", "unverified", null);
        Assert.IsFalse(linked.GetRawText().Contains("synthetic@example", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false, "scheme", "http://www.ica.gov.sg/enter-transit-depart/entering-singapore", null)]
    [DataRow(true, "scheme", "http://www.ica.gov.sg/enter-transit-depart/entering-singapore", null)]
    [DataRow(false, "credentials", "https://user:synthetic@www.ica.gov.sg/enter-transit-depart/entering-singapore", null)]
    [DataRow(true, "credentials", "https://user:synthetic@www.ica.gov.sg/enter-transit-depart/entering-singapore", null)]
    [DataRow(false, "host", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore")]
    [DataRow(true, "host", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore")]
    [DataRow(false, "ip", "https://127.0.0.1/enter-transit-depart/entering-singapore", null)]
    [DataRow(true, "ip", "https://127.0.0.1/enter-transit-depart/entering-singapore", null)]
    [DataRow(false, "port", "https://www.ica.gov.sg:444/enter-transit-depart/entering-singapore", null)]
    [DataRow(true, "port", "https://www.ica.gov.sg:444/enter-transit-depart/entering-singapore", null)]
    [DataRow(false, "query", "https://www.ica.gov.sg/enter-transit-depart/entering-singapore?fixture=1", null)]
    [DataRow(true, "query", "https://www.ica.gov.sg/enter-transit-depart/entering-singapore?fixture=1", null)]
    [DataRow(false, "fragment", "https://www.ica.gov.sg/enter-transit-depart/entering-singapore#fixture", null)]
    [DataRow(true, "fragment", "https://www.ica.gov.sg/enter-transit-depart/entering-singapore#fixture", null)]
    [DataRow(false, "whitespace", "https://www.ica.gov.sg/enter transit-depart/entering-singapore", null)]
    [DataRow(true, "whitespace", "https://www.ica.gov.sg/enter transit-depart/entering-singapore", null)]
    [DataRow(false, "path", "https://www.ica.gov.sg/other", "https://www.ica.gov.sg/other")]
    [DataRow(true, "path", "https://www.ica.gov.sg/other", "https://www.ica.gov.sg/other")]
    [DataRow(false, "exact-limit", null, null)]
    [DataRow(true, "exact-limit", null, null)]
    [DataRow(false, "over-limit", null, null)]
    [DataRow(true, "over-limit", null, null)]
    public async Task Unsafe_url_boundaries_are_isolated_and_never_confirm_an_official_link(bool cosmos, string boundary, string? suppliedUrl, string? expectedUrl)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var reminder = await host.Schedule(owner, "linked", "official");
        if (boundary is "exact-limit" or "over-limit")
        {
            const string prefix = "https://www.ica.gov.sg/";
            suppliedUrl = prefix + new string('a', (boundary == "exact-limit" ? 2048 : 2049) - prefix.Length);
            expectedUrl = boundary == "exact-limit" ? suppliedUrl : null;
        }
        await host.SetOfficial(trip, "confirmed", suppliedUrl, "2026-12-21T12:00:00Z");
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("confirmed", source.GetProperty("status").GetString(), boundary);
        Assert.AreEqual(expectedUrl, source.GetProperty("url").GetString(), boundary);
        AssertLink(source, "unverified", "unverified", expectedUrl);
        var listed = (await host.Get(trip, "sources", owner)).GetProperty("sources").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "official");
        Assert.AreEqual(expectedUrl, listed.GetProperty("url").GetString(), boundary);
        AssertLink(listed, "unverified", "unverified", expectedUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("sourceStatus").GetString(), boundary);
        Assert.AreEqual(expectedUrl, readiness.GetProperty("sourceUrl").GetString(), boundary);
        AssertLink(readiness, "unverified", "unverified", expectedUrl);
        var detail = await host.Get(trip, $"reminders/{reminder.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("confirmed", detail.GetProperty("sourceStatus").GetString(), boundary);
        AssertLink(detail, "unverified", "unverified", expectedUrl);
        AssertLink(detail.GetProperty("sourceFreshness"), "unverified", "unverified", expectedUrl);
        if (boundary == "credentials") Assert.IsFalse(detail.GetRawText().Contains("user:synthetic", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false, "malformed")]
    [DataRow(true, "malformed")]
    [DataRow(false, "offset-free")]
    [DataRow(true, "offset-free")]
    [DataRow(false, "utc")]
    [DataRow(true, "utc")]
    [DataRow(false, "offset")]
    [DataRow(true, "offset")]
    public async Task Stored_verification_timestamps_require_an_explicit_offset_before_confirming(bool cosmos, string timestampCase)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var reminder = await host.Schedule(owner, "linked", "official");
        await host.Patch(owner, new { maxAgeSeconds = 60 });
        var timestamp = timestampCase switch
        {
            "malformed" => "not-a-timestamp",
            "offset-free" => "2026-12-21T12:00:00",
            "utc" => "2026-12-21T12:00:00Z",
            _ => "2026-12-21T20:00:00+08:00"
        };
        var valid = timestampCase is "utc" or "offset";
        var status = valid ? "confirmed" : "unverified";
        await host.SetOfficial(trip, "confirmed", OfficialUrl, timestamp);
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual(status, source.GetProperty("status").GetString(), timestampCase);
        Assert.AreEqual(valid, source.GetProperty("confirmed").GetBoolean(), timestampCase);
        Assert.IsFalse(source.GetProperty("stale").GetBoolean(), timestampCase);
        Assert.AreEqual(timestamp, source.GetProperty("checkedAt").GetString(), timestampCase);
        Assert.AreEqual(timestamp, source.GetProperty("lastVerifiedAt").GetString(), timestampCase);
        AssertLink(source, status, "official-domain", OfficialUrl);
        var legacy = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual(status, legacy.GetProperty("status").GetString(), timestampCase);
        Assert.AreEqual(valid, legacy.GetProperty("confirmed").GetBoolean(), timestampCase);
        AssertLink(legacy, status, "official-domain", OfficialUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual(status, readiness.GetProperty("sourceStatus").GetString(), timestampCase);
        Assert.AreEqual(status, readiness.GetProperty("entryStatus").GetString(), timestampCase);
        Assert.AreEqual(status, readiness.GetProperty("entryEligibility").GetString(), timestampCase);
        Assert.AreEqual(timestamp, readiness.GetProperty("checkedAt").GetString(), timestampCase);
        AssertLink(readiness, status, "official-domain", OfficialUrl);
        var detail = await host.Get(trip, $"reminders/{reminder.GetProperty("id").GetString()}", owner);
        Assert.AreEqual(status, detail.GetProperty("sourceStatus").GetString(), timestampCase);
        Assert.AreEqual(valid, detail.GetProperty("sourceFreshness").GetProperty("confirmed").GetBoolean(), timestampCase);
        AssertLink(detail, status, "official-domain", OfficialUrl);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reminder_collections_batch_associations_and_load_each_trips_sources_once(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var other = await host.Create(owner);
        await host.Import(other);
        await host.Schedule(other, "foreign", "official");
        host.Reset();
        var legacy = await host.Schedule(owner, "legacy", null);
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("sourceKey").ValueKind);
        Assert.AreEqual("unverified", legacy.GetProperty("sourceStatus").GetString());
        Assert.AreEqual(0, host.Queries(Sql("ReminderSource")), "A newly scheduled unlinked reminder cannot have an association.");
        host.Reset();
        var legacyList = (await host.Get(trip, "reminders", owner)).GetProperty("reminders");
        Assert.AreEqual(1, legacyList.GetArrayLength());
        Assert.AreEqual("unverified", legacyList[0].GetProperty("sourceStatus").GetString());
        Assert.AreEqual(0, host.Queries(Sql("Sources")));
        Assert.AreEqual(0, host.Queries(Sql("ReminderSources")));
        var first = await host.Schedule(owner, "first", "official");
        var second = await host.Schedule(owner, "second", "official");
        var third = await host.Schedule(owner, "third", "hotel");
        var fourth = await host.Schedule(owner, "fourth", "hotel");

        host.Reset();
        var list = (await host.Get(trip, "reminders", owner)).GetProperty("reminders").EnumerateArray().ToArray();
        Assert.HasCount(5, list);
        Assert.AreEqual("suggested", list.Single(item => item.GetProperty("key").GetString() == "first").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("suggested", list.Single(item => item.GetProperty("key").GetString() == "second").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("confirmed", list.Single(item => item.GetProperty("key").GetString() == "third").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("confirmed", list.Single(item => item.GetProperty("key").GetString() == "fourth").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", list.Single(item => item.GetProperty("key").GetString() == "legacy").GetProperty("sourceStatus").GetString());
        Assert.AreEqual(1, host.Queries(Sql("Reminders")));
        Assert.AreEqual(0, host.Queries(Sql("ReminderSources")));
        Assert.AreEqual(0, host.Queries(Sql("ReminderSource")));
        Assert.AreEqual(1, host.Queries(Sql("Sources")));
        Assert.AreEqual(0, host.Queries(Sql("Source")));
        if (cosmos)
        {
            Assert.AreEqual(1, host.RawReads("import", trip));
            Assert.AreEqual(1, host.RawReads("template-itinerary", trip));
            Assert.AreEqual(0, host.RawReads("import", other.Trip));
        }

        host.Reset();
        var dispatched = await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner);
        Assert.AreEqual(HttpStatusCode.OK, dispatched.StatusCode);
        var delivered = (await Host.Body(dispatched)).GetProperty("reminders").EnumerateArray().ToArray();
        Assert.HasCount(5, delivered);
        Assert.IsTrue(delivered.All(item => item.GetProperty("state").GetString() == "accepted"));
        Assert.AreEqual("suggested", delivered.Single(item => item.GetProperty("key").GetString() == "first").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("confirmed", delivered.Single(item => item.GetProperty("key").GetString() == "fourth").GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", delivered.Single(item => item.GetProperty("key").GetString() == "legacy").GetProperty("sourceStatus").GetString());
        Assert.AreEqual(cosmos ? 0 : 1, host.Queries(Sql("ReminderSources")));
        Assert.AreEqual(0, host.Queries(Sql("ReminderSource")));
        Assert.AreEqual(1, host.Queries(Sql("Sources")));
        Assert.AreEqual(0, host.Queries(Sql("Source")));
        if (!cosmos)
        {
            var batch = host.Calls(Sql("ReminderSources")).Single();
            Assert.AreEqual(trip, batch[0]);
            var ids = JsonSerializer.Deserialize<string[]>((string)batch[1]!)!;
            CollectionAssert.AreEquivalent(new[] { first, second, third, fourth, legacy }.Select(item => item.GetProperty("id").GetString()!).ToArray(), ids);
        }
        else
        {
            Assert.AreEqual(1, host.RawReads("import", trip));
            Assert.AreEqual(1, host.RawReads("template-itinerary", trip));
            Assert.AreEqual(0, host.RawReads("import", other.Trip));
        }

        host.Reset();
        var scoped = await host.Query(Sql("ReminderSources"), [trip, JsonSerializer.Serialize(new[] {
            first.GetProperty("id").GetString()!, (await host.Get(other.Trip, "reminders", other)).GetProperty("reminders")[0].GetProperty("id").GetString()! })]);
        Assert.HasCount(1, scoped.Rows);
        Assert.AreEqual(first.GetProperty("id").GetString(), scoped.Rows[0].GetProperty("reminder_id").GetString());
        Assert.AreEqual("official", scoped.Rows[0].GetProperty("source_key").GetString());

        host.Reset();
        await host.SetReminderSource(trip, first.GetProperty("id").GetString()!, "missing");
        var updated = (await host.Get(trip, "reminders", owner)).GetProperty("reminders").EnumerateArray().ToArray();
        var orphan = updated.Single(item => item.GetProperty("key").GetString() == "first");
        Assert.AreEqual("missing", orphan.GetProperty("sourceKey").GetString());
        Assert.AreEqual("unverified", orphan.GetProperty("sourceStatus").GetString());
        AssertLink(orphan, "unverified", "unverified", null);
        Assert.AreEqual("suggested", updated.Single(item => item.GetProperty("key").GetString() == "second").GetProperty("sourceStatus").GetString());
        Assert.AreEqual(1, host.Queries(Sql("Sources")));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Dispatch_returns_committed_states_when_source_enrichment_is_unavailable(bool cosmos, bool association)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var linked = await host.Schedule(owner, "linked", "official");
        var legacy = await host.Schedule(owner, "legacy", null);
        host.FailQuery(association && !cosmos ? Sql("ReminderSources") : Sql("Sources"));
        var response = await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var reminders = (await Host.Body(response)).GetProperty("reminders").EnumerateArray().ToArray();
        Assert.HasCount(2, reminders);
        Assert.IsTrue(reminders.All(item => item.GetProperty("state").GetString() == "accepted"));
        var linkedResult = reminders.Single(item => item.GetProperty("id").GetString() == linked.GetProperty("id").GetString());
        Assert.AreEqual("unverified", linkedResult.GetProperty("sourceStatus").GetString());
        Assert.IsFalse(linkedResult.GetProperty("sourceFreshness").GetProperty("confirmed").GetBoolean());
        AssertLink(linkedResult, "unverified", "unverified", null);
        if (cosmos || !association) Assert.AreEqual("official", linkedResult.GetProperty("sourceKey").GetString());
        else Assert.AreEqual(JsonValueKind.Null, linkedResult.GetProperty("sourceKey").ValueKind);
        var legacyResult = reminders.Single(item => item.GetProperty("id").GetString() == legacy.GetProperty("id").GetString());
        Assert.AreEqual("unverified", legacyResult.GetProperty("sourceStatus").GetString());
        Assert.AreEqual(0, (await Host.Body(await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner))).GetProperty("reminders").GetArrayLength());
        host.FailQuery(null);
        var stored = await host.Get(trip, $"reminders/{linked.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("accepted", stored.GetProperty("state").GetString());
        Assert.AreEqual(1, stored.GetProperty("attempts").GetInt32());
        Assert.AreEqual("suggested", stored.GetProperty("sourceStatus").GetString());
        AssertLink(stored, "unverified", "official-domain", OfficialUrl);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Schedule_and_retry_return_committed_states_when_postcommit_enrichment_is_unavailable(bool cosmos, bool association)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        host.Reset();
        var scheduled = await host.Schedule(owner, "linked", "official");
        Assert.AreEqual("pending", scheduled.GetProperty("state").GetString());
        Assert.AreEqual("official", scheduled.GetProperty("sourceKey").GetString());
        Assert.AreEqual("suggested", scheduled.GetProperty("sourceStatus").GetString());
        Assert.AreEqual(1, host.Queries(Sql("Source")));
        AssertLink(scheduled, "unverified", "official-domain", OfficialUrl);
        host.FailQuery(Sql("Source"));
        var replay = await host.Schedule(owner, "linked", "official");
        Assert.AreEqual(scheduled.GetProperty("id").GetString(), replay.GetProperty("id").GetString());
        Assert.AreEqual("pending", replay.GetProperty("state").GetString());
        Assert.AreEqual("unverified", replay.GetProperty("sourceStatus").GetString());
        AssertLink(replay, "unverified", "unverified", null);
        host.FailQuery(null);
        var stored = await host.Get(trip, $"reminders/{scheduled.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("pending", stored.GetProperty("state").GetString());
        Assert.AreEqual("suggested", stored.GetProperty("sourceStatus").GetString());

        host.Delivery(TravelNotificationStatus.Unavailable);
        var dispatch = await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner);
        Assert.AreEqual(HttpStatusCode.OK, dispatch.StatusCode);
        var failed = (await Host.Body(dispatch)).GetProperty("reminders")[0];
        Assert.AreEqual("failed", failed.GetProperty("state").GetString());
        host.Delivery(TravelNotificationStatus.Accepted);
        host.FailQuery(association && !cosmos ? Sql("ReminderSource") : Sql("Source"));
        var retry = await host.Send("POST", $"/api/v1/trips/{trip}/reminders/{scheduled.GetProperty("id").GetString()}/retry", owner, new { attempt = 1 });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var retried = await Host.Body(retry);
        Assert.AreEqual("accepted", retried.GetProperty("state").GetString());
        Assert.AreEqual(2, retried.GetProperty("attempts").GetInt32());
        Assert.AreEqual("unverified", retried.GetProperty("sourceStatus").GetString());
        AssertLink(retried, "unverified", "unverified", null);
        if (cosmos || !association) Assert.AreEqual("official", retried.GetProperty("sourceKey").GetString());
        host.FailQuery(null);
        var duplicate = await host.Send("POST", $"/api/v1/trips/{trip}/reminders/{scheduled.GetProperty("id").GetString()}/retry", owner, new { attempt = 1 });
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        var accepted = await Host.Body(duplicate);
        Assert.AreEqual("accepted", accepted.GetProperty("state").GetString());
        Assert.AreEqual(2, accepted.GetProperty("attempts").GetInt32());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Linked_null_urls_and_unsafe_document_urls_never_fall_back_to_copied_evidence(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var linked = await host.Schedule(owner, "linked", "official");
        await host.SetOfficial(trip, "confirmed", null, "2026-12-21T12:00:00Z");
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("confirmed", source.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, source.GetProperty("url").ValueKind);
        AssertLink(source, "unverified", "unverified", null);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("sourceStatus").GetString());
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("sourceUrl").ValueKind);
        AssertLink(readiness, "unverified", "unverified", null);
        var reminder = await host.Get(trip, $"reminders/{linked.GetProperty("id").GetString()}", owner);
        AssertLink(reminder, "unverified", "unverified", null);

        foreach (var url in new[] { "https://user:synthetic@example.test/path", "https://www.ica.gov.sg/path?token=synthetic" })
        {
            await host.SetSourceUrl(trip, "hotel", url);
            await host.SetSourceUrl(trip, "dietary", url);
            var documents = (await host.Get(trip, "documents", owner)).GetProperty("documents");
            var document = documents.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "sg-test-itinerary");
            Assert.AreEqual(JsonValueKind.Null, document.GetProperty("sourceUrl").ValueKind);
            AssertLink(document, "unverified", "unverified", null);
            var metadata = await host.Get(trip, "documents/sg-test-itinerary/metadata", owner);
            Assert.AreEqual(JsonValueKind.Null, metadata.GetProperty("sourceUrl").ValueKind);
            AssertLink(metadata, "unverified", "unverified", null);
            Assert.IsFalse(metadata.GetRawText().Contains("synthetic", StringComparison.Ordinal) && metadata.GetRawText().Contains("https://", StringComparison.Ordinal));
            var readinessWithUnsafeSources = await host.Get(trip, "readiness", owner);
            Assert.AreEqual(JsonValueKind.Null, readinessWithUnsafeSources.GetProperty("dietarySourceUrl").ValueKind);
            var transfer = readinessWithUnsafeSources.GetProperty("transferBuffers")[0];
            Assert.AreEqual(JsonValueKind.Null, transfer.GetProperty("sourceUrl").ValueKind);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Document_status_and_official_link_use_one_freshness_snapshot_at_expiry(bool cosmos)
    {
        var boundary = new BoundaryClock();
        await using var host = await Host.Start(cosmos, boundary);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        await host.SetSourceUrl(trip, "hotel", OfficialUrl);
        var update = await host.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner,
            new { checkedAt = "2026-12-21T11:59:00Z", maxAgeSeconds = 60 });
        Assert.AreEqual(HttpStatusCode.OK, update.StatusCode, await update.Content.ReadAsStringAsync());
        host.OnQuery(ImportSql("Documents"), boundary.Arm);
        var list = await host.Get(trip, "documents", owner);
        var document = list.GetProperty("documents")[0];
        Assert.AreEqual("confirmed", document.GetProperty("sourceStatus").GetString());
        AssertLink(document, "confirmed", "official-domain", OfficialUrl);
        host.OnQuery(ImportSql("Document"), boundary.Arm);
        var metadata = await host.Get(trip, "documents/sg-test-itinerary/metadata", owner);
        Assert.AreEqual("confirmed", metadata.GetProperty("sourceStatus").GetString());
        AssertLink(metadata, "confirmed", "official-domain", OfficialUrl);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dietary_reminders_and_readiness_share_missing_and_conflicted_freshness(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var reminder = await host.Schedule(owner, "dietary", "dietary");
        await host.SetSourceState(trip, "dietary", "suggested", null);
        var readiness = await host.Get(trip, "readiness", owner);
        var linked = await host.Get(trip, $"reminders/{reminder.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("unverified", readiness.GetProperty("dietaryEvidenceStatus").GetString());
        Assert.AreEqual("unverified", linked.GetProperty("sourceStatus").GetString());
        Assert.IsFalse(linked.GetProperty("sourceFreshness").GetProperty("confirmed").GetBoolean());

        await host.SetSourceState(trip, "dietary", "conflicted", "2026-12-21T12:00:00Z");
        var patch = await host.Send("PATCH", $"/api/v1/trips/{trip}/freshness/dietary", owner, new { stale = true });
        Assert.AreEqual(HttpStatusCode.OK, patch.StatusCode, await patch.Content.ReadAsStringAsync());
        readiness = await host.Get(trip, "readiness", owner);
        linked = await host.Get(trip, $"reminders/{reminder.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("conflicted", readiness.GetProperty("dietaryEvidenceStatus").GetString());
        Assert.AreEqual("conflicted", linked.GetProperty("sourceStatus").GetString());
        Assert.IsTrue(readiness.GetProperty("dietaryStale").GetBoolean());
        Assert.IsTrue(linked.GetProperty("sourceFreshness").GetProperty("stale").GetBoolean());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Template_freshness_matches_itinerary_detail_edit_and_mcp_suggestions(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var template = await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "Synthetic template" });
        Assert.AreEqual(HttpStatusCode.Created, template.StatusCode, await template.Content.ReadAsStringAsync());
        var templateId = (await Host.Body(template)).GetProperty("id").GetString()!;
        var clone = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "Clone", slug = "clone", startDate = "2027-05-10", endDate = "2027-05-12" });
        Assert.AreEqual(HttpStatusCode.Created, clone.StatusCode, await clone.Content.ReadAsStringAsync());
        var cloneId = (await Host.Body(clone)).GetProperty("id").GetString()!;
        var items = (await host.Get(cloneId, "itinerary", owner)).GetProperty("itinerary");
        var entry = items[0];
        var id = entry.GetProperty("id").GetString()!;
        Assert.AreEqual("suggested", entry.GetProperty("sourceStatus").GetString());
        var detail = await host.Get(cloneId, $"itinerary/{id}", owner);
        Assert.AreEqual("suggested", detail.GetProperty("sourceStatus").GetString());
        var edit = await host.Send("PATCH", $"/api/v1/trips/{cloneId}/itinerary/{id}", owner,
            new { title = "Synthetic changed template entry", revision = 1, idempotencyKey = "template-parity" });
        Assert.AreEqual(HttpStatusCode.OK, edit.StatusCode, await edit.Content.ReadAsStringAsync());
        Assert.AreEqual("suggested", (await Host.Body(edit)).GetProperty("sourceStatus").GetString());
        var grant = await host.Send("POST", "/mcp/authorizations", owner, new { tripId = cloneId, scope = "read" });
        Assert.AreEqual(HttpStatusCode.Created, grant.StatusCode, await grant.Content.ReadAsStringAsync());
        var token = (await Host.Body(grant)).GetProperty("token").GetString()!;
        var suggestions = await host.Suggestions(token, cloneId);
        Assert.AreEqual("suggested", suggestions.GetProperty("suggestions")[0].GetProperty("sourceStatus").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Age_expired_conflicted_entry_source_retains_staleness_in_readiness_and_reminders(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var reminder = await host.Schedule(owner, "official", "official");
        await host.SetOfficial(trip, "conflicted", OfficialUrl, "2026-12-21T11:59:00Z");
        var patch = await host.Send("PATCH", $"/api/v1/trips/{trip}/freshness/official", owner, new { maxAgeSeconds = 60 });
        Assert.AreEqual(HttpStatusCode.OK, patch.StatusCode, await patch.Content.ReadAsStringAsync());
        var readiness = await host.Get(trip, "readiness", owner);
        var linked = await host.Get(trip, $"reminders/{reminder.GetProperty("id").GetString()}", owner);
        Assert.AreEqual("conflicted", readiness.GetProperty("sourceStatus").GetString());
        Assert.IsTrue(readiness.GetProperty("sourceFreshness").GetProperty("stale").GetBoolean());
        Assert.AreEqual("conflicted", linked.GetProperty("sourceStatus").GetString());
        Assert.IsTrue(linked.GetProperty("sourceFreshness").GetProperty("stale").GetBoolean());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Readiness_without_a_source_keeps_only_the_top_level_timestamp(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        const string timestamp = "2026-12-21T11:00:00Z";
        await host.SetReadinessTimestampWithoutSource(trip, timestamp);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual(timestamp, readiness.GetProperty("checkedAt").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("sourceStatus").GetString());
        var freshness = readiness.GetProperty("sourceFreshness");
        Assert.AreEqual(JsonValueKind.Null, freshness.GetProperty("key").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, freshness.GetProperty("checkedAt").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, freshness.GetProperty("lastVerifiedAt").ValueKind);
    }

    private static void AssertLink(JsonElement row, string status, string provenance, string? url)
    {
        var link = row.GetProperty("officialLink");
        Assert.AreEqual(status, link.GetProperty("status").GetString());
        Assert.AreEqual(status == "confirmed", link.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(provenance, link.GetProperty("provenance").GetString());
        Assert.AreEqual(url, link.GetProperty("url").GetString());
    }

    private static string Sql(string field) => (string)typeof(Reliability).Assembly.GetType("Travel.Api.M07Sql")!
        .GetField(field, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
    private static string ImportSql(string field) => (string)typeof(Reliability).Assembly.GetType("Travel.Api.Data.ImportSql")!
        .GetField(field, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private static string PointId(string type, params string[] keys) =>
        type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class Host(WebApplication app, HttpClient client, TrackingGateway gateway, CosmosGatewayTests.FakeCosmosStore? store,
        TrackingCosmosStore? tracking, TestClock clock, AcceptedDelivery delivery) : IAsyncDisposable
    {
        public TestClock Clock { get; } = clock;

        public static async Task<Host> Start(bool cosmos, TimeProvider? time = null)
        {
            var store = cosmos ? new CosmosGatewayTests.FakeCosmosStore() : null;
            var tracking = store is null ? null : new TrackingCosmosStore(store);
            var gateway = new TrackingGateway(store is null ? new TestGateway() : new CosmosGateway(tracking!));
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-freshness-bootstrap-for-test-only",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddMcp();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(time ?? clock);
            var delivery = new AcceptedDelivery();
            builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            var app = builder.Build();
            app.UseTravelApi();
            app.MapMcp();
            await app.StartAsync();
            return new Host(app, app.GetTestClient(), gateway, store, tracking, clock, delivery);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Synthetic owner", tripSlug = "freshness", tripTitle = "Synthetic freshness" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async Task Import(Session owner) => Assert.AreEqual(HttpStatusCode.Created,
            (await Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);

        public async Task<Session> Create(Session owner)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = "Synthetic other", slug = "other" });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return owner with { Trip = (await Body(response)).GetProperty("id").GetString()! };
        }

        public async Task<JsonElement> Get(string trip, string path, Session owner)
        {
            var response = await Send("GET", $"/api/v1/trips/{trip}/{path}", owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task<JsonElement> Schedule(Session owner, string key, string? source)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
                new { key, kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = source });
            Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task<JsonElement> Patch(Session owner, object body)
        {
            var response = await Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/official", owner, body);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task SetOfficial(string trip, string status, string? url, string? checkedAt)
        {
            if (store is null)
            {
                await gateway.Query("UPDATE sources SET status=?,url=?,checked_at=? WHERE trip_id=? AND key='official'", [status, url, checkedAt, trip], default);
                await gateway.Query("UPDATE travel_readiness SET entry_status='confirmed' WHERE trip_id=?", [trip], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            var source = data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == "official")!;
            source["status"] = status; source["url"] = url; source["checked_at"] = checkedAt;
            data["readiness"]!["entry_status"] = "confirmed";
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task SetSourceUrl(string trip, string key, string? url)
        {
            if (store is null)
            {
                await gateway.Query("UPDATE sources SET url=? WHERE trip_id=? AND key=?", [url, trip, key], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            var source = data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!;
            source["url"] = url;
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task SetSourceState(string trip, string key, string status, string? checkedAt)
        {
            if (store is null)
            {
                await gateway.Query("UPDATE sources SET status=?,checked_at=? WHERE trip_id=? AND key=?", [status, checkedAt, trip, key], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            var source = data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!;
            source["status"] = status; source["checked_at"] = checkedAt;
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task SetReadinessTimestampWithoutSource(string trip, string timestamp)
        {
            if (store is null)
            {
                await gateway.Query("PRAGMA ignore_check_constraints=ON", [], default);
                await gateway.Query("UPDATE travel_readiness SET source_id=NULL,source_reference=NULL,source_url=NULL,checked_at=? WHERE trip_id=?", [timestamp, trip], default);
                await gateway.Query("PRAGMA ignore_check_constraints=OFF", [], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            var readiness = data["readiness"]!;
            readiness["source_id"] = null; readiness["source_reference"] = null; readiness["source_url"] = null; readiness["checked_at"] = timestamp;
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task SetReminderSource(string trip, string id, string key)
        {
            if (store is null)
            {
                await gateway.Query("UPDATE m07_reminder_sources SET source_key=? WHERE trip_id=? AND reminder_id=?", [key, trip, id], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "reminder" && value.TripId == trip && value.Data.GetProperty("id").GetString() == id);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            data["source_key"] = key;
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task<JsonElement> Suggestions(string token, string trip)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            request.Headers.Add("Authorization", $"Bearer {token}");
            request.Headers.Add("Accept", "application/json, text/event-stream");
            request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "travel.suggest_itinerary", arguments = new { tripId = trip } } });
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("result").GetProperty("structuredContent");
        }

        public int Queries(string sql) => Calls(sql).Length;
        public object?[][] Calls(string sql) => gateway.Calls.Where(call => call.Sql == sql).Select(call => call.Args).ToArray();
        public Task<QueryResult> Query(string sql, object?[] args) => gateway.Query(sql, args, default);
        public int RawReads(string type, string trip) => tracking?.Gets.Count(id => id == PointId(type, trip)) ?? 0;
        public void Reset() { gateway.Calls.Clear(); tracking?.Gets.Clear(); }
        public void FailQuery(string? sql) { gateway.Failure = sql; gateway.FailureAfter = 0; gateway.Calls.Clear(); }
        public void FailQueryAfter(string sql, int count) { gateway.Failure = sql; gateway.FailureAfter = count; }
        public void Delivery(TravelNotificationStatus status) => delivery.Next = status;
        public void OnQuery(string sql, Action action) => gateway.OnQuery = current => { if (current == sql) action(); };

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
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-freshness-bootstrap-for-test-only");
            return await client.SendAsync(request);
        }

        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            if (gateway.Inner is IDisposable disposable) disposable.Dispose();
        }
    }

    private sealed class TrackingGateway(IWorkerGateway inner) : IWorkerGateway
    {
        public IWorkerGateway Inner { get; } = inner;
        public ConcurrentQueue<(string Sql, object?[] Args)> Calls { get; } = new();
        public string? Failure { get; set; }
        public int FailureAfter { get; set; }
        public Action<string>? OnQuery { get; set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            Calls.Enqueue((sql, parameters));
            OnQuery?.Invoke(sql);
            if (sql == Failure && Calls.Count(call => call.Sql == sql) > FailureAfter) throw new DataUnavailableException();
            return Inner.Query(sql, parameters, cancellationToken);
        }
        public Task<bool> Health(CancellationToken token) => Inner.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Inner.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Inner.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Inner.PutDocument(key, content, token);
    }

    private sealed class TrackingCosmosStore(ICosmosStore inner) : ICosmosStore
    {
        public ConcurrentQueue<string> Gets { get; } = new();
        public Task<bool> Health(CancellationToken token) => inner.Health(token);
        public Task<CosmosItem?> Get(string id, CancellationToken token) { Gets.Enqueue(id); return inner.Get(id, token); }
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token) { Gets.Enqueue(id); return inner.GetStrong(id, token); }
        public Task<bool> Exists(string id, CancellationToken token) => inner.Exists(id, token);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) => inner.List(type, tripId, token);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => inner.Memberships(user, token);
        public Task<IReadOnlyList<CosmosItem>> Reminders(CosmosReminderQuery query, string threshold, string? tripId, int limit, CancellationToken token) =>
            inner.Reminders(query, threshold, tripId, limit, token);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token) => inner.Commit(writes, token);
    }

    private sealed class AcceptedDelivery : ITravelNotificationDelivery
    {
        public TravelNotificationStatus Next { get; set; } = TravelNotificationStatus.Accepted;
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) =>
            Task.FromResult(new TravelNotificationResult(Next));
    }

    private sealed class BoundaryClock : TimeProvider
    {
        private readonly DateTimeOffset baseline = new DateTimeOffset(2026, 12, 21, 11, 59, 59, TimeSpan.Zero).AddTicks(TimeSpan.TicksPerSecond - 1);
        private bool armed;
        private int reads;
        public void Arm() { armed = true; reads = 0; }
        public override DateTimeOffset GetUtcNow()
        {
            if (!armed) return baseline;
            return reads++ == 0 ? baseline : baseline.AddTicks(1);
        }
    }
}
