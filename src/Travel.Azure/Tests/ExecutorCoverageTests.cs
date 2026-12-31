using System.Collections;
using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Context.Features;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Azure.Functions.Worker.Invocation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class ExecutorCoverageTests
{
    [TestMethod]
    [DataRow("Api", "Travel.Azure.TravelHttp.Api", "GET", "/api/v1/auth/session", 401, "unauthorized", DisplayName = "API entry point")]
    [DataRow("Mcp", "Travel.Azure.TravelHttp.Mcp", "POST", "/mcp", 401, "2.0", DisplayName = "MCP entry point")]
    [DataRow("Readiness", "Travel.Azure.TravelHttp.Readiness", "GET", "/healthz", 200, "ok", DisplayName = "Readiness entry point")]
    [DataRow("McpDiscovery", "Travel.Azure.McpDiscoveryHttp.McpDiscovery", "GET", "/.well-known/oauth-protected-resource/api/mcp", 200, "https://travel.test/api/mcp", DisplayName = "Discovery entry point")]
    public async Task Generated_executor_dispatches_registered_http_functions(string name, string entryPoint, string method, string path, int status, string bodyValue)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-executor-bootstrap-secret",
            ["Travel:McpPublicOrigin"] = "https://travel.test",
            ["Travel:McpAuthorizationServers:0"] = "https://issuer.test/tenant"
        }).Build();
        await using var pipeline = new TravelApiPipeline(configuration, new Environment(), services =>
        {
            services.RemoveAll<IWorkerGateway>();
            services.AddSingleton<IWorkerGateway>(new Gateway());
        });
        var activator = new Activator(pipeline);
        using var host = Host(activator);
        var executor = host.Services.GetRequiredService<IFunctionExecutor>();
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("travel.test");
        http.Request.Path = path;
        http.Response.Body = new MemoryStream();
        if (name == "Mcp")
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            http.Request.Body = new MemoryStream(bytes);
            http.Request.ContentLength = bytes.Length;
            http.Request.ContentType = "application/json";
        }
        var context = new Context(entryPoint, http.Request) { InstanceServices = host.Services };
        await executor.ExecuteAsync(context);

        Assert.AreEqual(status, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(http.Response.Body);
        var value = name switch
        {
            "Api" => body.RootElement.GetProperty("error").GetProperty("code").GetString(),
            "Mcp" => body.RootElement.GetProperty("jsonrpc").GetString(),
            "Readiness" => body.RootElement.GetProperty("status").GetString(),
            _ => body.RootElement.GetProperty("resource").GetString()
        };
        Assert.AreEqual(bodyValue, value);
        Assert.IsInstanceOfType<EmptyResult>(context.GetInvocationResult().Value);
        Assert.AreSame(context, context.Binding.Context);
        Assert.AreEqual(name == "McpDiscovery" ? typeof(McpDiscoveryHttp) : typeof(TravelHttp), activator.Types.Single());
        Assert.AreSame(context, activator.Context);
    }

    [TestMethod]
    public async Task Generated_executor_dispatches_liveness_with_worker_request_and_token()
    {
        var activator = new Activator();
        using var host = Host(activator);
        var executor = host.Services.GetRequiredService<IFunctionExecutor>();
        using var cancellation = new CancellationTokenSource();
        var context = new Context("Travel.Azure.Health.Run", cancellation.Token) { InstanceServices = host.Services };
        var request = new LivenessRequest(context);
        context.Binding.Values = [request, context.CancellationToken];
        await executor.ExecuteAsync(context);

        var response = context.GetInvocationResult().Value as HttpResponseData;
        Assert.IsNotNull(response);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("no-store", response.Headers.GetValues("Cache-Control").Single());
        Assert.AreEqual(cancellation.Token, ((LivenessBody)response.Body).WriteToken);
        response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(response.Body);
        Assert.AreEqual("alive", body.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(typeof(Health), activator.Types.Single());
        Assert.AreSame(context, activator.Context);
        Assert.AreSame(context, context.Binding.Context);
    }

    [TestMethod]
    public async Task Generated_executor_binds_unknown_entry_points_without_activating_a_function()
    {
        var activator = new Activator();
        using var host = Host(activator);
        var executor = host.Services.GetRequiredService<IFunctionExecutor>();
        var context = new Context("Travel.Azure.TravelHttp.Unknown") { InstanceServices = host.Services };
        var original = new object();
        context.GetInvocationResult().Value = original;

        await executor.ExecuteAsync(context);

        Assert.AreSame(context, context.Binding.Context);
        Assert.AreEqual(1, context.Binding.Calls);
        Assert.AreEqual(0, activator.Types.Count);
        Assert.AreSame(original, context.GetInvocationResult().Value);
    }

    [TestMethod]
    public void Generated_executor_rejects_a_missing_activator()
    {
        using var host = Host(new Activator());
        var executor = host.Services.GetRequiredService<IFunctionExecutor>();
        var constructor = executor.GetType().GetConstructor([typeof(IFunctionActivator)])!;
        var exception = Assert.ThrowsExactly<TargetInvocationException>(() => constructor.Invoke([null]));
        var failure = exception.InnerException as ArgumentNullException;
        Assert.IsNotNull(failure);
        Assert.AreEqual("functionActivator", failure.ParamName);
    }

    private static IHost Host(Activator activator)
    {
        var builder = new HostBuilder().ConfigureServices(services =>
        {
            services.AddFunctionsWorkerDefaults();
            services.AddSingleton<IFunctionActivator>(activator);
        });
        new FunctionExecutorAutoStartup().Configure(builder);
        return builder.Build();
    }

    private sealed class Activator(TravelApiPipeline? pipeline = null) : IFunctionActivator
    {
        public List<Type> Types { get; } = [];
        public FunctionContext? Context { get; private set; }

        public object CreateInstance(Type type, FunctionContext context)
        {
            Types.Add(type);
            Context = context;
            if (type == typeof(Health)) return new Health();
            if (type == typeof(McpDiscoveryHttp)) return new McpDiscoveryHttp(pipeline!);
            if (type == typeof(TravelHttp)) return new TravelHttp(pipeline!);
            throw new InvalidOperationException("Unexpected function type.");
        }
    }

    private sealed class Context : FunctionContext
    {
        public Context(string entryPoint, params object[] values) : this(entryPoint, default, values) { }

        public Context(string entryPoint, CancellationToken token, params object[] values)
        {
            FunctionDefinition = new Definition(entryPoint);
            CancellationToken = token;
            Binding = new Binding(values);
            Features = new Features(this);
            Features.Set<IFunctionInputBindingFeature>(Binding);
        }

        public override string InvocationId => "synthetic-executor";
        public override string FunctionId => "synthetic-executor";
        public override TraceContext TraceContext => throw new NotSupportedException();
        public override BindingContext BindingContext => throw new NotSupportedException();
        public override Microsoft.Azure.Functions.Worker.RetryContext RetryContext => null!;
        public override IServiceProvider InstanceServices { get; set; } = null!;
        public override FunctionDefinition FunctionDefinition { get; }
        public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();
        public override IInvocationFeatures Features { get; }
        public override CancellationToken CancellationToken { get; }
        public Binding Binding { get; }
    }

    private sealed class Definition(string entryPoint) : FunctionDefinition
    {
        public override ImmutableArray<FunctionParameter> Parameters => [];
        public override string PathToAssembly => typeof(Health).Assembly.Location;
        public override string EntryPoint => entryPoint;
        public override string Id => entryPoint;
        public override string Name => entryPoint.Split('.')[^1];
        public override IImmutableDictionary<string, BindingMetadata> InputBindings => ImmutableDictionary<string, BindingMetadata>.Empty;
        public override IImmutableDictionary<string, BindingMetadata> OutputBindings => ImmutableDictionary<string, BindingMetadata>.Empty;
    }

    private sealed class Binding(params object[] values) : IFunctionInputBindingFeature
    {
        public object[] Values { get; set; } = values;
        public FunctionContext? Context { get; private set; }
        public int Calls { get; private set; }

        public ValueTask<FunctionInputBindingResult> BindFunctionInputAsync(FunctionContext context)
        {
            Context = context;
            Calls++;
            return ValueTask.FromResult(new FunctionInputBindingResult(Values));
        }
    }

    private sealed class Features : IInvocationFeatures
    {
        private readonly Dictionary<Type, object> values = [];

        public Features(FunctionContext context)
        {
            // The worker's binding-result feature is internal; use its actual implementation, not a reflection-based result.
            var core = typeof(FunctionContext).Assembly;
            var grpc = Assembly.Load("Microsoft.Azure.Functions.Worker.Grpc");
            var feature = core.GetType("Microsoft.Azure.Functions.Worker.Context.Features.IFunctionBindingsFeature", true)!;
            var implementation = grpc.GetType("Microsoft.Azure.Functions.Worker.Grpc.Features.GrpcFunctionBindingsFeature", true)!;
            var request = grpc.GetType("Microsoft.Azure.Functions.Worker.Grpc.Messages.InvocationRequest", true)!;
            var provider = core.GetType("Microsoft.Azure.Functions.Worker.OutputBindings.DefaultOutputBindingsInfoProvider", true)!;
            values[feature] = System.Activator.CreateInstance(implementation, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                [context, System.Activator.CreateInstance(request, true), System.Activator.CreateInstance(provider, true)], null)!;
        }

        public T? Get<T>() => values.TryGetValue(typeof(T), out var value) ? (T)value : default;
        public void Set<T>(T instance) => values[typeof(T)] = instance!;
        public IEnumerator<KeyValuePair<Type, object>> GetEnumerator() => values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class LivenessRequest(FunctionContext context) : HttpRequestData(context)
    {
        public override Stream Body => Stream.Null;
        public override HttpHeadersCollection Headers { get; } = new();
        public override IReadOnlyCollection<IHttpCookie> Cookies => [];
        public override Uri Url => new("https://travel.test/api/live");
        public override IEnumerable<ClaimsIdentity> Identities => [];
        public override string Method => "GET";
        public override HttpResponseData CreateResponse() => new LivenessResponse(FunctionContext);
    }

    private sealed class LivenessResponse(FunctionContext context) : HttpResponseData(context)
    {
        public override HttpStatusCode StatusCode { get; set; }
        public override HttpHeadersCollection Headers { get; set; } = new();
        public override Stream Body { get; set; } = new LivenessBody();
        public override HttpCookies Cookies { get; } = new LivenessCookies();
    }

    private sealed class LivenessBody : MemoryStream
    {
        public CancellationToken? WriteToken { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteToken = cancellationToken;
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            WriteToken = cancellationToken;
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }
    }

    private sealed class LivenessCookies : HttpCookies
    {
        public override void Append(string name, string value) { }
        public override void Append(IHttpCookie cookie) { }
        public override IHttpCookie CreateNew() => throw new NotSupportedException();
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
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token) => Task.FromResult(new QueryResult([]));
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;
    }
}
