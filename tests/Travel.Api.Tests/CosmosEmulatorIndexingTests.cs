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
            Assert.HasCount(4, current.Resource.IndexingPolicy.CompositeIndexes);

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
        }
        finally
        {
            await database.DeleteAsync(cancellationToken: token.Token);
        }
    }

    private static CosmosItem Reminder(string id, string trip, string state, string due, string? claimed) =>
        new(id, "reminder", trip, JsonSerializer.SerializeToElement(new { id, trip_id = trip, state, due_at = due, claimed_at = claimed }));
}
