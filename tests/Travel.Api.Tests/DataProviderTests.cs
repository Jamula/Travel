using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class DataProviderTests
{
    [TestMethod]
    public async Task Cosmos_is_default_and_missing_configuration_fails_closed()
    {
        var builder = Builder();
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        var gateway = provider.GetRequiredService<IWorkerGateway>();
        Assert.IsInstanceOfType<UnavailableGateway>(gateway);
        Assert.IsFalse(await gateway.Health(default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(Sql.Health, [], default));
    }

    [TestMethod]
    public void Cosmos_endpoint_registers_the_Cosmos_gateway()
    {
        var builder = Builder(new() { ["Travel:CosmosEndpoint"] = "https://travel.documents.azure.com:443/" });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.IsInstanceOfType<CosmosGateway>(provider.GetRequiredService<IWorkerGateway>());
    }

    [TestMethod]
    public void Aspire_connection_string_registers_Cosmos_for_local_development()
    {
        var connection = "AccountEndpoint=https://localhost:8081/;AccountKey=" + Convert.ToBase64String(new byte[64]);
        var builder = Builder(new() { ["ConnectionStrings:cosmos"] = connection });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.IsInstanceOfType<CosmosGateway>(provider.GetRequiredService<IWorkerGateway>());
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection(connection));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection("AccountEndpoint=https://travel.documents.azure.com:443/;AccountKey=synthetic"));
    }

    [TestMethod]
    public void Worker_is_explicitly_opt_in_only()
    {
        var builder = Builder(new()
        {
            ["Travel:DataProvider"] = "worker",
            ["Travel:GatewayUrl"] = "http://localhost:8788"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.IsInstanceOfType<WorkerGateway>(provider.GetRequiredService<IWorkerGateway>());
    }

    [TestMethod]
    public void Production_rejects_key_based_Cosmos_configuration()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
            ["Travel:CosmosConnectionString"] = "AccountEndpoint=https://localhost:8081/;AccountKey=synthetic"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.ThrowsExactly<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TravelOptions>>().Value);
    }

    [TestMethod]
    public void Production_accepts_a_protected_certificate_credential()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Travel test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
            ["Travel:CosmosEndpoint"] = "https://travel.documents.azure.com:443/",
            ["Travel:CosmosClientCertificate"] = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx)),
            ["AZURE_TENANT_ID"] = "11111111-1111-1111-1111-111111111111",
            ["AZURE_CLIENT_ID"] = "22222222-2222-2222-2222-222222222222"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        Assert.IsInstanceOfType<CosmosGateway>(provider.GetRequiredService<IWorkerGateway>());
        Assert.IsNotNull(provider.GetRequiredService<CosmosClient>());
    }

    [TestMethod]
    public void Production_rejects_an_invalid_certificate_without_exposing_it()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
            ["Travel:CosmosEndpoint"] = "https://travel.documents.azure.com:443/",
            ["Travel:CosmosClientCertificate"] = "invalid-protected-value",
            ["AZURE_TENANT_ID"] = "11111111-1111-1111-1111-111111111111",
            ["AZURE_CLIENT_ID"] = "22222222-2222-2222-2222-222222222222"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var provider = builder.Services.BuildServiceProvider();
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => provider.GetRequiredService<CosmosClient>());
        Assert.AreEqual("Travel Cosmos certificate authentication requires a valid protected PFX certificate.", exception.Message);
        Assert.IsFalse(exception.ToString().Contains("invalid-protected-value", StringComparison.Ordinal));
    }

    private static WebApplicationBuilder Builder(Dictionary<string, string?>? values = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        var configuration = new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001"
        };
        if (values is not null)
            foreach (var pair in values) configuration[pair.Key] = pair.Value;
        builder.Configuration.AddInMemoryCollection(configuration);
        return builder;
    }
}
