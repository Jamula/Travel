using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
    public async Task Scheduler_can_explicitly_disable_unattended_reminders()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway();
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1, UnattendedRemindersEnabled = false }), logger, clock);
        await scheduler.StartAsync(default);
        await scheduler.ExecuteTask!;
        Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsTrue(logger.Entries.IsEmpty);
    }

    [TestMethod]
    public async Task Scheduler_explicit_standalone_host_can_enable_the_timer()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway();
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1, UnattendedRemindersEnabled = true,
                ReminderSchedulingHost = TravelOptions.StandaloneSchedulingHost }), logger, clock);
        await scheduler.StartAsync(default);
        await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));
        for (var tick = 0; tick < 4; tick++)
        {
            clock.Tick();
            await logger.Next();
        }
        clock.Tick();
        await gateway.Due.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await scheduler.StopAsync(default);
        Assert.IsTrue(scheduler.ExecuteTask!.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task Scheduler_zero_interval_disables_even_when_explicitly_enabled()
    {
        var clock = new ManualClock();
        var gateway = new SchedulerGateway();
        var logger = new SchedulerLogger();
        using var provider = Services(gateway, clock);
        using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TravelOptions { ReminderSchedulingSeconds = 0, UnattendedRemindersEnabled = true,
                ReminderSchedulingHost = TravelOptions.StandaloneSchedulingHost }), logger, clock);
        await scheduler.StartAsync(default);
        await scheduler.ExecuteTask!;
        Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
        Assert.IsFalse(clock.Created.IsCompleted);
        Assert.IsFalse(gateway.Due.Task.IsCompleted);
        Assert.IsTrue(logger.Entries.IsEmpty);
    }

    [TestMethod]
    public async Task Functions_scheduler_itself_remains_disabled_unless_both_enablement_and_host_are_explicit()
    {
        foreach (var (enabled, host, seconds) in new (bool?, string?, int)[]
        {
            (null, null, 1), (null, TravelOptions.AzureFunctionsSchedulingHost, 1),
            (false, TravelOptions.AzureFunctionsSchedulingHost, 1), (true, null, 1),
            (true, TravelOptions.StandaloneSchedulingHost, 1), (true, TravelOptions.AzureFunctionsSchedulingHost, 0)
        })
        {
            var clock = new ManualClock();
            var gateway = new SchedulerGateway();
            var logger = new SchedulerLogger();
            using var provider = Services(gateway, clock);
            using var scheduler = new ReminderScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new TravelOptions { ReminderSchedulingSeconds = seconds, UnattendedRemindersEnabled = enabled,
                    ReminderSchedulingHost = host }), logger, clock, azureFunctions: true);
            await scheduler.StartAsync(default);
            await scheduler.ExecuteTask!;
            Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
            Assert.IsFalse(clock.Created.IsCompleted);
            Assert.IsFalse(gateway.Due.Task.IsCompleted);
            Assert.IsTrue(logger.Entries.IsEmpty);
        }
    }

    [TestMethod]
    public async Task Functions_scheduler_registration_applies_the_adapter_gate_when_resolved_directly()
    {
        foreach (var host in new string?[] { null, TravelOptions.AzureFunctionsSchedulingHost })
        {
            var clock = new ManualClock();
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:ReminderSchedulingSeconds"] = "1",
                ["Travel:ReminderSchedulingHost"] = host
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment, azureFunctions: true);
            builder.Services.AddSingleton<TimeProvider>(clock);
            using var provider = builder.Services.BuildServiceProvider();
            var scheduler = provider.GetServices<IHostedService>().OfType<ReminderScheduler>().Single();
            await scheduler.StartAsync(default);
            await scheduler.ExecuteTask!;
            Assert.IsTrue(scheduler.ExecuteTask.IsCompletedSuccessfully);
            Assert.IsFalse(clock.Created.IsCompleted);
        }
    }

    [TestMethod]
    public async Task Scheduler_fixture_dispatches_only_due_reminders_once_across_restarts_with_stable_keys()
    {
        var clock = new ManualClock();
        var gateway = new TestGateway();
        var delivery = new RecordingDelivery();
        using var provider = Services(gateway, clock, delivery);
        var firstTrip = "00000000-0000-0000-0000-000000000010";
        var secondTrip = "00000000-0000-0000-0000-000000000020";
        var before = "00000000-0000-0000-0000-000000000001";
        var at = "00000000-0000-0000-0000-000000000002";
        var after = "00000000-0000-0000-0000-000000000003";
        foreach (var trip in new[] { firstTrip, secondTrip })
            await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)",
                [trip, trip, trip, "2026-12-21T12:00:00.0000000Z", "2026-12-21T12:00:00.0000000Z"], default);
        foreach (var (id, trip, due) in new[]
        {
            (before, firstTrip, "2026-12-21T11:59:59.9999999Z"),
            (at, secondTrip, "2026-12-21T12:00:00.0000000Z"),
            (after, firstTrip, "2026-12-21T12:00:00.0000001Z")
        })
            await gateway.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                [id, trip, id, "deadline", "Synthetic scheduling fixture", due, $"travel-reminder:{id}", due, due], default);

        using (var scheduler = StartScheduler(provider, clock))
        {
            await scheduler.StartAsync(default);
            await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Tick();
            await delivery.WaitFor(2);
            await WaitForState(gateway, at, "accepted");
            await scheduler.StopAsync(default);
        }
        CollectionAssert.AreEqual(new[] { (before, $"travel-reminder:{before}"), (at, $"travel-reminder:{at}") },
            delivery.Requests.Select(request => (request.ReminderId, request.IdempotencyKey)).ToArray());
        Assert.AreEqual(firstTrip, delivery.Requests[0].TripId);
        Assert.AreEqual(secondTrip, delivery.Requests[1].TripId);
        Assert.IsTrue(delivery.Requests.All(request => request.Kind == "deadline" && request.Message == "Synthetic scheduling fixture"));
        Assert.AreEqual("pending", (await gateway.Query("SELECT state FROM m07_reminders WHERE id=?", [after], default)).First!.Value.Text("state"));

        clock.Reset();
        using (var scheduler = StartScheduler(provider, clock))
        {
            await scheduler.StartAsync(default);
            await clock.Created.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromTicks(1));
            clock.Tick();
            await delivery.WaitFor(3);
            await WaitForState(gateway, after, "accepted");
            await scheduler.StopAsync(default);
        }
        CollectionAssert.AreEqual(new[] { (before, $"travel-reminder:{before}"), (at, $"travel-reminder:{at}"), (after, $"travel-reminder:{after}") },
            delivery.Requests.Select(request => (request.ReminderId, request.IdempotencyKey)).ToArray());
        var rows = await gateway.Query("SELECT state,attempts FROM m07_reminders ORDER BY id", [], default);
        Assert.HasCount(3, rows.Rows);
        Assert.IsTrue(rows.Rows.All(row => row.Text("state") == "accepted" && row.Number("attempts") == 1));
    }

    [TestMethod]
    public void Scheduling_options_validate_interval_and_explicit_host_selection()
    {
        var validator = new TravelOptionsValidator(new TestEnvironment(), new ConfigurationBuilder().Build());
        var options = new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001" };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        Assert.AreEqual(30, options.ReminderSchedulingSeconds);
        Assert.IsNull(options.UnattendedRemindersEnabled);
        Assert.IsNull(options.ReminderSchedulingHost);
        foreach (var host in new[] { TravelOptions.StandaloneSchedulingHost, TravelOptions.AzureFunctionsSchedulingHost })
        {
            options.ReminderSchedulingHost = host;
            Assert.IsTrue(validator.Validate(null, options).Succeeded);
        }
        foreach (var host in new[] { "", "managed", "AZURE-FUNCTIONS", "azure-functions " })
        {
            options.ReminderSchedulingHost = host;
            var failure = validator.Validate(null, options);
            Assert.IsTrue(failure.Failed);
            Assert.IsTrue(failure.Failures!.Any(value => value.Contains("Travel:ReminderSchedulingHost", StringComparison.Ordinal)));
        }
        options.ReminderSchedulingHost = null;
        foreach (var seconds in new[] { 0, 1, 3600 })
        {
            options.ReminderSchedulingSeconds = seconds;
            Assert.IsTrue(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(options,
                new System.ComponentModel.DataAnnotations.ValidationContext(options), [], true));
        }
        foreach (var seconds in new[] { -1, 3601 })
        {
            options.ReminderSchedulingSeconds = seconds;
            Assert.IsFalse(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(options,
                new System.ComponentModel.DataAnnotations.ValidationContext(options), [], true));
        }
    }

    [TestMethod]
    public void Standalone_api_rejects_an_explicit_functions_host_selection()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
            ["Travel:ReminderSchedulingHost"] = TravelOptions.AzureFunctionsSchedulingHost
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        var failure = Assert.ThrowsExactly<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TravelOptions>>().Value);
        Assert.IsTrue(failure.Failures.Any(value => value.Contains("standalone API", StringComparison.Ordinal)));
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
        CollectionAssert.AreEqual(new[] { (CosmosReminderQuery.Interrupted, (string?)null, 99), (CosmosReminderQuery.Interrupted, (string?)null, 99),
            (CosmosReminderQuery.Due, (string?)null, 100) }, store.Queries.Select(query => (query.Query, query.Trip, query.Limit)).ToArray());
        Assert.AreEqual(0, store.Lists);
    }

    [TestMethod]
    public async Task Cosmos_dispatch_queries_only_due_candidates_and_uses_indexed_trip_and_tie_order()
    {
        var store = new LimitedStore();
        var gateway = new CosmosGateway(store);
        var service = new ReliabilityService(gateway, new TestClock(), new AcceptedDelivery());
        var first = Guid.NewGuid().ToString();
        var second = Guid.NewGuid().ToString();
        var now = "2026-12-21T12:00:00.0000000Z";
        var earlier = "2026-12-21T11:59:00.0000000Z";
        var future = "2026-12-21T12:01:00.0000000Z";
        var firstId = "00000000-0000-0000-0000-000000000001";
        var secondId = "00000000-0000-0000-0000-000000000002";
        store.Seed(secondId, second, null, "pending", now);
        store.Seed(firstId, first, null, "pending", now);
        store.Seed(Guid.NewGuid().ToString(), first, null, "pending", future);
        store.Seed(Guid.NewGuid().ToString(), first, null, "accepted", earlier);
        store.Seed(Guid.NewGuid().ToString(), first, null, "failed", earlier);
        var global = await service.DispatchDueAsync(null, 1, default);
        Assert.HasCount(1, global);
        Assert.AreEqual(firstId, global[0].Text("id"));
        var scoped = await service.DispatchDueAsync(second, 2, default);
        Assert.HasCount(1, scoped);
        Assert.AreEqual(secondId, scoped[0].Text("id"));
        Assert.HasCount(0, await service.DispatchDueAsync(first, 100, default));
        CollectionAssert.AreEqual(new[] { (CosmosReminderQuery.Interrupted, (string?)null, 99), (CosmosReminderQuery.Due, (string?)null, 1),
            (CosmosReminderQuery.Interrupted, second, 99), (CosmosReminderQuery.Due, second, 2),
            (CosmosReminderQuery.Interrupted, first, 99), (CosmosReminderQuery.Due, first, 100) },
            store.Queries.Select(query => (query.Query, query.Trip, query.Limit)).ToArray());
        Assert.AreEqual(0, store.Lists);
    }

    [TestMethod]
    public void Cosmos_reminder_queries_use_server_limits_and_indexed_fields_and_writes_publish_them()
    {
        var index = typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.ReminderIndex")!;
        var queryMethod = index.GetMethod("Query", BindingFlags.Static | BindingFlags.NonPublic)!;
        var due = (QueryDefinition)queryMethod.Invoke(null, [CosmosReminderQuery.Due, "now", null, 100])!;
        var interrupted = (QueryDefinition)queryMethod.Invoke(null, [CosmosReminderQuery.Interrupted, "threshold", "trip", 99])!;
        var scopedDue = (QueryDefinition)queryMethod.Invoke(null, [CosmosReminderQuery.Due, "now", "trip", 1])!;
        var globalInterrupted = (QueryDefinition)queryMethod.Invoke(null, [CosmosReminderQuery.Interrupted, "threshold", null, 1])!;
        StringAssert.Contains(due.QueryText, "SELECT TOP @limit");
        StringAssert.Contains(due.QueryText, "c.reminderState = @state");
        StringAssert.Contains(due.QueryText, "c.reminderDueAt <= @threshold");
        StringAssert.Contains(due.QueryText, "ORDER BY c.type ASC,c.reminderState ASC,c.reminderDueAt ASC,c.reminderId ASC");
        StringAssert.Contains(due.QueryText, "c.data");
        Assert.IsFalse(due.QueryText.Contains("c.tripId = @trip", StringComparison.Ordinal));
        Assert.IsFalse(due.QueryText.Contains("CONTAINS", StringComparison.Ordinal));
        StringAssert.Contains(interrupted.QueryText, "IS_STRING(c.reminderClaimedAt)");
        StringAssert.Contains(interrupted.QueryText, "c.reminderClaimedAt <= @threshold");
        StringAssert.Contains(interrupted.QueryText, "c.tripId = @trip");
        StringAssert.Contains(interrupted.QueryText, "ORDER BY c.type ASC,c.tripId ASC,c.reminderState ASC,c.reminderClaimedAt ASC,c.reminderId ASC");
        StringAssert.Contains(scopedDue.QueryText, "ORDER BY c.type ASC,c.tripId ASC,c.reminderState ASC,c.reminderDueAt ASC,c.reminderId ASC");
        StringAssert.Contains(globalInterrupted.QueryText, "ORDER BY c.type ASC,c.reminderState ASC,c.reminderClaimedAt ASC,c.reminderId ASC");
        Assert.IsFalse(globalInterrupted.QueryText.Contains("c.tripId = @trip", StringComparison.Ordinal));
        var policy = CosmosIndexing.CreatePolicy();
        foreach (var query in new[] { due, interrupted, scopedDue, globalInterrupted })
        {
            var order = query.QueryText.Split("ORDER BY ")[1].Split(',').Select(path => path.Trim().Split(' ')[0].Replace("c.", "/")).ToArray();
            Assert.IsTrue(policy.CompositeIndexes.Any(index => index.Select(path => path.Path).SequenceEqual(order)), query.QueryText);
        }
        CollectionAssert.AreEqual(new[] { ("@limit", (object)100), ("@type", (object)"reminder"), ("@state", (object)"pending"), ("@threshold", (object)"now") },
            due.GetQueryParameters().ToArray());
        CollectionAssert.AreEqual(new[] { ("@limit", (object)99), ("@type", (object)"reminder"), ("@state", (object)"submitting"), ("@threshold", (object)"threshold"), ("@trip", (object)"trip") },
            interrupted.GetQueryParameters().ToArray());
        CollectionAssert.AreEqual(new[] { ("@limit", (object)1), ("@type", (object)"reminder"), ("@state", (object)"pending"), ("@threshold", (object)"now"), ("@trip", (object)"trip") },
            scopedDue.GetQueryParameters().ToArray());
        CollectionAssert.AreEqual(new[] { ("@limit", (object)1), ("@type", (object)"reminder"), ("@state", (object)"submitting"), ("@threshold", (object)"threshold") },
            globalInterrupted.GetQueryParameters().ToArray());
        var encode = typeof(CosmosStore).GetMethod("Encode", BindingFlags.Static | BindingFlags.NonPublic)!;
        var data = JsonSerializer.SerializeToElement(new { id = "id", state = "submitting", due_at = "due", claimed_at = "claimed" });
        var encoded = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("physical", "reminder", "trip", data)])!;
        Assert.AreEqual("id", encoded["reminderId"]);
        Assert.AreEqual("submitting", encoded["reminderState"]);
        Assert.AreEqual("due", encoded["reminderDueAt"]);
        Assert.AreEqual("claimed", encoded["reminderClaimedAt"]);
        var cleared = JsonSerializer.SerializeToElement(new { id = "id", state = "failed", due_at = "due", claimed_at = (string?)null });
        var failed = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("physical", "reminder", "trip", cleared)])!;
        Assert.AreEqual("failed", failed["reminderState"]);
        Assert.IsFalse(failed.ContainsKey("reminderClaimedAt"));
        var unrelated = (Dictionary<string, string>)encode.Invoke(null, [new CosmosItem("physical", "trip", "trip", data)])!;
        Assert.IsFalse(unrelated.ContainsKey("reminderState"));
    }

    [TestMethod]
    public void Cosmos_reminder_index_backfill_preserves_unrelated_fields_and_is_idempotent()
    {
        var index = typeof(CosmosStore).Assembly.GetType("Travel.Api.Data.ReminderIndex")!;
        var backfill = index.GetMethod("Backfill", BindingFlags.Static | BindingFlags.NonPublic)!;
        var data = JsonSerializer.SerializeToElement(new { id = "id", state = "submitting", due_at = "due", claimed_at = "claimed" });
        var item = new Dictionary<string, string> { ["id"] = "physical", ["data"] = data.GetRawText(), ["custom"] = "keep", ["reminderState"] = "stale" };
        Assert.IsTrue((bool)backfill.Invoke(null, [item])!);
        Assert.AreEqual("keep", item["custom"]);
        Assert.AreEqual("id", item["reminderId"]);
        Assert.AreEqual("submitting", item["reminderState"]);
        Assert.AreEqual("due", item["reminderDueAt"]);
        Assert.AreEqual("claimed", item["reminderClaimedAt"]);
        Assert.IsFalse((bool)backfill.Invoke(null, [item])!);
        item["data"] = JsonSerializer.Serialize(new { id = "id", state = "failed", due_at = "due", claimed_at = (string?)null });
        Assert.IsTrue((bool)backfill.Invoke(null, [item])!);
        Assert.AreEqual("failed", item["reminderState"]);
        Assert.IsFalse(item.ContainsKey("reminderClaimedAt"));
    }

    private static ServiceProvider Services(IWorkerGateway gateway, TimeProvider clock, ITravelNotificationDelivery? delivery = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(gateway);
        services.AddSingleton(clock);
        services.AddSingleton<ITravelNotificationDelivery>(delivery ?? new AcceptedDelivery());
        services.AddScoped<ReliabilityService>();
        return services.BuildServiceProvider();
    }

    private static ReminderScheduler StartScheduler(ServiceProvider provider, TimeProvider clock) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TravelOptions { ReminderSchedulingSeconds = 1 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance, clock);

    private static async Task WaitForState(TestGateway gateway, string id, string state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await gateway.Query("SELECT state FROM m07_reminders WHERE id=?", [id], timeout.Token)).First?.Text("state") != state)
            await Task.Delay(10, timeout.Token);
    }

    private static string SqlText(string field) => (string)typeof(Reliability).Assembly.GetType("Travel.Api.M07Sql")!
        .GetField(field, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Travel";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class AcceptedDelivery : ITravelNotificationDelivery
    {
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) =>
            Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Accepted));
    }

    private sealed class RecordingDelivery : ITravelNotificationDelivery
    {
        private readonly ConcurrentQueue<TravelNotificationRequest> requests = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> received = new();
        public TravelNotificationRequest[] Requests => requests.ToArray();
        public Task WaitFor(int count)
        {
            if (requests.Count >= count) return Task.CompletedTask;
            var completion = received.GetOrAdd(count, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (requests.Count >= count) completion.TrySetResult();
            return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token)
        {
            requests.Enqueue(request);
            foreach (var (count, completion) in received)
                if (requests.Count >= count) completion.TrySetResult();
            return Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Accepted));
        }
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
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Task.FromResult(false);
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
        private TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ManualTimer? timer;
        private DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public Task Created => created.Task;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
        public void Reset() { created = new(TaskCreationOptions.RunContinuationsAsynchronously); timer = null; }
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
        public List<(CosmosReminderQuery Query, string? Trip, int Limit)> Queries { get; } = [];
        public int Lists { get; private set; }
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult(items.GetValueOrDefault(id));
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(items.ContainsKey(id));
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(ReadList(type, tripId));
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" &&
                item.Data.Text("user_id") == user).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Reminders(CosmosReminderQuery query, string threshold, string? tripId, int limit, CancellationToken token)
        {
            Queries.Add((query, tripId, limit));
            var interrupted = query == CosmosReminderQuery.Interrupted;
            var field = interrupted ? "claimed_at" : "due_at";
            var state = interrupted ? "submitting" : "pending";
            return Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "reminder" && (tripId is null || item.TripId == tripId) &&
                item.Data.Text("state") == state && item.Data.OptionalText(field) is { } value && string.CompareOrdinal(value, threshold) <= 0)
                .OrderBy(item => item.Data.Text(field), StringComparer.Ordinal).ThenBy(item => item.Data.Text("id"), StringComparer.Ordinal).Take(limit).ToArray());
        }
        private CosmosItem[] ReadList(string type, string? tripId)
        {
            Lists++;
            return items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray();
        }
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
        public void Seed(string id, string trip, string? claimed, string state = "submitting", string due = "2026-12-21T12:00:00.0000000Z")
        {
            var data = JsonSerializer.SerializeToElement(new
            {
                id, trip_id = trip, key = id, kind = "deadline", message = "Synthetic", idempotency_key = id, state, attempts = state == "pending" ? 0 : 1,
                claimed_at = claimed, due_at = due, created_at = due, updated_at = due,
                attempt_history = new Dictionary<string, object?> { ["1"] = new Dictionary<string, object?> { ["state"] = "submitting" } }
            });
            var physical = "reminder-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trip + "\0" + id))).ToLowerInvariant();
            items[physical] = new CosmosItem(physical, "reminder", trip, data, (++revision).ToString());
        }
        public CosmosItem[] Snapshot() => items.Values.Where(item => item.Type == "reminder").ToArray();
        public bool HasCoordinator => items.Values.Any(item => item.Type == "coordinator");
    }
}
