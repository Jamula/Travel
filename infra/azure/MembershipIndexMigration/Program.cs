using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Travel.Api.Data;

var endpoint = Environment.GetEnvironmentVariable("TRAVEL_COSMOS_ENDPOINT");
if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
    throw new InvalidOperationException("TRAVEL_COSMOS_ENDPOINT must be an HTTPS Cosmos account endpoint without credentials.");
var database = Environment.GetEnvironmentVariable("TRAVEL_COSMOS_DATABASE") ?? "travel";
var container = Environment.GetEnvironmentVariable("TRAVEL_COSMOS_CONTAINER") ?? "data";
var limit = 25;
if (args.Length == 2 && args[0] == "--limit" && int.TryParse(args[1], out var supplied)) limit = supplied;
else if (args.Length != 0) throw new ArgumentException("Usage: --limit 1..100");
if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
using var client = new CosmosClient(uri.AbsoluteUri, new DefaultAzureCredential(),
    new CosmosClientOptions { ApplicationName = "TravelMembershipIndexMigration", ConsistencyLevel = ConsistencyLevel.Session });
var store = new CosmosStore(client.GetContainer(database, container));
var changed = await store.MigrateMembershipIndex(limit, timeout.Token);
Console.WriteLine($"updated={changed}");
