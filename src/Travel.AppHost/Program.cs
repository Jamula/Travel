using Microsoft.Azure.Cosmos;
using Travel.Api.Data;

var builder = DistributedApplication.CreateBuilder(args);

var bootstrapSecret = builder.AddParameter("bootstrap-secret", secret: true);
var cosmos = builder.AddAzureCosmosDB("cosmos")
    .RunAsEmulator(emulator => emulator.WithDataVolume("travel-cosmos"));
var database = cosmos.AddCosmosDatabase("travel");
var data = database.AddContainer("data", "/partitionKey");
data.Resource.ContainerProperties.IndexingPolicy = CosmosIndexing.CreatePolicy();
if (builder.ExecutionContext.IsRunMode)
{
    cosmos.OnResourceReady(async (resource, _, token) =>
    {
        var connection = await resource.ConnectionStringExpression.GetValueAsync(token);
        if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("The local Cosmos emulator connection string is unavailable.");
        using var client = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        await CosmosIndexing.EnsureContainerAsync(client, database.Resource.DatabaseName, data.Resource.ContainerProperties, token);
    });
}
var api = builder.AddProject<Projects.Travel_Api>("api")
    .WithHttpEndpoint(port: 5080, name: "http")
    .WithEnvironment("Travel__DataProvider", "cosmos")
    .WithEnvironment("Travel__CosmosDatabase", "travel")
    .WithEnvironment("Travel__CosmosContainer", "data")
    .WithEnvironment("Travel__AllowedOrigins__0", "http://localhost:5173")
    .WithEnvironment("Travel__BootstrapSecret", bootstrapSecret)
    .WithReference(cosmos)
    .WaitFor(cosmos);
builder.AddProject<Projects.Travel_Web>("web")
    .WithHttpEndpoint(port: 5173, name: "http")
    .WithReference(api);

builder.Build().Run();
