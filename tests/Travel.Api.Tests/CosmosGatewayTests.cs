using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosGatewayTests
{
    [TestMethod]
    public async Task TripIt_state_and_private_drafts_are_separate_and_owner_scoped()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        const string trip = "11111111-1111-4111-8111-111111111111";
        const string owner = "22222222-2222-4222-8222-222222222222";
        const string now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("tripit-recovery"), now, "2027-01-01T00:00:00Z");
        var state = "synthetic-state";
        await gateway.Query(TripItStatement("SaveState"), [state, trip, owner, "access", "encrypted-token", "encrypted-secret", now, now, 0, null, null, trip, owner, trip, owner, 0], default);
        Assert.AreEqual("encrypted-token", (await gateway.Query(TripItStatement("State"), [state], default)).First!.Value.Text("token"));
        await gateway.Query(TripItStatement("SaveDraft"), ["draft", trip, owner, "100", """{"source":{"type":"TripItApi"}}""", now, now, 0, trip, owner, trip, owner, 0, state, "encrypted-token"], default);
        Assert.AreEqual(1, (await gateway.Query(TripItStatement("Draft"), [trip, owner, "100"], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("Draft"), [trip, "other-owner", "100"], default)).Rows.Count);
        await gateway.Query(TripItStatement("SaveState"), ["pending", trip, owner, "request", "encrypted-token", "encrypted-secret", now, now, 0, null, null, trip, owner, trip, owner, 0], default);
        await gateway.Query(TripItStatement("DeleteRequests"), [trip, owner, 1, now], default);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("State"), ["pending"], default)).Rows.Count);
        await gateway.Query(TripItStatement("DeleteState"), [state], default);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("State"), [state], default)).Rows.Count);
        await gateway.Query(TripItStatement("DeleteDraft"), [trip, owner, "100", 0, trip, owner, trip, owner, 0], default);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("Draft"), [trip, owner, "100"], default)).Rows.Count);
    }

    private static string TripItStatement(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private static async Task SaveDraftCredential(CosmosGateway gateway, string trip, string owner, string now, long generation) =>
        Assert.AreEqual(1, (await gateway.Query(TripItStatement("SaveState"), ["draft-access", trip, owner, "access", "token", "secret", now, now,
            generation, null, null, trip, owner, trip, owner, generation], default)).Rows.Count);

    [TestMethod]
    public async Task TripIt_draft_save_is_fenced_against_credential_replacement_before_commit()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("tripit-recovery"), now, future);
        await SaveDraftCredential(gateway, trip, owner, now, 0);
        store.BeforeCommit = async writes =>
        {
            Assert.IsTrue(writes.Any(write => write.Item.Type == "tripit-draft"));
            store.BeforeCommit = null;
            Assert.AreEqual(1, (await new CosmosGateway(store).Query(TripItStatement("SaveState"), ["draft-access", trip, owner, "access", "replaced", "secret", now, now,
                0, null, null, trip, owner, trip, owner, 0], default)).Rows.Count);
        };
        var saved = await gateway.Query(TripItStatement("SaveDraft"), ["draft", trip, owner, "100", "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default);
        Assert.AreEqual(0, saved.Rows.Count);
        Assert.AreEqual(1, store.RejectedCommits);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "tripit-draft"));
    }

    [TestMethod]
    public async Task TripIt_cleanup_uses_bounded_index_queries_instead_of_trip_wide_lists()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("tripit-recovery"), now, future);
        await SaveDraftCredential(gateway, trip, owner, now, 0);
        for (var index = 0; index < 60; index++)
            await gateway.Query(TripItStatement("SaveDraft"), ["draft-" + index, trip, owner, index.ToString(), "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default);
        var initialLists = store.TripItListReads;
        var rows = await gateway.Query(TripItStatement("DeleteOwnerDrafts"), [trip, owner, 1], default);
        Assert.AreEqual(25, rows.Rows.Count);
        Assert.AreEqual(initialLists, store.TripItListReads);
        Assert.AreEqual(1, store.TripItIndexReads);
    }

    [TestMethod]
    public async Task TripIt_revoke_keeps_cleanup_marker_for_large_draft_inventory()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("tripit-recovery"), now, future);
        await SaveDraftCredential(gateway, trip, owner, now, 0);
        for (var index = 0; index < 130; index++)
            await gateway.Query(TripItStatement("SaveDraft"), ["draft-" + index, trip, owner, index.ToString(), "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default);
        await gateway.Query(TripItStatement("Revoke"), ["generation", "access", trip, owner, now, trip, owner], default);
        Assert.AreEqual(1, (await gateway.Query(TripItStatement("PendingCleanup"), [], default)).Rows.Count);
        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("PendingCleanup"), [], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "tripit-draft" && item.TripId == trip));
    }

    [TestMethod]
    public async Task TripIt_callback_and_revocation_are_atomic_and_pending_cleanup_is_bounded()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        var session = TokenService.NewId();
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("tripit-recovery"), now, future);
        for (var index = 0; index < 120; index++)
            await gateway.Query(TripItStatement("SaveState"), ["pending-" + index, trip, owner, "request", "encrypted-token", "encrypted-secret", future, now, 0, null, session, trip, owner, trip, owner, 0], default);
        var cleanup = await gateway.Query(TripItStatement("DeleteRequests"), [trip, owner, 1, now], default);
        Assert.AreEqual(25, cleanup.Rows.Count);
        var revoke = await gateway.Query(TripItStatement("Revoke"), ["generation", "access", trip, owner, now, trip, owner], default);
        Assert.AreEqual(1, revoke.Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("Complete"), ["pending-0", "access", trip, owner, 0, "token", "secret", future, now, "synthetic-fingerprint",
            "pending-0", trip, owner, 0, now, trip, owner, trip, owner, 0, "pending-0", owner, now, "synthetic-fingerprint"], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("State"), ["access"], default)).Rows.Count);
        await gateway.Query(TripItStatement("SaveState"), ["fresh", trip, owner, "request", "token", "secret", future, now, 1, "binding", session, trip, owner, trip, owner, 1], default);
        Assert.AreEqual(1, (await gateway.Query(TripItStatement("Complete"), ["fresh", "access", trip, owner, 1, "token", "secret", future, now, "synthetic-fingerprint",
            "fresh", trip, owner, 1, now, trip, owner, trip, owner, 1, "fresh", owner, now, "synthetic-fingerprint"], default)).Rows.Count);
        Assert.AreEqual("access", (await gateway.Query(TripItStatement("State"), ["access"], default)).First!.Value.Text("kind"));
    }

    [TestMethod]
    public async Task TripIt_ownership_loss_bounds_cosmos_cleanup_and_invalidates_inflight_drafts()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var next = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("tripit-recovery"), now, future);
        var invitation = TokenService.Hash("next-owner");
        await Invite(gateway, TokenService.NewId(), trip, owner, null, "owner", invitation, now, future);
        await gateway.Query(Sql.Redeem, [TokenService.NewId(), next, TokenService.Hash("next-session"), TokenService.NewId(), TokenService.Hash("next-csrf"),
            "Synthetic next", now, future, invitation, now, null], default);
        await SaveDraftCredential(gateway, trip, owner, now, 0);
        for (var index = 0; index < 80; index++)
        {
            await gateway.Query(TripItStatement("SaveState"), ["request-" + index, trip, owner, "request", "token", "secret", future, now, 0, null, null, trip, owner, trip, owner, 0], default);
            await gateway.Query(TripItStatement("SaveDraft"), ["draft-" + index, trip, owner, index.ToString(), "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default);
        }
        await gateway.Query(TripItStatement("SaveState"), ["access", trip, owner, "access", "token", "secret", future, now, 0, null, null, trip, owner, trip, owner, 0], default);
        var oldOwner = store.Snapshot().Single(item => item.Type == "member" && item.Data.Text("user_id") == owner);
        var staleCaller = new CosmosGateway(store);
        var demoted = await gateway.Query(Sql.ChangeMember, [TokenService.NewId(), next, trip, owner, "viewer", now, trip, next, trip, owner, "viewer", trip, owner, trip], default);
        Assert.AreEqual(1, demoted.Rows.Count);
        Assert.AreEqual(1L, (await gateway.Query(TripItStatement("Generation"), [trip, owner], default)).First!.Value.Number("generation"));
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("State"), ["access"], default)).Rows.Count);
        Assert.IsTrue(store.BatchSizes.All(size => size <= 100));
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("Revoke"), ["generation", "access", trip, owner, now, trip, owner], default)).Rows.Count);
        var generation = store.Snapshot().Single(item => item.Type == "tripit-generation");
        var oldGeneration = generation with { Data = JsonSerializer.SerializeToElement(new { generation = 0 }) };
        store.StalePointReads = new Dictionary<string, CosmosItem> { [oldOwner.Id] = oldOwner, [generation.Id] = oldGeneration };
        Assert.AreEqual(0, (await staleCaller.Query(TripItStatement("SaveDraft"), ["stale", trip, owner, "stale", "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default)).Rows.Count);
        store.StalePointReads = null;
        var restored = await gateway.Query(Sql.ChangeMember, [TokenService.NewId(), next, trip, owner, "owner", now, trip, next, trip, owner, "owner", trip, owner, trip], default);
        Assert.AreEqual(1, restored.Rows.Count);
        var retainedDraft = store.Snapshot().First(item => item.Type == "tripit-draft");
        store.StalePointReads = new Dictionary<string, CosmosItem> { [generation.Id] = oldGeneration };
        Assert.AreEqual(0, (await staleCaller.Query(TripItStatement("SaveDraft"), ["stale", trip, owner, "stale", "{}", now, now, 0, trip, owner, trip, owner, 0, "draft-access", "token"], default)).Rows.Count);
        Assert.AreEqual(0, (await staleCaller.Query(TripItStatement("DeleteDraft"), [trip, owner, retainedDraft.Data.Text("provider_trip_id"), 0, trip, owner, trip, owner, 0], default)).Rows.Count);
        Assert.IsTrue(store.Snapshot().Any(item => item.Id == retainedDraft.Id));
        store.StalePointReads = null;
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("Draft"), [trip, owner, "stale"], default)).Rows.Count);
        await SaveDraftCredential(gateway, trip, owner, now, 1);
        await gateway.Query(TripItStatement("SaveDraft"), ["fresh", trip, owner, "fresh", "{}", now, now, 1, trip, owner, trip, owner, 1, "draft-access", "token"], default);
        await gateway.Query(TripItStatement("DeleteState"), ["draft-access"], default);
        Assert.AreEqual(1, (await gateway.Query(TripItStatement("PendingCleanup"), [], default)).Rows.Count);
        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);
        Assert.AreEqual(0, (await gateway.Query(TripItStatement("PendingCleanup"), [], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "tripit-state" && item.Data.Text("owner_id") == owner));
        Assert.AreEqual("fresh", store.Snapshot().Single(item => item.Type == "tripit-draft" && item.Data.Text("owner_id") == owner).Data.Text("provider_trip_id"));
        Assert.IsTrue(store.BatchSizes.All(size => size <= 100));
    }

    [TestMethod]
    public async Task Membership_lookup_is_user_indexed_and_sees_writes_from_another_client()
    {
        var backing = new ConcurrentDictionary<string, CosmosItem>();
        var writer = new FakeCosmosStore(backing);
        var reader = new FakeCosmosStore(backing);
        var gateway = new CosmosGateway(writer);
        var otherClient = new CosmosGateway(reader);
        var owner = TokenService.NewId();
        var user = TokenService.NewId();
        var trip = TokenService.NewId();
        var extra = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        await Invite(gateway, TokenService.NewId(), trip, owner, null, "viewer", TokenService.Hash("invite"), now, expiry);
        await gateway.Query(Sql.Redeem, [TokenService.NewId(), user, TokenService.Hash("session"), TokenService.NewId(),
            TokenService.Hash("csrf"), "Synthetic", now, expiry, TokenService.Hash("invite"), now, null], default);
        var before = (await otherClient.Query(Sql.Memberships, [user], default)).Rows;
        Assert.AreEqual(trip, before.Single().Text("id"));
        Assert.IsTrue(await writer.Commit([new(new("member-extra", "member", extra, JsonSerializer.SerializeToElement(
            new { trip_id = extra, user_id = user, role = "viewer" })))], default));
        var after = (await otherClient.Query(Sql.Memberships, [user], default)).Rows;
        CollectionAssert.AreEquivalent(new[] { trip, extra }, after.Select(row => row.Text("id")).ToArray());
        Assert.AreEqual(2, reader.MembershipReads);
        Assert.AreEqual(0, reader.MembershipListReads);
        Assert.AreEqual(0, writer.MembershipReads);
        reader.FailMemberships = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => otherClient.Query(Sql.Memberships, [user], default));
        reader.FailMemberships = false;
        reader.FailMembershipArgument = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => otherClient.Query(Sql.Memberships, [user], default));
    }

    [TestMethod]
    public void Membership_index_encodes_and_backfills_only_user_ids()
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var queryMethod = typeof(CosmosStore).GetMethod("MembershipSnapshotQuery", flags)!;
        var backfill = typeof(CosmosStore).GetMethod("BackfillMembershipIndex", flags)!;
        var query = (QueryDefinition)queryMethod.Invoke(null, ["synthetic-user"])!;
        StringAssert.Contains(query.QueryText, "c.memberUserId = @user OR NOT IS_DEFINED(c.memberUserId)");
        StringAssert.Contains(query.QueryText, "STRINGTOOBJECT(c.data).user_id = @user) ? c.data : @blank");
        StringAssert.Contains(query.QueryText, "IS_STRING(STRINGTOOBJECT(c.data).user_id)");
        Assert.IsFalse(query.QueryText.Contains("SELECT *", StringComparison.Ordinal));
        Assert.AreEqual("member", query.GetQueryParameters().Single(item => item.Name == "@type").Value);
        Assert.AreEqual("synthetic-user", query.GetQueryParameters().Single(item => item.Name == "@user").Value);
        var readOptions = CosmosStore.MembershipReadOptions();
        Assert.AreEqual(ConsistencyLevel.Strong, readOptions.ConsistencyLevel);
        Assert.AreEqual(new PartitionKey(CosmosStore.Partition), readOptions.PartitionKey);
        Assert.AreEqual(CosmosStore.MembershipSnapshotPageSize, readOptions.MaxItemCount);
        var options = (CosmosClientOptions)typeof(CosmosRegistration).GetMethod("CreateClientOptions", flags)!.Invoke(null, null)!;
        Assert.AreEqual(ConsistencyLevel.Session, options.ConsistencyLevel);
        var encode = typeof(CosmosStore).GetMethod("Encode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var data = JsonSerializer.SerializeToElement(new { trip_id = "trip", user_id = "synthetic-user", role = "viewer" });
        var encoded = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("id", "member", "trip", data)])!;
        Assert.AreEqual("synthetic-user", encoded["memberUserId"]);
        Assert.IsFalse(encoded.ContainsKey("title"));
        var legacy = new Dictionary<string, string> { ["type"] = "member", ["data"] = data.GetRawText() };
        Assert.IsTrue((bool)backfill.Invoke(null, [legacy])!);
        Assert.IsFalse((bool)backfill.Invoke(null, [legacy])!);
        Assert.AreEqual("synthetic-user", legacy["memberUserId"]);
        CosmosStore.RequireMembershipIndex(encoded);
        encoded.Remove("memberUserId");
        Assert.ThrowsExactly<DataUnavailableException>(() => CosmosStore.RequireMembershipIndex(encoded));
        legacy["data"] = "{}";
        Assert.ThrowsExactly<DataUnavailableException>(() => { try { backfill.Invoke(null, [legacy]); } catch (System.Reflection.TargetInvocationException error) when (error.InnerException is DataUnavailableException) { throw error.InnerException; } });
    }

    [TestMethod]
    public async Task Another_reader_sees_a_completed_membership_write_or_fails_closed_without_strong()
    {
        var account = new DeterministicMembershipAccount();
        var writer = new CosmosStore(account.Read);
        var reader = new CosmosStore(account.Read);
        var otherGateway = new CosmosGateway(new SnapshotAccountStore(account, reader));
        Assert.AreNotSame(writer, reader);
        var user = TokenService.NewId();
        var other = TokenService.NewId();
        Assert.IsEmpty(await reader.Memberships(user, CancellationToken.None));

        account.Complete(MemberItem("dedicated", user));
        Assert.AreEqual("dedicated", (await writer.Memberships(user, CancellationToken.None)).Single().TripId);
        var visible = await otherGateway.Query(Sql.Memberships, [user], CancellationToken.None);
        Assert.AreEqual("dedicated", visible.Rows.Single().Text("id"));
        Assert.AreEqual("viewer", visible.Rows.Single().Text("role"));

        account.Complete(MemberItem("extra", user));
        account.StripIndex("member-dedicated");
        account.CompleteLegacy(MemberItem("hidden", other, "synthetic-private"));
        var scope = await reader.Memberships(user, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "dedicated", "extra" }, scope.Select(item => item.TripId).ToArray());
        Assert.AreEqual(1, account.Queries - account.QueriesBeforeLast);
        var serialized = JsonSerializer.Serialize(scope);
        Assert.IsFalse(serialized.Contains("synthetic-private", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains(other, StringComparison.Ordinal));
        var gatewayScope = await otherGateway.Query(Sql.Memberships, [user], CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "dedicated", "extra" }, gatewayScope.Rows.Select(row => row.Text("id")).ToArray());

        account.StrongAvailable = false;
        var queries = account.Queries;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => reader.Memberships(user, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => otherGateway.Query(Sql.Memberships, [user], CancellationToken.None));
        Assert.IsTrue(account.Queries > queries);
        Assert.IsFalse(account.ReturnedRowsAfterReject);
    }

    private static CosmosItem MemberItem(string trip, string user, string? sentinel = null) =>
        new("member-" + trip, "member", trip, JsonSerializer.SerializeToElement(new { trip_id = trip, user_id = user, role = "viewer", sentinel }));

    private sealed class DeterministicMembershipAccount
    {
        private readonly ConcurrentDictionary<string, Dictionary<string, string>> documents = new();
        public bool StrongAvailable { get; set; } = true;
        public int Queries { get; private set; }
        public int QueriesBeforeLast { get; private set; }
        public bool ReturnedRowsAfterReject { get; private set; }

        public void Complete(CosmosItem item)
        {
            var encoded = CosmosStore.EncodeDocument(item);
            encoded["_etag"] = "committed";
            documents[encoded["id"]] = encoded;
        }

        public void CompleteLegacy(CosmosItem item)
        {
            Complete(item);
            StripIndex("member-" + item.TripId);
        }

        public void StripIndex(string id)
        {
            var current = new Dictionary<string, string>(documents[id]);
            current.Remove("memberUserId");
            documents[id] = current;
        }

        public Task<CosmosStore.MembershipPage> Read(QueryDefinition query, QueryRequestOptions options, CancellationToken token)
        {
            QueriesBeforeLast = Queries;
            Queries++;
            Assert.AreEqual(CancellationToken.None, token);
            if (options.ConsistencyLevel != ConsistencyLevel.Strong || !StrongAvailable)
            {
                ReturnedRowsAfterReject = false;
                throw new ArgumentException("Consistency level is not supported.");
            }
            var expected = CosmosStore.MembershipSnapshotQuery("synthetic-user").QueryText;
            if (query.QueryText != expected) throw new InvalidOperationException("The production membership query changed.");
            var parameters = query.GetQueryParameters().ToDictionary(item => item.Name, item => item.Value);
            var user = (string)parameters["@user"];
            var rows = new List<Dictionary<string, string>>();
            foreach (var document in documents.Values)
            {
                if (document.GetValueOrDefault("type") != (string)parameters["@type"]) continue;
                var indexed = document.ContainsKey("memberUserId");
                if (indexed && document["memberUserId"] != user) continue;
                string? payloadUser = null;
                var payloadValid = false;
                using (var data = JsonDocument.Parse(document["data"]))
                {
                    if (data.RootElement.TryGetProperty("user_id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        payloadUser = id.GetString();
                        payloadValid = !string.IsNullOrWhiteSpace(payloadUser);
                    }
                }
                var own = indexed || payloadUser == user;
                var blank = (string)parameters["@blank"];
                rows.Add(new Dictionary<string, string>
                {
                    ["id"] = own ? document["id"] : blank,
                    ["tripId"] = own ? document.GetValueOrDefault("tripId") ?? blank : blank,
                    ["data"] = own ? document["data"] : blank,
                    ["_etag"] = own ? document.GetValueOrDefault("_etag") ?? blank : blank,
                    ["source"] = indexed ? (string)parameters["@indexed"] : (string)parameters["@legacy"],
                    ["validUser"] = indexed || payloadValid ? (string)parameters["@valid"] : (string)parameters["@invalid"]
                });
            }
            var limit = options.MaxItemCount ?? rows.Count;
            return Task.FromResult(new CosmosStore.MembershipPage(rows.Take(limit).ToArray(), rows.Count > limit));
        }
    }

    private sealed class SnapshotAccountStore(DeterministicMembershipAccount account, CosmosStore reader) : ICosmosStore
    {
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> Exists(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => reader.Memberships(user, token);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            foreach (var write in writes) account.Complete(write.Item);
            return Task.FromResult(true);
        }
    }

    [TestMethod]
    public void Suggestion_version_query_projects_only_etags_for_fixed_ids_and_trip_scoped_calendar_pages()
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var method = typeof(CosmosStore).GetMethod("EtagQuery", flags)!;
        var query = (QueryDefinition)method.Invoke(null, [new[] { "trip", "calendar" }, "synthetic-trip"])!;
        StringAssert.Contains(query.QueryText, "SELECT c.id,c._etag");
        StringAssert.Contains(query.QueryText, "ARRAY_CONTAINS(@ids,c.id) OR (c.type = @type AND c.tripId = @trip)");
        Assert.IsFalse(query.QueryText.Contains("c.data", StringComparison.Ordinal));
        var parameters = query.GetQueryParameters().ToDictionary(item => item.Name, item => item.Value);
        CollectionAssert.AreEqual(new[] { "trip", "calendar" }, (string[])parameters["@ids"]);
        Assert.AreEqual("import-calendar-page", parameters["@type"]);
        Assert.AreEqual("synthetic-trip", parameters["@trip"]);
        var fixedOnly = (QueryDefinition)method.Invoke(null, [new[] { "trip" }, null])!;
        Assert.IsFalse(fixedOnly.QueryText.Contains("c.type", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Legacy_memberships_remain_visible_in_one_snapshot_and_excess_fails_closed()
    {
        Dictionary<string, string> Row(string id, string user, string source, bool valid = true, bool blank = false) => new()
        {
            ["id"] = blank ? "" : id, ["tripId"] = blank ? "" : id, ["source"] = source, ["validUser"] = valid ? "true" : "false",
            ["data"] = blank ? "" : JsonSerializer.Serialize(new { trip_id = id, user_id = user, role = "viewer" }), ["_etag"] = blank ? "" : "etag"
        };
        var indexed = Row("one", "synthetic", "indexed");
        var stripped = Row("one", "synthetic", "legacy");
        var later = Row("two", "synthetic", "legacy");
        var unrelated = Row("three", "other", "legacy", blank: true);
        CollectionAssert.AreEqual(new[] { "one" }, CosmosStore.ParseMembershipSnapshot("synthetic", [indexed], 100).Select(item => item.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, CosmosStore.ParseMembershipSnapshot("synthetic", [stripped, later, unrelated], 100).Select(item => item.Id).ToArray());
        Assert.IsFalse(JsonSerializer.Serialize(CosmosStore.ParseMembershipSnapshot("synthetic", [unrelated, later], 100)).Contains("other", StringComparison.Ordinal));
        Assert.ThrowsExactly<DataUnavailableException>(() => CosmosStore.ParseMembershipSnapshot("synthetic", [indexed, indexed], 100));
        Assert.ThrowsExactly<DataUnavailableException>(() => CosmosStore.ParseMembershipSnapshot("synthetic", [later, unrelated], 1));
        Assert.ThrowsExactly<DataUnavailableException>(() => CosmosStore.ParseMembershipSnapshot("synthetic", [Row("bad", "synthetic", "legacy", valid: false)], 100));
        Assert.ThrowsExactly<DataUnavailableException>(() => CosmosStore.ParseMembershipSnapshot("synthetic", [Row("bad", "other", "indexed")], 100));
    }

    [TestMethod]
    public async Task Health_and_unsupported_commands_fail_closed_without_leaking_arguments()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        Assert.IsTrue(await gateway.Health(default));
        Assert.AreEqual(1L, (await gateway.Query(Sql.Health, [], default)).First!.Value.Number("ok"));
        Assert.IsFalse(CosmosGateway.IsSupported("SELECT ? AS private_token"));
        Assert.IsFalse(CosmosGateway.IsSupported(Sql.Session + " "));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query("SELECT ? AS private_token", ["private-token"], default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(Sql.Session, [], default));
        Assert.AreEqual(0, store.Reads);
        store.Available = false;
        Assert.IsFalse(await gateway.Health(default));
        Assert.AreEqual(0, (await gateway.Query(Sql.Health, [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Import_review_commands_reject_unsupported_arities_before_dispatch()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var draft = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        var command = SqlText("ImportSql", "Command", "Travel.Api.Data");
        var reads = store.Reads;
        var commits = store.Commits;
        object?[] Args(string kind) => [TokenService.NewId(), trip, draft, owner, 2, kind, now, draft, trip, 2, "confirmed", trip, owner, draft, trip, draft, trip, trip, draft, trip, draft];
        foreach (var count in new[] { 13, 17, 20, 22 })
        {
            Assert.IsFalse(CosmosGateway.IsSupported(command, count), $"arity {count}");
            foreach (var kind in new[] { "commit", "rollback" })
            {
                var args = Args(kind);
                if (count > args.Length) args = [.. args, null];
                await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(command, args.Take(count).ToArray(), default));
            }
        }
        Assert.AreEqual(reads, store.Reads);
        Assert.AreEqual(commits, store.Commits);
        Assert.IsTrue(CosmosGateway.IsSupported(command));
        Assert.IsTrue(CosmosGateway.IsSupported(command, 21));
        Assert.AreEqual(0, (await gateway.Query(command, Args("commit"), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(command, Args("rollback"), default)).Rows.Count);
        Assert.AreEqual(commits, store.Commits);
    }

    [TestMethod]
    public async Task Bootstrap_invite_recovery_and_membership_preserve_atomicity_and_privacy()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var ownerSession = TokenService.NewId();
        var recovery = TokenService.Hash("initial-recovery");
        var now = "2026-12-21T00:00:00Z";
        var later = "2026-12-21T01:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        var bootstrap = await Bootstrap(gateway, owner, trip, ownerSession, recovery, now, expiry);
        Assert.AreEqual(trip, bootstrap.Text("trip_id"));
        Assert.AreEqual(JsonValueKind.Undefined, (await Bootstrap(gateway, TokenService.NewId(), TokenService.NewId(), TokenService.NewId(), recovery, now, expiry)).ValueKind);
        var session = (await gateway.Query(Sql.Session, [TokenService.Hash("owner-session"), now], default)).First!.Value;
        Assert.AreEqual(owner, session.Text("user_id"));
        Assert.IsTrue(session.Boolean("is_owner"));
        Assert.AreEqual("owner", (await gateway.Query(Sql.Member, [trip, owner], default)).First!.Value.Text("role"));
        var invite = TokenService.Hash("invite");
        var inviteId = TokenService.NewId();
        await Invite(gateway, inviteId, trip, owner, null, "editor", invite, now, expiry);
        Assert.IsNull((await gateway.Query(Sql.InviteTarget, [invite, now], default)).First!.Value.OptionalText("target_user_id"));
        var editor = TokenService.NewId();
        var editorSession = TokenService.NewId();
        var redeemed = (await gateway.Query(Sql.Redeem, [TokenService.NewId(), editor, TokenService.Hash("editor-session"), editorSession, TokenService.Hash("editor-csrf"),
            "Synthetic editor", now, expiry, invite, now, null], default)).First!.Value;
        Assert.AreEqual(editor, redeemed.Text("user_id"));
        Assert.AreEqual(0, (await gateway.Query(Sql.Redeem, [TokenService.NewId(), editor, TokenService.Hash("editor-session"), editorSession, TokenService.Hash("editor-csrf"),
            "Synthetic editor", now, expiry, invite, now, null], default)).Rows.Count);
        Assert.AreEqual("editor", (await gateway.Query(Sql.Member, [trip, editor], default)).First!.Value.Text("role"));
        var members = (await gateway.Query(Sql.Members, [trip], default)).Rows;
        Assert.AreEqual(2, members.Count);
        Assert.IsTrue(members.Any(row => row.Text("display_name") == "Synthetic editor"));
        Assert.AreEqual(0, (await gateway.Query(Sql.RemoveMember, [TokenService.NewId(), owner, trip, owner, now, trip, owner, trip, owner, trip, owner, trip], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(Sql.ChangeMember, [TokenService.NewId(), owner, trip, editor, "viewer", now, trip, owner, trip, editor, "viewer", trip, editor, trip], default)).Rows.Count);
        Assert.AreEqual("viewer", (await gateway.Query(Sql.Member, [trip, editor], default)).First!.Value.Text("role"));
        Assert.AreEqual(1, (await gateway.Query(Sql.RevokeMemberSession, [later, owner, editorSession, trip, owner, trip], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(Sql.Session, [TokenService.Hash("editor-session"), later], default)).Rows.Count);
        var rotated = TokenService.Hash("rotated");
        await gateway.Query(Sql.RotateRecovery, [TokenService.NewId(), owner, rotated, later, expiry, owner], default);
        Assert.AreEqual(0, (await gateway.Query(Sql.Recovery, [TokenService.NewId(), TokenService.Hash("invalid"), TokenService.NewId(), TokenService.Hash("csrf"), TokenService.Hash("new"), later, expiry, expiry, recovery, later], default)).Rows.Count);
        var recovered = (await gateway.Query(Sql.Recovery, [TokenService.NewId(), TokenService.Hash("new-session"), TokenService.NewId(), TokenService.Hash("new-csrf"),
            TokenService.Hash("new-recovery"), later, expiry, expiry, rotated, later], default)).First!.Value;
        Assert.AreEqual(owner, recovered.Text("user_id"));
        Assert.AreEqual(0, (await gateway.Query(Sql.Session, [TokenService.Hash("owner-session"), later], default)).Rows.Count);
        Assert.IsNotNull((await gateway.Query(Sql.Session, [TokenService.Hash("new-session"), later], default)).First);
        var data = string.Join("", store.Snapshot().Select(item => item.Data.GetRawText()));
        Assert.IsFalse(data.Contains("initial-recovery", StringComparison.Ordinal));
        Assert.IsFalse(data.Contains("owner-session", StringComparison.Ordinal));
        Assert.IsFalse(data.Contains("private-token", StringComparison.Ordinal));
        Assert.IsTrue(store.Snapshot().Any(item => item.Type == "audit"));
    }

    [TestMethod]
    public async Task Legacy_invitation_cancellation_finds_an_active_token_beyond_one_hundred_unindexed_records()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        const string expired = "2026-12-01T00:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("synthetic-recovery"), now, future);
        for (var index = 0; index < 120; index++)
        {
            var token = TokenService.Hash("synthetic-unused-" + index);
            var item = LegacyInvitation("synthetic-unused-" + index, trip, token, index % 2 == 0 ? expired : future, index % 2 == 0 ? null : now);
            await store.Commit([new(item)], default);
        }
        const string id = "synthetic-legacy-target";
        var hash = TokenService.Hash("synthetic-active-token");
        await store.Commit([new(LegacyInvitation(id, trip, hash, future, null))], default);
        Assert.AreEqual(trip, (await gateway.Query(Sql.InviteTarget, [hash, now], default)).First!.Value.Text("trip_id"));
        Assert.IsNull(await store.Get(LegacyId("invite-id", id), default));
        Assert.AreEqual(id, (await gateway.Query(Sql.CancelInvite, [id, trip, owner, now, id, trip, trip, owner], default)).First!.Value.Text("id"));
        Assert.AreEqual(hash, (await store.Get(LegacyId("invite-id", id), default))!.Data.Text("token_hash"));
        Assert.AreEqual(now, (await store.Get(LegacyId("invite", hash), default))!.Data.Text("consumed_at"));
        Assert.AreEqual(0, (await gateway.Query(Sql.InviteTarget, [hash, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(Sql.Redeem, [TokenService.NewId(), TokenService.NewId(), TokenService.Hash("synthetic-session"), TokenService.NewId(),
            TokenService.Hash("synthetic-csrf"), "Synthetic", now, future, hash, now, null], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Legacy_invitation_scan_resumes_after_overflow_and_preserves_cursor_on_page_failure()
    {
        var index = typeof(CosmosStore).GetNestedType("InvitationIndex", System.Reflection.BindingFlags.NonPublic)!;
        var state = Activator.CreateInstance(typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.InvitationScanState", true)!, nonPublic: true)!;
        var method = index.GetMethod("FindLegacy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Task<(CosmosItem? Item, string? Cursor, bool Complete)> Find(string id, Func<string?, CancellationToken, Task<(IReadOnlyList<CosmosItem>, string?)>> page) =>
            (Task<(CosmosItem? Item, string? Cursor, bool Complete)>)method.Invoke(null, [id, state, page, CancellationToken.None])!;
        var first = Enumerable.Range(0, 100).Select(number => LegacyInvitation("unused-" + number, "trip", "synthetic", "future", null)).ToArray();
        var target = LegacyInvitation("target", "trip", "synthetic-token", "future", null);
        var cursors = new List<string?>();
        var page = 0;
        Task<(IReadOnlyList<CosmosItem>, string?)> Pages(string? cursor, CancellationToken token)
        {
            cursors.Add(cursor);
            page++;
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(page switch
            {
                1 => (first, "one"),
                2 => ([], "two"),
                3 => ([target], "unused"),
                _ => ([], null)
            });
        }
        var overflow = await Find("target", Pages);
        Assert.IsNull(overflow.Item);
        Assert.AreEqual("one", overflow.Cursor);
        Assert.IsFalse(overflow.Complete);
        var found = await Find("target", Pages);
        Assert.AreEqual("target", found.Item!.Data.Text("id"));
        Assert.IsTrue(found.Complete);
        CollectionAssert.AreEqual(new[] { (string?)null, "one", "two" }, cursors);
        var samePage = await Find("target", (_, _) => Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>((first.Append(target).ToArray(), "unused")));
        Assert.AreEqual("target", samePage.Item!.Data.Text("id"));
        Assert.IsTrue(samePage.Complete);
        var missing = await Find("missing", (_, _) => Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], null)));
        Assert.IsNull(missing.Item);
        Assert.IsTrue(missing.Complete);

        var attempts = 0;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Find("target", (cursor, _) =>
        {
            attempts++;
            if (attempts == 1) return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], "kept"));
            Assert.AreEqual("kept", cursor);
            throw new HttpRequestException("synthetic-outage");
        }));
        Assert.AreEqual("kept", state.GetType().GetProperty("Cursor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(state));

        var query = (QueryDefinition)index.GetMethod("Query", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, ["trip", "target"])!;
        StringAssert.Contains(query.QueryText, "c.tripId = @trip AND c.inviteId = @id");
        Assert.AreEqual("target", query.GetQueryParameters().Single(item => item.Name == "@id").Value);
        var legacy = (QueryDefinition)index.GetMethod("LegacyQuery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, ["trip"])!;
        StringAssert.Contains(legacy.QueryText, "c.tripId = @trip AND NOT IS_DEFINED(c.inviteId)");
        Assert.IsFalse(legacy.QueryText.Contains("TOP", StringComparison.Ordinal));
        Assert.AreEqual("trip", legacy.GetQueryParameters().Single(item => item.Name == "@trip").Value);
    }

    private static CosmosItem LegacyInvitation(string id, string trip, string hash, string expiry, string? consumed) =>
        new(LegacyId("invite", hash), "invite", trip, JsonSerializer.SerializeToElement(new
        {
            id, trip_id = trip, token_hash = hash, expires_at = expiry, consumed_at = consumed, target_user_id = (string?)null
        }));

    private static string LegacyId(string type, string key) =>
        type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    [TestMethod]
    public async Task Transactions_retry_and_private_documents_preserve_limits()
    {
        var store = new FakeCosmosStore { Conflicts = 1 };
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        Assert.AreEqual(2, store.Commits);
        Assert.IsTrue(store.BatchSizes.All(size => size <= 100));
        Assert.AreEqual(1, (await gateway.Query(Sql.SaveDocument, [trip, "private", trip + ".private", owner, now], default)).Rows.Count);
        var bytes = new byte[1_048_576];
        bytes[0] = 17;
        await gateway.PutDocument(trip + ".private", bytes, default);
        CollectionAssert.AreEqual(bytes, await gateway.GetDocument(trip + ".private", default));
        Assert.IsNull(await gateway.GetDocument("missing", default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.PutDocument("oversize", new byte[1_048_577], default));
        store.Available = false;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(Sql.Member, [trip, owner], default));
    }

    [TestMethod]
    public async Task Trip_template_collaboration_integrations_and_reminders_are_supported()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        var template = TokenService.NewId();
        var entry = TokenService.NewId();
        var entries = JsonSerializer.Serialize(new[] { new { id = entry, title = "Synthetic entry", dayOffset = 1, sortOrder = 2 } });
        Assert.AreEqual(1, (await gateway.Query(SqlText("M03Sql", "TemplateCreate"), [TokenService.NewId(), owner, template, "Template", entries, now], default)).Rows.Count);
        Assert.AreEqual(1L, (await gateway.Query(SqlText("M03Sql", "TemplateEntries"), [template], default)).First!.Value.Number("day_offset"));
        var cloned = TokenService.NewId();
        await gateway.Query(SqlText("M03Sql", "Clone"), [TokenService.NewId(), owner, cloned, template, "Clone", "clone", null, null, now, template, owner, "clone"], default);
        var clonedEntry = (await gateway.Query(SqlText("M03Sql", "ClonedEntries"), [cloned], default)).First!.Value;
        Assert.AreNotEqual(entry, clonedEntry.Text("id"));
        Assert.AreEqual(1L, clonedEntry.Number("day_offset"));
        Assert.AreEqual("Clone", (await gateway.Query(SqlText("M03Sql", "Trip"), [owner, cloned], default)).First!.Value.Text("title"));
        var message = TokenService.NewId();
        var command = TokenService.NewId();
        var key = "message-key";
        var args = new object?[] { command, trip, owner, "message.create", key, "fingerprint", message, 1L, now, "message", "Synthetic body", 1L, trip, 1L, trip, owner, TokenService.Hash(string.Join('\0', trip, owner, key)) };
        Assert.AreEqual("applied", (await gateway.Query(SqlText("M04Sql", "Create"), args, default)).First!.Value.Text("status"));
        Assert.AreEqual("applied", (await gateway.Query(SqlText("M04Sql", "Command"), [trip, owner, key, TokenService.Hash(string.Join('\0', trip, owner, key))], default)).First!.Value.Text("status"));
        Assert.AreEqual("Synthetic body", (await gateway.Query(SqlText("M04Sql", "Message"), [trip, message], default)).First!.Value.Text("body"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("M04Sql", "Create"), args, default)).Rows.Count);
        var eventHash = new string('a', 64);
        Assert.AreEqual(1L, (await gateway.Query(IntegrationSql.Event, [trip, "travel", "synthetic", "event", 1L, now, "", "confirmed", eventHash, trip], default)).First!.Value.Number("attempts"));
        Assert.AreEqual(2L, (await gateway.Query(IntegrationSql.Event, [trip, "travel", "synthetic", "event", 1L, now, "", "confirmed", eventHash, trip], default)).First!.Value.Number("attempts"));
        Assert.AreEqual("event", (await gateway.Query(IntegrationSql.State, [trip, "travel", "synthetic", ""], default)).First!.Value.Text("event_id"));
        var reminder = TokenService.NewId();
        var scheduled = (await gateway.Query(SqlText("M07Sql", "Schedule"), [reminder, trip, "reminder", "synthetic", "Synthetic reminder", now, "delivery-key", now, now, trip, owner, trip, "reminder"], default)).First!.Value;
        Assert.AreEqual("pending", scheduled.Text("state"));
        Assert.AreEqual("submitting", (await gateway.Query(SqlText("M07Sql", "ClaimDue"), [now, now, now, reminder, trip, now], default)).First!.Value.Text("state"));
        Assert.AreEqual("accepted", (await gateway.Query(SqlText("M07Sql", "Finish"), ["accepted", null, now, trip, reminder, 1L], default)).First!.Value.Text("state"));
    }

    [TestMethod]
    public async Task Import_review_commands_commit_once_and_rollback_without_changing_membership()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        var draft = TokenService.NewId();
        var preview = SqlText("ImportSql", "Preview", "Travel.Api.Data");
        var read = SqlText("ImportSql", "Draft", "Travel.Api.Data");
        var confirm = SqlText("ImportSql", "Confirm", "Travel.Api.Data");
        var command = SqlText("ImportSql", "Command", "Travel.Api.Data");
        var source = TokenService.NewId();
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "icalendar", reference = "tripit-calendar", type = "TripItCalendar", status = "unverified", checkedAt = now } },
            reservations = Array.Empty<object>(),
            itinerary = new[] { new { id = TokenService.NewId(), key = "synthetic-key", title = "Synthetic entry", kind = "activity", status = "unverified", sourceId = source,
                sourceReference = "tripit-calendar", localDate = "2027-04-02", dateOnly = true, position = 1 } },
            documents = Array.Empty<object>(), conflicts = Array.Empty<object>(), transportation = Array.Empty<object>(), readiness = new { }
        });
        Assert.AreEqual(1, (await gateway.Query(preview, [draft, trip, owner, null, "icalendar", now, now, payload, trip, owner], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(command, [TokenService.NewId(), trip, draft, owner, 1, "commit", now, draft, trip, 1, "confirmed", trip, owner, draft, trip, draft, trip, trip, draft, trip, draft], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(confirm, ["[]", now, payload, trip, draft, 1, trip, owner], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(command, [TokenService.NewId(), trip, draft, owner, 2, "commit", now, draft, trip, 2, "confirmed", trip, owner, draft, trip, draft, trip, trip, draft, trip, draft], default)).Rows.Count);
        var state = (await gateway.Query(read, [trip, draft], default)).First!.Value;
        Assert.AreEqual("committed", state.Text("state"));
        Assert.AreEqual(1L, state.Number("created_import"));
        Assert.AreEqual(1, (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(command, [TokenService.NewId(), trip, draft, owner, 2, "commit", now, draft, trip, 2, "confirmed", trip, owner, draft, trip, draft, trip, trip, draft, trip, draft], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(command, [TokenService.NewId(), trip, draft, owner, 3, "rollback", now, draft, trip, 3, "committed", trip, owner, draft, trip, draft, trip, trip, draft, trip, draft], default)).Rows.Count);
        Assert.AreEqual("rolled_back", (await gateway.Query(read, [trip, draft], default)).First!.Value.Text("state"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip], default)).Rows.Count);
        Assert.AreEqual("owner", (await gateway.Query(Sql.Member, [trip, owner], default)).First!.Value.Text("role"));
    }

    [TestMethod]
    public async Task Synthetic_import_and_mcp_grants_replay_without_persisting_raw_payloads()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var source = TokenService.NewId();
        const string official = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";
        await gateway.PutDocument(trip + ".manual", System.Text.Encoding.UTF8.GetBytes("synthetic"), default);
        await gateway.Query(Sql.SaveDocument, [trip, "manual", trip + ".manual", owner, now], default);
        var raw = (await gateway.Query(SqlText("ImportSql", "Documents", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("manual", raw.Text("key"));
        Assert.AreEqual("unverified", raw.Text("status"));
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "source", reference = "synthetic-reference", type = "synthetic", status = "confirmed", checkedAt = now, url = official } },
            reservations = Array.Empty<object>(),
            itinerary = new[] { new { id = TokenService.NewId(), key = "entry", title = "Synthetic entry", kind = "activity", status = "confirmed", sourceId = source,
                sourceReference = "synthetic-reference", reservationId = (string?)null, localDate = "2027-04-02", startsAtUtc = (string?)null, endsAtUtc = (string?)null,
                timeZone = (string?)null, dateOnly = true, position = 1 } },
            documents = new[] { new { id = TokenService.NewId(), key = "document", title = "Synthetic document", mediaType = "application/pdf", status = "confirmed",
                sourceId = source, sourceReference = "synthetic-reference" } },
            conflicts = Array.Empty<object>(), transportation = Array.Empty<object>(),
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "synthetic", suitableOptions = new[] { "synthetic option" },
                entryRequirement = "synthetic", entryStatus = "unverified", sourceId = source, sourceReference = "synthetic-reference", sourceUrl = official, checkedAt = now }
        });
        var import = SqlText("ImportSql", "Import", "Travel.Api.Data");
        Assert.AreEqual(1L, (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, now, payload], default)).First!.Value.Number("runs"));
        Assert.AreEqual(2L, (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, now, payload], default)).First!.Value.Number("runs"));
        var entry = (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("confirmed", entry.Text("source_status"));
        Assert.IsTrue(entry.Boolean("date_only"));
        var update = SqlText("ImportSql", "UpdateSource", "Travel.Api.Data");
        await gateway.Query(update, [now, now, trip, "source", trip, owner], default);
        var initial = (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(0L, initial.Number("stale"));
        Assert.AreEqual(JsonValueKind.Null, initial.GetProperty("max_age_seconds").ValueKind);
        await gateway.Query(SqlText("M07Sql", "Freshness"), [TokenService.NewId(), 1, 60, null, now, trip, "source", owner], default);
        var stale = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(1L, stale.Number("freshness_stale"));
        Assert.AreEqual(60L, stale.Number("freshness_max_age_seconds"));
        var readiness = (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("confirmed", readiness.Text("source_status"));
        Assert.AreEqual(1L, readiness.Number("source_stale"));
        Assert.AreEqual(60L, readiness.Number("source_max_age_seconds"));
        Assert.AreEqual(now, readiness.Text("source_checked_at"));
        Assert.AreEqual(official, readiness.Text("linked_source_url"));
        var document = (await gateway.Query(SqlText("ImportSql", "Document", "Travel.Api.Data"), [trip, "document"], default)).First!.Value;
        Assert.AreEqual(official, document.Text("source_url"));
        Assert.AreEqual(1L, document.Number("source_stale"));
        var listed = (await gateway.Query(SqlText("ImportSql", "Documents", "Travel.Api.Data"), [trip], default)).Rows;
        Assert.AreEqual(2, listed.Count);
        Assert.AreEqual("unverified", listed.Single(row => row.Text("key") == "manual").Text("status"));
        Assert.AreEqual("manual", listed.Single(row => row.Text("key") == "manual").Text("title"));
        Assert.IsTrue(await gateway.DocumentExists(trip + ".manual", default));
        Assert.IsFalse(await gateway.DocumentExists(trip + ".missing", default));
        Assert.IsFalse(await gateway.DocumentExists(trip + ".document", default));
        entry = (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual(1L, entry.Number("source_stale"));
        var suggestion = (await gateway.Query(SqlText("McpSql", "Suggestions"), [trip, null, null], default)).First!.Value;
        Assert.AreEqual(1L, suggestion.Number("source_stale"));
        var verifiedAt = "2026-12-21T01:00:00Z";
        Assert.AreEqual(0, (await gateway.Query(update, [verifiedAt, verifiedAt, trip, "source", trip, TokenService.NewId()], default)).Rows.Count);
        stale = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(1L, stale.Number("freshness_stale"));
        Assert.AreEqual(now, stale.Text("checked_at"));
        var updated = (await gateway.Query(update, [verifiedAt, verifiedAt, trip, "source", trip, owner], default)).First!.Value;
        Assert.AreEqual(source, updated.Text("id"));
        Assert.AreEqual(verifiedAt, updated.Text("checked_at"));
        stale = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(0L, stale.Number("freshness_stale"));
        Assert.AreEqual(60L, stale.Number("freshness_max_age_seconds"));
        Assert.AreEqual(verifiedAt, stale.Text("checked_at"));
        var freshness = (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(now, freshness.Text("updated_at"));
        await gateway.Query(SqlText("M07Sql", "Freshness"), [TokenService.NewId(), 1, 60, verifiedAt, verifiedAt, trip, "source", owner], default);
        freshness = (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(1L, freshness.Number("stale"));
        await gateway.Query(update, [verifiedAt, verifiedAt, trip, "source", trip, owner], default);
        freshness = (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "source"], default)).First!.Value;
        Assert.AreEqual(0L, freshness.Number("stale"));
        Assert.AreEqual(verifiedAt, freshness.Text("updated_at"));
        readiness = (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("[\"synthetic option\"]", readiness.Text("suitable_options"));
        Assert.AreEqual(verifiedAt, readiness.Text("source_checked_at"));
        Assert.AreEqual(0L, readiness.Number("source_stale"));
        Assert.IsFalse(store.Snapshot().Any(item => item.Data.GetRawText().Contains("synthetic-reference", StringComparison.Ordinal) && item.Type == "command"));
        var grant = TokenService.NewId();
        var hash = TokenService.Hash("grant-token");
        var granted = (await gateway.Query(SqlText("McpSql", "Grant"), [grant, owner, trip, session, hash, "write", now, expiry, owner, trip, session, owner, now], default)).First!.Value;
        Assert.AreEqual(grant, granted.Text("id"));
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, now, now], default)).First!.Value.Text("actor_id"));
        var approval = TokenService.NewId();
        var command = TokenService.NewId();
        var commandArgs = new object?[] { command, owner, trip, "travel.approve_action", "key", "fingerprint", approval, "booking", "target", null, null, now, expiry, "approve",
            trip, owner, "travel.approve_action", "travel.approve_action", trip, null, "travel.approve_action", approval, owner, trip, "booking", "target", now };
        Assert.AreEqual(command, (await gateway.Query(SqlText("McpSql", "Command"), commandArgs, default)).First!.Value.Text("id"));
        var prior = (await gateway.Query(SqlText("McpSql", "Find"), [owner, trip, "key"], default)).First!.Value;
        using var result = JsonDocument.Parse(prior.Text("result"));
        Assert.AreEqual(approval, result.RootElement.GetProperty("approvalId").GetString());
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Command"), commandArgs, default)).Rows.Count);
    }

    [TestMethod]
    public async Task Dietary_and_transfer_provenance_and_conflicts_are_trip_scoped()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var other = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        var dietary = TokenService.NewId();
        var transfer = TokenService.NewId();
        var reservation = TokenService.NewId();
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] {
                new { id = dietary, key = "dietary", reference = "synthetic-dietary", type = "synthetic", status = "suggested", checkedAt = now, url = (string?)null },
                new { id = transfer, key = "transfer", reference = "synthetic-transfer", type = "synthetic", status = "confirmed", checkedAt = now, url = (string?)null } },
            reservations = new[] { new { id = reservation, key = "reservation", title = "Synthetic reservation", category = "flight",
                reference = "synthetic", status = "conflicted", sourceId = transfer, sourceReference = "synthetic-transfer" } },
            itinerary = Array.Empty<object>(), documents = Array.Empty<object>(),
            conflicts = new[] { new { id = TokenService.NewId(), targetId = reservation, sourceId = transfer, otherSourceId = dietary, detail = "Synthetic conflict" } },
            transportation = new[] { new { id = TokenService.NewId(), key = "transfer", title = "Synthetic transfer", sourceId = transfer,
                sourceReference = "synthetic-transfer", reservationId = reservation, origin = "Synthetic origin", destination = "Synthetic destination",
                startsAtUtc = now, endsAtUtc = now, timeZone = "UTC", bufferMinutes = 30, requiredBufferMinutes = 90, status = "unverified" } },
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "synthetic", suitableOptions = new[] { "synthetic option" },
                entryRequirement = "synthetic", entryStatus = "unverified", sourceId = (string?)null, sourceReference = (string?)null, sourceUrl = (string?)null, checkedAt = (string?)null }
        });
        await gateway.Query(SqlText("ImportSql", "Import", "Travel.Api.Data"), [TokenService.NewId(), trip, "SG-TEST", owner, now, payload], default);
        var source = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "dietary"], default)).First!.Value;
        Assert.AreEqual("suggested", source.Text("status"));
        Assert.AreEqual(now, source.Text("checked_at"));
        var leg = (await gateway.Query(SqlText("ImportSql", "Transportation", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("confirmed", leg.Text("source_status"));
        Assert.AreEqual("synthetic-transfer", leg.Text("source_matched_reference"));
        Assert.AreEqual(now, leg.Text("source_checked_at"));
        Assert.AreEqual("conflicted", leg.Text("reservation_status"));
        Assert.AreEqual(1L, leg.Number("reservation_conflict"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("ImportSql", "Transportation", "Travel.Api.Data"), [other], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [other, "dietary"], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Manual_itinerary_revisions_and_source_are_atomic_and_scoped_to_the_trip()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var editor = TokenService.NewId(); var viewer = TokenService.NewId(); var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        await Invite(gateway, TokenService.NewId(), trip, owner, null, "editor", TokenService.Hash("editor-invite"), now, expiry);
        await gateway.Query(Sql.Redeem, [TokenService.NewId(), editor, TokenService.Hash("editor-session"), TokenService.NewId(), TokenService.Hash("editor-csrf"), "Editor", now, expiry, TokenService.Hash("editor-invite"), now, null], default);
        await Invite(gateway, TokenService.NewId(), trip, owner, null, "viewer", TokenService.Hash("viewer-invite"), now, expiry);
        await gateway.Query(Sql.Redeem, [TokenService.NewId(), viewer, TokenService.Hash("viewer-session"), TokenService.NewId(), TokenService.Hash("viewer-csrf"), "Viewer", now, expiry, TokenService.Hash("viewer-invite"), now, null], default);
        var create = SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data");
        var edit = SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data");
        var list = SqlText("ImportSql", "Itinerary", "Travel.Api.Data");
        var single = SqlText("ImportSql", "ItineraryEntry", "Travel.Api.Data");
        var command = SqlText("ImportSql", "ItineraryCommand", "Travel.Api.Data");
        var entry = TokenService.NewId(); var source = TokenService.NewId();
        var payload = JsonSerializer.Serialize(new { title = "Synthetic", kind = "activity", status = "optional", dateOnly = true, localDate = "2027-04-02", timeZone = "Asia/Singapore", position = 1 });
        object?[] Create(string actor, string key, string id, string entryKey = "manual-key") => [TokenService.NewId(), trip, actor, key, "fingerprint", id, entryKey, source, payload, now, trip, actor, trip, id, entryKey, entryKey, id, trip, actor, key];
        Assert.AreEqual(0, (await gateway.Query(create, Create(viewer, "denied", entry), default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(create, Create(editor, "key", entry), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(create, Create(editor, "key", entry), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(create, Create(owner, "another", TokenService.NewId()), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(create, Create(owner, "id-collision", TokenService.NewId(), entry), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(create, Create(owner, "key-collision", TokenService.NewId(), "manual-key"), default)).Rows.Count);
        var row = (await gateway.Query(single, [trip, entry, "manual-key", entry], default)).First!.Value;
        Assert.AreEqual(1, row.Number("revision"));
        Assert.AreEqual("unverified", row.Text("source_status"));
        Assert.AreEqual("manual", row.Text("source_reference"));
        Assert.AreEqual("Asia/Singapore", row.Text("time_zone"));
        var sourceView = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "manual"], default)).First!.Value;
        Assert.AreEqual(source, sourceView.Text("id"));
        var import = SqlText("ImportSql", "Import", "Travel.Api.Data");
        var collision = JsonSerializer.Serialize(new { itinerary = new[] { new { id = TokenService.NewId(), key = "manual-key" } } });
        Assert.AreEqual(0, (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, now, collision], default)).Rows.Count);
        collision = JsonSerializer.Serialize(new { itinerary = new[] { new { id = "manual-key", key = "other" } } });
        Assert.AreEqual(0, (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, now, collision], default)).Rows.Count);
        collision = JsonSerializer.Serialize(new { itinerary = new[] { new { id = TokenService.NewId(), key = entry } } });
        Assert.AreEqual(0, (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, now, collision], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "import"));
        var editPayload = JsonSerializer.Serialize(new { title = "Edited", kind = "activity", status = "unverified", dateOnly = true, localDate = "2027-04-03", timeZone = "Asia/Singapore", position = 1 });
        object?[] Edit(string actor, string key, long revision) => [TokenService.NewId(), trip, actor, key, "edit-fingerprint", entry, "manual-key", revision, editPayload, now, trip, actor, trip, entry, revision, trip, actor, key];
        Assert.AreEqual(0, (await gateway.Query(edit, Edit(viewer, "denied-edit", 1), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(edit, Edit(owner, "conflict", 3), default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(edit, Edit(owner, "edit", 1), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(edit, Edit(owner, "edit", 1), default)).Rows.Count);
        Assert.AreEqual("edit-fingerprint", (await gateway.Query(command, [trip, owner, "edit"], default)).First!.Value.Text("fingerprint"));
        row = (await gateway.Query(list, [trip], default)).First!.Value;
        Assert.AreEqual("Edited", row.Text("title"));
        Assert.AreEqual(2, row.Number("revision"));
        Assert.AreEqual(source, row.Text("source_id"));
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "itinerary-command" && item.Data.GetRawText().Contains("Edited", StringComparison.Ordinal)));
        Assert.IsTrue(store.Snapshot().Any(item => item.Type == "audit" && item.Data.Text("action") == "itinerary.edit" && item.Data.Number("revision") == 2));
    }

    [TestMethod]
    public async Task Itinerary_entry_prefers_exact_id_over_a_lower_position_key_collision()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        var source = TokenService.NewId();
        var create = SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data");
        var single = SqlText("ImportSql", "ItineraryEntry", "Travel.Api.Data");
        var list = SqlText("ImportSql", "Itinerary", "Travel.Api.Data");
        var edit = SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data");
        var exact = "exact-id";
        var fallback = TokenService.NewId();
        object?[] Create(string id, string key, string title, int position) => [TokenService.NewId(), trip, owner, "create-" + id, "fingerprint",
            id, key, source, JsonSerializer.Serialize(new { title, kind = "activity", status = "unverified", dateOnly = true,
                localDate = "2027-04-02", position }), now, trip, owner, trip, id, key, key, id, trip, owner, "create-" + id];
        Assert.AreEqual(1, (await gateway.Query(create, Create(exact, "exact-key", "Synthetic exact", 10), default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(create, Create(fallback, "fallback-key", "Synthetic fallback", 1), default)).Rows.Count);
        var state = store.Snapshot().Single(item => item.Type == "manual-itinerary");
        var entries = state.Data.GetProperty("entries").EnumerateArray()
            .Select(item => item.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone())).ToArray();
        entries.Single(item => item["id"].GetString() == fallback)["key"] = JsonSerializer.SerializeToElement(exact);
        var data = state.Data.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone());
        data["entries"] = JsonSerializer.SerializeToElement(entries);
        await store.Commit([new(state with { Data = JsonSerializer.SerializeToElement(data) })], default);
        var all = (await gateway.Query(list, [trip], default)).Rows;
        Assert.AreEqual(fallback, all[0].Text("id"));
        var found = (await gateway.Query(single, [trip, exact, exact, exact], default)).Rows;
        Assert.AreEqual(1, found.Count);
        Assert.AreEqual(exact, found[0].Text("id"));
        Assert.AreEqual("exact-key", found[0].Text("key"));
        var payload = JsonSerializer.Serialize(new { title = "Synthetic exact edit", kind = "activity", status = "unverified",
            dateOnly = true, localDate = "2027-04-02", position = 10 });
        var edited = (await gateway.Query(edit, [TokenService.NewId(), trip, owner, "edit-exact", "edit-fingerprint", exact, "exact-key", 1, payload,
            now, trip, owner, trip, exact, 1, trip, owner, "edit-exact"], default)).Rows;
        Assert.AreEqual(1, edited.Count);
        var exactRow = (await gateway.Query(single, [trip, exact, exact, exact], default)).First!.Value;
        Assert.AreEqual(exact, exactRow.Text("id"));
        Assert.AreEqual("Synthetic exact edit", exactRow.Text("title"));
        Assert.AreEqual(2, exactRow.Number("revision"));
        var fallbackRow = (await gateway.Query(single, [trip, fallback, fallback, fallback], default)).First!.Value;
        Assert.AreEqual("Synthetic fallback", fallbackRow.Text("title"));
        Assert.AreEqual(1, fallbackRow.Number("revision"));
    }

    [TestMethod]
    public async Task Mcp_external_binding_is_trip_scoped_and_requires_live_grant_and_session()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        var issuer = "https://issuer.test/tenant"; var subject = TokenService.Hash("subject");
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var grant = TokenService.NewId();
        await gateway.Query(SqlText("McpSql", "Grant"), [grant, owner, trip, session, TokenService.Hash("static"), "write", now, expiry, owner, trip, session, owner, now], default);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, grant, owner, TokenService.NewId(), now, now, issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, grant, owner, session, now, now, issuer, subject, now, now], default)).First!.Value.Text("id"));
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), [issuer, subject, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), ["https://other.test", subject, now, now], default)).Rows.Count);
        var second = TokenService.NewId();
        await gateway.Query(SqlText("McpSql", "Grant"), [second, owner, trip, session, TokenService.Hash("second"), "read", now, expiry, owner, trip, session, owner, now], default);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, second, owner, session, now, now, issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Unbind"), [grant, owner, session, now, now], default)).First!.Value.Text("id"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(second, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, second, owner, session, now, now, issuer, subject, now, now], default)).First!.Value.Text("id"));
        await gateway.Query(SqlText("McpSql", "Revoke"), [now, second, owner], default);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, grant, owner, session, now, now, issuer, subject, now, now], default)).First!.Value.Text("id"));
        await gateway.Query(Sql.RevokeSession, [now, owner, session, owner], default);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "ExternalAuthenticate"), [issuer, subject, now, now], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Where(item => item.Type == "grant").Any(item =>
            item.Data.TryGetProperty("external_subject_hash", out var field) && field.ValueKind == JsonValueKind.String && field.GetString() == "subject"));
    }

    [TestMethod]
    public async Task Mcp_external_subject_index_survives_hidden_grant_lists_and_fences_rebinding()
    {
        var store = new FakeCosmosStore { HideGrantList = true };
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        var issuer = "https://issuer.test/tenant"; var otherIssuer = "https://other.test/tenant"; var subject = TokenService.Hash("subject");
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var first = TokenService.NewId(); var second = TokenService.NewId(); var third = TokenService.NewId();
        object?[] Static(string id) => [id, owner, trip, session, TokenService.Hash(id), "read", now, expiry, owner, trip, session, owner, now];
        object?[] Bound(string id, string selectedIssuer = "https://issuer.test/tenant") =>
            [id, owner, trip, session, TokenService.Hash(id), "read", now, expiry, owner, trip, session, owner, now,
                selectedIssuer, subject, selectedIssuer, subject, now, now];
        object?[] Bind(string id, string selectedIssuer = "https://issuer.test/tenant") =>
            [selectedIssuer, subject, now, id, owner, session, now, now, selectedIssuer, subject, now, now];
        var external = SqlText("McpSql", "ExternalAuthenticate"); var boundGrant = SqlText("McpSql", "BoundGrant");
        Assert.AreEqual(first, (await gateway.Query(SqlText("McpSql", "GrantBound"), Bound(first), default)).First!.Value.Text("id"));
        var index = store.Snapshot().Single(item => item.Type == "grant-subject");
        Assert.AreEqual(first, index.Data.Text("grant_id"));
        Assert.IsFalse(index.Data.GetRawText().Contains("subject", StringComparison.Ordinal));
        var lists = store.GrantListReads;
        Assert.AreEqual(trip, (await gateway.Query(external, [issuer, subject, now, now], default)).First!.Value.Text("trip_id"));
        Assert.AreEqual(first, (await gateway.Query(boundGrant, [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
        Assert.AreEqual(0, (await gateway.Query(external, [otherIssuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(boundGrant, [issuer, subject, TokenService.NewId(), now, now], default)).Rows.Count);
        Assert.AreEqual(lists + 1, store.GrantListReads);
        Assert.AreEqual(second, (await gateway.Query(SqlText("McpSql", "Grant"), Static(second), default)).First!.Value.Text("id"));
        var beforeBinding = store.Snapshot().Single(item => item.Type == "grant" && item.Data.Text("id") == second);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Bind"), Bind(second), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "GrantBound"), Bound(third), default)).Rows.Count);
        Assert.AreEqual(second, (await gateway.Query(SqlText("McpSql", "Bind"), Bind(second, otherIssuer), default)).First!.Value.Text("id"));
        store.StaleGrantList = [beforeBinding];
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "GrantBound"), Bound(third, otherIssuer), default)).Rows.Count);
        Assert.AreEqual(second, (await gateway.Query(boundGrant, [otherIssuer, subject, owner, now, now], default)).First!.Value.Text("id"));
        store.StaleGrantList = null;
        Assert.AreEqual(owner, (await gateway.Query(external, [otherIssuer, subject, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(first, store.Snapshot().Single(item => item.Id == index.Id).Data.Text("grant_id"));
        Assert.AreEqual(first, (await gateway.Query(SqlText("McpSql", "Unbind"), [first, owner, session, now, now], default)).First!.Value.Text("id"));
        var tombstone = store.Snapshot().Single(item => item.Id == index.Id);
        Assert.IsNull(tombstone.Data.OptionalText("grant_id"));
        Assert.AreEqual(0, (await gateway.Query(external, [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(boundGrant, [issuer, subject, owner, now, now], default)).Rows.Count);
        Assert.AreEqual(second, (await gateway.Query(SqlText("McpSql", "Bind"), Bind(second), default)).First!.Value.Text("id"));
        Assert.AreEqual(second, store.Snapshot().Single(item => item.Id == index.Id).Data.Text("grant_id"));
        Assert.AreEqual(second, (await gateway.Query(boundGrant, [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
        Assert.AreEqual(0, (await gateway.Query(external, [otherIssuer, subject, now, now], default)).Rows.Count);
        var otherIndex = store.Snapshot().Single(item => item.Type == "grant-subject" && item.Id != index.Id);
        Assert.IsNull(otherIndex.Data.OptionalText("grant_id"));
        var beforeRevoke = store.Snapshot().ToDictionary(item => item.Id);
        Assert.AreEqual(second, (await gateway.Query(SqlText("McpSql", "Revoke"), [now, second, owner], default)).First!.Value.Text("id"));
        Assert.IsNull(store.Snapshot().Single(item => item.Id == index.Id).Data.OptionalText("grant_id"));
        store.StalePointReads = beforeRevoke;
        Assert.AreEqual(0, (await gateway.Query(external, [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(boundGrant, [issuer, subject, owner, now, now], default)).Rows.Count);
        store.StalePointReads = null;
        Assert.AreEqual(third, (await gateway.Query(SqlText("McpSql", "GrantBound"), Bound(third), default)).First!.Value.Text("id"));
        Assert.AreEqual(third, (await gateway.Query(boundGrant, [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
    }

    [TestMethod]
    public async Task Mcp_external_legacy_subjects_recheck_point_grants_and_fence_stale_lists()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        var issuer = "https://issuer.test/tenant"; var subject = TokenService.Hash("subject");
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var grant = TokenService.NewId();
        await gateway.Query(SqlText("McpSql", "Grant"), [grant, owner, trip, session, TokenService.Hash("static"), "read", now, expiry,
            owner, trip, session, owner, now], default);
        var beforeBinding = store.Snapshot().Single(item => item.Type == "grant");
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Bind"), [issuer, subject, now, grant, owner, session, now, now,
            issuer, subject, now, now], default)).First!.Value.Text("id"));
        var index = store.Snapshot().Single(item => item.Type == "grant-subject");
        var staleGrant = store.Snapshot().Single(item => item.Type == "grant");
        Assert.IsTrue(await store.Commit([new(index, true)], default));
        var lists = store.GrantListReads;
        var external = SqlText("McpSql", "ExternalAuthenticate");
        Assert.AreEqual(owner, (await gateway.Query(external, [issuer, subject, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "BoundGrant"), [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
        Assert.AreEqual(lists + 2, store.GrantListReads);
        var replacement = TokenService.NewId();
        object?[] BoundReplacement() =>
            [replacement, owner, trip, session, TokenService.Hash("replacement"), "read", now, expiry, owner, trip, session, owner, now,
                issuer, subject, issuer, subject, now, now];
        store.FailSubjectConsistency = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(external, [issuer, subject, now, now], default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("McpSql", "GrantBound"), BoundReplacement(), default));
        store.FailSubjectConsistency = false;
        store.StaleGrantList = [beforeBinding];
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "GrantBound"), BoundReplacement(), default)).Rows.Count);
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "BoundGrant"), [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
        store.StaleGrantList = null;
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Unbind"), [grant, owner, session, now, now], default)).First!.Value.Text("id"));
        var tombstone = store.Snapshot().Single(item => item.Id == index.Id);
        Assert.IsNull(tombstone.Data.OptionalText("grant_id"));
        lists = store.GrantListReads;
        Assert.AreEqual(0, (await gateway.Query(external, [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "BoundGrant"), [issuer, subject, owner, now, now], default)).Rows.Count);
        Assert.AreEqual(lists, store.GrantListReads);
        Assert.IsTrue(await store.Commit([new(tombstone, true)], default));
        store.SubjectGrantSnapshot = [staleGrant];
        store.StalePointReads = new Dictionary<string, CosmosItem> { [staleGrant.Id] = staleGrant };
        Assert.AreEqual(0, (await gateway.Query(external, [issuer, subject, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "BoundGrant"), [issuer, subject, owner, now, now], default)).Rows.Count);
        Assert.AreEqual(replacement, (await gateway.Query(SqlText("McpSql", "GrantBound"), BoundReplacement(), default)).First!.Value.Text("id"));
        Assert.AreEqual(owner, (await gateway.Query(external, [issuer, subject, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(replacement, (await gateway.Query(SqlText("McpSql", "BoundGrant"), [issuer, subject, owner, now, now], default)).First!.Value.Text("id"));
    }

    [TestMethod]
    public async Task Mcp_static_bearer_point_reads_survive_stale_grant_lists_and_revoke_atomically()
    {
        var store = new FakeCosmosStore { HideGrantList = true };
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var grant = TokenService.NewId(); var bound = TokenService.NewId();
        var hash = TokenService.Hash("static"); var boundHash = TokenService.Hash("bound");
        var issuer = "https://issuer.test/tenant"; var subject = TokenService.Hash("subject");
        object?[] Static(string id, string tokenHash) => [id, owner, trip, session, tokenHash, "write", now, expiry, owner, trip, session, owner, now];
        object?[] Bound(string id, string tokenHash) => [id, owner, trip, session, tokenHash, "read", now, expiry, owner, trip, session, owner, now,
            issuer, subject, issuer, subject, now, now];
        store.Conflicts = 1;
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Grant"), Static(grant, hash), default)).First!.Value.Text("id"));
        Assert.AreEqual(bound, (await gateway.Query(SqlText("McpSql", "GrantBound"), Bound(bound, boundHash), default)).First!.Value.Text("id"));
        var index = store.Snapshot().Single(item => item.Type == "grant-token" && item.Id == GrantIndexId(hash));
        Assert.AreEqual(grant, index.Data.Text("grant_id"));
        Assert.AreEqual(trip, index.Data.Text("trip_id"));
        Assert.AreEqual(trip, index.TripId);
        Assert.AreEqual(bound, store.Snapshot().Single(item => item.Id == GrantIndexId(boundHash)).Data.Text("grant_id"));
        var lists = store.GrantListReads;
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual("read", (await gateway.Query(SqlText("McpSql", "Authenticate"), [boundHash, now, now], default)).First!.Value.Text("scope"));
        Assert.AreEqual(lists, store.GrantListReads);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Grant"), Static(TokenService.NewId(), hash), default)).Rows.Count);
        Assert.AreEqual(2, store.Snapshot().Count(item => item.Type == "grant"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Revoke"), [now, grant, TokenService.NewId()], default)).Rows.Count);
        Assert.IsNotNull(store.Snapshot().SingleOrDefault(item => item.Id == index.Id));
        var activeGrant = store.Snapshot().Single(item => item.Type == "grant" && item.Data.Text("id") == grant);
        var activeSession = store.Snapshot().Single(item => item.Type == "session");
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Revoke"), [now, grant, owner], default)).First!.Value.Text("id"));
        Assert.IsNull(store.Snapshot().SingleOrDefault(item => item.Id == index.Id));
        Assert.IsNotNull(store.Snapshot().Single(item => item.Id == GrantIndexId(boundHash)));
        store.StalePointReads = new Dictionary<string, CosmosItem>
        {
            [index.Id] = index,
            [activeGrant.Id] = activeGrant,
            [activeSession.Id] = activeSession
        };
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(SqlText("McpSql", "Authenticate"), [boundHash, now, now], default)).Rows.Count);
        store.HideGrantList = false;
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(Sql.RevokeSession, [now, owner, session, owner], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [boundHash, now, now], default)).Rows.Count);
        Assert.IsNotNull(store.Snapshot().SingleOrDefault(item => item.Id == GrantIndexId(boundHash)));
    }

    [TestMethod]
    public async Task Mcp_static_bearer_legacy_fallback_and_expiry_remain_safe()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2026-12-21T01:00:00Z";
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        var legacy = TokenService.NewId(); var legacyHash = TokenService.Hash("legacy");
        var indexed = TokenService.NewId(); var indexedHash = TokenService.Hash("indexed");
        object?[] Grant(string id, string hash) => [id, owner, trip, session, hash, "read", now, expiry, owner, trip, session, owner, now];
        await gateway.Query(SqlText("McpSql", "Grant"), Grant(legacy, legacyHash), default);
        await gateway.Query(SqlText("McpSql", "Grant"), Grant(indexed, indexedHash), default);
        var legacyIndex = store.Snapshot().Single(item => item.Id == GrantIndexId(legacyHash));
        Assert.IsTrue(await store.Commit([new(legacyIndex, true)], default));
        var lists = store.GrantListReads;
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [legacyHash, now, now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(lists + 1, store.GrantListReads);
        store.HideGrantList = true;
        lists = store.GrantListReads;
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [indexedHash, expiry, now], default)).Rows.Count);
        Assert.AreEqual(lists, store.GrantListReads);
        Assert.IsNotNull(store.Snapshot().SingleOrDefault(item => item.Id == GrantIndexId(indexedHash)));
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [legacyHash, now, now], default)).Rows.Count);
        Assert.AreEqual(lists + 1, store.GrantListReads);
        var legacyGrant = store.Snapshot().Single(item => item.Type == "grant" && item.Data.Text("id") == legacy);
        Assert.AreEqual(legacy, (await gateway.Query(SqlText("McpSql", "Revoke"), [now, legacy, owner], default)).First!.Value.Text("id"));
        store.StaleGrantList = [legacyGrant];
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [legacyHash, now, now], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Mcp_revoke_never_deletes_an_index_owned_by_another_grant()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var grant = TokenService.NewId(); var other = TokenService.NewId();
        var hash = TokenService.Hash("static"); var otherHash = TokenService.Hash("other");
        object?[] Grant(string id, string tokenHash) => [id, owner, trip, session, tokenHash, "read", now, expiry, owner, trip, session, owner, now];
        await gateway.Query(SqlText("McpSql", "Grant"), Grant(grant, hash), default);
        await gateway.Query(SqlText("McpSql", "Grant"), Grant(other, otherHash), default);
        var index = store.Snapshot().Single(item => item.Id == GrantIndexId(hash));
        Assert.IsTrue(await store.Commit([new(index with { Data = JsonSerializer.SerializeToElement(new { grant_id = other, trip_id = trip }) })], default));
        Assert.AreEqual(0, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, now, now], default)).Rows.Count);
        Assert.AreEqual(grant, (await gateway.Query(SqlText("McpSql", "Revoke"), [now, grant, owner], default)).First!.Value.Text("id"));
        Assert.AreEqual(other, store.Snapshot().Single(item => item.Id == index.Id).Data.Text("grant_id"));
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [otherHash, now, now], default)).First!.Value.Text("actor_id"));
    }

    [TestMethod]
    public async Task Registry_covers_each_public_sql_constant_and_its_exact_arity()
    {
        var gateway = new CosmosGateway(new FakeCosmosStore());
        foreach (var type in new[] { ("Sql", "Travel.Api.Data"), ("ImportSql", "Travel.Api.Data"), ("IntegrationSql", "Travel.Api.Data"),
            ("TemplateItinerarySql", "Travel.Api"),
            ("M03Sql", "Travel.Api"), ("M04Sql", "Travel.Api"), ("McpSql", "Travel.Api"), ("M07Sql", "Travel.Api") })
        {
            var sqlType = typeof(MultiTrip).Assembly.GetType(type.Item2 + "." + type.Item1)!;
            foreach (var field in sqlType.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
            {
                if (!field.IsLiteral || field.IsPrivate) continue;
                var sql = (string)field.GetRawConstantValue()!;
                Assert.IsTrue(CosmosGateway.IsSupported(sql), type.Item1 + "." + field.Name);
                var count = sql.Count(character => character == '?');
                Assert.IsTrue(CosmosGateway.IsSupported(sql, count), type.Item1 + "." + field.Name + " arity");
                await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(sql, Enumerable.Repeat<object?>(null, count + 1).ToArray(), default));
            }
        }
    }

    [TestMethod]
    public async Task Oidc_sign_in_creates_only_sessions_for_existing_linked_users()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        var subject = TokenService.Hash("oidc:synthetic-subject");
        var signIn = SqlText("M04Sql", "IdentitySignIn");
        object?[] Args(string id, string token) => [id, TokenService.Hash(token), TokenService.Hash("csrf"), expiry, now, "oidc", subject, id, TokenService.Hash(token)];
        Assert.AreEqual(0, (await gateway.Query(signIn, Args(TokenService.NewId(), "first"), default)).Rows.Count);
        var link = SqlText("M04Sql", "IdentityLink");
        var linked = (await gateway.Query(link, [TokenService.NewId(), owner, "oidc", subject, now, "oidc", subject, owner, "oidc"], default)).First;
        Assert.IsNotNull(linked);
        var session = TokenService.NewId();
        var signed = (await gateway.Query(signIn, Args(session, "second"), default)).First!.Value;
        Assert.AreEqual(owner, signed.Text("user_id"));
        Assert.AreEqual(session, signed.Text("id"));
        Assert.AreEqual(owner, (await gateway.Query(Sql.Session, [TokenService.Hash("second"), now], default)).First!.Value.Text("user_id"));
        Assert.AreEqual(0, (await gateway.Query(signIn, Args(session, "third"), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(signIn, Args(TokenService.NewId(), "second"), default)).Rows.Count);
        var unlink = SqlText("M04Sql", "IdentityUnlink");
        Assert.IsTrue((await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).First!.Value.Boolean("linked"));
        Assert.AreEqual(0, (await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "oidc-unlink"));
        Assert.AreEqual(0, (await gateway.Query(signIn, Args(TokenService.NewId(), "fourth"), default)).Rows.Count);
        var revision = store.Snapshot().Single(item => item.Type == "coordinator").Data.GetProperty("revision").GetInt64();
        Assert.AreEqual(0, (await gateway.Query(unlink, [TokenService.NewId(), owner, "unknown", now], default)).Rows.Count);
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "oidc-generation" && item.Data.GetProperty("provider").GetString() == "unknown"));
        Assert.AreEqual(revision, store.Snapshot().Single(item => item.Type == "coordinator").Data.GetProperty("revision").GetInt64());
    }

    [TestMethod]
    public async Task Oidc_continuations_are_consumed_once_and_unlink_invalidates_outstanding_flows()
    {
        var gateway = new CosmosGateway(new FakeCosmosStore());
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, trip, session, TokenService.Hash("recovery"), now, expiry);
        var flow = TokenService.NewToken();
        var subject = TokenService.Hash("oidc:synthetic-subject");
        var create = SqlText("M04Sql", "ContinuationCreate");
        var bind = SqlText("M04Sql", "ContinuationBind");
        var complete = SqlText("M04Sql", "ContinuationComplete");
        var unlink = SqlText("M04Sql", "IdentityUnlink");
        object?[] Create(string value) => [TokenService.Hash(value), owner, "oidc", session, expiry, now, owner, "oidc", session, owner, now];
        object?[] Bind(string value) => [subject, TokenService.NewId(), expiry, TokenService.Hash(value), owner, "oidc", session, now, owner, "oidc"];
        object?[] Complete(string value) => [now, "oidc", subject, owner, "oidc", subject, owner, "oidc", TokenService.Hash(value), owner, "oidc", session, subject, now, session, owner, now, owner, "oidc"];
        Assert.IsNotNull((await gateway.Query(create, Create(flow), default)).First);
        Assert.IsNotNull((await gateway.Query(bind, Bind(flow), default)).First);
        Assert.AreEqual("linked", (await gateway.Query(complete, Complete(flow), default)).First!.Value.Text("result"));
        Assert.AreEqual(0, (await gateway.Query(complete, Complete(flow), default)).Rows.Count);
        var pending = TokenService.NewToken();
        Assert.IsNotNull((await gateway.Query(create, Create(pending), default)).First);
        Assert.IsNotNull((await gateway.Query(bind, Bind(pending), default)).First);
        Assert.IsTrue((await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).First!.Value.Boolean("linked"));
        Assert.AreEqual(0, (await gateway.Query(complete, Complete(pending), default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(complete, Complete(flow), default)).Rows.Count);
        var identities = await gateway.Query(SqlText("M04Sql", "Identities"), [owner], default);
        Assert.AreEqual(0, identities.Rows.Count);
    }

    [TestMethod]
    public async Task Oidc_cleanup_and_unlink_stay_within_cosmos_transaction_limits()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, TokenService.NewId(), session, TokenService.Hash("recovery"), now, expiry);
        var expired = Enumerable.Range(0, 120).Select(index => new CosmosWrite(new CosmosItem("oidc-continuation-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("expired-" + index))).ToLowerInvariant(),
            "oidc-continuation", null, JsonSerializer.SerializeToElement(new { id = "expired-" + index, user_id = owner, provider = "oidc",
                session_id = session, expires_at = "2020-01-01T00:00:00Z", created_at = now, generation = "initial" })))).ToArray();
        Assert.IsTrue(await store.Commit(expired[..60], default));
        Assert.IsTrue(await store.Commit(expired[60..], default));
        store.BatchSizes.Clear();
        var flow = TokenService.NewToken();
        var create = SqlText("M04Sql", "ContinuationCreate");
        var bind = SqlText("M04Sql", "ContinuationBind");
        var subject = TokenService.Hash("oidc:synthetic-subject");
        Assert.IsNotNull((await gateway.Query(create, [TokenService.Hash(flow), owner, "oidc", session, expiry, now, owner, "oidc", session, owner, now], default)).First);
        Assert.AreEqual(100, store.BatchSizes.Last());
        Assert.AreEqual(1, store.ContinuationQueries);
        Assert.AreEqual(0, store.ContinuationListReads);
        store.BatchSizes.Clear();
        var unlink = SqlText("M04Sql", "IdentityUnlink");
        Assert.IsFalse((await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).First!.Value.Boolean("linked"));
        Assert.IsTrue(store.BatchSizes.Last() <= 100);
        Assert.AreEqual(0, (await gateway.Query(bind, [subject, TokenService.NewId(), expiry, TokenService.Hash(flow), owner, "oidc", session, now, owner, "oidc"], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Cosmos_active_continuation_query_reads_past_empty_pages()
    {
        var method = typeof(CosmosStore).GetMethod("HasAnyPage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var pages = new Queue<bool>([false, false, true, false]);
        var found = await (Task<bool>)method.Invoke(null, [new Func<bool>(() => pages.Count > 0),
            new Func<CancellationToken, Task<bool>>(_ => Task.FromResult(pages.Dequeue())), default(CancellationToken)])!;
        Assert.IsTrue(found);
        Assert.AreEqual(1, pages.Count);
        pages = new Queue<bool>([false, false]);
        found = await (Task<bool>)method.Invoke(null, [new Func<bool>(() => pages.Count > 0),
            new Func<CancellationToken, Task<bool>>(_ => Task.FromResult(pages.Dequeue())), default(CancellationToken)])!;
        Assert.IsFalse(found);
    }

    [TestMethod]
    public void Cosmos_continuation_queries_and_projections_use_indexed_fields()
    {
        var expired = typeof(CosmosStore).GetMethod("ExpiredContinuationQuery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var active = typeof(CosmosStore).GetMethod("ActiveContinuationQuery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var expiry = (QueryDefinition)expired.Invoke(null, ["user", "oidc", "now", 98])!;
        var current = (QueryDefinition)active.Invoke(null, ["user", "oidc", "generation", "now"])!;
        StringAssert.Contains(expiry.QueryText, "SELECT TOP @limit");
        StringAssert.Contains(expiry.QueryText, "c.oidcUserId = @user");
        StringAssert.Contains(expiry.QueryText, "c.oidcProvider = @provider");
        StringAssert.Contains(expiry.QueryText, "c.oidcExpiresAt < @now");
        StringAssert.Contains(current.QueryText, "c.oidcGeneration = @generation");
        StringAssert.Contains(current.QueryText, "c.oidcExpiresAt > @now");
        StringAssert.Contains(current.QueryText, "NOT IS_DEFINED(c.oidcConsumedAt)");
        CollectionAssert.AreEqual(new[] { ("@limit", (object)98), ("@type", (object)"oidc-continuation"), ("@user", (object)"user"),
            ("@provider", (object)"oidc"), ("@now", (object)"now") }, expiry.GetQueryParameters().ToArray());
        CollectionAssert.AreEqual(new[] { ("@limit", (object)1), ("@type", (object)"oidc-continuation"), ("@user", (object)"user"),
            ("@provider", (object)"oidc"), ("@generation", (object)"generation"), ("@now", (object)"now") }, current.GetQueryParameters().ToArray());
        var encode = typeof(CosmosStore).GetMethod("Encode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var data = JsonSerializer.SerializeToElement(new { user_id = "user", provider = "oidc", expires_at = "expiry", generation = "generation", consumed_at = (string?)null });
        var encoded = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("id", "oidc-continuation", null, data)])!;
        Assert.AreEqual("user", encoded["oidcUserId"]);
        Assert.AreEqual("oidc", encoded["oidcProvider"]);
        Assert.AreEqual("expiry", encoded["oidcExpiresAt"]);
        Assert.AreEqual("generation", encoded["oidcGeneration"]);
        Assert.IsFalse(encoded.ContainsKey("oidcConsumedAt"));
        data = JsonSerializer.SerializeToElement(new { user_id = "user", provider = "oidc", expires_at = "expiry", generation = "generation", consumed_at = "consumed" });
        encoded = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("id", "oidc-continuation", null, data)])!;
        Assert.AreEqual("consumed", encoded["oidcConsumedAt"]);
    }

    [TestMethod]
    public async Task Oidc_noop_unlink_rechecks_the_coordinator_after_concurrent_linking()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, TokenService.NewId(), TokenService.NewId(), TokenService.Hash("recovery"), now, expiry);
        var subject = TokenService.Hash("oidc:synthetic-subject");
        var link = SqlText("M04Sql", "IdentityLink");
        var calls = 0;
        store.OnActiveContinuation = async () =>
        {
            calls++;
            Assert.IsNotNull((await gateway.Query(link, [TokenService.NewId(), owner, "oidc", subject, now, "oidc", subject, owner, "oidc"], default)).First);
        };
        var unlink = SqlText("M04Sql", "IdentityUnlink");
        var result = (await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).First;
        Assert.IsTrue(result!.Value.Boolean("linked"));
        Assert.AreEqual(1, calls);
        Assert.AreEqual(0, (await gateway.Query(SqlText("M04Sql", "Identities"), [owner], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Oidc_noop_unlink_retries_when_a_stale_query_misses_a_concurrent_continuation()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        var expiry = "2027-01-01T00:00:00Z";
        await Bootstrap(gateway, owner, TokenService.NewId(), session, TokenService.Hash("recovery"), now, expiry);
        var stale = store.Snapshot().Single(item => item.Type == "coordinator");
        var flow = TokenService.NewToken();
        var create = SqlText("M04Sql", "ContinuationCreate");
        store.HideActiveContinuationOnce = true;
        store.OnActiveContinuation = async () =>
        {
            var result = await gateway.Query(create, [TokenService.Hash(flow), owner, "oidc", session, expiry, now, owner, "oidc", session, owner, now], default);
            Assert.IsNotNull(result.First);
            store.StaleCoordinatorOnce = stale;
        };
        var unlink = SqlText("M04Sql", "IdentityUnlink");
        var result = (await gateway.Query(unlink, [TokenService.NewId(), owner, "oidc", now], default)).First;
        Assert.IsFalse(result!.Value.Boolean("linked"));
        var generation = store.Snapshot().Single(item => item.Type == "oidc-generation");
        Assert.AreNotEqual("initial", generation.Data.GetProperty("generation").GetString());
        Assert.AreEqual(0, (await gateway.Query(SqlText("M04Sql", "ContinuationBind"),
            [TokenService.Hash("oidc:synthetic-subject"), TokenService.NewId(), expiry, TokenService.Hash(flow), owner, "oidc", session, now, owner, "oidc"], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Cosmos_template_adapter_copy_is_atomic_and_uses_the_existing_source()
    {
        var store = new FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z";
        await Bootstrap(gateway, owner, trip, TokenService.NewId(), TokenService.Hash("recovery"), now, "2027-01-01T00:00:00Z");
        var target = TokenService.NewId();
        var tripCreate = SqlText("M03Sql", "TripCreate");
        var sourceSql = SqlText("TemplateItinerarySql", "Source");
        var itinerarySql = SqlText("ImportSql", "Itinerary", "Travel.Api.Data");
        await gateway.Query(tripCreate, [TokenService.NewId(), owner, target, "Target", "target", "2027-05-10", "2027-05-11", now, "target"], default);
        var adapter = new TripTemplateItinerary(gateway);
        var entries = new[] { new TemplateEntry("First", 0, 1), new TemplateEntry("Second", 1, 2) };
        await adapter.CopyAsync(target, entries, default);
        var source = (await gateway.Query(sourceSql, [target], default)).First!.Value.Text("id");
        await adapter.CopyAsync(target, entries, default);
        Assert.AreEqual(source, (await gateway.Query(sourceSql, [target], default)).First!.Value.Text("id"));
        var rows = (await gateway.Query(itinerarySql, [target], default)).Rows;
        Assert.AreEqual(2, rows.Count);
        CollectionAssert.AreEqual(new[] { "First", "Second" }, rows.Select(row => row.Text("title")).ToArray());
        var freshness = SqlText("M07Sql", "Freshness");
        await gateway.Query(freshness, [TokenService.NewId(), 1, 60, null, now, target, "template", owner], default);
        var sourceView = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [target, "template"], default)).First!.Value;
        Assert.AreEqual(1L, sourceView.Number("freshness_stale"));
        Assert.AreEqual(60L, sourceView.Number("freshness_max_age_seconds"));
        await gateway.Query(SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [now, now, target, "template", target, owner], default);
        sourceView = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [target, "template"], default)).First!.Value;
        Assert.AreEqual(0L, sourceView.Number("freshness_stale"));
        Assert.AreEqual(now, sourceView.Text("checked_at"));
        var failed = TokenService.NewId();
        await gateway.Query(tripCreate, [TokenService.NewId(), owner, failed, "Failed", "failed", "2027-05-10", "2027-05-11", now, "failed"], default);
        store.FailTemplateCopy = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => adapter.CopyAsync(failed, [new("Third", 0, 3)], default));
        Assert.AreEqual(0, (await gateway.Query(itinerarySql, [failed], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(sourceSql, [failed], default)).Rows.Count);
        Assert.AreEqual(2, (await gateway.Query(itinerarySql, [target], default)).Rows.Count);
    }

    private static string SqlText(string type, string field, string space = "Travel.Api") =>
        (string)typeof(MultiTrip).Assembly.GetType(space + "." + type)!.GetField(field, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    private static string GrantIndexId(string hash) =>
        "grant-token-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash))).ToLowerInvariant();

    private static async Task<JsonElement> Bootstrap(CosmosGateway gateway, string owner, string trip, string session, string recovery, string now, string expiry)
    {
        var row = (await gateway.Query(Sql.Bootstrap, [TokenService.NewId(), owner, trip, recovery, TokenService.Hash("owner-session"), session, TokenService.Hash("owner-csrf"),
            "Synthetic owner", expiry, expiry, "Synthetic trip", "family", recovery, now], default)).First;
        return row ?? default;
    }

    private static async Task Invite(CosmosGateway gateway, string id, string trip, string owner, string? target, string role, string hash, string now, string expiry) =>
        Assert.AreEqual(1, (await gateway.Query(Sql.Invite, [id, trip, owner, target, role, hash, expiry, now, trip, owner, target, target, target, role, trip, target, trip, target, trip, target, now], default)).Rows.Count);

    internal sealed class FakeCosmosStore : ICosmosStore
    {
        private readonly ConcurrentDictionary<string, CosmosItem> items;
        private readonly SemaphoreSlim gate = new(1, 1);
        private int revision;
        private ApprovalReadBarrier? approvalBarrier;
        public FakeCosmosStore(ConcurrentDictionary<string, CosmosItem>? shared = null) { items = shared ?? new(); }
        public bool Available { get; set; } = true;
        public int Conflicts { get; set; }
        public bool FailTemplateCopy { get; set; }
        public bool HideGrantList { get; set; }
        public IReadOnlyList<CosmosItem>? StaleGrantList { get; set; }
        public IReadOnlyList<CosmosItem>? SubjectGrantSnapshot { get; set; }
        public bool FailSubjectConsistency { get; set; }
        public IReadOnlyDictionary<string, CosmosItem>? StalePointReads { get; set; }
        public bool FailMemberships { get; set; }
        public bool FailMembershipArgument { get; set; }
        public int Reads { get; private set; }
        public int EtagReads { get; private set; }
        public int CalendarPageListReads { get; private set; }
        public int GrantListReads { get; private set; }
        public int MembershipReads { get; private set; }
        public int MembershipListReads { get; private set; }
        public int TripItListReads { get; private set; }
        public int TripItIndexReads { get; private set; }
        public int ContinuationQueries { get; private set; }
        public int ContinuationListReads { get; private set; }
        public int ActiveContinuationQueries { get; private set; }
        public Func<Task>? OnActiveContinuation { get; set; }
        public bool HideActiveContinuationOnce { get; set; }
        public CosmosItem? StaleCoordinatorOnce { get; set; }
        public int Commits { get; private set; }
        public int RejectedCommits { get; private set; }
        public List<int> BatchSizes { get; } = [];
        public bool ApprovalReadsOverlapped => approvalBarrier?.Overlapped ?? false;
        public List<(CosmosCollaborationQuery Query, int Limit, int Returned)> CollaborationReads { get; } = [];
        public List<(string Type, string? Trip)> ListReads { get; } = [];
        public Func<IReadOnlyList<CosmosWrite>, Task>? BeforeCommit { get; set; }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(Available);
        public Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, CancellationToken token) => Etags(ids, null, token);
        public Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, string? calendarTrip, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            EtagReads++;
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => ids.Contains(item.Id, StringComparer.Ordinal) ||
                calendarTrip is not null && item.Type == "import-calendar-page" && item.TripId == calendarTrip)
                .Select(item => new CosmosItem(item.Id, item.Type, item.TripId, JsonSerializer.SerializeToElement(new { }), item.ETag)).ToArray());
        }
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Get(id, false, token);
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token) => Get(id, true, token);

        private async Task<CosmosItem?> Get(string id, bool strong, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            Reads++;
            if (id.StartsWith("coordinator-", StringComparison.Ordinal) && StaleCoordinatorOnce is { } stale)
            {
                StaleCoordinatorOnce = null;
                return stale;
            }
            var item = !strong && StalePointReads?.TryGetValue(id, out var old) == true ? old : items.GetValueOrDefault(id);
            if (approvalBarrier is { } barrier) await barrier.Wait(item, token);
            return item;
        }
        public void HoldApprovalReads(string approvalId, int participants) => approvalBarrier = new(approvalId, participants);
        public Task<bool> Exists(string id, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            return Task.FromResult(items.ContainsKey(id));
        }
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            ListReads.Add((type, tripId));
            if (type == "grant") GrantListReads++;
            if (type == "member") MembershipListReads++;
            if (type is "tripit-state" or "tripit-draft") TripItListReads++;
            if (type == "import-calendar-page") CalendarPageListReads++;
            if (type == "oidc-continuation") ContinuationListReads++;
            if (type == "grant" && StaleGrantList is { } stale) return Task.FromResult(stale);
            if (type == "grant" && HideGrantList) return Task.FromResult<IReadOnlyList<CosmosItem>>([]);
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray());
        }
        public Task<IReadOnlyList<CosmosItem>> SubjectGrants(CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            if (FailSubjectConsistency) throw new ArgumentException("Strong consistency is unavailable.");
            ListReads.Add(("grant", null));
            GrantListReads++;
            return Task.FromResult(SubjectGrantSnapshot ?? items.Values.Where(item => item.Type == "grant").ToArray());
        }
        public Task<IReadOnlyList<CosmosItem>> TripItOlder(string type, string trip, string owner, long generation, int limit, CancellationToken token)
        {
            TripItIndexReads++;
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && item.TripId == trip &&
                item.Data.Text("owner_id") == owner && item.Data.Number("generation") < generation)
                .OrderBy(item => item.Id, StringComparer.Ordinal).Take(limit).ToArray());
        }
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token)
        {
            MembershipReads++;
            if (!Available || FailMemberships) throw new DataUnavailableException();
            if (FailMembershipArgument) throw new ArgumentException("Consistency level is not supported.");
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" &&
                item.Data.Text("user_id") == user).ToArray());
        }
        public Task<IReadOnlyList<CosmosItem>> ExpiredOidcContinuations(string user, string provider, string now, int limit, CancellationToken token)
        {
            ContinuationQueries++;
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "oidc-continuation" &&
                item.Data.GetProperty("user_id").GetString() == user && item.Data.GetProperty("provider").GetString() == provider &&
                string.CompareOrdinal(item.Data.GetProperty("expires_at").GetString(), now) < 0).Take(limit).ToArray());
        }
        public async Task<bool> HasActiveOidcContinuation(string user, string provider, string generation, string now, CancellationToken token)
        {
            ActiveContinuationQueries++;
            if (OnActiveContinuation is { } hook) { OnActiveContinuation = null; await hook(); }
            if (HideActiveContinuationOnce) { HideActiveContinuationOnce = false; return false; }
            return items.Values.Any(item => item.Type == "oidc-continuation" && item.Data.GetProperty("user_id").GetString() == user &&
                item.Data.GetProperty("provider").GetString() == provider && item.Data.GetProperty("generation").GetString() == generation &&
                string.CompareOrdinal(item.Data.GetProperty("expires_at").GetString(), now) > 0 &&
                (!item.Data.TryGetProperty("consumed_at", out var consumed) || consumed.ValueKind == JsonValueKind.Null));
        }
        public Task<IReadOnlyList<CosmosItem>> Collaboration(CosmosCollaborationQuery query, string? tripId, string? actorId,
            IReadOnlyList<string>? commandIds, int limit, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            Assert.IsTrue(limit is >= 1 and <= 40);
            var rows = query switch
            {
                CosmosCollaborationQuery.Commands => items.Values.Where(item => item.Type == "collaboration" && item.TripId == tripId &&
                    item.Data.OptionalText("actor_id") == actorId).OrderBy(item => item.Data.Text("created_at"), StringComparer.Ordinal)
                    .ThenBy(item => item.Data.Text("id"), StringComparer.Ordinal).Take(limit).ToArray(),
                CosmosCollaborationQuery.Remaining => items.Values.Where(item => item.Type == "collaboration" && item.TripId == tripId &&
                    item.Data.OptionalText("actor_id") == actorId).Take(1).ToArray(),
                CosmosCollaborationQuery.Conflicts => items.Values.Where(item => item.Type == "conflict" &&
                    commandIds!.Contains(item.Data.Text("command_id"), StringComparer.Ordinal)).ToArray(),
                _ => throw new ArgumentOutOfRangeException(nameof(query))
            };
            CollaborationReads.Add((query, limit, rows.Length));
            return Task.FromResult<IReadOnlyList<CosmosItem>>(rows);
        }
        public async Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            if (!Available) throw new DataUnavailableException();
            if (BeforeCommit is { } before) await before(writes);
            await gate.WaitAsync(token);
            try
            {
                Commits++; BatchSizes.Add(writes.Count);
                if (Conflicts > 0) { Conflicts--; return false; }
                if (FailTemplateCopy && writes.Any(write => write.Item.Type == "template-itinerary" &&
                    write.Item.Data.GetProperty("entries").GetArrayLength() > 0))
                { FailTemplateCopy = false; throw new DataUnavailableException(); }
                if (writes.Any(write => items.GetValueOrDefault(write.Item.Id)?.ETag != write.Item.ETag)) { RejectedCommits++; return false; }
                foreach (var write in writes)
                    if (write.Delete) items.TryRemove(write.Item.Id, out _);
                    else items[write.Item.Id] = write.Item with { ETag = (++revision).ToString() };
                return true;
            }
            finally { gate.Release(); }
        }
        public CosmosItem[] Snapshot() => items.Values.ToArray();

        private sealed class ApprovalReadBarrier(string approvalId, int participants)
        {
            private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int reads;
            public bool Overlapped => reached.Task.IsCompletedSuccessfully;

            public async Task Wait(CosmosItem? item, CancellationToken token)
            {
                if (item?.Type != "approval" || item.Data.Text("id") != approvalId) return;
                var position = Interlocked.Increment(ref reads);
                if (position > participants) return;
                if (position == participants) reached.TrySetResult();
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
        }
    }
}
