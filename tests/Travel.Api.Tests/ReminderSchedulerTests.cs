using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ReminderSchedulerTests
{
    private static readonly string Interrupted = SqlText("Interrupted");
    private static readonly string Due = SqlText("Due");

    [TestMethod]
    public async Task Scheduler_logs_only_safe_outcomes_and_continues_after_unexpected_failures()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway();
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1 }), logger, clock);
        await scheduler.StartAsync(default);
        await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));

        clock.Tick();
        var unavailable = await logger.Next();
        Assert.AreEqual(LogLevel.Warning, unavailable.Level);
        Assert.AreEqual("reminder.dispatch", unavailable.Operation);
        Assert.AreEqual("unavailable", unavailable.Outcome);
        Assert.IsNull(unavailable.Exception);

        clock.Tick();
        var failed = await logger.Next();
        Assert.AreEqual(LogLevel.Error, failed.Level);
        Assert.AreEqual("reminder.dispatch", failed.Operation);
        Assert.AreEqual("failed", failed.Outcome);
        Assert.IsNull(failed.Exception);
        Assert.IsFalse(failed.Message.Contains("private-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(3, failed.Fields);

        clock.Tick();
        var transport = await logger.Next();
        Assert.AreEqual(LogLevel.Error, transport.Level);
        Assert.AreEqual("failed", transport.Outcome);
        Assert.IsNull(transport.Exception);
        Assert.IsFalse(transport.Message.Contains("private-sentinel", StringComparison.Ordinal));

        clock.Tick();
        var cancellation = await logger.Next();
        Assert.AreEqual(LogLevel.Error, cancellation.Level);
        Assert.AreEqual("failed", cancellation.Outcome);
        Assert.IsNull(cancellation.Exception);

        clock.Tick();
        await gateway.Due.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(scheduler.ExecuteTask!.IsCompleted);
        await scheduler.StopAsync(default);
        await scheduler.ExecuteTask;
        Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task Scheduler_stops_cleanly_when_shutdown_cancels_a_tick()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway { WaitForCancellation = true };
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1 }), logger, clock);
        await scheduler.StartAsync(default);
        await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Tick();
        await gateway.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await scheduler.StopAsync(default);
        await scheduler.ExecuteTask!;
        Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsTrue(gateway.Cancelled);
        Assert.IsTrue(logger.Entries.IsEmpty);
    }

    [TestMethod]
    public async Task Scheduler_stops_cleanly_while_waiting_for_the_next_tick()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway();
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1 }), logger, clock);
        await scheduler.StartAsync(default);
        await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));
        await scheduler.StopAsync(default);
        await scheduler.ExecuteTask!;
        Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsTrue(logger.Entries.IsEmpty);
    }

    [TestMethod]
    public async Task SQLite_recovery_drains_global_backlog_in_batches_before_dispatch_and_keeps_trip_scope()
    {
        using var gateway = new TestGateway();
        var service = new ReliabilityService(gateway, new TestClock(), new AcceptedDelivery());
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        var scoped = Guid.NewGuid().ToString();
        var expired = "2026-12-21T11:54:59.0000000Z";
        var fresh = "2026-12-21T11:55:01.0000000Z";
        var now = "2026-12-21T12:00:00.0000000Z";
        foreach (var trip in new[] { first, second, scoped })
            await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [trip, trip, trip, now, now], default);
        for (var index = 0; index < 105; index++)
        {
            var id = $"00000000-0000-0000-0000-{index:D12}";
            await gateway.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,attempts,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?,?)",
                [id, index % 2 == 0 ? first : second, id, "deadline", "Synthetic", now, id, 1, now, now], default);
            await gateway.Query("UPDATE m07_reminders SET state='submitting',claimed_at=? WHERE id=?", [expired, id], default);
        }
        var active = Guid.NewGuid().ToString();
        await gateway.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,state,attempts,claimed_at,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
            [active, first, active, "deadline", "Synthetic", now, active, "submitting", 1, fresh, now, now], default);
        var pending = Guid.NewGuid().ToString();
        await gateway.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
            [pending, second, pending, "deadline", "Synthetic", now, pending, now, now], default);
        var scopedReminder = Guid.NewGuid().ToString();
        await gateway.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,state,attempts,claimed_at,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
            [scopedReminder, scoped, scopedReminder, "deadline", "Synthetic", now, scopedReminder, "submitting", 1, expired, now, now], default);

        Assert.HasCount(0, await service.DispatchDueAsync(scoped, 100, default));
        Assert.AreEqual("failed", (await gateway.Query("SELECT state FROM m07_reminders WHERE id=?", [scopedReminder], default)).First!.Value.Text("state"));
        Assert.AreEqual("submitting", (await gateway.Query("SELECT state FROM m07_reminders WHERE trip_id=? AND state='submitting' AND id<>?", [second, active], default)).Rows[0].Text("state"));
        var dispatched = await service.DispatchDueAsync(null, 100, default);
        Assert.HasCount(1, dispatched);
        Assert.AreEqual(pending, dispatched[0].Text("id"));
        var recovered = await gateway.Query("SELECT state,last_failure,claimed_at FROM m07_reminders WHERE id LIKE '00000000-%'", [], default);
        Assert.HasCount(105, recovered.Rows);
        Assert.IsTrue(recovered.Rows.All(row => row.Text("state") == "failed" && row.Text("last_failure") == "interrupted" && row.OptionalText("claimed_at") is null));
        var attempts = await gateway.Query("SELECT state,failure FROM m07_reminder_attempts WHERE reminder_id LIKE '00000000-%'", [], default);
        Assert.HasCount(105, attempts.Rows);
        Assert.IsTrue(attempts.Rows.All(row => row.Text("state") == "failed" && row.Text("failure") == "interrupted"));
        Assert.AreEqual("submitting", (await gateway.Query("SELECT state FROM m07_reminders WHERE id=?", [active], default)).First!.Value.Text("state"));
        Assert.AreEqual(3, gateway.Statements.Count(sql => sql == Interrupted));
    }

    [TestMethod]
    public async Task Cosmos_recovery_leaves_room_for_coordinator_and_drains_across_trips()
    {
        var store = new LimitedStore();
        var gateway = new CosmosGateway(store);
        var service = new ReliabilityService(gateway, new TestClock(), new AcceptedDelivery());
        var trips = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        for (var index = 0; index < 105; index++)
            store.Seed($"00000000-0000-0000-0000-{index:D12}", trips[index % 2], "2026-12-21T11:54:59.0000000Z");
        var active = Guid.NewGuid().ToString();
        store.Seed(active, trips[0], "2026-12-21T11:55:01.0000000Z");
        var unclaimed = Guid.NewGuid().ToString();
        store.Seed(unclaimed, trips[1], null);

        Assert.HasCount(0, await service.DispatchDueAsync(null, 100, default));
        CollectionAssert.AreEqual(new[] { 100, 7 }, store.BatchSizes);
        Assert.HasCount(105, store.Snapshot().Where(item => item.Data.Text("state") == "failed" && item.Data.Text("last_failure") == "interrupted").ToArray());
        Assert.IsTrue(store.Snapshot().Where(item => item.Data.Text("state") == "failed").All(item =>
            item.Data.OptionalText("claimed_at") is null &&
            item.Data.GetProperty("attempt_history").GetProperty("1").Text("failure") == "interrupted"));
        Assert.AreEqual("submitting", store.Snapshot().Single(item => item.Data.Text("id") == active).Data.Text("state"));
        Assert.AreEqual("submitting", store.Snapshot().Single(item => item.Data.Text("id") == unclaimed).Data.Text("state"));
        Assert.IsTrue(store.HasCoordinator);
    }

    private static ServiceProvider Services(IWorkerGateway gateway, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton(gateway);
        services.AddSingleton(clock);
        services.AddSingleton<ITravelNotificationDelivery, AcceptedDelivery>();
        services.AddScoped<ReliabilityService>();
        return services.BuildServiceProvider();
    }

    private static string SqlText(string field) => (string)typeof(Reliability).Assembly.GetType("Travel.Api.M07Sql")!
        .GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    private sealed class AcceptedDelivery : ITravelNotificationDelivery
    {
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) =>
            Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Accepted));
    }

    private sealed class SchedulerGateway : IWorkerGateway
    {
        private int calls;
        public bool WaitForCancellation { get; init; }
        public bool Cancelled { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Due { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            if (sql == Interrupted)
            {
                calls++;
                Entered.TrySetResult();
                if (WaitForCancellation)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { Cancelled = true; throw; }
                }
                if (calls == 1) throw new DataUnavailableException();
                if (calls == 2) throw new InvalidOperationException("private-sentinel");
                if (calls == 3) throw new HttpRequestException("private-sentinel");
                if (calls == 4) throw new OperationCanceledException("private-sentinel");
            }
            if (sql == ReminderSchedulerTests.Due) Due.TrySetResult();
            return new QueryResult([]);
        }
        public Task<bool> Health(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SchedulerLogger : ILogger<ReminderScheduler>
    {
        private readonly Channel<Entry> channel = Channel.CreateUnbounded<Entry>();
        public ConcurrentQueue<Entry> Entries { get; } = new();
        public Task<Entry> Next() => channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
            var entry = new Entry(logLevel, fields.GetValueOrDefault("Operation")?.ToString(), fields.GetValueOrDefault("Outcome")?.ToString(),
                fields.Count, formatter(state, exception), exception);
            Entries.Enqueue(entry);
            channel.Writer.TryWrite(entry);
        }
        public sealed record Entry(LogLevel Level, string? Operation, string? Outcome, int Fields, string Message, Exception? Exception);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualTimer? timer;
        public Task Created => created.Task;
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new ManualTimer(callback, state);
            created.TrySetResult();
            return timer;
        }
        public void Tick() => timer!.Fire();

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            public void Fire() { if (!disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class LimitedStore : ICosmosStore
    {
        private readonly ConcurrentDictionary<string, CosmosItem> items = new();
        private int revision;
        public List<int> BatchSizes { get; } = [];
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult(items.GetValueOrDefault(id));
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray());
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            BatchSizes.Add(writes.Count);
            if (writes.Count > 100) throw new InvalidOperationException("Cosmos transaction limit exceeded");
            if (writes.Any(write => items.GetValueOrDefault(write.Item.Id)?.ETag != write.Item.ETag)) return Task.FromResult(false);
            foreach (var write in writes)
                if (write.Delete) items.TryRemove(write.Item.Id, out _);
                else items[write.Item.Id] = write.Item with { ETag = (++revision).ToString() };
            return Task.FromResult(true);
        }
        public void Seed(string id, string trip, string? claimed)
        {
            var data = JsonSerializer.SerializeToElement(new
            {
                id, trip_id = trip, state = "submitting", attempts = 1, claimed_at = claimed, due_at = "2026-12-21T12:00:00.0000000Z",
                attempt_history = new Dictionary<string, object?> { ["1"] = new Dictionary<string, object?> { ["state"] = "submitting" } }
            });
            items[id] = new CosmosItem(id, "reminder", trip, data, (++revision).ToString());
        }
        public CosmosItem[] Snapshot() => items.Values.Where(item => item.Type == "reminder").ToArray();
        public bool HasCoordinator => items.Values.Any(item => item.Type == "coordinator");
    }
}
