using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelReminderSchedulerTests
{
    [TestMethod]
    public async Task Functions_host_runs_scheduler_without_an_http_request_only_when_host_and_enablement_are_explicit()
    {
        var gateway = new SchedulerGateway();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-scheduler-secret-for-tests",
            ["Travel:ReminderSchedulingSeconds"] = "1",
            ["Travel:UnattendedRemindersEnabled"] = "true",
            ["Travel:ReminderSchedulingHost"] = TravelOptions.AzureFunctionsSchedulingHost
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(), services =>
            {
                services.RemoveAll<IWorkerGateway>();
                services.AddSingleton<IWorkerGateway>(gateway);
            }));
        builder.Services.AddTravelApiPipeline();
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            await gateway.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(gateway.ReceivedHttpRequest);
            Assert.IsTrue(gateway.Queries >= 2);
            var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("travel.test");
            context.Request.Path = "/healthz";
            context.Response.Body = new MemoryStream();
            await pipeline.Invoke(context);
            Assert.AreEqual(200, context.Response.StatusCode);
            context.Response.Body.Position = 0;
            using var body = await JsonDocument.ParseAsync(context.Response.Body);
            Assert.AreEqual("ok", body.RootElement.GetProperty("status").GetString());
            await host.StopAsync();
            var queries = gateway.Queries;
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
            Assert.AreEqual(queries, gateway.Queries);
        }
        finally { await host.StopAsync(); }
    }

    [TestMethod]
    public async Task Managed_http_host_gates_unattended_reminders_by_default_and_when_explicitly_disabled()
    {
        foreach (var gate in new string?[] { null, "false" })
        {
            var gateway = new SchedulerGateway();
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-azure-scheduler-secret-for-tests",
                ["Travel:ReminderSchedulingSeconds"] = "1",
                ["Travel:UnattendedRemindersEnabled"] = gate
            });
            builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
                provider.GetRequiredService<IHostEnvironment>(), services =>
                {
                    services.RemoveAll<IWorkerGateway>();
                    services.AddSingleton<IWorkerGateway>(gateway);
                }));
            builder.Services.AddTravelApiPipeline();
            using var host = builder.Build();
            await host.StartAsync();
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200));
                Assert.AreEqual(0, gateway.Queries);
                Assert.IsFalse(gateway.Dispatched.Task.IsCompleted);
                var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
                var context = new DefaultHttpContext();
                context.Request.Method = "GET";
                context.Request.Scheme = "https";
                context.Request.Host = new HostString("travel.test");
                context.Request.Path = "/healthz";
                context.Response.Body = new MemoryStream();
                await pipeline.Invoke(context);
                Assert.AreEqual(200, context.Response.StatusCode);
                Assert.IsTrue(gateway.ReceivedHttpRequest);
                Assert.AreEqual(1, gateway.HealthCalls);
                Assert.AreEqual(0, gateway.Queries);
            }
            finally { await host.StopAsync(); }
        }
    }

    [TestMethod]
    public async Task Managed_host_requires_an_explicit_host_selection_when_enabled_and_fails_closed()
    {
        foreach (var selection in new string?[] { null, TravelOptions.StandaloneSchedulingHost })
        {
            var gateway = new SchedulerGateway();
            using var host = SchedulerHost(gateway, "true", selection);
            var failure = await Assert.ThrowsExactlyAsync<OptionsValidationException>(() => host.StartAsync());
            Assert.IsTrue(failure.Failures.Any(value => value.Contains("Travel:ReminderSchedulingHost", StringComparison.Ordinal)));
            Assert.AreEqual(0, gateway.Queries);
            Assert.IsFalse(gateway.Dispatched.Task.IsCompleted);
        }
    }

    [TestMethod]
    public async Task Managed_host_stays_disabled_when_host_is_selected_without_enablement_or_interval_is_zero()
    {
        foreach (var (enabled, selection, seconds) in new (string?, string?, string)[]
        {
            (null, TravelOptions.AzureFunctionsSchedulingHost, "1"),
            ("false", TravelOptions.AzureFunctionsSchedulingHost, "1"),
            ("true", TravelOptions.AzureFunctionsSchedulingHost, "0"),
            ("true", null, "0"),
            ("true", TravelOptions.StandaloneSchedulingHost, "0")
        })
        {
            var gateway = new SchedulerGateway();
            using var host = SchedulerHost(gateway, enabled, selection, seconds);
            await host.StartAsync();
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200));
                Assert.AreEqual(0, gateway.Queries);
                Assert.IsFalse(gateway.Dispatched.Task.IsCompleted);
            }
            finally { await host.StopAsync(); }
        }
    }

    [TestMethod]
    public async Task Functions_pipeline_disposal_waits_for_an_in_flight_scheduled_dispatch_to_stop()
    {
        var gateway = new SchedulerGateway { WaitForReminderCancellation = true };
        using var host = SchedulerHost(gateway, "true", TravelOptions.AzureFunctionsSchedulingHost);
        await host.StartAsync();
        try
        {
            await gateway.Dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(gateway.ReceivedHttpRequest);
            var disposal = host.Services.GetRequiredService<TravelApiPipeline>().DisposeAsync().AsTask();
            await gateway.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(disposal.IsCompleted);
            gateway.Release.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            gateway.Release.TrySetResult();
            await host.StopAsync();
        }
    }

    private static IHost SchedulerHost(SchedulerGateway gateway, string? enabled, string? host, string seconds = "1")
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-scheduler-secret-for-tests",
            ["Travel:ReminderSchedulingSeconds"] = seconds,
            ["Travel:UnattendedRemindersEnabled"] = enabled,
            ["Travel:ReminderSchedulingHost"] = host
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(), services =>
            {
                services.RemoveAll<IWorkerGateway>();
                services.AddSingleton<IWorkerGateway>(gateway);
            }));
        builder.Services.AddTravelApiPipeline();
        return builder.Build();
    }

    private sealed class SchedulerGateway : IWorkerGateway
    {
        private int queries;
        private int healthCalls;
        public bool WaitForReminderCancellation { get; init; }
        public TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReceivedHttpRequest { get; private set; }
        public int Queries => Volatile.Read(ref queries);
        public int HealthCalls => Volatile.Read(ref healthCalls);
        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref queries);
            if (sql == Sql.Health) ReceivedHttpRequest = true;
            if (sql.Contains("m07_reminders", StringComparison.Ordinal) && sql.Contains("ORDER BY r.due_at", StringComparison.Ordinal))
            {
                Dispatched.TrySetResult();
                if (WaitForReminderCancellation)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        Cancelled.TrySetResult();
                        await Release.Task;
                        throw;
                    }
                }
            }
            return sql == Sql.Health ? new QueryResult([JsonSerializer.SerializeToElement(new { ok = 1 })]) : new QueryResult([]);
        }
        public Task<bool> Health(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref healthCalls);
            ReceivedHttpRequest = true;
            return Task.FromResult(true);
        }
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
