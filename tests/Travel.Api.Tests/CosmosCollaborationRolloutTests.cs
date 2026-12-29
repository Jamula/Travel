using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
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

    [TestMethod]
    public async Task Waiting_scan_reacquires_current_cache_after_completed_state_is_removed()
    {
        var store = new CosmosStore(null!);
        var old = await Acquire(store);
        var key = (string)old.GetType().GetProperty("Key", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(old)!;
        var waiting = Acquire(store);
        Assert.IsFalse(waiting.IsCompleted);
        var scans = typeof(CosmosStore).GetField("collaborationScans", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        var remove = scans.GetType().GetMethods().Single(method => method.Name == "TryRemove" && method.GetParameters().Length == 2 &&
            method.GetParameters()[0].ParameterType == typeof(string));
        object?[] removed = [key, null];
        Assert.IsTrue((bool)remove.Invoke(scans, removed)!);
        var replacement = State(key);
        var add = scans.GetType().GetMethods().Single(method => method.Name == "TryAdd");
        Assert.IsTrue((bool)add.Invoke(scans, [key, replacement])!);
        Gate(old).Release();
        var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreSame(replacement, acquired);
        Gate(acquired).Release();
    }

    [TestMethod]
    public async Task Failed_index_refresh_discards_completed_scan_and_next_call_starts_fresh()
    {
        var state = State();
        var reads = 0;
        var legacy = 0;
        var cached = Conflict("cached", "cmd");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd"], 1, state,
            _ =>
            {
                reads++;
                return reads == 2 ? Task.FromException<IReadOnlyList<CosmosItem>>(new InvalidOperationException("private-sentinel")) :
                    Task.FromResult<IReadOnlyList<CosmosItem>>([]);
            }, (_, _, _) =>
            {
                legacy++;
                return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([cached], null));
            }));
        Assert.AreEqual(2, reads);
        Assert.IsNull(Property<string?>(state, "Cursor"));
        Assert.IsFalse(Property<bool>(state, "Started"));
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd"], 1, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), (_, cursor, _) =>
        {
            Assert.IsNull(cursor);
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], null));
        });
        Assert.HasCount(0, rows);
        Assert.AreEqual(1, legacy);
    }

    [TestMethod]
    public async Task Malformed_conflict_does_not_advance_cursor_or_skip_later_dependents()
    {
        var state = State();
        var malformed = new CosmosItem("bad", "conflict", "trip", JsonSerializer.SerializeToElement(new { id = "bad" }));
        var attempts = 0;
        var cursors = new List<string?>();
        Task<(IReadOnlyList<CosmosItem>, string?)> Legacy(bool global, string? cursor, CancellationToken token)
        {
            Assert.IsTrue(global);
            attempts++;
            cursors.Add(cursor);
            return Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(attempts switch
            {
                1 => ([Conflict("a", "cmd-a")], "one"),
                2 => ([], "two"),
                3 => ([], "three"),
                4 => ([], "four"),
                5 => ([Conflict("b", "cmd-b"), malformed, Conflict("c", "cmd-c")], "five"),
                _ => ([Conflict("b", "cmd-b"), Conflict("c", "cmd-c")], null)
            });
        }
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => Discover(CosmosCollaborationQuery.Conflicts, null, null,
            ["cmd-a", "cmd-b", "cmd-c"], 40, state, _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy));
        await Assert.ThrowsExactlyAsync<KeyNotFoundException>(() => Discover(CosmosCollaborationQuery.Conflicts, null, null,
            ["cmd-a", "cmd-b", "cmd-c"], 40, state, _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy));
        Assert.AreEqual("four", Property<string?>(state, "Cursor"));
        var rows = await Discover(CosmosCollaborationQuery.Conflicts, null, null, ["cmd-a", "cmd-b", "cmd-c"], 40, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), Legacy);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, rows.Select(item => item.Id).ToArray());
        Assert.AreEqual("four", cursors[4]);
        Assert.AreEqual("four", cursors[5]);
    }

    [TestMethod]
    public async Task Backfill_uses_bounded_continuation_past_failed_records_with_safe_diagnostics()
    {
        var state = BackfillState();
        var cursors = new List<string?>();
        var repaired = new List<string>();
        var failures = new List<(string Outcome, int Count)>();
        var pages = 0;
        Task<(IReadOnlyList<string>, string?)> Page(string? cursor, CancellationToken token)
        {
            cursors.Add(cursor);
            pages++;
            return Task.FromResult<(IReadOnlyList<string>, string?)>(pages switch
            {
                1 => (["bad", "good-a"], "next"),
                _ => (["good-b", "good-c"], null)
            });
        }
        Task Repair(string id, CancellationToken token)
        {
            repaired.Add(id);
            if (id == "bad") throw new JsonException("private-sentinel");
            return Task.CompletedTask;
        }
        Assert.AreEqual(2, await Backfill(2, state, Page, Repair, (outcome, count) => failures.Add((outcome, count))));
        Assert.AreEqual("next", Property<string?>(state, "Cursor"));
        Assert.AreEqual(2, await Backfill(2, state, Page, Repair, (outcome, count) => failures.Add((outcome, count))));
        CollectionAssert.AreEqual(new[] { "bad", "good-a", "good-b", "good-c" }, repaired);
        CollectionAssert.AreEqual(new[] { (string?)null, "next" }, cursors);
        CollectionAssert.AreEqual(new[] { ("invalid", 1) }, failures);
        var query = (QueryDefinition)typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!
            .GetMethod("BackfillQuery", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
        Assert.IsFalse(query.QueryText.Contains("TOP", StringComparison.Ordinal));
        Assert.IsFalse(query.GetQueryParameters().Any(item => item.Name == "@limit"));
    }

    [TestMethod]
    public async Task Backfill_page_failure_keeps_cursor_and_overflow_is_not_discarded()
    {
        var state = BackfillState();
        var pages = 0;
        var repaired = new List<string>();
        Task<(IReadOnlyList<string>, string?)> Page(string? cursor, CancellationToken token)
        {
            pages++;
            if (pages == 1) return Task.FromResult<(IReadOnlyList<string>, string?)>((["a", "b"], "next"));
            if (pages == 2) { Assert.AreEqual("next", cursor); throw new HttpRequestException("private-sentinel"); }
            return Task.FromResult<(IReadOnlyList<string>, string?)>((["c"], null));
        }
        Task Repair(string id, CancellationToken token) { repaired.Add(id); return Task.CompletedTask; }
        Assert.AreEqual(1, await Backfill(1, state, Page, Repair, (_, _) => Assert.Fail("Unexpected diagnostic")));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Backfill(2, state, Page, Repair, (_, _) => Assert.Fail("Unexpected diagnostic")));
        Assert.AreEqual("next", Property<string?>(state, "Cursor"));
        Assert.AreEqual(1, await Backfill(1, state, Page, Repair, (_, _) => Assert.Fail("Unexpected diagnostic")));
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, repaired);
    }

    [TestMethod]
    public async Task Backfill_reports_prior_failed_records_even_when_next_page_is_unavailable()
    {
        var state = BackfillState();
        var diagnostics = new List<(string Outcome, int Count)>();
        var pages = 0;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Backfill(40, state, (cursor, _) =>
        {
            pages++;
            if (pages == 1) return Task.FromResult<(IReadOnlyList<string>, string?)>((["bad"], "next"));
            Assert.AreEqual("next", cursor);
            throw new HttpRequestException("private-sentinel");
        }, (_, _) => throw new JsonException("private-sentinel"), (outcome, count) => diagnostics.Add((outcome, count))));
        Assert.AreEqual("next", Property<string?>(state, "Cursor"));
        CollectionAssert.AreEqual(new[] { ("invalid", 1) }, diagnostics);
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        var indexed = index.GetMethod("Indexed", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.IsFalse((bool)indexed.Invoke(null, [new Dictionary<string, string> { ["type"] = "conflict" }])!);
        Assert.IsTrue((bool)indexed.Invoke(null, [new Dictionary<string, string> { ["type"] = "conflict", ["collaborationCommandId"] = "cmd" }])!);
    }

    [TestMethod]
    public async Task Backfill_progress_counts_attempts_and_actual_repairs_separately_with_safe_tags()
    {
        var progress = new ConcurrentQueue<(long Value, string? Operation, string? Outcome, int Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name == "travel.collaboration.backfill.progress") observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var attributes = tags.ToArray();
            progress.Enqueue((value, attributes.SingleOrDefault(tag => tag.Key == "operation").Value as string,
                attributes.SingleOrDefault(tag => tag.Key == "outcome").Value as string, attributes.Length));
        });
        listener.Start();
        var index = typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!;
        var method = index.GetMethod("BackfillPagesWithRepairs", BindingFlags.NonPublic | BindingFlags.Static)!;
        var state = BackfillState();
        var failures = new List<(string Outcome, int Count)>();
        Func<string?, CancellationToken, Task<(IReadOnlyList<string> Items, string? Continuation)>> page = (_, _) =>
            Task.FromResult<(IReadOnlyList<string>, string?)>((["repair", "indexed", "missing", "bad", "outage"], null));
        Func<string, CancellationToken, Task<bool>> repair = (id, _) => id switch
        {
            "repair" => Task.FromResult(true),
            "bad" => throw new JsonException("private-sentinel"),
            "outage" => throw new HttpRequestException("private-sentinel"),
            _ => Task.FromResult(false)
        };
        var count = await (Task<int>)method.Invoke(null, [5, state, page, repair, (Action<string, int>)((outcome, value) => failures.Add((outcome, value))), CancellationToken.None])!;
        Assert.AreEqual(5, count);
        CollectionAssert.AreEquivalent(new[] { ("invalid", 1), ("unavailable", 1) }, failures);
        var measurements = progress.ToArray().Where(item => item.Operation == "collaboration.backfill").ToArray();
        Assert.IsFalse(measurements.Any(item => item.Outcome == "attempted"));
        Assert.AreEqual(1L, measurements.Where(item => item.Outcome == "repaired").Sum(item => item.Value));
        Assert.AreEqual(1L, measurements.Where(item => item.Outcome == "invalid").Sum(item => item.Value));
        Assert.AreEqual(1L, measurements.Where(item => item.Outcome == "unavailable").Sum(item => item.Value));
        Assert.IsTrue(measurements.All(item => item.Tags == 2));
        Assert.IsTrue(Observability.AllowedTag("operation", "collaboration.backfill"));
        Assert.IsTrue(Observability.AllowedTag("outcome", "repaired"));
    }

    [TestMethod]
    public async Task Successful_backfill_pass_reports_attempted_count_without_calling_it_repairs()
    {
        var progress = new ConcurrentQueue<(long Value, string? Operation, string? Outcome, int Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name == "travel.collaboration.backfill.progress") observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var attributes = tags.ToArray();
            progress.Enqueue((value, attributes.SingleOrDefault(tag => tag.Key == "operation").Value as string,
                attributes.SingleOrDefault(tag => tag.Key == "outcome").Value as string, attributes.Length));
        });
        listener.Start();
        var store = new BackfillStore { Backfill = _ => Task.FromResult(3) };
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Backfill = _ => { complete.TrySetResult(); return Task.FromResult(3); };
        using var service = Service(store, new BackfillLogger());
        await service.StartAsync(default);
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await service.ExecuteTask!;
        var measurements = progress.ToArray().Where(item => item.Operation == "collaboration.backfill").ToArray();
        Assert.IsTrue(measurements.Any(item => item == (3L, "collaboration.backfill", "attempted", 2)));
        Assert.IsFalse(measurements.Any(item => item.Outcome == "repaired"));
        Assert.IsTrue(measurements.All(item => item.Tags == 2));
    }

    [TestMethod]
    public async Task Pending_scan_is_measured_and_classified_separately_from_generic_failure()
    {
        var responses = new ConcurrentQueue<(string? Operation, string? Outcome, int Tags)>();
        var data = new ConcurrentQueue<(string? Operation, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name is "travel.collaboration.scan.responses" or "travel.data.count")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var attributes = tags.ToArray();
            var operation = attributes.SingleOrDefault(tag => tag.Key == "operation").Value as string;
            var outcome = attributes.SingleOrDefault(tag => tag.Key == "outcome").Value as string;
            if (instrument.Name == "travel.collaboration.scan.responses") responses.Enqueue((operation, outcome, attributes.Length));
            else data.Enqueue((operation, outcome));
        });
        listener.Start();
        var state = State();
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, state,
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([]), (_, _, _) => Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], "next"))));
        await Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, State(),
            _ => Task.FromResult<IReadOnlyList<CosmosItem>>([Command("indexed", "actor", "now")]), (_, _, _) =>
                throw new InvalidOperationException("synthetic-unexpected-scan"));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Discover(CosmosCollaborationQuery.Remaining, "trip", "actor", null, 1, State(),
            _ => throw new HttpRequestException("synthetic-outage"), (_, _, _) => Task.FromResult<(IReadOnlyList<CosmosItem>, string?)>(([], null))));
        var gateway = new CosmosGateway(new BackfillStore { Scan = _ => throw new CollaborationScanPendingException() });
        var sql = (string)typeof(CosmosGateway).Assembly.GetType("Travel.Api.M04Sql")!.GetField("Conflict", BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue()!;
        await Assert.ThrowsExactlyAsync<CollaborationScanPendingException>(() => gateway.Query(sql, ["synthetic-command"], default));
        Assert.IsTrue(responses.Any(item => item == ("collaboration.scan", "pending", 2)));
        Assert.IsTrue(responses.Any(item => item == ("collaboration.scan", "ok", 2)));
        Assert.IsTrue(responses.Any(item => item == ("collaboration.scan", "failure", 2)));
        Assert.IsTrue(responses.All(item => item.Operation == "collaboration.scan" && item.Tags == 2));
        Assert.IsTrue(data.Contains(("query", "pending")));
        Assert.IsFalse(data.Contains(("query", "failure")));
        Assert.IsTrue(Observability.AllowedTag("operation", "collaboration.scan"));
        Assert.IsTrue(Observability.AllowedTag("outcome", "pending"));
    }

    private static object State() => Activator.CreateInstance(typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.CollaborationScanState", true)!,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, ["test"], null)!;

    private static object State(string key) => Activator.CreateInstance(typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.CollaborationScanState", true)!,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [key], null)!;

    private static object BackfillState() => Activator.CreateInstance(typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.CollaborationBackfillState", true)!,
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, null, null)!;

    private static T Property<T>(object target, string name) => (T)target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static SemaphoreSlim Gate(object target) => Property<SemaphoreSlim>(target, "Gate");

    private static async Task<object> Acquire(CosmosStore store)
    {
        var task = (Task)typeof(CosmosStore).GetMethod("AcquireCollaborationScan", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(store, [CosmosCollaborationQuery.Commands, "trip", "actor", null, CancellationToken.None])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static Task<int> Backfill(int limit, object state, Func<string?, CancellationToken, Task<(IReadOnlyList<string>, string?)>> page,
        Func<string, CancellationToken, Task> repair, Action<string, int> failed) =>
        (Task<int>)typeof(CosmosStore).GetNestedType("CollaborationIndex", BindingFlags.NonPublic)!.GetMethod("BackfillPages", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [limit, state, page, repair, failed, CancellationToken.None])!;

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
        public Func<CosmosCollaborationQuery, Task<IReadOnlyList<CosmosItem>>>? Scan { get; set; }
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult<CosmosItem?>(null);
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token) => Task.FromResult(true);
        public Task<int> BackfillCollaboration(int limit, CancellationToken token) => Backfill(token);
        public Task<IReadOnlyList<CosmosItem>> Collaboration(CosmosCollaborationQuery query, string? tripId, string? actorId,
            IReadOnlyList<string>? commandIds, int limit, CancellationToken token) =>
            Scan?.Invoke(query) ?? Task.FromResult<IReadOnlyList<CosmosItem>>([]);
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
