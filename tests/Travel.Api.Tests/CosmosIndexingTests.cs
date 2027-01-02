using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosIndexingTests
{
    [TestMethod]
    public void TripIt_cleanup_queries_use_indexed_owner_generation_and_limit()
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var query = (QueryDefinition)typeof(CosmosStore).GetMethod("TripItCleanupQuery", flags)!.Invoke(null, ["tripit-state", "trip", "owner", 2L, 25])!;
        StringAssert.Contains(query.QueryText, "c.type = @type AND c.tripId = @trip AND c.tripitOwnerId = @owner AND c.tripitGeneration < @generation");
        StringAssert.Contains(query.QueryText, "TOP @limit");
        CollectionAssert.AreEquivalent(new[] { ("@limit", (object)25), ("@type", (object)"tripit-state"), ("@trip", (object)"trip"),
            ("@owner", (object)"owner"), ("@generation", (object)"00000000000000000002") }, query.GetQueryParameters().ToArray());
        var legacy = (QueryDefinition)typeof(CosmosStore).GetMethod("TripItLegacyQuery", flags)!.Invoke(null, ["tripit-draft", "trip"])!;
        StringAssert.Contains(legacy.QueryText, "NOT IS_DEFINED(c.tripitOwnerId)");
        var encode = typeof(CosmosStore).GetMethod("Encode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new { owner_id = "owner", generation = 2 });
        var item = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("id", "tripit-draft", "trip", data)])!;
        Assert.AreEqual("owner", item["tripitOwnerId"]);
        Assert.AreEqual("00000000000000000002", item["tripitGeneration"]);
    }

    [TestMethod]
    public void Policy_matches_every_reminder_query_shape_without_indexing_private_data()
    {
        var policy = CosmosIndexing.CreatePolicy();
        Assert.IsTrue(policy.Automatic);
        Assert.AreEqual(IndexingMode.Consistent, policy.IndexingMode);
        CollectionAssert.AreEqual(new[] { "/*" }, policy.IncludedPaths.Select(path => path.Path).ToArray());
        CollectionAssert.AreEqual(new[] { "/data/?" }, policy.ExcludedPaths.Select(path => path.Path).ToArray());
        var indexes = policy.CompositeIndexes.Select(index => string.Join(",", index.Select(path => path.Path))).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            "/type,/reminderState,/reminderDueAt,/reminderId",
            "/type,/reminderState,/reminderClaimedAt,/reminderId",
            "/type,/tripId,/reminderState,/reminderDueAt,/reminderId",
            "/type,/tripId,/reminderState,/reminderClaimedAt,/reminderId",
            "/type,/tripId,/collaborationActor,/collaborationCreatedAt,/collaborationId",
            "/type,/tripId,/tripitOwnerId,/tripitGeneration"
        }, indexes);
        Assert.IsTrue(policy.CompositeIndexes.SelectMany(index => index).All(path => path.Order == CompositePathSortOrder.Ascending));
        Assert.IsFalse(CosmosIndexing.Apply(new ContainerProperties("data", "/partitionKey") { IndexingPolicy = policy }));
    }

    [TestMethod]
    public void Retained_default_container_gets_missing_indexes_idempotently_and_preserves_unrelated_policy()
    {
        var properties = new ContainerProperties("data", "/partitionKey");
        properties.IndexingPolicy = new IndexingPolicy { Automatic = true, IndexingMode = IndexingMode.Consistent };
        properties.IndexingPolicy.IncludedPaths.Clear();
        properties.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = "/*" });
        properties.IndexingPolicy.ExcludedPaths.Clear();
        properties.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = "/_etag/?" });
        var unrelated = new Collection<CompositePath>
        {
            new() { Path = "/other", Order = CompositePathSortOrder.Descending },
            new() { Path = "/id", Order = CompositePathSortOrder.Ascending }
        };
        properties.IndexingPolicy.CompositeIndexes.Add(unrelated);

        Assert.IsTrue(CosmosIndexing.Apply(properties));
        Assert.HasCount(7, properties.IndexingPolicy.CompositeIndexes);
        Assert.IsTrue(properties.IndexingPolicy.CompositeIndexes.Contains(unrelated));
        Assert.IsTrue(properties.IndexingPolicy.ExcludedPaths.Any(path => path.Path == "/_etag/?"));
        Assert.IsTrue(properties.IndexingPolicy.ExcludedPaths.Any(path => path.Path == "/data/?"));
        Assert.IsFalse(CosmosIndexing.Apply(properties));
        Assert.HasCount(7, properties.IndexingPolicy.CompositeIndexes);
    }

    [TestMethod]
    public void Retained_container_repairs_conflicting_order_and_reenables_indexing()
    {
        var properties = new ContainerProperties("data", "/partitionKey") { IndexingPolicy = CosmosIndexing.CreatePolicy() };
        var wrong = properties.IndexingPolicy.CompositeIndexes[0];
        wrong[2].Order = CompositePathSortOrder.Descending;
        properties.IndexingPolicy.Automatic = false;
        properties.IndexingPolicy.IndexingMode = IndexingMode.None;
        Assert.IsTrue(CosmosIndexing.Apply(properties));
        Assert.IsTrue(properties.IndexingPolicy.Automatic);
        Assert.AreEqual(IndexingMode.Consistent, properties.IndexingPolicy.IndexingMode);
        Assert.HasCount(6, properties.IndexingPolicy.CompositeIndexes);
        Assert.IsTrue(properties.IndexingPolicy.CompositeIndexes[3].All(path => path.Order == CompositePathSortOrder.Ascending));
        Assert.IsFalse(CosmosIndexing.Apply(properties));
    }

    [TestMethod]
    public async Task Collaboration_queries_are_bounded_and_match_the_index_and_legacy_fallback()
    {
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        QueryDefinition Query(string name, params object?[] args) => (QueryDefinition)index.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args)!;
        var commands = Query("Query", CosmosCollaborationQuery.Commands, "trip", "actor", null, 40);
        StringAssert.Contains(commands.QueryText, "c.collaborationActor = @actor");
        StringAssert.Contains(commands.QueryText, "ORDER BY c.type ASC,c.tripId ASC,c.collaborationActor ASC,c.collaborationCreatedAt ASC,c.collaborationId ASC");
        var order = commands.QueryText.Split("ORDER BY ")[1].Split(',').Select(path => path.Trim().Split(' ')[0].Replace("c.", "/")).ToArray();
        Assert.IsTrue(CosmosIndexing.CreatePolicy().CompositeIndexes.Any(paths => paths.Select(path => path.Path).SequenceEqual(order)));
        CollectionAssert.AreEqual(new[] { ("@limit", (object)40), ("@type", (object)"collaboration"), ("@trip", (object)"trip"), ("@actor", (object)"actor") }, commands.GetQueryParameters().ToArray());
        var remaining = Query("Query", CosmosCollaborationQuery.Remaining, "trip", "actor", null, 40);
        Assert.IsFalse(remaining.QueryText.Contains("ORDER BY", StringComparison.Ordinal));
        Assert.AreEqual(1, remaining.GetQueryParameters().Single(item => item.Name == "@limit").Value);
        var conflicts = Query("Query", CosmosCollaborationQuery.Conflicts, null, null, new[] { "a", "b" }, 40);
        StringAssert.Contains(conflicts.QueryText, "ARRAY_CONTAINS(@ids,c.collaborationCommandId)");
        CollectionAssert.AreEqual(new[] { "a", "b" }, (string[])conflicts.GetQueryParameters().Single(item => item.Name == "@ids").Value);
        var legacy = Query("LegacyQuery", CosmosCollaborationQuery.Commands, "trip");
        StringAssert.Contains(legacy.QueryText, "c.tripId = @trip");
        StringAssert.Contains(legacy.QueryText, "NOT IS_DEFINED(c.collaborationActor)");
        Assert.IsFalse(legacy.QueryText.Contains("collaborationActor = @actor", StringComparison.Ordinal));
        var fallback = Query("LegacyQuery", CosmosCollaborationQuery.Conflicts, null);
        StringAssert.Contains(fallback.QueryText, "NOT IS_DEFINED(c.collaborationCommandId)");
        Assert.IsFalse(fallback.QueryText.Contains("c.tripId = @trip", StringComparison.Ordinal));
        var store = new CosmosStore(null!);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.Collaboration(CosmosCollaborationQuery.Commands, "trip", "actor", null, 41, default));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.Collaboration(CosmosCollaborationQuery.Commands, "trip", null, null, 40, default));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, null, 40, default));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, [""], 40, default));
        Assert.HasCount(0, await store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, [], 40, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.BackfillCollaboration(101, default));
    }

    [TestMethod]
    public void Collaboration_encoding_backfill_and_legacy_merge_preserve_private_data_and_ids()
    {
        var encode = typeof(CosmosStore).GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic)!;
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        var backfill = index.GetMethod("Backfill", BindingFlags.Static | BindingFlags.NonPublic)!;
        var match = index.GetMethod("LegacyMatch", BindingFlags.Static | BindingFlags.NonPublic)!;
        var merge = index.GetMethod("Merge", BindingFlags.Static | BindingFlags.NonPublic)!;
        var command = new CosmosItem("physical", "collaboration", "trip", JsonSerializer.SerializeToElement(new { id = "cmd", actor_id = "actor", created_at = "now", key = "private-key" }));
        var encoded = (Dictionary<string, string>)encode.Invoke(null, [command])!;
        Assert.AreEqual("actor", encoded["collaborationActor"]);
        Assert.AreEqual("now", encoded["collaborationCreatedAt"]);
        Assert.AreEqual("cmd", encoded["collaborationId"]);
        Assert.IsFalse(encoded.ContainsKey("key"));
        var raw = new Dictionary<string, string> { ["type"] = "collaboration", ["data"] = command.Data.GetRawText(), ["private"] = "keep" };
        Assert.IsTrue((bool)backfill.Invoke(null, [raw])!);
        Assert.AreEqual("keep", raw["private"]);
        Assert.AreEqual("actor", raw["collaborationActor"]);
        Assert.IsFalse((bool)backfill.Invoke(null, [raw])!);
        var conflict = new CosmosItem("conflict", "conflict", "another-trip", JsonSerializer.SerializeToElement(new { id = "conflict", command_id = "cmd" }));
        var encodedConflict = (Dictionary<string, string>)encode.Invoke(null, [conflict])!;
        Assert.AreEqual("cmd", encodedConflict["collaborationCommandId"]);
        Assert.IsFalse(encodedConflict.ContainsKey("collaborationActor"));
        Assert.IsTrue((bool)match.Invoke(null, [CosmosCollaborationQuery.Conflicts, conflict, "another-actor", new[] { "cmd" }])!);
        Assert.IsFalse((bool)match.Invoke(null, [CosmosCollaborationQuery.Conflicts, conflict, null, new[] { "other" }])!);
        Assert.IsTrue((bool)match.Invoke(null, [CosmosCollaborationQuery.Commands, command, "actor", null])!);
        Assert.IsFalse((bool)match.Invoke(null, [CosmosCollaborationQuery.Commands, command, "other", null])!);
        var second = new CosmosItem("second", "collaboration", "trip", JsonSerializer.SerializeToElement(new { id = "second", created_at = "later" }));
        var merged = (CosmosItem[])merge.Invoke(null, [new[] { second }, new[] { command, second }, 40])!;
        CollectionAssert.AreEqual(new[] { "second", "physical" }, merged.Select(item => item.Id).ToArray());
        Assert.HasCount(1, (CosmosItem[])merge.Invoke(null, [new[] { second }, new[] { command }, 1])!);
        var marker = new CosmosItem("physical", "collaboration-marker", null, JsonSerializer.SerializeToElement(new { marker = "hash" }));
        var encodedMarker = (Dictionary<string, string>)encode.Invoke(null, [marker])!;
        Assert.AreEqual("collaboration-marker", encodedMarker["type"]);
        Assert.IsFalse(encodedMarker.ContainsKey("tripId"));
        Assert.IsFalse(encodedMarker.ContainsKey("collaborationActor"));
        Assert.IsFalse(encodedMarker.ContainsKey("key"));
    }

    [TestMethod]
    public async Task Collaboration_query_boundaries_reject_empty_ids_and_invalid_limits_without_a_container()
    {
        var store = new CosmosStore(null!);
        foreach (var query in new[] { CosmosCollaborationQuery.Commands, CosmosCollaborationQuery.Remaining, CosmosCollaborationQuery.Conflicts })
        foreach (var limit in new[] { -1, 0, 41 })
        {
            var failure = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
                store.Collaboration(query, "trip", "actor", ["cmd"], limit, default));
            Assert.AreEqual("limit", failure.ParamName);
        }
        foreach (var query in new[] { CosmosCollaborationQuery.Commands, CosmosCollaborationQuery.Remaining })
        foreach (var (trip, actor) in new (string?, string?)[] { (null, "actor"), ("", "actor"), ("trip", null), ("trip", ""), ("", "") })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.Collaboration(query, trip, actor, null, 1, default));
            var failure = Assert.ThrowsExactly<TargetInvocationException>(() => Collaboration("Query", query, trip, actor, null, 1));
            Assert.IsInstanceOfType<ArgumentException>(failure.InnerException);
        }
        foreach (var ids in new IReadOnlyList<string>?[] { null, [""], ["valid", ""], new[] { "valid", null! }, Enumerable.Range(0, 41).Select(index => "cmd-" + index).ToArray() })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, ids, 40, default));
            var failure = Assert.ThrowsExactly<TargetInvocationException>(() => Collaboration("Query", CosmosCollaborationQuery.Conflicts, null, null, ids, 40));
            Assert.IsInstanceOfType<ArgumentException>(failure.InnerException);
        }
        Assert.HasCount(0, await store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, [], 1, default));
        Assert.HasCount(0, await store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, [], 40, default));
        foreach (var limit in new[] { -1, 0, 101 })
        {
            var failure = await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => store.BackfillCollaboration(limit, default));
            Assert.AreEqual("limit", failure.ParamName);
        }
    }

    [TestMethod]
    public void Collaboration_queries_keep_legacy_scopes_and_server_limits_separate_from_client_sorting()
    {
        var commands = Query("Query", CosmosCollaborationQuery.Commands, "trip", "actor", null, 1);
        var max = Query("Query", CosmosCollaborationQuery.Commands, "trip", "actor", null, 40);
        var remaining = Query("Query", CosmosCollaborationQuery.Remaining, "trip", "actor", null, 40);
        var ids = Enumerable.Range(0, 40).Select(index => "cmd-" + index).ToArray();
        var conflicts = Query("Query", CosmosCollaborationQuery.Conflicts, null, null, ids, 40);
        StringAssert.Contains(commands.QueryText, "SELECT TOP @limit c.id,c.type,c.tripId,c.data,c._etag FROM c");
        StringAssert.Contains(commands.QueryText, "c.type = @type AND c.tripId = @trip AND c.collaborationActor = @actor");
        Assert.AreEqual(1, commands.GetQueryParameters().Single(item => item.Name == "@limit").Value);
        Assert.AreEqual(40, max.GetQueryParameters().Single(item => item.Name == "@limit").Value);
        CollectionAssert.AreEqual(new[] { ("@limit", (object)1), ("@type", (object)"collaboration"), ("@trip", (object)"trip"), ("@actor", (object)"actor") },
            remaining.GetQueryParameters().ToArray());
        StringAssert.Contains(remaining.QueryText, "c.tripId = @trip AND c.collaborationActor = @actor");
        Assert.IsFalse(remaining.QueryText.Contains("ORDER BY", StringComparison.Ordinal));
        Assert.IsFalse(conflicts.QueryText.Contains("c.tripId = @trip", StringComparison.Ordinal));
        Assert.IsFalse(conflicts.QueryText.Contains("c.collaborationActor", StringComparison.Ordinal));
        Assert.IsFalse(conflicts.QueryText.Contains("ORDER BY", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "@limit", "@type", "@ids" }, conflicts.GetQueryParameters().Select(item => item.Name).ToArray());
        Assert.AreEqual(40, conflicts.GetQueryParameters().Single(item => item.Name == "@limit").Value);
        Assert.AreEqual("conflict", conflicts.GetQueryParameters().Single(item => item.Name == "@type").Value);
        CollectionAssert.AreEqual(ids, (string[])conflicts.GetQueryParameters().Single(item => item.Name == "@ids").Value);

        foreach (var query in new[] { CosmosCollaborationQuery.Commands, CosmosCollaborationQuery.Remaining })
        {
            var legacy = Query("LegacyQuery", query, "trip");
            CollectionAssert.AreEqual(new[] { ("@type", (object)"collaboration"), ("@trip", (object)"trip") }, legacy.GetQueryParameters().ToArray());
            StringAssert.Contains(legacy.QueryText, "c.tripId = @trip");
            StringAssert.Contains(legacy.QueryText, "NOT IS_DEFINED(c.collaborationActor) OR NOT IS_DEFINED(c.collaborationCreatedAt) OR NOT IS_DEFINED(c.collaborationId)");
            Assert.IsFalse(legacy.QueryText.Contains("TOP", StringComparison.Ordinal));
            Assert.IsFalse(legacy.QueryText.Contains("@actor", StringComparison.Ordinal));
        }
        var legacyConflicts = Query("LegacyQuery", CosmosCollaborationQuery.Conflicts, "ignored");
        CollectionAssert.AreEqual(new[] { ("@type", (object)"conflict") }, legacyConflicts.GetQueryParameters().ToArray());
        StringAssert.Contains(legacyConflicts.QueryText, "c.type = @type AND NOT IS_DEFINED(c.collaborationCommandId)");
        Assert.IsFalse(legacyConflicts.QueryText.Contains("c.tripId = @trip", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Collaboration_legacy_match_and_merge_handle_boundaries_and_fail_on_malformed_fields()
    {
        var command = Item("physical", "collaboration", "trip", new { id = "cmd", actor_id = "actor", created_at = "same" });
        var missingActor = Item("missing", "collaboration", "trip", new { id = "missing", created_at = "same" });
        var malformedActor = Item("invalid", "collaboration", "trip", new { id = "invalid", actor_id = 7, created_at = "same" });
        var conflict = Item("conflict", "conflict", "different-trip", new { command_id = "cmd", actor_id = "different-actor" });
        var nullCommand = Item("null", "conflict", "trip", new { command_id = (string?)null });
        var missingCommand = Item("missing", "conflict", "trip", new { id = "missing" });
        Assert.IsTrue((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Commands, command, "actor", null])!);
        Assert.IsTrue((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Remaining, command, "actor", null])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Commands, missingActor, "actor", null])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Remaining, command, "other", null])!);
        var invalidActor = Assert.ThrowsExactly<TargetInvocationException>(() =>
            Collaboration("LegacyMatch", [CosmosCollaborationQuery.Commands, malformedActor, "actor", null]));
        Assert.IsInstanceOfType<InvalidOperationException>(invalidActor.InnerException);
        Assert.IsTrue((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, conflict, "another-actor", new[] { "cmd" }])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, conflict, null, Array.Empty<string>()])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, conflict, null, null])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, conflict, null, new[] { "CMD" }])!);
        Assert.IsFalse((bool)Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, nullCommand, null, new[] { "cmd" }])!);
        Assert.IsFalse(missingCommand.Data.TryGetProperty("command_id", out _));
        var invalidCommand = Assert.ThrowsExactly<TargetInvocationException>(() =>
            Collaboration("LegacyMatch", [CosmosCollaborationQuery.Conflicts, missingCommand, null, new[] { "cmd" }]));
        Assert.IsInstanceOfType<KeyNotFoundException>(invalidCommand.InnerException);

        var older = Item("older-physical", "collaboration", "trip", new { id = "z", created_at = "earlier" });
        var tie = Item("tie-physical", "collaboration", "trip", new { id = "b", created_at = "same" });
        var duplicate = command with { Data = JsonSerializer.SerializeToElement(new { id = "a", created_at = "earlier" }) };
        var merged = (CosmosItem[])Collaboration("Merge", new[] { command, older }, new[] { duplicate, tie }, 40)!;
        CollectionAssert.AreEqual(new[] { "older-physical", "tie-physical", "physical" }, merged.Select(item => item.Id).ToArray());
        Assert.AreEqual("same", merged[2].Data.Text("created_at"));
        CollectionAssert.AreEqual(new[] { "older-physical" }, ((CosmosItem[])Collaboration("Merge", new[] { command, older }, new[] { tie }, 1)!).Select(item => item.Id).ToArray());
        Assert.HasCount(0, (CosmosItem[])Collaboration("Merge", Array.Empty<CosmosItem>(), Array.Empty<CosmosItem>(), 40)!);
    }

    [TestMethod]
    public void Collaboration_backfill_only_repairs_string_fields_and_fails_closed_on_malformed_payloads()
    {
        var raw = new Dictionary<string, string>
        {
            ["id"] = "physical", ["type"] = "collaboration", ["tripId"] = "trip", ["private"] = "keep",
            ["collaborationActor"] = "stale", ["collaborationCreatedAt"] = "stale", ["collaborationId"] = "stale",
            ["data"] = JsonSerializer.Serialize(new { id = "id", actor_id = "actor", created_at = "now", key = "private-key" })
        };
        Assert.IsTrue((bool)Collaboration("Backfill", raw)!);
        Assert.AreEqual("actor", raw["collaborationActor"]);
        Assert.AreEqual("now", raw["collaborationCreatedAt"]);
        Assert.AreEqual("id", raw["collaborationId"]);
        Assert.AreEqual("keep", raw["private"]);
        Assert.AreEqual("trip", raw["tripId"]);
        Assert.IsFalse(raw.ContainsKey("key"));
        var before = raw.ToArray();
        Assert.IsFalse((bool)Collaboration("Backfill", raw)!);
        CollectionAssert.AreEqual(before, raw.ToArray());
        raw["data"] = JsonSerializer.Serialize(new { id = (string?)null, actor_id = 7, created_at = new[] { "invalid" }, key = "private-key" });
        raw.Remove("collaborationActor");
        raw.Remove("collaborationCreatedAt");
        raw.Remove("collaborationId");
        using var malformedData = JsonDocument.Parse(raw["data"]);
        var encoded = (Dictionary<string, string>)typeof(CosmosStore).GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [new CosmosItem("physical", "collaboration", "trip", malformedData.RootElement)])!;
        Assert.IsFalse(encoded.Keys.Any(key => key.StartsWith("collaboration", StringComparison.Ordinal)));
        Assert.IsFalse((bool)Collaboration("Backfill", raw)!);
        Assert.IsFalse(raw.Keys.Any(key => key.StartsWith("collaboration", StringComparison.Ordinal)));

        var conflict = new Dictionary<string, string>
        {
            ["type"] = "conflict", ["data"] = JsonSerializer.Serialize(new { command_id = "cmd", actor_id = "private" }),
            ["private"] = "keep", ["collaborationCommandId"] = "stale"
        };
        Assert.IsTrue((bool)Collaboration("Backfill", conflict)!);
        Assert.AreEqual("cmd", conflict["collaborationCommandId"]);
        Assert.AreEqual("keep", conflict["private"]);
        Assert.IsFalse(conflict.ContainsKey("collaborationActor"));
        Assert.IsFalse((bool)Collaboration("Backfill", conflict)!);
        foreach (var type in new[] { "collaboration", "conflict" })
        {
            var malformed = new Dictionary<string, string> { ["type"] = type, ["data"] = "{", ["private"] = "keep" };
            var failure = Assert.ThrowsExactly<TargetInvocationException>(() => Collaboration("Backfill", malformed));
            Assert.IsInstanceOfType<JsonException>(failure.InnerException);
            CollectionAssert.AreEqual(new[] { "type", "data", "private" }, malformed.Keys.ToArray());
            Assert.AreEqual("keep", malformed["private"]);
            malformed["data"] = "[]";
            failure = Assert.ThrowsExactly<TargetInvocationException>(() => Collaboration("Backfill", malformed));
            Assert.IsInstanceOfType<InvalidOperationException>(failure.InnerException);
            malformed.Remove("data");
            failure = Assert.ThrowsExactly<TargetInvocationException>(() => Collaboration("Backfill", malformed));
            Assert.IsInstanceOfType<KeyNotFoundException>(failure.InnerException);
        }
        var unrelated = new Dictionary<string, string> { ["type"] = "collaboration-marker", ["data"] = "{", ["private"] = "keep" };
        Assert.IsFalse((bool)Collaboration("Backfill", unrelated)!);
        Assert.IsFalse((bool)Collaboration("Backfill", new Dictionary<string, string> { ["data"] = "{" })!);
    }

    [TestMethod]
    public void Collaboration_tombstone_encoding_keeps_only_the_replay_marker_and_etag()
    {
        var contextType = typeof(CosmosGateway).Assembly.GetType("Travel.Api.Data.CosmosContext")!;
        var rowType = typeof(CosmosGateway).Assembly.GetType("Travel.Api.Data.CosmosRow")!;
        var context = Activator.CreateInstance(contextType, new CosmosGatewayTests.FakeCosmosStore(), default(CancellationToken), false)!;
        var row = Activator.CreateInstance(rowType, "physical", "collaboration", "trip",
            new Dictionary<string, object?> { ["id"] = "command", ["actor_id"] = "actor", ["key"] = "private-key", ["body"] = "private-body" }, "etag")!;
        contextType.GetMethod("Tombstone")!.Invoke(context, [row, "hash"]);
        var writes = (IReadOnlyList<CosmosWrite>)contextType.GetProperty("Writes")!.GetValue(context)!;
        Assert.HasCount(1, writes);
        var write = writes[0];
        Assert.IsFalse(write.Delete);
        Assert.AreEqual("etag", write.Item.ETag);
        Assert.AreEqual("physical", write.Item.Id);
        Assert.AreEqual("collaboration-marker", write.Item.Type);
        Assert.IsNull(write.Item.TripId);
        CollectionAssert.AreEqual(new[] { "marker" }, write.Item.Data.EnumerateObject().Select(field => field.Name).ToArray());
        Assert.AreEqual("hash", write.Item.Data.Text("marker"));
        var encoded = (Dictionary<string, string>)typeof(CosmosStore).GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [write.Item])!;
        CollectionAssert.AreEqual(new[] { "id", "partitionKey", "type", "data" }, encoded.Keys.ToArray());
        Assert.AreEqual("physical", encoded["id"]);
        Assert.AreEqual(CosmosStore.Partition, encoded["partitionKey"]);
        Assert.AreEqual("collaboration-marker", encoded["type"]);
        Assert.IsFalse(encoded["data"].Contains("private", StringComparison.Ordinal));
        Assert.IsFalse((bool)Collaboration("Backfill", encoded)!);
    }

    private static CosmosItem Item(string id, string type, string trip, object data) =>
        new(id, type, trip, JsonSerializer.SerializeToElement(data));

    private static QueryDefinition Query(string name, params object?[] args) => (QueryDefinition)Collaboration(name, args)!;

    private static object? Collaboration(string name, params object?[] args) =>
        typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!
            .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);
}
