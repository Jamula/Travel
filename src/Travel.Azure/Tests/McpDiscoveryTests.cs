using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class McpDiscoveryTests
{
    [TestMethod]
    public async Task Dedicated_anonymous_well_known_route_exposes_configured_metadata_without_data()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway, true);
        var functions = new McpDiscoveryHttp(pipeline);
        foreach (var path in new[] { "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/api/mcp",
            "/api/.well-known/oauth-protected-resource", "/api/.well-known/oauth-protected-resource/api/mcp" })
        {
            var context = Request(path);
            Assert.IsInstanceOfType<EmptyResult>(await functions.McpDiscovery(context.Request));
            Assert.AreEqual(200, context.Response.StatusCode);
            Assert.AreEqual("https://travel.test/api/mcp", Body(context).GetProperty("resource").GetString());
            Assert.AreEqual("https://issuer.test/tenant", Body(context).GetProperty("authorization_servers")[0].GetString());
        }
        var direct = Request("/.well-known/oauth-protected-resource/mcp");
        await functions.McpDiscovery(direct.Request);
        Assert.AreEqual("https://travel.test/mcp", Body(direct).GetProperty("resource").GetString());
        var prefixed = Request("/api/.well-known/oauth-protected-resource/mcp");
        await functions.McpDiscovery(prefixed.Request);
        Assert.AreEqual("https://travel.test/mcp", Body(prefixed).GetProperty("resource").GetString());
        var mcp = new TravelHttp(pipeline);
        var alias = Request("/api/mcp/.well-known/oauth-protected-resource");
        await mcp.AzureMcp(alias.Request);
        Assert.AreEqual(200, alias.Response.StatusCode);
        Assert.AreEqual("https://travel.test/api/mcp", Body(alias).GetProperty("resource").GetString());
        Assert.IsFalse(Body(alias).TryGetProperty("scopes_supported", out _));
        var challenge = Request("/api/mcp", "POST");
        await mcp.AzureMcp(challenge.Request);
        Assert.AreEqual(401, challenge.Response.StatusCode);
        Assert.AreEqual("Bearer resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\"",
            challenge.Response.Headers.WWWAuthenticate.ToString());
        Assert.AreEqual(0, gateway.Queries);
        var trigger = typeof(McpDiscoveryHttp).GetMethod(nameof(McpDiscoveryHttp.McpDiscovery))!.GetParameters()[0].GetCustomAttribute<HttpTriggerAttribute>()!;
        Assert.AreEqual(".well-known/oauth-protected-resource/{*path}", trigger.Route);
        Assert.AreEqual(AuthorizationLevel.Anonymous, trigger.AuthLevel);
        CollectionAssert.AreEqual(new[] { "get" }, trigger.Methods);
        using var host = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "host.json")));
        var prefix = host.RootElement.GetProperty("extensions").GetProperty("http").GetProperty("routePrefix").GetString();
        Assert.AreEqual("api", prefix);
        Assert.AreEqual("/api/.well-known/oauth-protected-resource/api/mcp", "/" + prefix + "/" + trigger.Route!.Replace("{*path}", "api/mcp"));
    }

    [TestMethod]
    public async Task Discovery_fails_closed_without_an_authorization_server()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway, false);
        var context = Request("/.well-known/oauth-protected-resource/api/mcp");
        await new McpDiscoveryHttp(pipeline).McpDiscovery(context.Request);
        Assert.AreEqual(404, context.Response.StatusCode);
        var mcp = Request("/api/mcp", "POST");
        await new TravelHttp(pipeline).AzureMcp(mcp.Request);
        Assert.AreEqual(401, mcp.Response.StatusCode);
        Assert.AreEqual("Bearer", mcp.Response.Headers.WWWAuthenticate.ToString());
        Assert.AreEqual(0, gateway.Queries);
    }

    private static TravelApiPipeline Pipeline(Gateway gateway, bool oauth)
    {
        var values = new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-discovery-bootstrap-secret-for-tests" };
        if (oauth)
        {
            values["Travel:McpPublicOrigin"] = "https://travel.test";
            values["Travel:McpAuthorizationServers:0"] = "https://issuer.test/tenant";
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new TravelApiPipeline(configuration, new Environment(), services =>
        {
            services.RemoveAll<IWorkerGateway>();
            services.AddSingleton<IWorkerGateway>(gateway);
        });
    }

    private static DefaultHttpContext Request(string path, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("attacker.test");
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static JsonElement Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return JsonSerializer.Deserialize<JsonElement>(context.Response.Body);
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Travel.Azure.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class Gateway : IWorkerGateway
    {
        public int Queries { get; private set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            Queries++;
            throw new InvalidOperationException("Discovery must not query data.");
        }
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;
    }
}
