using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelReminderSchedulerTests
{
    [TestMethod]
    public async Task Functions_host_runs_scheduler_from_shared_pipeline_without_an_http_request()
    {
        var gateway = new SchedulerGateway();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-scheduler-secret-for-tests",
            ["Travel:ReminderSchedulingSeconds"] = "1"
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

    private sealed class SchedulerGateway : IWorkerGateway
    {
        private int queries;
        public TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReceivedHttpRequest { get; private set; }
        public int Queries => Volatile.Read(ref queries);
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref queries);
            if (sql == Sql.Health) ReceivedHttpRequest = true;
            if (sql.Contains("m07_reminders", StringComparison.Ordinal) && sql.Contains("ORDER BY r.due_at", StringComparison.Ordinal))
                Dispatched.TrySetResult();
            return Task.FromResult(sql == Sql.Health ? new QueryResult([JsonSerializer.SerializeToElement(new { ok = 1 })]) : new QueryResult([]));
        }
        public Task<bool> Health(CancellationToken cancellationToken) { ReceivedHttpRequest = true; return Task.FromResult(true); }
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
