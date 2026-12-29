using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosEmulatorIndexingTests
{
    [TestMethod]
    [TestCategory("Emulator")]
    public async Task Retained_default_container_gets_indexes_and_serves_all_reminder_queries()
    {
        var connection = Environment.GetEnvironmentVariable("TRAVEL_TEST_COSMOS");
        if (string.IsNullOrWhiteSpace(connection)) Assert.Inconclusive("Set TRAVEL_TEST_COSMOS to a disposable localhost Cosmos emulator connection.");
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection(connection), "This test only accepts a localhost Cosmos emulator connection.");
        using var token = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var client = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        var name = "travel-index-" + Guid.NewGuid().ToString("N");
        var database = (await client.CreateDatabaseAsync(name, cancellationToken: token.Token)).Database;
        try
        {
            var old = await database.CreateContainerAsync(new ContainerProperties("data", "/partitionKey"), cancellationToken: token.Token);
            Assert.HasCount(0, old.Resource.IndexingPolicy.CompositeIndexes);
            var desired = new ContainerProperties("data", "/partitionKey") { IndexingPolicy = CosmosIndexing.CreatePolicy() };
            await CosmosIndexing.EnsureContainerAsync(client, name, desired, token.Token);
            await CosmosIndexing.EnsureContainerAsync(client, name, desired, token.Token);
            var current = await database.GetContainer("data").ReadContainerAsync(cancellationToken: token.Token);
            Assert.HasCount(5, current.Resource.IndexingPolicy.CompositeIndexes);

            var store = new CosmosStore(current.Container);
            var due = "2026-12-21T12:00:00Z";
            var claimed = "2026-12-21T11:00:00Z";
            Assert.IsTrue(await store.Commit([
                new(Reminder("a", "first", "pending", due, null)),
                new(Reminder("b", "second", "pending", due, null)),
                new(Reminder("c", "first", "submitting", due, claimed))
            ], token.Token));
            CollectionAssert.AreEqual(new[] { "a", "b" }, (await store.Reminders(CosmosReminderQuery.Due, due, null, 10, token.Token)).Select(item => item.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "a" }, (await store.Reminders(CosmosReminderQuery.Due, due, "first", 10, token.Token)).Select(item => item.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "c" }, (await store.Reminders(CosmosReminderQuery.Interrupted, claimed, null, 10, token.Token)).Select(item => item.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "c" }, (await store.Reminders(CosmosReminderQuery.Interrupted, claimed, "first", 10, token.Token)).Select(item => item.Id).ToArray());
            Assert.HasCount(0, await store.Reminders(CosmosReminderQuery.Interrupted, claimed, "second", 10, token.Token));

            var legacy = new Dictionary<string, string>
            {
                ["id"] = "cmd-a", ["partitionKey"] = CosmosStore.Partition, ["type"] = "collaboration", ["tripId"] = "first",
                ["data"] = JsonSerializer.Serialize(new { id = "cmd-a", trip_id = "first", actor_id = "editor", created_at = due })
            };
            await current.Container.CreateItemAsync(legacy, new PartitionKey(CosmosStore.Partition), cancellationToken: token.Token);
            Assert.IsTrue(await store.Commit([
                new(Collaboration("cmd-b", "collaboration", "first", "editor", "command-b", due)),
                new(Collaboration("cmd-c", "collaboration", "second", "editor", "command-c", due)),
                new(Collaboration("conflict-a", "conflict", "second", "different", "cmd-a", due))
            ], token.Token));
            CollectionAssert.AreEqual(new[] { "cmd-a", "cmd-b" }, (await store.Collaboration(CosmosCollaborationQuery.Commands, "first", "editor", null, 40, token.Token))
                .Select(item => item.Id).ToArray());
            Assert.HasCount(1, await store.Collaboration(CosmosCollaborationQuery.Remaining, "first", "editor", null, 1, token.Token));
            Assert.HasCount(0, await store.Collaboration(CosmosCollaborationQuery.Remaining, "first", "missing", null, 1, token.Token));
            CollectionAssert.AreEqual(new[] { "conflict-a" }, (await store.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, ["cmd-a", "cmd-b"], 40, token.Token))
                .Select(item => item.Id).ToArray());
            var repaired = await current.Container.ReadItemAsync<Dictionary<string, string>>("cmd-a", new PartitionKey(CosmosStore.Partition), cancellationToken: token.Token);
            Assert.IsFalse(repaired.Resource.ContainsKey("collaborationActor"));
            Assert.AreEqual(1, await store.BackfillCollaboration(40, token.Token));
            repaired = await current.Container.ReadItemAsync<Dictionary<string, string>>("cmd-a", new PartitionKey(CosmosStore.Partition), cancellationToken: token.Token);
            Assert.AreEqual("editor", repaired.Resource["collaborationActor"]);
            Assert.AreEqual(0, await store.BackfillCollaboration(40, token.Token));
        }
        finally
        {
            await database.DeleteAsync(cancellationToken: token.Token);
        }
    }

    private static CosmosItem Reminder(string id, string trip, string state, string due, string? claimed) =>
        new(id, "reminder", trip, JsonSerializer.SerializeToElement(new { id, trip_id = trip, state, due_at = due, claimed_at = claimed }));

    private static CosmosItem Collaboration(string id, string type, string trip, string actor, string command, string now) =>
        new(id, type, trip, JsonSerializer.SerializeToElement(new { id, trip_id = trip, actor_id = actor, command_id = command, created_at = now }));
}
