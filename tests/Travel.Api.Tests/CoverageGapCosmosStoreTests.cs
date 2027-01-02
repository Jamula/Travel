using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapCosmosStoreTests
{
    private const string Trip = "synthetic-trip";
    private const string OtherTrip = "synthetic-trip-b";
    private const string User = "synthetic-user";
    private const string Owner = "synthetic-owner";
    private const string Actor = "synthetic-actor";
    private const string Earlier = "2026-01-01T00:00:00Z";
    private const string Now = "2026-06-01T00:00:00Z";
    private const string Later = "2026-12-01T00:00:00Z";

    [TestMethod]
    public async Task Health_ContainerReadSucceeds_ReturnsTrue()
    {
        var (container, store) = Create();

        Assert.IsTrue(await store.Health(CancellationToken.None));
        Assert.AreEqual(1, container.ContainerReads);
    }

    [TestMethod]
    public async Task Health_UnavailableResponses_ReturnFalseWithoutPropagating()
    {
        foreach (var failure in new Exception[]
        {
            Status(HttpStatusCode.ServiceUnavailable),
            new HttpRequestException("synthetic"),
            new TaskCanceledException("synthetic")
        })
        {
            var (container, store) = Create();
            container.HealthException = failure;

            Assert.IsFalse(await store.Health(CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task Health_TaskCanceledWhenCallerCancelled_Propagates()
    {
        var (container, store) = Create();
        container.HealthException = new TaskCanceledException("synthetic");
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => store.Health(source.Token));
    }

    [TestMethod]
    public async Task Get_ExistingDocument_DecodesFieldsAndEtag()
    {
        var (container, store) = Create();
        container.Seed("synthetic-doc", "note", Json(new { marker = "kept" }), Trip, "seed-etag");

        var item = await store.Get("synthetic-doc", CancellationToken.None);

        Assert.IsNotNull(item);
        Assert.AreEqual("synthetic-doc", item.Id);
        Assert.AreEqual("note", item.Type);
        Assert.AreEqual(Trip, item.TripId);
        Assert.AreEqual("seed-etag", item.ETag);
        Assert.AreEqual("kept", item.Data.GetProperty("marker").GetString());
    }

    [TestMethod]
    public async Task Get_MissingDocument_ReturnsNull()
    {
        var (_, store) = Create();

        Assert.IsNull(await store.Get("synthetic-missing", CancellationToken.None));
    }

    [TestMethod]
    public async Task Get_NonMissingCosmosStatus_Propagates()
    {
        var (container, store) = Create();
        container.Seed("synthetic-doc", "note", Json(new { marker = "kept" }));
        container.FailRead("synthetic-doc", Status(HttpStatusCode.Conflict));

        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() => store.Get("synthetic-doc", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.Conflict, exception.StatusCode);
    }

    [TestMethod]
    public async Task Exists_PresentAbsentAndEmptyPage_ReturnsExpected()
    {
        var (container, store) = Create();
        container.Seed("synthetic-doc", "note", Json(new { marker = "kept" }));
        container.LeadingEmptyPages = 1;

        Assert.IsTrue(await store.Exists("synthetic-doc", CancellationToken.None));
        Assert.IsFalse(await store.Exists("synthetic-missing", CancellationToken.None));
    }

    [TestMethod]
    public async Task Exists_QueryFailures_Propagate()
    {
        var (cancelled, store) = Create();
        cancelled.FailQuery(new OperationCanceledException("synthetic"));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => store.Exists("synthetic-doc", CancellationToken.None));

        var (failed, failedStore) = Create();
        failed.FailQuery(Status(HttpStatusCode.ServiceUnavailable));
        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() => failedStore.Exists("synthetic-doc", CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [TestMethod]
    public async Task List_PagesFiltersAndDecodes()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        container.LeadingEmptyPages = 1;
        container.Seed("synthetic-a", "note", Json(new { marker = "a" }), Trip, "seed-a");
        container.Seed("synthetic-b", "note", Json(new { marker = "b" }), OtherTrip, "seed-b");
        container.Seed("synthetic-c", "other", Json(new { marker = "c" }), Trip, "seed-c");

        var all = await store.List("note", null, CancellationToken.None);
        var trip = await store.List("note", Trip, CancellationToken.None);
        var none = await store.List("absent", null, CancellationToken.None);

        Assert.HasCount(2, all);
        Assert.AreEqual("a", all.Single(item => item.Id == "synthetic-a").Data.GetProperty("marker").GetString());
        Assert.AreEqual("seed-b", all.Single(item => item.Id == "synthetic-b").ETag);
        var only = Assert.ContainsSingle(trip);
        Assert.AreEqual("synthetic-a", only.Id);
        Assert.IsEmpty(none);
    }

    [TestMethod]
    public async Task List_InvalidPayloadAndQueryFailures_Propagate()
    {
        var (missing, missingStore) = Create();
        missing.SeedRaw("synthetic-raw", new Dictionary<string, string> { ["id"] = "synthetic-raw", ["type"] = "note" });
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() => missingStore.List("note", null, CancellationToken.None));

        var (bad, badStore) = Create();
        bad.Seed("synthetic-bad", "note", "not-json");
        await Assert.ThrowsAsync<JsonException>(() => badStore.List("note", null, CancellationToken.None));

        var (cancelled, cancelledStore) = Create();
        cancelled.FailQuery(new OperationCanceledException("synthetic"));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => cancelledStore.List("note", null, CancellationToken.None));
    }

    [TestMethod]
    public async Task List_UnparsedQuery_DecodesSyntheticPageThenEmptyPage()
    {
        var (container, store) = Create();
        container.UnparsedQueries = true;

        var items = await store.List("note", Trip, CancellationToken.None);

        var item = Assert.ContainsSingle(items);
        Assert.AreEqual("synthetic-unparsed", item.Id);
        Assert.AreEqual("synthetic", item.Type);
        Assert.AreEqual("unparsed", item.Data.GetProperty("marker").GetString());
        Assert.AreEqual("etag-unparsed", item.ETag);
    }

    [TestMethod]
    public async Task Etags_ProjectsKnownIdsCalendarPagesAndSkipsIncompleteRows()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        container.Seed("synthetic-a", "note", Json(new { marker = "a" }), Trip, "seed-a");
        container.Seed("synthetic-b", "note", Json(new { marker = "b" }), Trip, "seed-b");
        container.SeedRaw("synthetic-no-etag", new Dictionary<string, string> { ["id"] = "synthetic-no-etag", ["type"] = "note" });
        container.SeedRaw("synthetic-no-id", new Dictionary<string, string> { ["type"] = "note", ["_etag"] = "seed-x" });
        container.Seed("synthetic-page", "import-calendar-page", Json(new { marker = "page" }), Trip, "seed-page");
        container.Seed("synthetic-other-page", "import-calendar-page", Json(new { marker = "other" }), OtherTrip, "seed-other");

        var ids = await store.Etags(["synthetic-a", "synthetic-no-etag", "synthetic-no-id"], CancellationToken.None);
        var withCalendar = await store.Etags(["synthetic-b"], Trip, CancellationToken.None);

        Assert.AreEqual("seed-a", ids.Single(item => item.Id == "synthetic-a").ETag);
        Assert.HasCount(1, ids);
        Assert.IsTrue(withCalendar.Any(item => item.Id == "synthetic-b" && item.ETag == "seed-b"));
        Assert.IsTrue(withCalendar.Any(item => item.Id == "synthetic-page" && item.ETag == "seed-page"));
        Assert.IsFalse(withCalendar.Any(item => item.Id == "synthetic-other-page"));
    }

    [TestMethod]
    public async Task Etags_QueryFailure_Propagates()
    {
        var (container, store) = Create();
        container.FailQuery(Status(HttpStatusCode.TooManyRequests));

        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() => store.Etags(["synthetic-a"], CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.TooManyRequests, exception.StatusCode);
    }

    [TestMethod]
    public async Task LegacyInvite_IndexedHit_ReturnsMatchWithoutLegacyScan()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        container.Seed("synthetic-invite-row", "invite", Json(new { id = "synthetic-invite" }), Trip, "seed-etag", ("inviteId", "synthetic-invite"));
        for (var index = 0; index < 5; index++)
            container.Seed("synthetic-legacy-" + index, "invite", Json(new { id = "synthetic-other-" + index }), Trip);

        var item = await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None);

        Assert.IsNotNull(item);
        Assert.AreEqual("synthetic-invite-row", item.Id);
        Assert.AreEqual("synthetic-invite", item.Data.GetProperty("id").GetString());
    }

    [TestMethod]
    public async Task LegacyInvite_IndexedIdMismatch_FallsThroughToLegacyMatch()
    {
        var (container, store) = Create();
        container.Seed("synthetic-indexed", "invite", Json(new { id = "synthetic-other" }), Trip, "seed-etag", ("inviteId", "synthetic-invite"));
        container.Seed("synthetic-legacy", "invite", Json(new { id = "synthetic-invite" }), Trip, "seed-legacy");

        var item = await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None);

        Assert.IsNotNull(item);
        Assert.AreEqual("synthetic-legacy", item.Id);
        Assert.AreEqual("seed-legacy", item.ETag);
    }

    [TestMethod]
    public async Task LegacyInvite_PendingScan_ResumesAndReturnsLaterMatch()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        for (var index = 0; index < 4; index++)
            container.Seed("synthetic-legacy-" + index, "invite", Json(new { id = "synthetic-other-" + index }), Trip);
        container.Seed("synthetic-legacy-match", "invite", Json(new { id = "synthetic-invite" }), Trip, "seed-match");

        await Assert.ThrowsExactlyAsync<InvitationScanPendingException>(() => store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None));
        var item = await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None);

        Assert.IsNotNull(item);
        Assert.AreEqual("synthetic-legacy-match", item.Id);
        Assert.AreEqual("seed-match", item.ETag);
    }

    [TestMethod]
    public async Task LegacyInvite_CompletedMiss_StartsAFreshScan()
    {
        var (container, store) = Create();
        container.Seed("synthetic-legacy", "invite", Json(new { id = "synthetic-other" }), Trip);

        Assert.IsNull(await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None));
        container.Seed("synthetic-added", "invite", Json(new { id = "synthetic-invite" }), Trip, "seed-added");

        var item = await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None);

        Assert.IsNotNull(item);
        Assert.AreEqual("synthetic-added", item.Id);
    }

    [TestMethod]
    public async Task LegacyInvite_ManyPendingScans_ExercisesScanAcquisition()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        for (var scan = 0; scan < 65; scan++)
        {
            var trip = "synthetic-trip-" + scan.ToString(CultureInfo.InvariantCulture);
            for (var index = 0; index < 5; index++)
                container.Seed(trip + "-" + index.ToString(CultureInfo.InvariantCulture), "invite", Json(new { id = "synthetic-other" }), trip);
        }

        for (var scan = 0; scan < 65; scan++)
        {
            var trip = "synthetic-trip-" + scan.ToString(CultureInfo.InvariantCulture);
            await Assert.ThrowsExactlyAsync<InvitationScanPendingException>(() =>
                store.LegacyInvite(trip, "synthetic-invite", CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task Memberships_MergesIndexedAndMatchingLegacy()
    {
        var (container, store) = Create();
        container.Seed("synthetic-indexed", "member", Json(new { user_id = User, role = "owner" }), Trip, "seed-indexed", ("memberUserId", User));
        container.Seed("synthetic-legacy", "member", Json(new { user_id = User, role = "editor" }), OtherTrip, "seed-legacy");
        container.Seed("synthetic-other", "member", Json(new { user_id = "synthetic-other-user", role = "viewer" }), Trip, "seed-other");

        var items = await store.Memberships(User, CancellationToken.None);

        Assert.HasCount(2, items);
        Assert.IsTrue(items.Any(item => item.Id == "synthetic-indexed" && item.ETag == "seed-indexed"));
        Assert.IsTrue(items.Any(item => item.Id == "synthetic-legacy"));
        Assert.IsFalse(items.Any(item => item.Id == "synthetic-other"));
    }

    [TestMethod]
    public async Task Memberships_InvalidUserOrLegacyPayload_Throws()
    {
        var (_, blankStore) = Create();
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => blankStore.Memberships(" ", CancellationToken.None));

        var (emptyUser, emptyStore) = Create();
        emptyUser.Seed("synthetic-blank", "member", Json(new { user_id = " " }));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => emptyStore.Memberships(User, CancellationToken.None));

        var (wrongType, wrongStore) = Create();
        wrongType.Seed("synthetic-note", "note", Json(new { marker = "kept" }));
        wrongType.ExtraLegacyMembers.Add("synthetic-note");
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => wrongStore.Memberships(User, CancellationToken.None));

        var (tooMany, tooManyStore) = Create();
        for (var index = 0; index < 101; index++)
            tooMany.Seed("synthetic-legacy-" + index.ToString(CultureInfo.InvariantCulture), "member", Json(new { user_id = "synthetic-other-user" }));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => tooManyStore.Memberships(User, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("note", Trip, Owner, 1, 1, DisplayName = "Type")]
    [DataRow("tripit-state", "", Owner, 1, 1, DisplayName = "Trip")]
    [DataRow("tripit-state", Trip, " ", 1, 1, DisplayName = "Owner")]
    [DataRow("tripit-draft", Trip, Owner, -1, 1, DisplayName = "Generation")]
    [DataRow("tripit-state", Trip, Owner, 0, 0, DisplayName = "LimitLow")]
    [DataRow("tripit-state", Trip, Owner, 0, 101, DisplayName = "LimitHigh")]
    public async Task TripItOlder_InvalidArguments_Throws(string type, string trip, string owner, int generation, int limit)
    {
        var (_, store) = Create();

        var exception = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.TripItOlder(type, trip, owner, generation, limit, CancellationToken.None));

        Assert.AreEqual("type", exception.ParamName);
    }

    [TestMethod]
    public async Task TripItOlder_IndexedLimit_SkipsLegacyBackfill()
    {
        var (container, store) = Create();
        container.Seed("synthetic-indexed", "tripit-draft", Json(new { owner_id = Owner, generation = 1 }), Trip, "seed-indexed",
            ("tripitOwnerId", Owner), ("tripitGeneration", "00000000000000000001"));
        container.Seed("synthetic-newer", "tripit-draft", Json(new { owner_id = Owner, generation = 9 }), Trip, "seed-newer",
            ("tripitOwnerId", Owner), ("tripitGeneration", "00000000000000000009"));
        container.Seed("synthetic-legacy", "tripit-draft", Json(new { owner_id = Owner, generation = 1 }), Trip, "seed-legacy");

        var first = await store.TripItOlder("tripit-draft", Trip, Owner, 5, 1, CancellationToken.None);
        Assert.AreEqual("synthetic-indexed", Assert.ContainsSingle(first).Id);
        Assert.IsNull(container.Field("synthetic-legacy", "tripitOwnerId"));

        var second = await store.TripItOlder("tripit-draft", Trip, Owner, 5, 100, CancellationToken.None);
        Assert.HasCount(2, second);
        Assert.AreEqual(Owner, container.Field("synthetic-legacy", "tripitOwnerId"));
        Assert.AreEqual("00000000000000000001", container.Field("synthetic-legacy", "tripitGeneration"));
        Assert.IsFalse(second.Any(item => item.Id == "synthetic-newer"));
    }

    [TestMethod]
    public async Task TripItOlder_LegacyBackfill_FiltersOwnerAndGeneration()
    {
        var (container, store) = Create();
        container.Seed("synthetic-match", "tripit-state", Json(new { owner_id = Owner, generation = 2 }), Trip);
        container.Seed("synthetic-other-owner", "tripit-state", Json(new { owner_id = "synthetic-other", generation = 2 }), Trip);
        container.Seed("synthetic-equal", "tripit-state", Json(new { owner_id = Owner, generation = 5 }), Trip);
        container.Seed("synthetic-missing", "tripit-state", Json(new { owner_id = Owner }), Trip);
        container.Seed("synthetic-no-owner", "tripit-state", Json(new { marker = "kept" }), Trip);
        container.Seed("synthetic-other-type", "tripit-draft", Json(new { owner_id = Owner, generation = 2 }), Trip);

        var items = await store.TripItOlder("tripit-state", Trip, Owner, 5, 100, CancellationToken.None);

        Assert.IsTrue(items.Any(item => item.Id == "synthetic-match"));
        Assert.IsTrue(items.Any(item => item.Id == "synthetic-missing"));
        Assert.IsFalse(items.Any(item => item.Id == "synthetic-other-owner"));
        Assert.IsFalse(items.Any(item => item.Id == "synthetic-equal"));
        Assert.IsFalse(items.Any(item => item.Id == "synthetic-no-owner"));
        Assert.IsFalse(items.Any(item => item.Id == "synthetic-other-type"));
        Assert.IsNull(container.Field("synthetic-no-owner", "tripitOwnerId"));

        foreach (var payload in new[] { """{"owner_id":"synthetic-owner","generation":null}""", """{"owner_id":"synthetic-owner","generation":"2"}""" })
        {
            var (invalid, invalidStore) = Create();
            invalid.Seed("synthetic-invalid", "tripit-state", payload, Trip);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                invalidStore.TripItOlder("tripit-state", Trip, Owner, 5, 10, CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task TripItOlder_AlreadyIndexedLegacyRow_DoesNotRewrite()
    {
        var (container, store) = Create();
        container.Seed("synthetic-indexed", "tripit-state", Json(new { owner_id = Owner, generation = 1 }), Trip, "seed-etag",
            ("tripitOwnerId", Owner), ("tripitGeneration", "00000000000000000001"));
        container.ExtraLegacyTripIt.Add("synthetic-indexed");

        var item = Assert.ContainsSingle(await store.TripItOlder("tripit-state", Trip, Owner, 5, 10, CancellationToken.None));

        Assert.AreEqual("synthetic-indexed", item.Id);
        Assert.AreEqual("seed-etag", container.Field("synthetic-indexed", "_etag"));
    }

    [TestMethod]
    public async Task TripItOlder_BackfillConflicts_RetriesThenSucceeds()
    {
        var (container, store) = Create();
        container.Seed("synthetic-legacy", "tripit-draft", Json(new { owner_id = Owner, generation = 1 }), Trip, "seed-etag");
        container.FailReplace("synthetic-legacy", Status(HttpStatusCode.PreconditionFailed));
        container.FailReplace("synthetic-legacy", Status(HttpStatusCode.Conflict));

        var item = Assert.ContainsSingle(await store.TripItOlder("tripit-draft", Trip, Owner, 2, 10, CancellationToken.None));

        Assert.AreEqual("synthetic-legacy", item.Id);
        Assert.AreNotEqual("seed-etag", container.Field("synthetic-legacy", "_etag"));
        Assert.AreEqual(Owner, container.Field("synthetic-legacy", "tripitOwnerId"));
    }

    [TestMethod]
    public async Task Strong_missing_membership_distinguishes_item_from_container_availability()
    {
        var container = new MemoryContainer();
        var store = new CosmosStore(container);
        Assert.IsNull(await store.GetStrong("missing", default));
        Assert.AreEqual(0, container.ContainerReads);
        container.HealthException = Status(HttpStatusCode.NotFound);
        Assert.IsNull(await store.GetStrong("missing", default));
        Assert.AreEqual(0, container.ContainerReads);
        container.FailRead("missing", new CosmosException("synthetic", HttpStatusCode.NotFound, 1003, "synthetic", 1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.GetStrong("missing", default));
        container.FailRead("missing", new CosmosException("Owner resource does not exist", HttpStatusCode.NotFound, 0, "synthetic", 1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.GetStrong("missing", default));
        container.FailRead("missing", new CosmosException("synthetic", HttpStatusCode.NotFound, 1002, "synthetic", 1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.GetStrong("missing", default));
        container.FailRead("missing", new CosmosException("synthetic", HttpStatusCode.NotFound, 1004, "synthetic", 1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.GetStrong("missing", default));
        container.FailRead("missing", new CosmosException("synthetic", HttpStatusCode.NotFound, 42, "synthetic", 1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.GetStrong("missing", default));
        Assert.AreEqual(0, container.ContainerReads);
    }

    [TestMethod]
    public async Task TripItOlder_BackfillNotFoundOrExhausted_HandlesBothOutcomes()
    {
        var (missing, missingStore) = Create();
        missing.Seed("synthetic-legacy", "tripit-draft", Json(new { owner_id = Owner, generation = 1 }), Trip);
        missing.FailRead("synthetic-legacy", Status(HttpStatusCode.NotFound));
        Assert.IsEmpty(await missingStore.TripItOlder("tripit-draft", Trip, Owner, 2, 10, CancellationToken.None));
        Assert.IsNull(missing.Field("synthetic-legacy", "tripitOwnerId"));

        var (exhausted, exhaustedStore) = Create();
        exhausted.Seed("synthetic-legacy", "tripit-draft", Json(new { owner_id = Owner, generation = 1 }), Trip);
        exhausted.FailReplace("synthetic-legacy", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-legacy", Status(HttpStatusCode.PreconditionFailed));
        exhausted.FailReplace("synthetic-legacy", Status(HttpStatusCode.Conflict));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            exhaustedStore.TripItOlder("tripit-draft", Trip, Owner, 2, 10, CancellationToken.None));
        Assert.AreEqual("seed-etag", exhausted.Field("synthetic-legacy", "_etag"));
        Assert.IsNull(exhausted.Field("synthetic-legacy", "tripitOwnerId"));
    }

    [TestMethod]
    public async Task MigrateMembershipIndex_BackfillsPagesAndNoOpsWhenAlreadyIndexed()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        container.Seed("synthetic-a", "member", Json(new { user_id = User }), Trip, "seed-a");
        container.Seed("synthetic-b", "member", Json(new { user_id = Owner }), Trip, "seed-b");
        container.Seed("synthetic-ready", "member", Json(new { user_id = User }), Trip, "seed-ready", ("memberUserId", User));
        container.ExtraLegacyMembers.Add("synthetic-ready");

        Assert.AreEqual(1, await store.MigrateMembershipIndex(1, CancellationToken.None));
        Assert.AreEqual(User, container.Field("synthetic-a", "memberUserId"));
        Assert.IsNull(container.Field("synthetic-b", "memberUserId"));
        Assert.AreEqual(1, await store.MigrateMembershipIndex(1, CancellationToken.None));
        Assert.AreEqual(Owner, container.Field("synthetic-b", "memberUserId"));
        Assert.AreEqual("seed-ready", container.Field("synthetic-ready", "_etag"));
        Assert.AreEqual(0, await store.MigrateMembershipIndex(100, CancellationToken.None));
    }

    [TestMethod]
    public async Task MigrateMembershipIndex_RejectsLimitsAndSurfacesRepairOutcomes()
    {
        var (_, store) = Create();
        var low = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.MigrateMembershipIndex(0, CancellationToken.None));
        var high = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.MigrateMembershipIndex(101, CancellationToken.None));
        Assert.AreEqual("limit", low.ParamName);
        Assert.AreEqual("limit", high.ParamName);

        var (missing, missingStore) = Create();
        missing.Seed("synthetic-member", "member", Json(new { user_id = User }), etag: "seed-etag");
        missing.FailRead("synthetic-member", Status(HttpStatusCode.NotFound));
        Assert.AreEqual(0, await missingStore.MigrateMembershipIndex(10, CancellationToken.None));
        Assert.AreEqual(1, await missingStore.MigrateMembershipIndex(10, CancellationToken.None));
        Assert.AreEqual(User, missing.Field("synthetic-member", "memberUserId"));

        var (invalid, invalidStore) = Create();
        invalid.Seed("synthetic-member", "member", Json(new { marker = "kept" }));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => invalidStore.MigrateMembershipIndex(10, CancellationToken.None));

        var (exhausted, exhaustedStore) = Create();
        exhausted.Seed("synthetic-member", "member", Json(new { user_id = User }), etag: "seed-etag");
        exhausted.FailReplace("synthetic-member", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-member", Status(HttpStatusCode.PreconditionFailed));
        exhausted.FailReplace("synthetic-member", Status(HttpStatusCode.Conflict));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => exhaustedStore.MigrateMembershipIndex(10, CancellationToken.None));
        Assert.AreEqual("seed-etag", exhausted.Field("synthetic-member", "_etag"));
    }

    [TestMethod]
    public async Task ExpiredOidcContinuations_FiltersLimitsAndRejectsBounds()
    {
        var (container, store) = Create();
        container.Seed("synthetic-expired", "oidc-continuation", Json(new { user_id = User, provider = "synthetic-provider" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcExpiresAt"] = Earlier
        });
        container.Seed("synthetic-active", "oidc-continuation", Json(new { user_id = User, provider = "synthetic-provider" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcExpiresAt"] = Later
        });
        container.Seed("synthetic-other", "oidc-continuation", Json(new { user_id = Owner, provider = "synthetic-provider" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = Owner, ["oidcProvider"] = "synthetic-provider", ["oidcExpiresAt"] = Earlier
        });
        container.Seed("synthetic-equal", "oidc-continuation", Json(new { user_id = User, provider = "synthetic-provider" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcExpiresAt"] = Now
        });

        var expired = await store.ExpiredOidcContinuations(User, "synthetic-provider", Now, 1, CancellationToken.None);
        Assert.AreEqual("synthetic-expired", Assert.ContainsSingle(expired).Id);
        Assert.IsEmpty(await store.ExpiredOidcContinuations(User, "synthetic-provider", Earlier, 98, CancellationToken.None));
        var low = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.ExpiredOidcContinuations(User, "synthetic-provider", Now, 0, CancellationToken.None));
        var high = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.ExpiredOidcContinuations(User, "synthetic-provider", Now, 99, CancellationToken.None));
        Assert.AreEqual("limit", low.ParamName);
        Assert.AreEqual("limit", high.ParamName);
    }

    [TestMethod]
    public async Task HasActiveOidcContinuation_RequiresUnconsumedFutureGeneration()
    {
        var (container, store) = Create();
        container.LeadingEmptyPages = 1;
        container.Seed("synthetic-active", "oidc-continuation", Json(new { marker = "active" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcGeneration"] = "g1", ["oidcExpiresAt"] = Later
        });
        container.Seed("synthetic-consumed", "oidc-continuation", Json(new { marker = "consumed" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcGeneration"] = "g1",
            ["oidcExpiresAt"] = Later, ["oidcConsumedAt"] = Now
        });
        container.Seed("synthetic-equal", "oidc-continuation", Json(new { marker = "equal" }), fields: new Dictionary<string, string>
        {
            ["oidcUserId"] = User, ["oidcProvider"] = "synthetic-provider", ["oidcGeneration"] = "g2", ["oidcExpiresAt"] = Now
        });

        Assert.IsTrue(await store.HasActiveOidcContinuation(User, "synthetic-provider", "g1", Now, CancellationToken.None));
        Assert.IsFalse(await store.HasActiveOidcContinuation(User, "synthetic-provider", "initial", Now, CancellationToken.None));
        Assert.IsFalse(await store.HasActiveOidcContinuation(User, "synthetic-provider", "g2", Now, CancellationToken.None));
        Assert.IsFalse(await store.HasActiveOidcContinuation(Owner, "synthetic-provider", "g1", Now, CancellationToken.None));
    }

    [TestMethod]
    public async Task Reminders_BackfillsMissingIndexThenQueriesDueAndInterrupted()
    {
        var (container, store) = Create();
        container.Seed("synthetic-due", "reminder", Json(new { id = "synthetic-due", state = "pending", due_at = Earlier, claimed_at = Later }), Trip, "seed-due");
        container.Seed("synthetic-later", "reminder", Json(new { id = "synthetic-later", state = "pending", due_at = Later, claimed_at = Later }), Trip, "seed-later",
            ("reminderId", "synthetic-later"), ("reminderState", "pending"), ("reminderDueAt", Later), ("reminderClaimedAt", Later));
        container.Seed("synthetic-claim", "reminder", Json(new { id = "synthetic-claim", state = "submitting", due_at = Later, claimed_at = Earlier }), OtherTrip, "seed-claim");
        container.ExtraReminderBackfill.Add("synthetic-later");

        var due = await store.Reminders(CosmosReminderQuery.Due, Now, Trip, 100, CancellationToken.None);
        var interrupted = await store.Reminders(CosmosReminderQuery.Interrupted, Now, null, 1, CancellationToken.None);
        var again = await store.Reminders(CosmosReminderQuery.Due, Now, Trip, 1, CancellationToken.None);

        Assert.AreEqual("synthetic-due", Assert.ContainsSingle(due).Id);
        Assert.AreEqual(Earlier, container.Field("synthetic-due", "reminderDueAt"));
        Assert.AreEqual("pending", container.Field("synthetic-due", "reminderState"));
        Assert.AreEqual("seed-later", container.Field("synthetic-later", "_etag"));
        Assert.AreEqual("synthetic-claim", Assert.ContainsSingle(interrupted).Id);
        Assert.AreEqual("synthetic-due", Assert.ContainsSingle(again).Id);
    }

    [TestMethod]
    public async Task Reminders_InvalidQueryOrLimit_Throws()
    {
        var (_, store) = Create();

        var query = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.Reminders((CosmosReminderQuery)99, Now, null, 1, CancellationToken.None));
        var low = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.Reminders(CosmosReminderQuery.Due, Now, null, 0, CancellationToken.None));
        var high = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.Reminders(CosmosReminderQuery.Interrupted, Now, Trip, 101, CancellationToken.None));

        Assert.AreEqual("query", query.ParamName);
        Assert.AreEqual("limit", low.ParamName);
        Assert.AreEqual("limit", high.ParamName);
    }

    [TestMethod]
    public async Task Reminders_RepairConflictsNotFoundAndParallelReadyCheck()
    {
        var (retried, retriedStore) = Create();
        retried.Seed("synthetic-due", "reminder", Json(new { id = "synthetic-due", state = "pending", due_at = Earlier }), Trip);
        retried.FailReplace("synthetic-due", Status(HttpStatusCode.Conflict));
        retried.FailReplace("synthetic-due", Status(HttpStatusCode.PreconditionFailed));
        Assert.AreEqual("synthetic-due", Assert.ContainsSingle(await retriedStore.Reminders(CosmosReminderQuery.Due, Now, null, 10, CancellationToken.None)).Id);

        var (missing, missingStore) = Create();
        missing.Seed("synthetic-due", "reminder", Json(new { id = "synthetic-due", state = "pending", due_at = Earlier }));
        missing.FailRead("synthetic-due", Status(HttpStatusCode.NotFound));
        Assert.IsEmpty(await missingStore.Reminders(CosmosReminderQuery.Due, Now, null, 10, CancellationToken.None));

        var (exhausted, exhaustedStore) = Create();
        exhausted.Seed("synthetic-due", "reminder", Json(new { id = "synthetic-due", state = "pending", due_at = Earlier }));
        exhausted.FailReplace("synthetic-due", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-due", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-due", Status(HttpStatusCode.PreconditionFailed));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            exhaustedStore.Reminders(CosmosReminderQuery.Due, Now, null, 10, CancellationToken.None));

        var (container, store) = Create();
        container.Seed("synthetic-due", "reminder", Json(new { id = "synthetic-due", state = "pending", due_at = Earlier }), fields: new Dictionary<string, string>
        {
            ["reminderId"] = "synthetic-due", ["reminderState"] = "pending", ["reminderDueAt"] = Earlier
        });
        container.FirstQueryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        container.QueryDelay = TimeSpan.FromMilliseconds(200);
        var first = store.Reminders(CosmosReminderQuery.Due, Now, null, 10, CancellationToken.None);
        await container.FirstQueryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = store.Reminders(CosmosReminderQuery.Due, Now, null, 10, CancellationToken.None);
        await Task.WhenAll(first, second);
        Assert.AreEqual("synthetic-due", Assert.ContainsSingle(await first).Id);
        Assert.AreEqual("synthetic-due", Assert.ContainsSingle(await second).Id);
    }

    [TestMethod]
    public async Task Collaboration_RejectsInvalidArgumentsAndEmptyConflictIds()
    {
        var (container, store) = Create();
        container.FailQuery(new InvalidOperationException("synthetic query should not run"));
        var limit = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 0, CancellationToken.None));
        Assert.AreEqual("limit", limit.ParamName);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Remaining, Trip, Actor, null, 41, CancellationToken.None));
        var trip = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Commands, "", Actor, null, 1, CancellationToken.None));
        Assert.AreEqual("Trip and actor are required.", trip.Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Remaining, Trip, null, null, 40, CancellationToken.None));
        var ids = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Conflicts, Trip, null, ["synthetic-command", ""], 40, CancellationToken.None));
        Assert.AreEqual("Command IDs must be bounded.", ids.Message);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, null, 40, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, Enumerable.Range(0, 41).Select(index => "synthetic-" + index.ToString(CultureInfo.InvariantCulture)).ToArray(), 40, CancellationToken.None));

        Assert.IsEmpty(await store.Collaboration(CosmosCollaborationQuery.Conflicts, Trip, null, [], 40, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.List("note", null, CancellationToken.None));
    }

    [TestMethod]
    public async Task Collaboration_IndexedCommandsRemainingAndConflicts_ReturnMatches()
    {
        var (container, store) = Create();
        container.Seed("synthetic-later", "collaboration", Json(new { id = "synthetic-later", actor_id = Actor, created_at = Later }), Trip, "seed-later",
            ("collaborationActor", Actor), ("collaborationCreatedAt", Later), ("collaborationId", "synthetic-later"));
        container.Seed("synthetic-earlier", "collaboration", Json(new { id = "synthetic-earlier", actor_id = Actor, created_at = Earlier }), Trip, "seed-earlier",
            ("collaborationActor", Actor), ("collaborationCreatedAt", Earlier), ("collaborationId", "synthetic-earlier"));
        container.Seed("synthetic-conflict", "conflict", Json(new { command_id = "synthetic-command" }), Trip, "seed-conflict",
            ("collaborationCommandId", "synthetic-command"));
        container.Seed("synthetic-legacy-conflict", "conflict", Json(new { command_id = "synthetic-other-command" }), OtherTrip);

        var commands = await store.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 40, CancellationToken.None);
        Assert.AreEqual("synthetic-earlier", commands[0].Id);
        Assert.AreEqual("synthetic-later", commands[1].Id);
        Assert.AreEqual("synthetic-later", Assert.ContainsSingle(await store.Collaboration(CosmosCollaborationQuery.Remaining, Trip, Actor, null, 1, CancellationToken.None)).Id);
        var conflicts = await store.Collaboration(CosmosCollaborationQuery.Conflicts, Trip, null, ["synthetic-command", "synthetic-other-command"], 40, CancellationToken.None);
        Assert.IsTrue(conflicts.Any(item => item.Id == "synthetic-conflict"));
        Assert.IsTrue(conflicts.Any(item => item.Id == "synthetic-legacy-conflict"));
        Assert.AreEqual(0, (await store.Collaboration(CosmosCollaborationQuery.Commands, " ", " ", null, 1, CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task Collaboration_RemainingIndexedHit_SkipsLegacyPending()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        container.Seed("synthetic-indexed", "collaboration", Json(new { id = "synthetic-indexed", actor_id = Actor, created_at = Now }), Trip, "seed-etag",
            ("collaborationActor", Actor), ("collaborationCreatedAt", Now), ("collaborationId", "synthetic-indexed"));
        for (var index = 0; index < 5; index++)
            container.Seed("synthetic-legacy-" + index.ToString(CultureInfo.InvariantCulture), "collaboration",
                Json(new { id = "synthetic-legacy-" + index.ToString(CultureInfo.InvariantCulture), actor_id = Actor, created_at = Earlier }), Trip);

        var item = Assert.ContainsSingle(await store.Collaboration(CosmosCollaborationQuery.Remaining, Trip, Actor, null, 10, CancellationToken.None));

        Assert.AreEqual("synthetic-indexed", item.Id);
    }

    [TestMethod]
    public async Task Collaboration_LegacyPending_ResumesAndReturnsMatches()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        for (var index = 0; index < 5; index++)
        {
            var id = "synthetic-legacy-" + index.ToString(CultureInfo.InvariantCulture);
            container.Seed(id, "collaboration", Json(new { id, actor_id = Actor, created_at = "2026-01-0" + (index + 1).ToString(CultureInfo.InvariantCulture) }), Trip);
        }

        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() =>
            store.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 40, CancellationToken.None));
        var items = await store.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 40, CancellationToken.None);

        Assert.HasCount(5, items);
        Assert.AreEqual("synthetic-legacy-0", items[0].Id);
        Assert.AreEqual("synthetic-legacy-4", items[4].Id);
    }

    [TestMethod]
    public async Task Collaboration_QueryFailures_MapToExpectedExceptions()
    {
        var (missing, missingStore) = Create();
        missing.Seed("synthetic-command", "collaboration", "", new Dictionary<string, string>
        {
            ["collaborationActor"] = Actor, ["collaborationCreatedAt"] = Now, ["collaborationId"] = "synthetic-command"
        }, Trip);
        missing.Items["synthetic-command"].Remove("data");
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            missingStore.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 10, CancellationToken.None));

        var (format, formatStore) = Create();
        format.FailQuery(new FormatException("synthetic"));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            formatStore.Collaboration(CosmosCollaborationQuery.Remaining, Trip, Actor, null, 10, CancellationToken.None));

        var (bad, badStore) = Create();
        bad.Seed("synthetic-command", "collaboration", "not-json", new Dictionary<string, string>
        {
            ["collaborationActor"] = Actor, ["collaborationCreatedAt"] = Now, ["collaborationId"] = "synthetic-command"
        }, Trip);
        await Assert.ThrowsAsync<JsonException>(() =>
            badStore.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 10, CancellationToken.None));

        var (unavailable, unavailableStore) = Create();
        unavailable.FailQuery(Status(HttpStatusCode.ServiceUnavailable));
        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() =>
            unavailableStore.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, ["synthetic-command"], 10, CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [TestMethod]
    public async Task Collaboration_ManyPendingScans_ExercisesScanAcquisition()
    {
        var (container, store) = Create();
        container.ForcedPageSize = 1;
        for (var scan = 0; scan < 65; scan++)
        {
            var trip = "synthetic-trip-" + scan.ToString(CultureInfo.InvariantCulture);
            for (var index = 0; index < 5; index++)
                container.Seed(trip + "-" + index.ToString(CultureInfo.InvariantCulture), "collaboration",
                    Json(new { id = "synthetic-command", actor_id = Actor, created_at = Now }), trip);
        }

        for (var scan = 0; scan < 65; scan++)
        {
            var trip = "synthetic-trip-" + scan.ToString(CultureInfo.InvariantCulture);
            await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() =>
                store.Collaboration(CosmosCollaborationQuery.Commands, trip, Actor, null, 10, CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task BackfillCollaboration_RepairsIndexesAndClassifiesItemFailures()
    {
        var (container, store) = Create();
        container.Seed("synthetic-command", "collaboration", Json(new { id = "synthetic-command", actor_id = Actor, created_at = Now }), Trip, "seed-command");
        container.Seed("synthetic-conflict", "conflict", Json(new { command_id = "synthetic-command" }), Trip, "seed-conflict");
        container.Seed("synthetic-ready", "collaboration", Json(new { id = "synthetic-ready", actor_id = Actor, created_at = Now }), Trip, "seed-ready",
            ("collaborationActor", Actor), ("collaborationCreatedAt", Now), ("collaborationId", "synthetic-ready"));
        container.ExtraBackfill.Add("synthetic-ready");

        Assert.AreEqual(1, await store.BackfillCollaboration(1, CancellationToken.None));
        Assert.AreEqual(Actor, container.Field("synthetic-command", "collaborationActor"));
        Assert.AreEqual(Now, container.Field("synthetic-command", "collaborationCreatedAt"));
        Assert.AreEqual("synthetic-command", container.Field("synthetic-command", "collaborationId"));
        Assert.IsNull(container.Field("synthetic-conflict", "collaborationCommandId"));
        Assert.AreEqual(2, await store.BackfillCollaboration(100, CancellationToken.None));
        Assert.AreEqual("synthetic-command", container.Field("synthetic-conflict", "collaborationCommandId"));
        Assert.AreEqual("seed-ready", container.Field("synthetic-ready", "_etag"));

        var (invalid, invalidStore) = Create();
        invalid.Seed("synthetic-invalid", "collaboration", Json(new { marker = "kept" }));
        Assert.AreEqual(1, await invalidStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.IsNull(invalid.Field("synthetic-invalid", "collaborationActor"));

        var (bad, badStore) = Create();
        bad.Seed("synthetic-bad", "conflict", "not-json");
        Assert.AreEqual(1, await badStore.BackfillCollaboration(10, CancellationToken.None));

        var (missingData, missingDataStore) = Create();
        missingData.SeedRaw("synthetic-raw", new Dictionary<string, string> { ["id"] = "synthetic-raw", ["type"] = "conflict" });
        Assert.AreEqual(1, await missingDataStore.BackfillCollaboration(10, CancellationToken.None));

        var (missing, missingStore) = Create();
        missing.Seed("synthetic-missing", "conflict", Json(new { command_id = "synthetic-command" }));
        missing.FailRead("synthetic-missing", Status(HttpStatusCode.NotFound));
        Assert.AreEqual(1, await missingStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.AreEqual(1, await missingStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.AreEqual("synthetic-command", missing.Field("synthetic-missing", "collaborationCommandId"));

        var (retried, retriedStore) = Create();
        retried.Seed("synthetic-retry", "collaboration", Json(new { id = "synthetic-retry", actor_id = Actor, created_at = Now }), etag: "seed-etag");
        retried.FailReplace("synthetic-retry", Status(HttpStatusCode.PreconditionFailed));
        Assert.AreEqual(1, await retriedStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.AreNotEqual("seed-etag", retried.Field("synthetic-retry", "_etag"));

        var (exhausted, exhaustedStore) = Create();
        exhausted.Seed("synthetic-exhausted", "collaboration", Json(new { id = "synthetic-exhausted", actor_id = Actor, created_at = Now }), etag: "seed-etag");
        exhausted.FailReplace("synthetic-exhausted", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-exhausted", Status(HttpStatusCode.Conflict));
        exhausted.FailReplace("synthetic-exhausted", Status(HttpStatusCode.PreconditionFailed));
        Assert.AreEqual(1, await exhaustedStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.AreEqual("seed-etag", exhausted.Field("synthetic-exhausted", "_etag"));

        var (cancelledRepair, cancelledRepairStore) = Create();
        cancelledRepair.Seed("synthetic-cancel", "conflict", Json(new { command_id = "synthetic-command" }));
        cancelledRepair.FailRead("synthetic-cancel", new OperationCanceledException("synthetic"));
        Assert.AreEqual(1, await cancelledRepairStore.BackfillCollaboration(10, CancellationToken.None));

        var (http, httpStore) = Create();
        http.Seed("synthetic-http", "conflict", Json(new { command_id = "synthetic-command" }));
        http.FailRead("synthetic-http", new HttpRequestException("synthetic"));
        Assert.AreEqual(1, await httpStore.BackfillCollaboration(10, CancellationToken.None));

        var (failed, failedStore) = Create();
        failed.Seed("synthetic-failed", "conflict", Json(new { command_id = "synthetic-command" }));
        failed.FailRead("synthetic-failed", new InvalidCastException("synthetic"));
        Assert.AreEqual(1, await failedStore.BackfillCollaboration(10, CancellationToken.None));
    }

    [TestMethod]
    public async Task BackfillCollaboration_RejectsLimitsAndPropagatesQueryOrWaitCancellation()
    {
        var (_, store) = Create();
        var low = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.BackfillCollaboration(0, CancellationToken.None));
        var high = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.BackfillCollaboration(101, CancellationToken.None));
        Assert.AreEqual("limit", low.ParamName);
        Assert.AreEqual("limit", high.ParamName);

        var (container, failedStore) = Create();
        container.FailQuery(Status(HttpStatusCode.ServiceUnavailable));
        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() => failedStore.BackfillCollaboration(10, CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        container.Seed("synthetic-command", "collaboration", Json(new { id = "synthetic-command", actor_id = Actor, created_at = Now }));
        Assert.AreEqual(1, await failedStore.BackfillCollaboration(10, CancellationToken.None));

        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => store.BackfillCollaboration(1, source.Token));
    }

    [TestMethod]
    public async Task Commit_CreateReplaceAndDelete_AppliesOnlyMatchingEtags()
    {
        var (container, store) = Create();
        Assert.IsTrue(await store.Commit([Write("synthetic-a", "note", new { marker = "created" }, Trip)], CancellationToken.None));
        var created = await store.Get("synthetic-a", CancellationToken.None);
        Assert.IsNotNull(created);
        Assert.AreEqual("created", created.Data.GetProperty("marker").GetString());
        Assert.AreEqual(Trip, created.TripId);
        Assert.IsNotNull(created.ETag);

        Assert.IsFalse(await store.Commit([Write("synthetic-a", "note", new { marker = "conflict" }, Trip)], CancellationToken.None));
        Assert.AreEqual("created", (await store.Get("synthetic-a", CancellationToken.None))!.Data.GetProperty("marker").GetString());

        Assert.IsFalse(await store.Commit([Write("synthetic-a", "note", new { marker = "stale" }, Trip, "stale-etag")], CancellationToken.None));
        Assert.AreEqual("created", (await store.Get("synthetic-a", CancellationToken.None))!.Data.GetProperty("marker").GetString());

        Assert.IsTrue(await store.Commit(
        [
            Write("synthetic-a", "note", new { marker = "replaced" }, Trip, created.ETag),
            Write("synthetic-b", "note", new { marker = "added" })
        ], CancellationToken.None));
        var replaced = await store.Get("synthetic-a", CancellationToken.None);
        Assert.AreEqual("replaced", replaced!.Data.GetProperty("marker").GetString());
        Assert.AreNotEqual(created.ETag, replaced.ETag);
        Assert.IsNotNull(await store.Get("synthetic-b", CancellationToken.None));

        Assert.IsFalse(await store.Commit([Delete("synthetic-b", "note", "stale-etag")], CancellationToken.None));
        Assert.IsNotNull(await store.Get("synthetic-b", CancellationToken.None));
        Assert.IsTrue(await store.Commit([Delete("synthetic-b", "note", container.Field("synthetic-b", "_etag"))], CancellationToken.None));
        Assert.IsNull(await store.Get("synthetic-b", CancellationToken.None));
        Assert.IsNotNull(await store.Get("synthetic-a", CancellationToken.None));

        Assert.IsTrue(await store.Commit([Delete("synthetic-a", "note", null)], CancellationToken.None));
        Assert.IsNull(await store.Get("synthetic-a", CancellationToken.None));
    }

    [TestMethod]
    public async Task Commit_BatchStatusesAndPartialPreconditions_DoNotApplyWrites()
    {
        var (container, store) = Create();
        container.Seed("synthetic-existing", "note", Json(new { marker = "kept" }), etag: "seed-etag");

        Assert.IsFalse(await store.Commit([Write("synthetic-existing", "note", new { marker = "new" })], CancellationToken.None));
        Assert.AreEqual("kept", (await store.Get("synthetic-existing", CancellationToken.None))!.Data.GetProperty("marker").GetString());
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-missing", "note", new { marker = "new" }, etag: "seed-etag")], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Delete("synthetic-missing", "note", "seed-etag")], CancellationToken.None));

        foreach (var status in new[] { HttpStatusCode.Conflict, HttpStatusCode.PreconditionFailed, HttpStatusCode.TooManyRequests })
        {
            container.ForcedBatchStatus = status;
            Assert.IsFalse(await store.Commit([Write("synthetic-forced-" + (int)status, "note", new { marker = "forced" })], CancellationToken.None));
            Assert.IsNull(container.Read("synthetic-forced-" + (int)status));
        }

        container.ForcedBatchStatus = HttpStatusCode.BadRequest;
        container.ForcedOperationStatus = HttpStatusCode.Conflict;
        Assert.IsFalse(await store.Commit([Write("synthetic-bad-conflict", "note", new { marker = "nope" })], CancellationToken.None));
        container.ForcedBatchStatus = HttpStatusCode.FailedDependency;
        container.ForcedOperationStatus = HttpStatusCode.TooManyRequests;
        Assert.IsFalse(await store.Commit([Write("synthetic-dependency", "note", new { marker = "nope" })], CancellationToken.None));
        container.ForcedBatchStatus = HttpStatusCode.BadRequest;
        container.ForcedOperationStatus = HttpStatusCode.BadRequest;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-bad", "note", new { marker = "nope" })], CancellationToken.None));
        container.ForcedBatchStatus = HttpStatusCode.FailedDependency;
        container.ForcedOperationStatus = HttpStatusCode.BadRequest;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-bad-dependency", "note", new { marker = "nope" })], CancellationToken.None));
        container.ForcedBatchStatus = HttpStatusCode.InternalServerError;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-error", "note", new { marker = "nope" })], CancellationToken.None));
        Assert.AreEqual("kept", (await store.Get("synthetic-existing", CancellationToken.None))!.Data.GetProperty("marker").GetString());
        Assert.AreEqual(1, container.Count);
    }

    [TestMethod]
    public async Task Commit_RejectsBatchSizeAndInvalidMembers()
    {
        var (container, store) = Create();
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.Commit([], CancellationToken.None));
        var tooMany = Enumerable.Range(0, 101).Select(index => Write("synthetic-batch-" + index.ToString(CultureInfo.InvariantCulture), "note", new { marker = index })).ToArray();
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.Commit(tooMany, CancellationToken.None));
        Assert.AreEqual(0, container.Count);

        var boundary = Enumerable.Range(0, 100).Select(index => Write("synthetic-batch-" + index.ToString(CultureInfo.InvariantCulture), "note", new { marker = index })).ToArray();
        Assert.IsTrue(await store.Commit(boundary, CancellationToken.None));
        Assert.AreEqual(100, container.Count);
        Assert.IsNotNull(await store.Get("synthetic-batch-0", CancellationToken.None));
        Assert.IsNotNull(await store.Get("synthetic-batch-99", CancellationToken.None));

        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-member", "member", new { role = "owner" }, Trip)], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-member", "member", new { user_id = " " }, Trip)], CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() =>
            store.Commit([Write("synthetic-member", "member", new { user_id = 5 }, Trip)], CancellationToken.None));
        Assert.IsNull(container.Read("synthetic-member"));
    }

    [TestMethod]
    public async Task Commit_EncodedIndexes_AreUsedByTargetedQueries()
    {
        var (container, store) = Create();
        Assert.IsTrue(await store.Commit(
        [
            Write("synthetic-member", "member", new { user_id = User, role = "owner" }, Trip),
            Write("synthetic-invite", "invite", new { id = "synthetic-invite" }, Trip),
            Write("synthetic-invite-blank", "invite", new { marker = "kept" }, Trip),
            Write("synthetic-expired", "oidc-continuation", new { user_id = User, provider = "synthetic-provider", expires_at = Earlier, generation = "g1" }),
            Write("synthetic-active", "oidc-continuation", new { user_id = User, provider = "synthetic-provider", expires_at = Later, generation = "g1", consumed_at = (string?)null }),
            Write("synthetic-consumed", "oidc-continuation", new { user_id = User, provider = "synthetic-provider", expires_at = Later, generation = "g1", consumed_at = Now }),
            Write("synthetic-command", "collaboration", new { id = "synthetic-command", actor_id = Actor, created_at = Now }, Trip),
            Write("synthetic-conflict", "conflict", new { command_id = "synthetic-command" }, Trip),
            Write("synthetic-reminder", "reminder", new { id = "synthetic-reminder", state = "pending", due_at = Earlier, claimed_at = Later }, Trip),
            Write("synthetic-tripit", "tripit-state", new { owner_id = Owner, generation = 3 }, Trip),
            Write("synthetic-draft", "tripit-draft", new { marker = "kept" }, Trip),
            Write("synthetic-note", "note", new { marker = "kept" })
        ], CancellationToken.None));

        Assert.AreEqual(User, container.Field("synthetic-member", "memberUserId"));
        Assert.AreEqual("synthetic-invite", container.Field("synthetic-invite", "inviteId"));
        Assert.IsNull(container.Field("synthetic-invite-blank", "inviteId"));
        Assert.AreEqual(Earlier, container.Field("synthetic-expired", "oidcExpiresAt"));
        Assert.IsNull(container.Field("synthetic-active", "oidcConsumedAt"));
        Assert.AreEqual(Now, container.Field("synthetic-consumed", "oidcConsumedAt"));
        Assert.AreEqual(Actor, container.Field("synthetic-command", "collaborationActor"));
        Assert.AreEqual("synthetic-command", container.Field("synthetic-conflict", "collaborationCommandId"));
        Assert.AreEqual("pending", container.Field("synthetic-reminder", "reminderState"));
        Assert.AreEqual(Owner, container.Field("synthetic-tripit", "tripitOwnerId"));
        Assert.AreEqual("00000000000000000003", container.Field("synthetic-tripit", "tripitGeneration"));
        Assert.IsNull(container.Field("synthetic-draft", "tripitOwnerId"));
        Assert.IsNull(container.Field("synthetic-note", "tripId"));
        Assert.AreEqual(CosmosStore.Partition, container.Field("synthetic-note", "partitionKey"));

        Assert.AreEqual("synthetic-member", Assert.ContainsSingle(await store.Memberships(User, CancellationToken.None)).Id);
        Assert.AreEqual("synthetic-invite", (await store.LegacyInvite(Trip, "synthetic-invite", CancellationToken.None))!.Id);
        Assert.AreEqual("synthetic-expired", Assert.ContainsSingle(await store.ExpiredOidcContinuations(User, "synthetic-provider", Now, 10, CancellationToken.None)).Id);
        Assert.IsTrue(await store.HasActiveOidcContinuation(User, "synthetic-provider", "g1", Now, CancellationToken.None));
        Assert.IsFalse(await store.HasActiveOidcContinuation(User, "synthetic-provider", "g1", Later, CancellationToken.None));
        Assert.AreEqual("synthetic-command", Assert.ContainsSingle(await store.Collaboration(CosmosCollaborationQuery.Commands, Trip, Actor, null, 10, CancellationToken.None)).Id);
        Assert.AreEqual("synthetic-conflict", Assert.ContainsSingle(await store.Collaboration(CosmosCollaborationQuery.Conflicts, Trip, null, ["synthetic-command"], 10, CancellationToken.None)).Id);
        Assert.AreEqual("synthetic-reminder", Assert.ContainsSingle(await store.Reminders(CosmosReminderQuery.Due, Now, Trip, 10, CancellationToken.None)).Id);
        Assert.AreEqual("synthetic-tripit", Assert.ContainsSingle(await store.TripItOlder("tripit-state", Trip, Owner, 4, 10, CancellationToken.None)).Id);
    }

    private static (MemoryContainer Container, CosmosStore Store) Create()
    {
        var container = new MemoryContainer();
        return (container, new CosmosStore(container, NullLogger<CosmosStore>.Instance));
    }

    private static CosmosException Status(HttpStatusCode status) => new("synthetic", status, 0, "synthetic", 1);

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static CosmosWrite Write(string id, string type, object data, string? tripId = null, string? etag = null)
    {
        using var document = JsonDocument.Parse(Json(data));
        return new CosmosWrite(new CosmosItem(id, type, tripId, document.RootElement.Clone(), etag));
    }

    private static CosmosWrite Delete(string id, string type, string? etag)
    {
        using var document = JsonDocument.Parse("""{"marker":"delete"}""");
        return new CosmosWrite(new CosmosItem(id, type, null, document.RootElement.Clone(), etag), true);
    }

    private sealed class MemoryContainer : Container
    {
        private readonly Dictionary<string, Dictionary<string, string>> items = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<Exception>> readFailures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<Exception>> replaceFailures = new(StringComparer.Ordinal);
        private readonly Queue<Exception> queryFailures = new();
        private int etagCounter;

        internal int ContainerReads { get; private set; }
        internal int Count => items.Count;
        internal Exception? HealthException { get; set; }
        internal int? ForcedPageSize { get; set; }
        internal int LeadingEmptyPages { get; set; }
        internal bool UnparsedQueries { get; set; }
        internal TimeSpan QueryDelay { get; set; }
        internal TaskCompletionSource? FirstQueryStarted { get; set; }
        internal HttpStatusCode? ForcedBatchStatus { get; set; }
        internal HttpStatusCode ForcedOperationStatus { get; set; } = HttpStatusCode.BadRequest;
        internal HashSet<string> ExtraLegacyMembers { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ExtraLegacyTripIt { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ExtraBackfill { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ExtraReminderBackfill { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Dictionary<string, string>> Items => items;

        internal void Seed(string id, string type, string data, string? tripId = null, string? etag = "seed-etag",
            params (string Name, string Value)[] indexed)
        {
            var item = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["id"] = id, ["type"] = type, ["data"] = data, ["partitionKey"] = CosmosStore.Partition
            };
            if (tripId is not null) item["tripId"] = tripId;
            if (etag is not null) item["_etag"] = etag;
            foreach (var field in indexed) item[field.Name] = field.Value;
            items[id] = item;
        }

        internal void Seed(string id, string type, string data, Dictionary<string, string> fields, string? tripId = null, string? etag = "seed-etag")
        {
            Seed(id, type, data, tripId, etag);
            foreach (var field in fields) items[id][field.Key] = field.Value;
        }

        internal void SeedRaw(string key, Dictionary<string, string> document) => items[key] = new Dictionary<string, string>(document, StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, string>? Read(string id) => items.TryGetValue(id, out var item) ? item : null;

        internal string? Field(string id, string name) =>
            items.TryGetValue(id, out var item) && item.TryGetValue(name, out var value) ? value : null;

        internal void FailRead(string id, Exception exception) => Enqueue(readFailures, id, exception);

        internal void FailReplace(string id, Exception exception) => Enqueue(replaceFailures, id, exception);

        internal void FailQuery(Exception exception) => queryFailures.Enqueue(exception);

        public override string Id => "synthetic-container";
        public override Database Database => throw new NotSupportedException();
        public override Conflicts Conflicts => throw new NotSupportedException();
        public override Microsoft.Azure.Cosmos.Scripts.Scripts Scripts => throw new NotSupportedException();

        public override Task<ContainerResponse> ReadContainerAsync(ContainerRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            ContainerReads++;
            if (HealthException is { } exception) throw exception;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ContainerResponse>(new ContainerRead());
        }

        public override Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            Require(partitionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (typeof(T) != typeof(Dictionary<string, string>)) throw new NotSupportedException();
            if (Dequeue(readFailures, id) is { } failure) throw failure;
            if (!items.TryGetValue(id, out var stored)) throw Status(HttpStatusCode.NotFound);
            var copy = Copy(stored);
            return Task.FromResult<ItemResponse<T>>((ItemResponse<T>)(object)new StoredItem(copy, copy.GetValueOrDefault("_etag") ?? ""));
        }

        public override Task<ItemResponse<T>> CreateItemAsync<T>(T item, PartitionKey? partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            Require(partitionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not Dictionary<string, string> document) throw new NotSupportedException();
            return Task.FromResult<ItemResponse<T>>((ItemResponse<T>)(object)CreateCore(document));
        }

        public override Task<ItemResponse<T>> UpsertItemAsync<T>(T item, PartitionKey? partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            Require(partitionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not Dictionary<string, string> document) throw new NotSupportedException();
            var id = document["id"];
            return Task.FromResult<ItemResponse<T>>((ItemResponse<T>)(object)(items.ContainsKey(id) ? ReplaceCore(id, document, null) : CreateCore(document)));
        }

        public override Task<ItemResponse<T>> ReplaceItemAsync<T>(T item, string id, PartitionKey? partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            Require(partitionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not Dictionary<string, string> document) throw new NotSupportedException();
            if (Dequeue(replaceFailures, id) is { } failure) throw failure;
            return Task.FromResult<ItemResponse<T>>((ItemResponse<T>)(object)ReplaceCore(id, document, requestOptions));
        }

        public override Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
        {
            Require(partitionKey);
            cancellationToken.ThrowIfCancellationRequested();
            if (!items.TryGetValue(id, out var stored)) throw Status(HttpStatusCode.NotFound);
            if (requestOptions?.IfMatchEtag is { } etag && stored.GetValueOrDefault("_etag") != etag)
                throw Status(HttpStatusCode.PreconditionFailed);
            items.Remove(id);
            return Task.FromResult<ItemResponse<T>>((ItemResponse<T>)(object)new StoredItem(Copy(stored), stored.GetValueOrDefault("_etag") ?? ""));
        }

        public override FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition, string continuationToken, QueryRequestOptions requestOptions) =>
            CreateIterator<T>(queryDefinition, continuationToken, requestOptions);

        public override TransactionalBatch CreateTransactionalBatch(PartitionKey partitionKey)
        {
            Require(partitionKey);
            return new MemoryBatch(this);
        }

        public override Task<ResponseMessage> ReadContainerStreamAsync(ContainerRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ContainerResponse> ReplaceContainerAsync(ContainerProperties containerProperties, ContainerRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> ReplaceContainerStreamAsync(ContainerProperties containerProperties, ContainerRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ContainerResponse> DeleteContainerAsync(ContainerRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> DeleteContainerStreamAsync(ContainerRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<int?> ReadThroughputAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ThroughputResponse> ReadThroughputAsync(RequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ThroughputResponse> ReplaceThroughputAsync(int throughput, RequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ThroughputResponse> ReplaceThroughputAsync(ThroughputProperties throughputProperties, RequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> CreateItemStreamAsync(Stream streamPayload, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> ReadItemStreamAsync(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> UpsertItemStreamAsync(Stream streamPayload, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> ReplaceItemStreamAsync(Stream streamPayload, string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> ReadManyItemsStreamAsync(IReadOnlyList<(string, PartitionKey)> items, ReadManyRequestOptions readManyRequestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<FeedResponse<T>> ReadManyItemsAsync<T>(IReadOnlyList<(string, PartitionKey)> items, ReadManyRequestOptions readManyRequestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ItemResponse<T>> PatchItemAsync<T>(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations, PatchItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> PatchItemStreamAsync(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations, PatchItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<ResponseMessage> DeleteItemStreamAsync(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override FeedIterator GetItemQueryStreamIterator(QueryDefinition queryDefinition, string continuationToken, QueryRequestOptions requestOptions) => throw new NotSupportedException();
        public override FeedIterator GetItemQueryStreamIterator(string queryText, string continuationToken, QueryRequestOptions requestOptions) => throw new NotSupportedException();
        public override FeedIterator<T> GetItemQueryIterator<T>(string queryText, string continuationToken, QueryRequestOptions requestOptions) => throw new NotSupportedException();
        public override FeedIterator GetItemQueryStreamIterator(FeedRange feedRange, QueryDefinition queryDefinition, string continuationToken, QueryRequestOptions requestOptions) => throw new NotSupportedException();
        public override FeedIterator<T> GetItemQueryIterator<T>(FeedRange feedRange, QueryDefinition queryDefinition, string continuationToken, QueryRequestOptions requestOptions) => throw new NotSupportedException();
        public override IOrderedQueryable<T> GetItemLinqQueryable<T>(bool allowSynchronousQueryExecution, string continuationToken, QueryRequestOptions requestOptions, CosmosLinqSerializerOptions linqSerializerOptions) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder<T>(string processorName, ChangesHandler<T> onChangesDelegate) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedEstimatorBuilder(string processorName, ChangesEstimationHandler estimationDelegate, TimeSpan? estimationPeriod) => throw new NotSupportedException();
        public override ChangeFeedEstimator GetChangeFeedEstimator(string processorName, Container leaseContainer) => throw new NotSupportedException();
        public override Task<IReadOnlyList<FeedRange>> GetFeedRangesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override FeedIterator GetChangeFeedStreamIterator(ChangeFeedStartFrom changeFeedStartFrom, ChangeFeedMode changeFeedMode, ChangeFeedRequestOptions changeFeedRequestOptions) => throw new NotSupportedException();
        public override FeedIterator<T> GetChangeFeedIterator<T>(ChangeFeedStartFrom changeFeedStartFrom, ChangeFeedMode changeFeedMode, ChangeFeedRequestOptions changeFeedRequestOptions) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder<T>(string processorName, ChangeFeedHandler<T> onChangesDelegate) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilderWithManualCheckpoint<T>(string processorName, ChangeFeedHandlerWithManualCheckpoint<T> onChangesDelegate) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder(string processorName, ChangeFeedStreamHandler onChangesDelegate) => throw new NotSupportedException();
        public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilderWithManualCheckpoint(string processorName, ChangeFeedStreamHandlerWithManualCheckpoint onChangesDelegate) => throw new NotSupportedException();

        private FeedIterator<T> CreateIterator<T>(QueryDefinition query, string? continuation, QueryRequestOptions? options)
        {
            if (queryFailures.Count > 0) return new ThrowingIterator<T>(queryFailures.Dequeue());
            var matches = UnparsedQueries ? [Synthetic()] : Match(query);
            if (continuation is not null)
            {
                var position = matches.FindIndex(item => item.GetValueOrDefault("id") == continuation);
                if (position >= 0) matches = matches.Skip(position + 1).ToList();
            }
            var pages = Page(matches, options, continuation is null && !UnparsedQueries);
            if (UnparsedQueries) pages.Add([]);
            if (typeof(T) != typeof(string) && typeof(T) != typeof(Dictionary<string, string>))
                throw new NotSupportedException(typeof(T).FullName);
            var slices = new List<(IReadOnlyList<T> Items, string? Token)>(pages.Count);
            for (var pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                var page = pages[pageIndex];
                var values = new List<T>(page.Count);
                foreach (var item in page)
                    values.Add(typeof(T) == typeof(string) ? (T)(object)item.GetValueOrDefault("id")! : (T)(object)item);
                var last = pageIndex == pages.Count - 1;
                slices.Add((values, last ? null : page.Count == 0 ? "empty-" + pageIndex.ToString(CultureInfo.InvariantCulture) : page[^1].GetValueOrDefault("id")));
            }
            return new DocumentIterator<T>(slices, this);
        }

        private List<List<Dictionary<string, string>>> Page(IReadOnlyList<Dictionary<string, string>> matches, QueryRequestOptions? options, bool includeEmptyPrefix)
        {
            var size = ForcedPageSize ?? options?.MaxItemCount ?? 100;
            if (size < 1) size = 100;
            var pages = new List<List<Dictionary<string, string>>>();
            if (includeEmptyPrefix)
                for (var index = 0; index < LeadingEmptyPages; index++) pages.Add([]);
            if (matches.Count == 0) pages.Add([]);
            else
            {
                for (var index = 0; index < matches.Count; index += size)
                    pages.Add(matches.Skip(index).Take(Math.Min(size, matches.Count - index)).ToList());
            }
            return pages;
        }

        private List<Dictionary<string, string>> Match(QueryDefinition query)
        {
            var text = query.QueryText;
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var parameter in query.GetQueryParameters()) parameters[parameter.Name] = parameter.Value;
            if (text.Contains("ARRAY_CONTAINS(@ids,c.id)", StringComparison.Ordinal))
                return Finish(EtagMatches(parameters, text), parameters, text);
            if (text.Contains("SELECT VALUE c.id", StringComparison.Ordinal))
                return Finish(items.Values.Where(item => item.GetValueOrDefault("id") == Text(parameters, "@id")), parameters, text);
            if (text.Contains("c.inviteId = @id", StringComparison.Ordinal))
                return Finish(OfType(parameters, "invite").Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") && item.GetValueOrDefault("inviteId") == Text(parameters, "@id")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.inviteId)", StringComparison.Ordinal))
                return Finish(OfType(parameters, "invite").Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") && !item.ContainsKey("inviteId")), parameters, text);
            if (text.Contains("c.tripitOwnerId = @owner", StringComparison.Ordinal))
                return Finish(OfType(parameters).Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") && item.GetValueOrDefault("tripitOwnerId") == Text(parameters, "@owner") &&
                    string.CompareOrdinal(item.GetValueOrDefault("tripitGeneration"), Text(parameters, "@generation")) < 0), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.tripitOwnerId)", StringComparison.Ordinal))
                return Finish(WithExtra(OfType(parameters).Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") && !item.ContainsKey("tripitOwnerId")), ExtraLegacyTripIt), parameters, text);
            if (text.Contains("AS validUser", StringComparison.Ordinal))
                return MembershipSnapshot(parameters);
            if (text.Contains("c.memberUserId = @user", StringComparison.Ordinal))
                return Finish(OfType(parameters, "member").Where(item => item.GetValueOrDefault("memberUserId") == Text(parameters, "@user")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.memberUserId)", StringComparison.Ordinal))
                return Finish(WithExtra(OfType(parameters, "member").Where(item => !item.ContainsKey("memberUserId")), ExtraLegacyMembers), parameters, text);
            if (text.Contains("c.oidcExpiresAt < @now", StringComparison.Ordinal))
                return Finish(Oidc(parameters).Where(item => string.CompareOrdinal(item.GetValueOrDefault("oidcExpiresAt"), Text(parameters, "@now")) < 0), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.oidcConsumedAt)", StringComparison.Ordinal))
                return Finish(Oidc(parameters).Where(item => item.GetValueOrDefault("oidcGeneration") == Text(parameters, "@generation") &&
                    string.CompareOrdinal(item.GetValueOrDefault("oidcExpiresAt"), Text(parameters, "@now")) > 0 && !item.ContainsKey("oidcConsumedAt")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.reminderId)", StringComparison.Ordinal))
                return Finish(WithExtra(items.Values.Where(NeedsReminderBackfill), ExtraReminderBackfill), parameters, text);
            if (text.Contains("c.reminderState = @state", StringComparison.Ordinal))
                return Finish(Reminders(parameters, text), parameters, text);
            if (text.Contains("@commands", StringComparison.Ordinal) && text.Contains("@conflicts", StringComparison.Ordinal))
                return Finish(WithExtra(items.Values.Where(NeedsCollaborationBackfill), ExtraBackfill), parameters, text);
            if (text.Contains("ARRAY_CONTAINS(@ids,c.collaborationCommandId)", StringComparison.Ordinal))
                return Finish(OfType(parameters, "conflict").Where(item => Strings(parameters, "@ids").Contains(item.GetValueOrDefault("collaborationCommandId") ?? "")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.collaborationCommandId) AND c.tripId = @trip", StringComparison.Ordinal))
                return Finish(OfType(parameters, "conflict").Where(item => !item.ContainsKey("collaborationCommandId") && item.GetValueOrDefault("tripId") == Text(parameters, "@trip")), parameters, text);
            if (text.Contains("c.tripId != @trip", StringComparison.Ordinal))
                return Finish(OfType(parameters, "conflict").Where(item => !item.ContainsKey("collaborationCommandId") && item.GetValueOrDefault("tripId") != Text(parameters, "@trip")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.collaborationCommandId)", StringComparison.Ordinal))
                return Finish(OfType(parameters, "conflict").Where(item => !item.ContainsKey("collaborationCommandId")), parameters, text);
            if (text.Contains("NOT IS_DEFINED(c.collaborationActor) OR c.collaborationActor = @actor", StringComparison.Ordinal))
                return Finish(LegacyActor(parameters), parameters, text);
            if (text.Contains("c.collaborationActor = @actor", StringComparison.Ordinal))
                return Finish(OfType(parameters, "collaboration").Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") && item.GetValueOrDefault("collaborationActor") == Text(parameters, "@actor")), parameters, text);
            if (text.Contains("c.type = @type", StringComparison.Ordinal))
            {
                var rows = OfType(parameters);
                if (text.Contains("c.tripId = @trip", StringComparison.Ordinal))
                    rows = rows.Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip"));
                return Finish(rows, parameters, text);
            }
            throw new InvalidOperationException("Unrecognized query: " + text);
        }

        private IEnumerable<Dictionary<string, string>> EtagMatches(IReadOnlyDictionary<string, object?> parameters, string text)
        {
            var ids = Strings(parameters, "@ids");
            var rows = items.Values.Where(item => ids.Contains(item.GetValueOrDefault("id") ?? ""));
            if (!text.Contains("c.type = @type", StringComparison.Ordinal)) return rows;
            var extra = items.Values.Where(item => item.GetValueOrDefault("type") == Text(parameters, "@type") && item.GetValueOrDefault("tripId") == Text(parameters, "@trip"));
            return rows.Concat(extra).GroupBy(item => item.GetValueOrDefault("id"), StringComparer.Ordinal).Select(group => group.First());
        }

        private IEnumerable<Dictionary<string, string>> LegacyActor(IReadOnlyDictionary<string, object?> parameters) =>
            OfType(parameters, "collaboration").Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip") &&
                (!item.ContainsKey("collaborationActor") || item["collaborationActor"] == Text(parameters, "@actor")) &&
                (!item.ContainsKey("collaborationActor") || !item.ContainsKey("collaborationCreatedAt") || !item.ContainsKey("collaborationId")));

        private IEnumerable<Dictionary<string, string>> Reminders(IReadOnlyDictionary<string, object?> parameters, string text)
        {
            var claimed = text.Contains("c.reminderClaimedAt <= @threshold", StringComparison.Ordinal);
            var field = claimed ? "reminderClaimedAt" : "reminderDueAt";
            var rows = OfType(parameters, "reminder").Where(item => item.GetValueOrDefault("reminderState") == Text(parameters, "@state") &&
                item.ContainsKey(field) && string.CompareOrdinal(item[field], Text(parameters, "@threshold")) <= 0);
            if (text.Contains("c.tripId = @trip", StringComparison.Ordinal))
                rows = rows.Where(item => item.GetValueOrDefault("tripId") == Text(parameters, "@trip"));
            return rows.OrderBy(item => item.GetValueOrDefault(field), StringComparer.Ordinal).ThenBy(item => item.GetValueOrDefault("reminderId"), StringComparer.Ordinal);
        }

        private IEnumerable<Dictionary<string, string>> Oidc(IReadOnlyDictionary<string, object?> parameters) =>
            OfType(parameters, "oidc-continuation").Where(item => item.GetValueOrDefault("oidcUserId") == Text(parameters, "@user") &&
                item.GetValueOrDefault("oidcProvider") == Text(parameters, "@provider"));

        private IEnumerable<Dictionary<string, string>> OfType(IReadOnlyDictionary<string, object?> parameters, string? type = null)
        {
            var expected = type ?? Text(parameters, "@type");
            return items.Values.Where(item => item.GetValueOrDefault("type") == expected);
        }

        private IEnumerable<Dictionary<string, string>> WithExtra(IEnumerable<Dictionary<string, string>> rows, HashSet<string> extra)
        {
            var list = rows.ToList();
            var seen = list.Select(item => item.GetValueOrDefault("id")).ToHashSet(StringComparer.Ordinal);
            foreach (var id in extra)
                if (seen.Add(id) && items.TryGetValue(id, out var item)) list.Add(item);
            return list;
        }

        private List<Dictionary<string, string>> MembershipSnapshot(IReadOnlyDictionary<string, object?> parameters)
        {
            var user = Text(parameters, "@user") ?? "";
            var rows = new List<Dictionary<string, string>>();
            foreach (var item in items.Values.Where(item => item.GetValueOrDefault("type") == "member"))
            {
                var indexed = item.ContainsKey("memberUserId");
                if (indexed && item.GetValueOrDefault("memberUserId") != user) continue;
                rows.Add(ProjectMembership(item, user, indexed));
            }
            foreach (var id in ExtraLegacyMembers)
            {
                if (!rows.Any(row => row.GetValueOrDefault("id") == id))
                    rows.Add(new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["id"] = id, ["source"] = "missing", ["validUser"] = "false", ["data"] = ""
                    });
            }
            return rows;
        }

        private static Dictionary<string, string> ProjectMembership(Dictionary<string, string> item, string user, bool indexed)
        {
            var data = item.GetValueOrDefault("data") ?? "";
            var userId = MemberUser(data);
            var selected = indexed || userId == user;
            var valid = indexed || !string.IsNullOrWhiteSpace(userId);
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["id"] = selected ? item.GetValueOrDefault("id") ?? "" : "",
                ["tripId"] = selected ? item.GetValueOrDefault("tripId") ?? "" : "",
                ["data"] = selected ? data : "",
                ["_etag"] = selected ? item.GetValueOrDefault("_etag") ?? "" : "",
                ["source"] = indexed ? "indexed" : "legacy",
                ["validUser"] = valid ? "true" : "false"
            };
        }

        private static string? MemberUser(string data)
        {
            try
            {
                using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(data) ? "{}" : data);
                return json.RootElement.TryGetProperty("user_id", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }
            catch (JsonException) { return null; }
        }

        private static List<Dictionary<string, string>> Finish(IEnumerable<Dictionary<string, string>> rows, IReadOnlyDictionary<string, object?> parameters, string text)
        {
            var limited = text.Contains("SELECT TOP", StringComparison.Ordinal) ? rows.Take(Int(parameters, "@limit")) : rows;
            return limited.Select(Copy).ToList();
        }

        private static bool NeedsReminderBackfill(Dictionary<string, string> item) =>
            item.GetValueOrDefault("type") == "reminder" && (!item.ContainsKey("reminderId") || !item.ContainsKey("reminderState") ||
                !item.ContainsKey("reminderDueAt") || (item.GetValueOrDefault("reminderState") == "submitting" && !item.ContainsKey("reminderClaimedAt")));

        private static bool NeedsCollaborationBackfill(Dictionary<string, string> item) =>
            item.GetValueOrDefault("type") == "collaboration" && (!item.ContainsKey("collaborationActor") || !item.ContainsKey("collaborationCreatedAt") || !item.ContainsKey("collaborationId")) ||
            item.GetValueOrDefault("type") == "conflict" && !item.ContainsKey("collaborationCommandId");

        private StoredItem CreateCore(Dictionary<string, string> document)
        {
            var id = document["id"];
            if (items.ContainsKey(id)) throw Status(HttpStatusCode.Conflict);
            var saved = Copy(document);
            saved["_etag"] = NextEtag();
            items[id] = saved;
            return new StoredItem(Copy(saved), saved["_etag"]);
        }

        private StoredItem ReplaceCore(string id, Dictionary<string, string> document, ItemRequestOptions? options)
        {
            if (!items.TryGetValue(id, out var stored)) throw Status(HttpStatusCode.NotFound);
            if (options?.IfMatchEtag is { } etag && stored.GetValueOrDefault("_etag") != etag)
                throw Status(HttpStatusCode.PreconditionFailed);
            var saved = Copy(document);
            saved["id"] = id;
            saved["_etag"] = NextEtag();
            items[id] = saved;
            return new StoredItem(Copy(saved), saved["_etag"]);
        }

        private string NextEtag() => "saved-" + (++etagCounter).ToString(CultureInfo.InvariantCulture);

        private static Dictionary<string, string> Copy(Dictionary<string, string> item) => new(item, StringComparer.Ordinal);

        private static Dictionary<string, string> Synthetic() => new(StringComparer.Ordinal)
        {
            ["id"] = "synthetic-unparsed", ["type"] = "synthetic", ["data"] = """{"marker":"unparsed"}""", ["_etag"] = "etag-unparsed"
        };

        private static void Require(PartitionKey? partitionKey)
        {
            if (partitionKey is null || partitionKey.Value != new PartitionKey(CosmosStore.Partition))
                throw new InvalidOperationException("Unexpected partition.");
        }

        private static void Enqueue(Dictionary<string, Queue<Exception>> queues, string id, Exception exception)
        {
            if (!queues.TryGetValue(id, out var queue)) queues[id] = queue = new Queue<Exception>();
            queue.Enqueue(exception);
        }

        private static Exception? Dequeue(Dictionary<string, Queue<Exception>> queues, string id) =>
            queues.TryGetValue(id, out var queue) && queue.Count > 0 ? queue.Dequeue() : null;

        private static string? Text(IReadOnlyDictionary<string, object?> parameters, string name) =>
            parameters.TryGetValue(name, out var value) ? value as string : null;

        private static int Int(IReadOnlyDictionary<string, object?> parameters, string name) => parameters[name] switch
        {
            int value => value,
            long value => (int)value,
            _ => throw new InvalidOperationException("Missing " + name)
        };

        private static HashSet<string> Strings(IReadOnlyDictionary<string, object?> parameters, string name)
        {
            if (parameters[name] is string[] values) return values.ToHashSet(StringComparer.Ordinal);
            if (parameters[name] is IEnumerable<string> generic) return generic.ToHashSet(StringComparer.Ordinal);
            return new HashSet<string>(StringComparer.Ordinal);
        }

        private static CosmosException Status(HttpStatusCode status) => new("synthetic", status, 0, "synthetic", 1);

        private sealed class MemoryBatch(MemoryContainer container) : TransactionalBatch
        {
            private readonly List<Operation> operations = [];

            public override TransactionalBatch CreateItem<T>(T item, TransactionalBatchItemRequestOptions requestOptions)
            {
                if (item is not Dictionary<string, string> document) throw new NotSupportedException();
                operations.Add(new Operation(Kind.Create, document["id"], document, requestOptions?.IfMatchEtag));
                return this;
            }

            public override TransactionalBatch ReplaceItem<T>(string id, T item, TransactionalBatchItemRequestOptions requestOptions)
            {
                if (item is not Dictionary<string, string> document) throw new NotSupportedException();
                operations.Add(new Operation(Kind.Replace, id, document, requestOptions?.IfMatchEtag));
                return this;
            }

            public override TransactionalBatch DeleteItem(string id, TransactionalBatchItemRequestOptions requestOptions)
            {
                operations.Add(new Operation(Kind.Delete, id, null, requestOptions?.IfMatchEtag));
                return this;
            }

            public override Task<TransactionalBatchResponse> ExecuteAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (container.ForcedBatchStatus is { } forced)
                {
                    container.ForcedBatchStatus = null;
                    return Task.FromResult<TransactionalBatchResponse>(new BatchRead(forced, container.ForcedOperationStatus));
                }
                foreach (var operation in operations)
                {
                    var status = Validate(operation);
                    if (status != HttpStatusCode.OK)
                        return Task.FromResult<TransactionalBatchResponse>(new BatchRead(status, status));
                }
                foreach (var operation in operations) Apply(operation);
                return Task.FromResult<TransactionalBatchResponse>(new BatchRead(HttpStatusCode.OK, HttpStatusCode.OK));
            }

            public override Task<TransactionalBatchResponse> ExecuteAsync(TransactionalBatchRequestOptions requestOptions, CancellationToken cancellationToken) =>
                ExecuteAsync(cancellationToken);

            public override TransactionalBatch CreateItemStream(Stream streamPayload, TransactionalBatchItemRequestOptions requestOptions) => throw new NotSupportedException();
            public override TransactionalBatch ReadItem(string id, TransactionalBatchItemRequestOptions requestOptions) => throw new NotSupportedException();
            public override TransactionalBatch UpsertItem<T>(T item, TransactionalBatchItemRequestOptions requestOptions) => throw new NotSupportedException();
            public override TransactionalBatch UpsertItemStream(Stream streamPayload, TransactionalBatchItemRequestOptions requestOptions) => throw new NotSupportedException();
            public override TransactionalBatch ReplaceItemStream(string id, Stream streamPayload, TransactionalBatchItemRequestOptions requestOptions) => throw new NotSupportedException();
            public override TransactionalBatch PatchItem(string id, IReadOnlyList<PatchOperation> patchOperations, TransactionalBatchPatchItemRequestOptions requestOptions) => throw new NotSupportedException();

            private HttpStatusCode Validate(Operation operation)
            {
                if (operation.Kind == Kind.Create)
                    return container.items.ContainsKey(operation.Id) ? HttpStatusCode.Conflict : HttpStatusCode.OK;
                if (!container.items.TryGetValue(operation.Id, out var stored)) return HttpStatusCode.NotFound;
                if (operation.Etag is not null && stored.GetValueOrDefault("_etag") != operation.Etag) return HttpStatusCode.PreconditionFailed;
                return HttpStatusCode.OK;
            }

            private void Apply(Operation operation)
            {
                if (operation.Kind == Kind.Create) container.CreateCore(operation.Document!);
                else if (operation.Kind == Kind.Replace)
                {
                    var options = new ItemRequestOptions { IfMatchEtag = operation.Etag };
                    container.ReplaceCore(operation.Id, operation.Document!, options);
                }
                else
                {
                    if (operation.Etag is not null && container.items[operation.Id].GetValueOrDefault("_etag") != operation.Etag)
                        throw Status(HttpStatusCode.PreconditionFailed);
                    container.items.Remove(operation.Id);
                }
            }

            private enum Kind { Create, Replace, Delete }

            private sealed record Operation(Kind Kind, string Id, Dictionary<string, string>? Document, string? Etag);
        }

        private sealed class DocumentIterator<T>(IReadOnlyList<(IReadOnlyList<T> Items, string? Token)> pages, MemoryContainer owner) : FeedIterator<T>
        {
            private int index;

            public override bool HasMoreResults => index < pages.Count;

            public override async Task<FeedResponse<T>> ReadNextAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner.FirstQueryStarted?.TrySetResult();
                if (owner.QueryDelay > TimeSpan.Zero)
                {
                    var delay = owner.QueryDelay;
                    owner.QueryDelay = TimeSpan.Zero;
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                var page = pages[index++];
                return new DocumentPage<T>(page.Items, page.Token);
            }
        }

        private sealed class ThrowingIterator<T>(Exception exception) : FeedIterator<T>
        {
            public override bool HasMoreResults => true;

            public override Task<FeedResponse<T>> ReadNextAsync(CancellationToken cancellationToken) =>
                Task.FromException<FeedResponse<T>>(exception);
        }

        private sealed class DocumentPage<T>(IReadOnlyList<T> items, string? continuation) : FeedResponse<T>
        {
            public override string ContinuationToken => continuation!;
            public override int Count => items.Count;
            public override string IndexMetrics => "synthetic";
            public override IEnumerator<T> GetEnumerator() => items.GetEnumerator();
            public override IEnumerable<T> Resource => items;
            public override Headers Headers { get; } = new();
            public override HttpStatusCode StatusCode => HttpStatusCode.OK;
            public override CosmosDiagnostics Diagnostics => throw new NotSupportedException();
        }

        private sealed class StoredItem(Dictionary<string, string> resource, string etag) : ItemResponse<Dictionary<string, string>>
        {
            public override Dictionary<string, string> Resource { get; } = resource;
            public override string ETag { get; } = etag;
            public override HttpStatusCode StatusCode => HttpStatusCode.OK;
        }

        private sealed class ContainerRead : ContainerResponse
        {
            public override HttpStatusCode StatusCode => HttpStatusCode.OK;
        }

        private sealed class BatchRead(HttpStatusCode status, HttpStatusCode operationStatus) : TransactionalBatchResponse
        {
            public override HttpStatusCode StatusCode => status;
            public override bool IsSuccessStatusCode => (int)status is >= 200 and <= 299;
            public override TransactionalBatchOperationResult<T> GetOperationResultAtIndex<T>(int index) => new BatchOperation<T>(operationStatus);
            protected override void Dispose(bool disposing) { }
        }

        private sealed class BatchOperation<T>(HttpStatusCode status) : TransactionalBatchOperationResult<T>
        {
            public override HttpStatusCode StatusCode => status;
        }
    }
}
