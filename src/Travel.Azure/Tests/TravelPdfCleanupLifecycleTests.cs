using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelPdfCleanupLifecycleTests
{
    [TestMethod]
    public async Task Cleanup_failure_does_not_skip_the_pdf_sweeper_shutdown()
    {
        var sweep = new Sweep();
        var resolutions = 0;
        TripItCleanupService? cleanup = null;
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-pdf-cleanup-secret-for-tests"
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(), services =>
            {
                services.RemoveAll<IWorkerGateway>();
                services.AddSingleton<IWorkerGateway, UnavailableGateway>();
                services.RemoveAll<IPdfDraftSweep>();
                services.AddSingleton<IPdfDraftSweep>(sweep);
                services.RemoveAll<TripItCleanupService>();
                services.AddTransient(provider =>
                {
                    if (++resolutions > 1) throw new InvalidOperationException("synthetic cleanup failure");
                    cleanup = new TripItCleanupService(provider.GetRequiredService<IWorkerGateway>(),
                        provider.GetRequiredService<IOptions<TravelOptions>>(), provider.GetRequiredService<ILogger<TripItCleanupService>>());
                    return cleanup;
                });
            }));
        builder.Services.AddTravelApiPipeline();
        using var host = builder.Build();
        var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
        await pipeline.StartBackgroundServicesAsync(default);
        try
        {
            await sweep.Swept.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => pipeline.StopBackgroundServicesAsync(default));
            var calls = sweep.Calls;
            await Task.Delay(1300);
            Assert.AreEqual(calls, sweep.Calls);
        }
        finally
        {
            if (cleanup is not null) await cleanup.StopAsync(default);
            await pipeline.DisposeAsync();
        }
    }

    private sealed class Sweep : IPdfDraftSweep
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource Swept { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int IPdfDraftSweep.Sweep()
        {
            Interlocked.Increment(ref calls);
            Swept.TrySetResult();
            return 0;
        }
    }
}
