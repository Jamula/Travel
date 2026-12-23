using System.Collections.ObjectModel;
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
}
