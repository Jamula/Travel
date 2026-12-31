using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelPdfImportTests
{
    [TestMethod]
    public async Task Functions_host_purges_expired_pdf_drafts_without_an_http_request()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-azure-pdf-sweep-secret-for-tests"
        });
        builder.Services.AddSingleton(provider => new TravelApiPipeline(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>()));
        builder.Services.AddTravelApiPipeline();
        using var host = builder.Build();
        var pipeline = host.Services.GetRequiredService<TravelApiPipeline>();
        var store = pipeline.Services.GetRequiredService<PdfDraftStore>();
        var clock = pipeline.Services.GetRequiredService<TimeProvider>();
        Assert.IsNotNull(store.Create("trip", [], [], clock.GetUtcNow().AddMinutes(-PdfImportPolicy.RetentionMinutes)));
        await host.StartAsync();
        try
        {
            var purged = false;
            for (var attempt = 0; attempt < 20 && !purged; attempt++)
            {
                await Task.Delay(150);
                purged = store.Count == 0;
            }
            Assert.IsTrue(purged);
            await host.StopAsync();
            Assert.IsNotNull(store.Create("trip", [], [], clock.GetUtcNow().AddMinutes(-PdfImportPolicy.RetentionMinutes)));
            await Task.Delay(1200);
            Assert.AreEqual(1, store.Count);
        }
        finally { await host.StopAsync(); }
    }
}
