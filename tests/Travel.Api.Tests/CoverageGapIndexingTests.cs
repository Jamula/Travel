using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapIndexingTests
{
    [TestMethod]
    public async Task EnsureContainer_covers_policy_repair_and_progress_branches()
    {
        var desired = new ContainerProperties("data", "/partitionKey") { IndexingPolicy = CosmosIndexing.CreatePolicy() };
        var matched = JsonSerializer.Serialize(desired.IndexingPolicy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await using var repaired = new IndexingGateway("""{"automatic":false,"indexingMode":"none"}""", "100");
        await CosmosIndexing.EnsureContainerAsync(repaired.Client, "synthetic-db", desired, CancellationToken.None);
        Assert.IsTrue(repaired.Methods.Any(method => method.StartsWith("PUT", StringComparison.Ordinal)), string.Join(" | ", repaired.Methods));

        await using var current = new IndexingGateway(matched, "");
        await CosmosIndexing.EnsureContainerAsync(current.Client, "synthetic-db", desired, CancellationToken.None);
        Assert.IsFalse(current.Methods.Contains("PUT"));

        await using var invalid = new IndexingGateway(matched, "not-a-percent");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CosmosIndexing.EnsureContainerAsync(invalid.Client, "synthetic-db", desired, CancellationToken.None));
        await using var negative = new IndexingGateway(matched, "-1");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CosmosIndexing.EnsureContainerAsync(negative.Client, "synthetic-db", desired, CancellationToken.None));
        await using var overflow = new IndexingGateway(matched, "101");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => CosmosIndexing.EnsureContainerAsync(overflow.Client, "synthetic-db", desired, CancellationToken.None));

        await using var pending = new IndexingGateway(matched, "50", "100");
        await CosmosIndexing.EnsureContainerAsync(pending.Client, "synthetic-db", desired, CancellationToken.None);
        Assert.IsGreaterThan(1, pending.Reads);
    }

    private sealed class IndexingGateway : HttpMessageHandler, IAsyncDisposable
    {
        private readonly string containerJson;
        private readonly string[] progress;
        private int reads;
        public List<string> Methods { get; } = [];
        public int Reads => reads;
        public CosmosClient Client { get; }

        public IndexingGateway(string containerJson, params string[] progress)
        {
            this.containerJson = containerJson;
            this.progress = progress;
            Client = new CosmosClient("https://synthetic.documents.azure.com", Convert.ToBase64String(new byte[64]), new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                LimitToEndpoint = true,
                HttpClientFactory = () => new HttpClient(this, disposeHandler: false)
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method.Method + " " + request.RequestUri);
            var path = request.RequestUri!.AbsolutePath;
            var creatingContainer = path.Contains("/colls", StringComparison.OrdinalIgnoreCase);
            var body = path is "/" or "" ? AccountBody() : creatingContainer ? ContainerBody() : DatabaseBody();
            var quota = request.Headers.TryGetValues("x-ms-documentdb-populatequotainfo", out var values) && values.Any(value => value.Equals("true", StringComparison.OrdinalIgnoreCase));
            if (quota) Interlocked.Increment(ref reads);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("x-ms-request-charge", "1");
            response.Headers.TryAddWithoutValidation("x-ms-activity-id", Guid.NewGuid().ToString());
            response.Headers.TryAddWithoutValidation("x-ms-session-token", "1:1");
            response.Headers.TryAddWithoutValidation("x-ms-schemaversion", "1.0");
            response.Headers.TryAddWithoutValidation("lsn", "1");
            response.Headers.TryAddWithoutValidation("x-ms-last-state-change-utc", "Mon, 01 Jun 2026 00:00:00 GMT");
            response.Headers.TryAddWithoutValidation("x-ms-resource-quota", "collections=5000");
            response.Headers.TryAddWithoutValidation("x-ms-resource-usage", "collections=1");
            if (quota)
                response.Headers.TryAddWithoutValidation("x-ms-documentdb-collection-index-transformation-progress", progress[Math.Min(reads - 1, progress.Length - 1)]);
            return Task.FromResult(response);
        }

        private string ContainerBody() => $$"""
            {"id":"data","partitionKey":{"paths":["/partitionKey"],"kind":"Hash"},"indexingPolicy":{{containerJson}},"_rid":"syntheticcoll","_self":"dbs/syntheticdb/colls/syntheticcoll/","_etag":"\"synthetic-etag\"","_ts":1}
            """;

        private static string DatabaseBody() => """
            {"id":"synthetic-db","_rid":"syntheticdb","_self":"dbs/syntheticdb/","_etag":"\"synthetic-etag\"","_colls":"colls/","_users":"users/","_ts":1}
            """;

        private static string AccountBody() => """
            {"id":"synthetic","_self":"","_rid":"synthetic","writableLocations":[{"name":"Synthetic","databaseAccountEndpoint":"https://synthetic.documents.azure.com/"}],"readableLocations":[{"name":"Synthetic","databaseAccountEndpoint":"https://synthetic.documents.azure.com/"}],"userConsistencyPolicy":{"defaultConsistencyLevel":"Session"},"consistencyPolicy":{"defaultConsistencyLevel":"Session"},"addresses":"https://synthetic.documents.azure.com/","enableMultipleWriteLocations":false}
            """;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Task.CompletedTask;
        }
    }
}
