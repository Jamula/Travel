using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelCollaborationIndexTests
{
    [TestMethod]
    public async Task Functions_host_starts_and_stops_cosmos_backfill_without_http_or_reminder_enablement()
    {
        foreach (var (enabled, seconds) in new (string?, string)[] { (null, "30"), ("false", "1"), ("true", "0") })
        {
            var store = new IndexStore();
            var other = new OtherService();
            using var host = BuildHost(store, other, "cosmos", "https://cosmos.test", enabled, seconds);
            await host.StartAsync();
            try
            {
                await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.AreEqual(40, store.Limit);
                Assert.AreEqual(0, other.Starts);
            }
            finally { await host.StopAsync(); }
            await store.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(1, store.Calls);
            Assert.AreEqual(0, other.Stops);
        }
    }

    [TestMethod]
    public async Task Functions_host_does_not_start_backfill_for_worker_or_unconfigured_cosmos()
    {
        foreach (var (provider, endpoint) in new (string, string?)[] { ("worker", null), ("cosmos", null) })
        {
            var store = new IndexStore();
            var other = new OtherService();
            using var host = BuildHost(store, other, provider, endpoint, null, "1");
            await host.StartAsync();
            try
            {
                Assert.IsFalse(store.Started.Task.IsCompleted);
                Assert.AreEqual(0, store.Calls);
                Assert.AreEqual(0, other.Starts);
            }
            finally { await host.StopAsync(); }
            Assert.IsFalse(store.Stopped.Task.IsCompleted);
            Assert.AreEqual(0, other.Stops);
        }
    }

    [TestMethod]
    public async Task Maintenance_resolution_failure_does_not_block_functions_host_startup()
    {
        var logs = new CaptureLogs();
        using var host = BuildHost(new(), new(), "cosmos", "https://cosmos.test", null, "1", true, logs);
        await host.StartAsync();
        await host.StopAsync();
        var log = logs.Entries.Single();
        Assert.AreEqual("Travel.Api.Observability", log.Category);
        Assert.AreEqual(LogLevel.Warning, log.Level);
        Assert.AreEqual("collaboration.backfill", log.Fields["Operation"]);
        Assert.AreEqual("unavailable", log.Fields["Outcome"]);
        Assert.IsNull(log.Exception);
        Assert.IsFalse(log.Message.Contains("private maintenance sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Collaboration_index_start_propagates_cancellation_during_service_resolution()
    {
        using var host = BuildHost(new(), new(), "cosmos", "https://cosmos.test", null,         "1", true, cancellationFailure: true);
        var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => Invoke(pipeline, "StartCollaborationIndexAsync", cancellation.Token));
    }

    [TestMethod]
    public async Task Collaboration_index_start_is_idempotent_and_stop_is_a_no_op_before_start()
    {
        var store = new IndexStore();
        using var host = BuildHost(store, new(), "cosmos", "https://cosmos.test", null, "1");
        var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
        await Invoke(pipeline, "StopCollaborationIndexAsync");
        await Invoke(pipeline, "StopBackgroundServicesAsync");
        await host.StartAsync();
        try
        {
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Invoke(pipeline, "StartCollaborationIndexAsync");
            Assert.AreEqual(1, store.Calls);
        }
        finally { await host.StopAsync(); }
    }

    private static Task Invoke(TravelApiPipeline pipeline, string name, CancellationToken token = default) =>
        (Task)typeof(TravelApiPipeline).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(pipeline, [token])!;

    private static IHost BuildHost(IndexStore store, OtherService other, string provider, string? endpoint, string? enabled, string seconds, bool fail = false,
        ILoggerProvider? logs = null, bool cancellationFailure = false)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-index-secret-for-tests",
            ["Travel:DataProvider"] = provider,
            ["Travel:CosmosEndpoint"] = endpoint,
            ["Travel:UnattendedRemindersEnabled"] = enabled,
            ["Travel:ReminderSchedulingSeconds"] = seconds
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(), services =>
            {
                services.RemoveAll<ICosmosStore>();
                services.AddSingleton<ICosmosStore>(store);
                services.AddSingleton<IHostedService>(other);
                if (fail) services.AddSingleton<IHostedService>(_ =>
                {
                    if (cancellationFailure) throw new OperationCanceledException("synthetic cancellation sentinel");
                    throw new InvalidOperationException("private maintenance sentinel");
                });
                if (logs is not null) services.AddLogging(logging => logging.AddProvider(logs));
            }));
        builder.Services.AddTravelApiPipeline();
        return builder.Build();
    }

    private sealed class CaptureLogs : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, Dictionary<string, object?> Fields, Exception? Exception, string Message)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, this);
        public void Dispose() { }

        private sealed class Logger(string category, CaptureLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
                var values = fields.ToDictionary(field => field.Key, field => field.Value);
                if (values.ContainsKey("Operation"))
                    logs.Entries.Add((category, level, values, exception, formatter(state, exception)));
            }
        }
    }

    private sealed class OtherService : IHostedService
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public Task StartAsync(CancellationToken token) { Starts++; return Task.CompletedTask; }
        public Task StopAsync(CancellationToken token) { Stops++; return Task.CompletedTask; }
    }

    private sealed class IndexStore : ICosmosStore
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public int Limit { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> BackfillCollaboration(int limit, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            Limit = limit;
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { Stopped.TrySetResult(); throw; }
            return 0;
        }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult<CosmosItem?>(null);
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token) => Task.FromResult(true);
    }
}
