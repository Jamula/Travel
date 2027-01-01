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

    // Supplementary only. The required cross-instance regression does not use this emulator or TRAVEL_TEST_COSMOS.
    [TestMethod]
    [TestCategory("Emulator")]
    public async Task Membership_scope_is_one_strong_read_across_clients_or_fails_closed()
    {
        var connection = Environment.GetEnvironmentVariable("TRAVEL_TEST_COSMOS");
        if (string.IsNullOrWhiteSpace(connection)) Assert.Inconclusive("Set TRAVEL_TEST_COSMOS to a disposable localhost Cosmos emulator connection.");
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection(connection), "This test only accepts a localhost Cosmos emulator connection.");
        using var token = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var observed = new ConsistencyProbe();
        using var writerClient = new CosmosClient(connection, EmulatorOptions());
        using var readerClient = new CosmosClient(connection, EmulatorOptions(observed));
        var name = "travel-membership-" + Guid.NewGuid().ToString("N");
        var database = (await writerClient.CreateDatabaseAsync(name, cancellationToken: token.Token)).Database;
        try
        {
            var container = (await database.CreateContainerAsync(new ContainerProperties("data", "/partitionKey"), cancellationToken: token.Token)).Container;
            var readerContainer = readerClient.GetDatabase(name).GetContainer("data");
            var writer = new CosmosStore(container);
            var reader = new CosmosStore(readerContainer);
            const string user = "11111111-1111-4111-8111-111111111111";
            const string other = "22222222-2222-4222-8222-222222222222";
            Assert.IsTrue(await writer.Commit([new(new("indexed", "member", "dedicated", JsonSerializer.SerializeToElement(
                new { trip_id = "dedicated", user_id = user, role = "viewer" })))], token.Token));
            await container.CreateItemAsync(new Dictionary<string, string>
            {
                ["id"] = "legacy", ["partitionKey"] = CosmosStore.Partition, ["type"] = "member", ["tripId"] = "extra",
                ["data"] = JsonSerializer.Serialize(new { trip_id = "extra", user_id = user, role = "viewer" })
            }, new PartitionKey(CosmosStore.Partition), cancellationToken: token.Token);
            await container.CreateItemAsync(new Dictionary<string, string>
            {
                ["id"] = "unrelated", ["partitionKey"] = CosmosStore.Partition, ["type"] = "member", ["tripId"] = "hidden",
                ["data"] = JsonSerializer.Serialize(new { trip_id = "hidden", user_id = other, role = "viewer", sentinel = "synthetic-private" })
            }, new PartitionKey(CosmosStore.Partition), cancellationToken: token.Token);

            try
            {
                var rows = await reader.Memberships(user, token.Token);
                CollectionAssert.AreEquivalent(new[] { "dedicated", "extra" }, rows.Select(item => item.TripId).ToArray());
                Assert.IsFalse(JsonSerializer.Serialize(rows).Contains("synthetic-private", StringComparison.Ordinal));
                Assert.IsFalse(JsonSerializer.Serialize(rows).Contains(other, StringComparison.Ordinal));
            }
            catch (DataUnavailableException)
            {
                Assert.IsTrue(observed.Queries > 0, "An unavailable Strong view must fail inside the production query, not before it is requested.");
            }
            Assert.IsTrue(observed.Queries >= 1 && observed.Levels.All(level => level == "Strong"), "The production scope read must request Strong consistency.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await database.DeleteAsync(cancellationToken: cleanup.Token);
        }
    }

    private static CosmosClientOptions EmulatorOptions(ConsistencyProbe? probe = null)
    {
        var options = new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, ConsistencyLevel = ConsistencyLevel.Session };
        if (probe is not null) options.CustomHandlers.Add(probe);
        return options;
    }

    private sealed class ConsistencyProbe : RequestHandler
    {
        public int Queries { get; private set; }
        public List<string?> Levels { get; } = [];

        public override async Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(request.Headers["x-ms-documentdb-isquery"], "True", StringComparison.OrdinalIgnoreCase))
            {
                Queries++;
                Levels.Add(request.Headers["x-ms-consistency-level"]);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private static CosmosItem Reminder(string id, string trip, string state, string due, string? claimed) =>
        new(id, "reminder", trip, JsonSerializer.SerializeToElement(new { id, trip_id = trip, state, due_at = due, claimed_at = claimed }));

    private static CosmosItem Collaboration(string id, string type, string trip, string actor, string command, string now) =>
        new(id, type, trip, JsonSerializer.SerializeToElement(new { id, trip_id = trip, actor_id = actor, command_id = command, created_at = now }));
}
