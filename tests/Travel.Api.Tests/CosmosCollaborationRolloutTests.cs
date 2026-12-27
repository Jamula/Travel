using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosCollaborationRolloutTests
{
    [TestMethod]
    public async Task Backfill_between_indexed_and_legacy_conflicts_is_found_and_refreshed_version_wins()
    {
        var state = State();
        var indexed = Array.Empty<CosmosItem>();
        var indexReads = 0;
        var legacyReads = 0;
        var stale = Conflict("same", "cmd", "old");
        var current = Conflict("same", "cmd", "new");
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd"], 1, state, _ =>
        {
            indexReads++;
            return Task.FromResult<IReadOnlyList<CosmosItem>>(indexed);
        }, (global, continuation, _) =>
        {
            legacyReads++;
            Assert.IsTrue(global);
            Assert.IsNull(continuation);
            indexed = [current];
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([stale], null));
        });
        Assert.AreEqual(2, indexReads);
        Assert.AreEqual(1, legacyReads);
        Assert.HasCount(1, rows);
        Assert.AreEqual("new", rows[0].ETag);

        indexed = [];
        rows = await Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd"], 1, State(), _ =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(indexed), (global, _, _) =>
        {
            Assert.IsTrue(global);
            indexed = [current];
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], null));
        });
        Assert.AreEqual("same", rows.Single().Id);
    }

    [TestMethod]
    public async Task Remaining_rereads_after_legacy_and_reports_pending_instead_of_false()
    {
        var state = State();
        var indexed = Array.Empty<CosmosItem>();
        var reads = 0;
        var rows = await Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, state, _ =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<CosmosItem>>(indexed);
        }, (_, _, _) =>
        {
            indexed = [Command("backfilled", "actor", "now")];
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], null));
        });
        Assert.AreEqual(2, reads);
        Assert.AreEqual("backfilled", rows.Single().Id);

        state = State();
        var cursors = new List<string?>();
        var pages = 0;
        Task<(IReadOnlyList<CosmosItem>, string?)> Legacy(bool global, string? cursor, CancellationToken token)
        {
            Assert.IsFalse(global);
            cursors.Add(cursor);
            pages++;
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], pages < 5 ? pages == 4 ? "four" : pages.ToString() : null));
        }
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy));
        Assert.AreEqual(4, pages);
        rows = await Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy);
        Assert.HasCount(0, rows);
        Assert.AreEqual("four", cursors[4]);
    }

    [TestMethod]
    public async Task Commands_resume_and_merge_refreshed_documents_by_physical_id()
    {
        var state = State();
        var indexed = new[] { Command("duplicate", "actor", "same", "old") };
        var pages = 0;
        var cursors = new List<string?>();
        Task<(IReadOnlyList<CosmosItem>, string?)> Legacy(bool global, string? cursor, CancellationToken token)
        {
            Assert.IsFalse(global);
            cursors.Add(cursor);
            pages++;
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(pages switch
            {
                1 => ([Command("legacy", "actor", "earlier"), Command("duplicate", "actor", "same", "legacy")], "one"),
                2 => ([Command("other-actor", "other", "earlier")], "two"),
                3 => ([], "three"),
                4 => ([], "four"),
                _ => ([Command("last", "actor", "z-latest")], null)
            });
        }
        Task<IReadOnlyList<CosmosItem>> Indexed(CancellationToken _)
        {
            if (pages >= 4) indexed = [Command("duplicate", "actor", "same", "new")];
            return Task.FromResult<IReadOnlyList<CosmosItem>>(indexed);
        }
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => Discover(CosmosCollaborationQuery.Commands, "trip", "actor", null, 40, state, Indexed, Legacy));
        Assert.AreEqual(4, pages);
        var rows = await Discover(CosmosCollaborationQuery.Commands, "trip", "actor", null, 40, state, Indexed, Legacy);
        CollectionAssert.AreEqual(new[] { "legacy", "duplicate", "last" }, rows.Select(item => item.Id).ToArray());
        Assert.AreEqual("new", rows.Single(item => item.Id == "duplicate").ETag);
        Assert.AreEqual("four", cursors[4]);
    }

    [TestMethod]
    public async Task Scoped_conflicts_continue_globally_to_preserve_cross_trip_and_unscoped_dependents()
    {
        var state = State();
        var scopes = new List<(bool Global, string? Cursor)>();
        var crossTrip = Conflict("cross-trip", "cmd", "old") with { TripId = "another-trip" };
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, "trip", null, ["cmd"], 40, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), (global, cursor, _) =>
        {
            scopes.Add((global, cursor));
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(scopes.Count switch
            {
                1 => ([], "scoped"),
                2 => ([], null),
                3 => ([], "global"),
                _ => ([crossTrip], null)
            });
        });
        CollectionAssert.AreEqual(new[] { (false, (string?)null), (false, "scoped"), (true, (string?)null), (true, "global") }, scopes);
        Assert.AreEqual("cross-trip", rows.Single().Id);
        Assert.AreEqual("another-trip", rows.Single().TripId);
    }

    [TestMethod]
    public async Task Conflicts_resume_without_truncating_unverified_dependents()
    {
        var state = State();
        var pages = 0;
        var cursors = new List<string?>();
        Task<(IReadOnlyList<CosmosItem>, string?)> Legacy(bool global, string? cursor, CancellationToken token)
        {
            Assert.IsTrue(global);
            pages++;
            cursors.Add(cursor);
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(pages switch
            {
                1 => ([Conflict("a", "cmd-a")], "one"),
                4 => ([], "four"),
                5 => ([Conflict("b", "cmd-b")], null),
                _ => ([], pages.ToString())
            });
        }
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd-a", "cmd-b"], 40, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy));
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd-a", "cmd-b"], 40, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy);
        CollectionAssert.AreEqual(new[] { "a", "b" }, rows.Select(item => item.Id).ToArray());
        Assert.AreEqual("four", cursors[4]);
    }

    [TestMethod]
    public async Task Conflicts_stop_once_indexed_and_legacy_results_cover_all_requested_ids()
    {
        var state = State();
        var indexed = new[] { Conflict("indexed", "cmd-a") };
        var pages = 0;
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, "trip", null, ["cmd-a", "cmd-b"], 40, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>(indexed), (global, _, _) =>
        {
            pages++;
            Assert.IsFalse(global);
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([Conflict("legacy", "cmd-b")], "unneeded"));
        });
        Assert.AreEqual(1, pages);
        CollectionAssert.AreEqual(new[] { "indexed", "legacy" }, rows.Select(item => item.Id).ToArray());
    }

    [TestMethod]
    public void Legacy_queries_scope_known_trip_and_actor_but_preserve_global_conflicts()
    {
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        QueryDefinition Query(string name, params object?[] args) => (QueryDefinition)index.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args)!;
        var actor = Query("LegacyActorQuery", "trip", "actor");
        StringAssert.Contains(actor.QueryText, "c.collaborationActor = @actor");
        Assert.AreEqual("actor", actor.GetQueryParameters().Single(item => item.Name == "@actor").Value);
        var scoped = Query("LegacyTripQuery", "trip");
        StringAssert.Contains(scoped.QueryText, "c.tripId = @trip");
        Assert.AreEqual("trip", scoped.GetQueryParameters().Single(item => item.Name == "@trip").Value);
        var global = Query("LegacyGlobalQuery", "trip");
        StringAssert.Contains(global.QueryText, "NOT IS_DEFINED(c.tripId) OR c.tripId != @trip");
        Assert.AreEqual("trip", global.GetQueryParameters().Single(item => item.Name == "@trip").Value);
        var unscoped = Query("LegacyGlobalQuery", new object?[] { null });
        Assert.IsFalse(unscoped.QueryText.Contains("c.tripId =", StringComparison.Ordinal));
        Assert.IsFalse(unscoped.QueryText.Contains("c.tripId !=", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "@type" }, unscoped.GetQueryParameters().Select(item => item.Name).ToArray());
    }

    [TestMethod]
    public async Task Maintenance_recovers_from_non_shutdown_timeout_and_malformed_payload_without_logging_it()
    {
        var store = new BackfillStore();
        var logger = new BackfillLogger();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.Backfill = _ =>
        {
            calls++;
            if (calls == 1) throw new TaskCanceledException("private-sentinel");
            if (calls == 2) throw new JsonException("private-sentinel");
            complete.TrySetResult();
            return Task.FromResult(0);
        };
        using var service = Service(store, logger);
        await service.StartAsync(default);
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await service.ExecuteTask!;
        Assert.IsTrue(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsTrue(calls >= 3);
        Assert.IsTrue(logger.Entries.Any(entry => entry.Level == LogLevel.Error));
        Assert.IsTrue(logger.Entries.All(entry => entry.Exception is null && !entry.Message.Contains("private-sentinel", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Maintenance_shutdown_propagates_to_backfill_without_faulting_or_logging()
    {
        var store = new BackfillStore();
        var logger = new BackfillLogger();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Backfill = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        };
        using var service = Service(store, logger);
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await service.ExecuteTask!;
        Assert.IsTrue(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsTrue(logger.Entries.IsEmpty);
    }

    private static object State() => Activator.CreateInstance(typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.CollaborationScanState", true)!,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, ["test"], null)!;

    private static Task<IReadOnlyList<CosmosItem>> Discover(CosmosCollaborationQuery query, string? trip, string? actor, IReadOnlyList<string>? ids,
        int limit, object state, Func<CancellationToken, Task<IReadOnlyList<CosmosItem>>> indexed,
        Func<bool, string?, CancellationToken, Task<(IReadOnlyList<CosmosItem>, string?)>> legacy)
    {
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        var method = index.GetMethod("Discover", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (Task<IReadOnlyList<CosmosItem>>)method.Invoke(null, [query, trip, actor, ids, limit, state, indexed, legacy, CancellationToken.None])!;
    }

    private static CosmosItem Command(string id, string actor, string now, string? etag = null) =>
        new(id, "collaboration", "trip", JsonSerializer.SerializeToElement(new { id, actor_id = actor, created_at = now }), etag);

    private static CosmosItem Conflict(string id, string command, string? etag = null) =>
        new(id, "conflict", "trip", JsonSerializer.SerializeToElement(new { id, command_id = command }), etag);

    private static CosmosCollaborationIndexService Service(ICosmosStore store, ILogger<CosmosCollaborationIndexService> logger) =>
        (CosmosCollaborationIndexService)Activator.CreateInstance(typeof(CosmosCollaborationIndexService), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [store, logger, TimeSpan.FromMilliseconds(15)], null)!;

    private sealed class BackfillStore : ICosmosStore
    {
        public Func<CancellationToken, Task<int>> Backfill { get; set; } = _ => Task.FromResult(0);
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult<CosmosItem?>(null);
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token) => Task.FromResult(true);
        public Task<int> BackfillCollaboration(int limit, CancellationToken token) => Backfill(token);
    }

    private sealed class BackfillLogger : ILogger<CosmosCollaborationIndexService>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
