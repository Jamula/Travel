var builder = DistributedApplication.CreateBuilder(args);

var bootstrapSecret = builder.AddParameter("bootstrap-secret", secret: true);
var gateway = builder.AddProject<Projects.Travel_DevGateway>("gateway")
    .WithHttpEndpoint(port: 8788, name: "http");
var api = builder.AddProject<Projects.Travel_Api>("api")
    .WithHttpEndpoint(port: 5080, name: "http")
    .WithEnvironment("Travel__GatewayUrl", "http://localhost:8788")
    .WithEnvironment("Travel__AllowedOrigins__0", "http://localhost:5173")
    .WithEnvironment("Travel__BootstrapSecret", bootstrapSecret)
    .WithReference(gateway);
builder.AddProject<Projects.Travel_Web>("web")
    .WithHttpEndpoint(port: 5173, name: "http")
    .WithReference(api);

builder.Build().Run();
