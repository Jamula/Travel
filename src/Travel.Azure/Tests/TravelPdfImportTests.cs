using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelPdfImportTests
{
    [TestMethod]
    public async Task Functions_host_purges_expired_drafts_without_an_http_request_and_stops_the_sweeper()
    {
        var clock = new Clock();
        var store = new PdfDraftStore(clock);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        var sweep = new SweepProbe(store);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-pdf-secret-for-tests"
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(), services =>
            {
                services.RemoveAll<IWorkerGateway>();
                services.AddSingleton<IWorkerGateway>(new Gateway());
                services.RemoveAll<PdfDraftStore>();
                services.AddSingleton(store);
                services.RemoveAll<IPdfDraftSweep>();
                services.AddSingleton<IPdfDraftSweep>(sweep);
            }));
        builder.Services.AddTravelApiPipeline();
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            Assert.AreEqual(1, await sweep.First.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsNull(store.Get("trip", draft.Id));
        }
        finally { await host.StopAsync(); }
        var calls = sweep.Calls;
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        Assert.AreEqual(calls, sweep.Calls);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class SweepProbe(PdfDraftStore store) : IPdfDraftSweep
    {
        private readonly TaskCompletionSource<int> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        public Task<int> First => first.Task;
        public int Calls => Volatile.Read(ref calls);

        public int Sweep()
        {
            Interlocked.Increment(ref calls);
            var removed = store.Sweep();
            first.TrySetResult(removed);
            return removed;
        }
    }

    private sealed class Gateway : IWorkerGateway
    {
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken) => Task.FromResult(new QueryResult([]));
        public Task<bool> Health(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
