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
            "/type,/tripId,/collaborationActor,/collaborationCreatedAt,/collaborationId"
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
        Assert.HasCount(6, properties.IndexingPolicy.CompositeIndexes);
        Assert.IsTrue(properties.IndexingPolicy.CompositeIndexes.Contains(unrelated));
        Assert.IsTrue(properties.IndexingPolicy.ExcludedPaths.Any(path => path.Path == "/_etag/?"));
        Assert.IsTrue(properties.IndexingPolicy.ExcludedPaths.Any(path => path.Path == "/data/?"));
        Assert.IsFalse(CosmosIndexing.Apply(properties));
        Assert.HasCount(6, properties.IndexingPolicy.CompositeIndexes);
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
        Assert.HasCount(5, properties.IndexingPolicy.CompositeIndexes);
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
}
