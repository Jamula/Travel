using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class McpOAuthTests
{
    private const string Origin = "https://travel.test";
    private const string Issuer = "https://issuer.test/tenant";
    private const string SecondIssuer = "https://second.test/tenant";
    private const string Keys = "https://issuer.test/keys";
    private const string NewKeys = "https://issuer.test/new-keys";
    private const string OAuth = "https://issuer.test/.well-known/oauth-authorization-server/tenant";
    private const string Oidc = "https://issuer.test/tenant/.well-known/openid-configuration";
    private static readonly MethodInfo ValidateMethod = typeof(McpJwtValidator).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [TestMethod]
    public async Task Supported_algorithms_and_signatures_are_verified_with_key_filters()
    {
        foreach (var algorithm in new[] { "RS256", "PS256", "ES256" })
        {
            using var key = new Signer(algorithm);
            var fixture = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } })), pinned: true);
            Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "travel:read"))).Scope);
            Assert.IsNull(await fixture.Validate(key.Token("key", "travel:read", wrongSignature: true)));
            Assert.IsNull(await fixture.Validate(key.Token("key", "travel:read", algorithm: algorithm == "ES256" ? "RS256" : "ES256")));
            Assert.IsNull(await fixture.Validate(key.Token("missing", "travel:read")));
        }
        using var rsa = new Signer("RS256");
        var generic = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { rsa.Jwk("key", algorithm: null, use: null) } })), pinned: true);
        Assert.AreEqual("write", (await generic.Validate(rsa.Token("key", "write"))).Scope);
        foreach (var invalid in new[]
        {
            rsa.Jwk("key", use: "enc"), rsa.Jwk("key", algorithm: "HS256"), rsa.Jwk("key", operations: new[] { "sign" }),
            rsa.Jwk("key", operations: new object[] { 1 }), rsa.Jwk("key", use: ""), rsa.Jwk("key", keyType: "oct")
        })
        {
            var fixture = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { invalid } })), pinned: true);
            Assert.IsNull(await fixture.Validate(rsa.Token("key", "read")));
        }
        var duplicates = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { rsa.Jwk("key"), rsa.Jwk("key") } })), pinned: true);
        Assert.IsNull(await duplicates.Validate(rsa.Token("key", "read")));
        using var ec = new Signer("ES256");
        var wrongCurve = ec.Jwk("key"); wrongCurve["crv"] = "P-384";
        var curve = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { wrongCurve } })), pinned: true);
        Assert.IsNull(await curve.Validate(ec.Token("key", "read")));
    }

    [TestMethod]
    public async Task Scope_and_scp_support_builtins_and_explicit_issuer_mappings()
    {
        using var key = new Signer("RS256");
        var fixture = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } })), pinned: true);
        fixture.Options.McpOAuthIssuers[0].ScopeGrants = new(StringComparer.Ordinal)
        {
            ["api://approved/read"] = "read", ["api://approved/write"] = "write"
        };
        fixture.Options.McpOAuthIssuers[0].ScopeMappings = [new() { Scope = "api://approved/indexed", Grant = "read" }];
        foreach (var scope in new[] { "read", "travel:read", "api://approved/read" })
            Assert.AreEqual("read", (await fixture.Validate(key.Token("key", scope))).Scope);
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "api://approved/indexed"))).Scope);
        foreach (var scope in new[] { "write", "travel:write", "api://approved/write" })
            Assert.AreEqual("write", (await fixture.Validate(key.Token("key", scope))).Scope);
        Assert.AreEqual("write", (await fixture.Validate(key.Token("key", "read travel:write unrelated"))).Scope);
        Assert.AreEqual("write", (await fixture.Validate(key.Token("key", null, claims: new() { ["scp"] = new[] { "api://approved/write", "read" } }))).Scope);
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", null, claims: new() { ["scp"] = "read" }))).Scope);
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "travel:read", claims: new() { ["scp"] = new[] { "read" } }))).Scope);
        Assert.IsNull(await fixture.Validate(key.Token("key", "travel:write", claims: new() { ["scp"] = "read" })));
        Assert.IsNull(await fixture.Validate(key.Token("key", null, claims: new() { ["scp"] = new[] { "unmapped" } })));
        Assert.IsNull(await fixture.Validate(key.Token("key", "api://unapproved/write")));
        Assert.IsNull(await fixture.Validate(key.Token("key", null, claims: new() { ["scp"] = new object[] { 1 } })));
        Assert.IsNull(await fixture.Validate(key.Token("key", null, claims: new() { ["scp"] = new string[0] })));
        Assert.IsNull(await fixture.Validate(key.Token("key", "read", claims: new() { ["scope"] = new[] { "read" } })));
        Assert.IsNull(await fixture.Validate(key.Token("key", null)));
        var isolated = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } })), pinned: true);
        isolated.Options.McpOAuthIssuers[0].ScopeGrants = new() { ["api://approved/read"] = "read" };
        Assert.IsNull(await isolated.Validate(key.Token("key", "api://approved/read", issuer: SecondIssuer)));
        isolated.Options.McpAuthorizationServers = [Issuer, SecondIssuer];
        isolated.Options.McpOAuthIssuers = [isolated.Options.McpOAuthIssuers[0], new() { Issuer = SecondIssuer, JwksUri = Keys }];
        Assert.IsNull(await isolated.Validate(key.Token("key", "api://approved/read", issuer: SecondIssuer)));
    }

    [TestMethod]
    public async Task Expiry_is_rechecked_after_the_fetch_and_after_waiting_for_the_key_lock()
    {
        using var key = new Signer("RS256");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture(async (uri, cancellation) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(cancellation);
            return Json(new { keys = new[] { key.Jwk("key") } });
        }, pinned: true);
        var token = key.Token("key", "read", expiry: fixture.Clock.GetUtcNow().AddSeconds(2).ToUnixTimeSeconds());
        var first = fixture.Validate(token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Validate(token);
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        finish.SetResult();
        Assert.IsNull(await first);
        Assert.IsNull(await second);
        Assert.AreEqual(1, fixture.Calls.Count);
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read", expiry: fixture.Clock.GetUtcNow().AddSeconds(60).ToUnixTimeSeconds()))).Scope);
        Assert.AreEqual(1, fixture.Calls.Count);
    }

    [TestMethod]
    public async Task Unknown_kid_refreshes_once_with_cooldown_and_concurrent_coordination()
    {
        using var old = new Signer("RS256");
        using var rotated = new Signer("RS256");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var fixture = new Fixture(async (uri, cancellation) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Json(new { keys = new[] { old.Jwk("old") } });
            started.TrySetResult();
            await finish.Task.WaitAsync(cancellation);
            return Json(new { keys = new[] { old.Jwk("old"), rotated.Jwk("new") } });
        }, pinned: true);
        Assert.AreEqual("read", (await fixture.Validate(old.Token("old", "read"))).Scope);
        var token = rotated.Token("new", "read");
        var validations = Enumerable.Range(0, 8).Select(_ => fixture.Validate(token)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        finish.SetResult();
        foreach (var validation in validations) Assert.AreEqual("read", (await validation).Scope);
        Assert.AreEqual(2, fixture.Calls.Count);
        Assert.IsNull(await fixture.Validate(rotated.Token("missing", "read")));
        Assert.AreEqual(2, fixture.Calls.Count);
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.IsNull(await fixture.Validate(rotated.Token("missing", "read")));
        Assert.AreEqual(3, fixture.Calls.Count);
    }

    [TestMethod]
    public async Task Discovery_expires_and_failed_keys_trigger_bounded_rediscovery()
    {
        using var key = new Signer("RS256");
        var current = Keys;
        var fail = false;
        var fixture = new Fixture((uri, _) =>
        {
            if (uri == OAuth) return Task.FromResult(Json(new { issuer = Issuer, jwks_uri = current }));
            if (uri == Keys && fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } }));
        });
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read"))).Scope);
        Assert.AreEqual(1, fixture.Calls.Count(uri => uri == OAuth));
        fixture.Clock.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));
        current = NewKeys;
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read"))).Scope);
        Assert.AreEqual(2, fixture.Calls.Count(uri => uri == OAuth));
        Assert.AreEqual(1, fixture.Calls.Count(uri => uri == NewKeys));

        var fallback = Keys;
        var unavailable = false;
        var rediscovery = new Fixture((uri, _) =>
        {
            if (uri == OAuth) return Task.FromResult(Json(new { issuer = Issuer, jwks_uri = fallback }));
            if (uri == Keys && unavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } }));
        });
        Assert.AreEqual("read", (await rediscovery.Validate(key.Token("key", "read"))).Scope);
        unavailable = true;
        fallback = NewKeys;
        Assert.IsNull(await rediscovery.Validate(key.Token("missing", "read")));
        Assert.AreEqual(2, rediscovery.Calls.Count(uri => uri == OAuth));
        Assert.AreEqual(1, rediscovery.Calls.Count(uri => uri == NewKeys));
        Assert.IsNull(await rediscovery.Validate(key.Token("missing", "read")));
        Assert.AreEqual(2, rediscovery.Calls.Count(uri => uri == OAuth));
        Assert.AreEqual(1, rediscovery.Calls.Count(uri => uri == NewKeys));
        Assert.AreEqual("read", (await rediscovery.Validate(key.Token("key", "read"))).Scope);
    }

    [TestMethod]
    public async Task Malformed_metadata_falls_back_and_failed_discovery_is_cached_per_issuer()
    {
        using var key = new Signer("RS256");
        foreach (var malformed in new[] { "<html>no</html>", "{", "null", "{}", "{\"issuer\":\"https://other.test\",\"jwks_uri\":\"https://issuer.test/keys\"}",
            "{\"issuer\":\"https://issuer.test/tenant\",\"jwks_uri\":\"https://attacker.test/keys\"}" })
        {
            var fixture = new Fixture((uri, _) => Task.FromResult(uri == OAuth ? Raw(malformed) :
                uri == Oidc ? Json(new { issuer = Issuer, jwks_uri = Keys }) : Json(new { keys = new[] { key.Jwk("key") } })));
            Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read"))).Scope, malformed);
            CollectionAssert.AreEqual(new[] { OAuth, Oidc, Keys }, fixture.Calls.ToArray());
        }
        var unavailableKey = false;
        var fallback = new Fixture((uri, _) => Task.FromResult(uri == OAuth ? Raw("not json") :
            uri == Oidc ? Json(new { issuer = Issuer, jwks_uri = Keys }) :
            unavailableKey ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(new { keys = new[] { key.Jwk("key") } })));
        Assert.AreEqual("read", (await fallback.Validate(key.Token("key", "read"))).Scope);
        unavailableKey = true;
        Assert.IsNull(await fallback.Validate(key.Token("missing", "read")));
        Assert.AreEqual(1, fallback.Calls.Count(uri => uri == OAuth));
        Assert.AreEqual(2, fallback.Calls.Count(uri => uri == Oidc));
        var available = false;
        var failed = new Fixture((uri, _) => Task.FromResult(uri == OAuth || uri == Oidc ?
            available ? Json(new { issuer = Issuer, jwks_uri = Keys }) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
            Json(new { keys = new[] { key.Jwk("key") } })));
        Assert.IsNull(await failed.Validate(key.Token("key", "read")));
        Assert.IsNull(await failed.Validate(key.Token("key", "read")));
        Assert.AreEqual(1, failed.Calls.Count(uri => uri == OAuth));
        Assert.AreEqual(1, failed.Calls.Count(uri => uri == Oidc));
        available = true;
        Assert.IsNull(await failed.Validate(key.Token("key", "read")));
        failed.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.AreEqual("read", (await failed.Validate(key.Token("key", "read"))).Scope);
        Assert.AreEqual(2, failed.Calls.Count(uri => uri == OAuth));
    }

    [TestMethod]
    public async Task Slow_issuer_does_not_block_other_uris_and_failed_keys_are_cached()
    {
        using var key = new Signer("RS256");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var available = false;
        var fixture = new Fixture(async (uri, cancellation) =>
        {
            if (uri == Keys)
            {
                if (!available)
                {
                    started.TrySetResult();
                    await finish.Task.WaitAsync(cancellation);
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
            }
            return Json(new { keys = new[] { key.Jwk("key") } });
        }, pinned: true);
        fixture.Options.McpAuthorizationServers = [Issuer, SecondIssuer];
        fixture.Options.McpOAuthIssuers = [fixture.Options.McpOAuthIssuers[0], new() { Issuer = SecondIssuer, JwksUri = "https://second.test/keys" }];
        var first = fixture.Validate(key.Token("key", "read"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Validate(key.Token("key", "read", issuer: SecondIssuer));
        Assert.AreEqual(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(3))));
        Assert.AreEqual("read", (await second).Scope);
        finish.SetResult();
        Assert.IsNull(await first);
        available = true;
        Assert.IsNull(await fixture.Validate(key.Token("key", "read")));
        Assert.AreEqual(1, fixture.Calls.Count(uri => uri == Keys));
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read"))).Scope);
        Assert.AreEqual(2, fixture.Calls.Count(uri => uri == Keys));
    }

    [TestMethod]
    public async Task Jwks_document_and_key_limits_are_enforced_for_known_and_streamed_content_lengths()
    {
        using var key = new Signer("RS256");
        var documents = new[]
        {
            Raw("not json"), Raw("{"), Json(new { keys = Enumerable.Range(0, 101).Select(_ => key.Jwk("key")).ToArray() }),
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string(' ', 262_145)) },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ChunkedStream(Encoding.UTF8.GetBytes(new string(' ', 262_145)))) }
        };
        foreach (var document in documents)
        {
            var fixture = new Fixture((uri, _) => Task.FromResult(document), pinned: true);
            Assert.IsNull(await fixture.Validate(key.Token("key", "read")));
            Assert.AreEqual(1, fixture.Calls.Count);
        }
        var exact = JsonSerializer.Serialize(new { keys = new[] { key.Jwk("key") } });
        var exactFixture = new Fixture((uri, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new ChunkedStream(Encoding.UTF8.GetBytes(exact.PadRight(262_144)))) }), pinned: true);
        Assert.AreEqual("read", (await exactFixture.Validate(key.Token("key", "read"))).Scope);
    }

    [TestMethod]
    public async Task Gateway_encodes_the_target_uri_and_preserves_pinned_cross_host_keys()
    {
        using var key = new Signer("RS256");
        const string pinned = "https://traveljamula.ciamlogin.com/06b3fa70-2f4e-4e65-87fe-bad522ac2705/discovery/v2.0/keys";
        const string gateway = "http://localhost:8181";
        var fixture = new Fixture((uri, _) => Task.FromResult(Json(new { keys = new[] { key.Jwk("key") } })), pinned: true);
        fixture.Options.DataProvider = "worker";
        fixture.Options.McpOAuthGatewayUrl = gateway;
        fixture.Options.McpOAuthIssuers[0].JwksUri = pinned;
        Assert.AreEqual("read", (await fixture.Validate(key.Token("key", "read"))).Scope);
        var target = new Uri(fixture.Calls.Single());
        Assert.AreEqual("localhost", target.Host);
        Assert.AreEqual("/fetch", target.AbsolutePath);
        Assert.AreEqual(pinned, Uri.UnescapeDataString(target.Query["?url=".Length..]));
    }

    [TestMethod]
    public async Task Linked_timeout_covers_headers_and_entire_response_body()
    {
        using var key = new Signer("RS256");
        var headers = new Fixture(async (uri, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return Json(new { });
        }, pinned: true);
        var body = new Fixture((uri, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new SlowStream()) }), pinned: true);
        var validations = new[] { headers.Validate(key.Token("key", "read")), body.Validate(key.Token("key", "read")) };
        foreach (var validation in validations) Assert.IsNull(await validation.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.AreEqual(1, headers.Calls.Count);
        Assert.AreEqual(1, body.Calls.Count);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static HttpResponseMessage Raw(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "text/html") };

    private sealed class Fixture : IHttpClientFactory
    {
        private readonly Func<string, CancellationToken, Task<HttpResponseMessage>> handler;
        private readonly Lazy<McpJwtValidator> validator;
        public TravelOptions Options { get; } = new() { McpPublicOrigin = Origin, McpOAuthAudience = Origin, McpAuthorizationServers = [Issuer] };
        public TestClock Clock { get; } = new();
        public ConcurrentQueue<string> Calls { get; } = new();
        public Fixture(Func<string, CancellationToken, Task<HttpResponseMessage>> handler, bool pinned = false)
        {
            this.handler = handler;
            if (pinned) Options.McpOAuthIssuers = [new() { Issuer = Issuer, JwksUri = Keys }];
            validator = new(() => new(Microsoft.Extensions.Options.Options.Create(Options), this, Clock, new Environment()));
        }
        public async Task<Token> Validate(string value)
        {
            var task = (Task)ValidateMethod.Invoke(validator.Value, [value, "/mcp", CancellationToken.None])!;
            await task;
            var result = task.GetType().GetProperty("Result")!.GetValue(task);
            return result is null ? null! : new((string)result.GetType().GetProperty("Issuer")!.GetValue(result)!,
                (string)result.GetType().GetProperty("Subject")!.GetValue(result)!, (string)result.GetType().GetProperty("Scope")!.GetValue(result)!);
        }
        public HttpClient CreateClient(string name)
        {
            Assert.AreEqual("mcp-jwks", name);
            return new HttpClient(new Handler((request, token) =>
            {
                Calls.Enqueue(request.RequestUri!.AbsoluteUri);
                return handler(request.RequestUri.AbsoluteUri, token);
            }), false) { Timeout = Timeout.InfiniteTimeSpan };
        }
        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
        }
    }

    private sealed record Token(string Issuer, string Subject, string Scope);
    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Travel.Api.Tests";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Signer : IDisposable
    {
        private readonly string algorithm;
        private readonly RSA? rsa;
        private readonly ECDsa? ec;
        public Signer(string algorithm)
        {
            this.algorithm = algorithm;
            if (algorithm == "ES256") ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            else rsa = RSA.Create(2048);
        }
        public Dictionary<string, object?> Jwk(string kid, string? algorithm = "default", string? use = "sig", object? operations = null, string? keyType = null)
        {
            var result = new Dictionary<string, object?> { ["kid"] = kid, ["kty"] = keyType ?? (rsa is null ? "EC" : "RSA") };
            if (algorithm == "default") algorithm = this.algorithm;
            if (algorithm is not null) result["alg"] = algorithm;
            if (use is not null) result["use"] = use;
            if (operations is not null) result["key_ops"] = operations;
            if (rsa is not null)
            {
                var parameters = rsa.ExportParameters(false);
                result["n"] = Encode(parameters.Modulus!); result["e"] = Encode(parameters.Exponent!);
            }
            if (ec is not null)
            {
                var parameters = ec.ExportParameters(false);
                result["crv"] = "P-256"; result["x"] = Encode(parameters.Q.X!); result["y"] = Encode(parameters.Q.Y!);
            }
            return result;
        }
        public string Token(string kid, string? scope, string issuer = Issuer, long? expiry = null, string? algorithm = null,
            Dictionary<string, object?>? claims = null, bool wrongSignature = false)
        {
            var header = new Dictionary<string, object?> { ["alg"] = algorithm ?? this.algorithm, ["kid"] = kid };
            var body = new Dictionary<string, object?> { ["iss"] = issuer, ["sub"] = "subject", ["aud"] = Origin,
                ["exp"] = expiry ?? new DateTimeOffset(2026, 12, 21, 12, 10, 0, TimeSpan.Zero).ToUnixTimeSeconds() };
            if (scope is not null) body["scope"] = scope;
            if (claims is not null) foreach (var claim in claims) body[claim.Key] = claim.Value;
            var data = Encode(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(body));
            var bytes = Encoding.ASCII.GetBytes(data);
            var signature = wrongSignature ? new byte[rsa is null ? 64 : 256] : rsa is not null ?
                rsa.SignData(bytes, HashAlgorithmName.SHA256, this.algorithm == "PS256" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1) :
                ec!.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return data + "." + Encode(signature);
        }
        public void Dispose() { rsa?.Dispose(); ec?.Dispose(); }
        private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class ChunkedStream(byte[] data) : Stream
    {
        private readonly MemoryStream stream = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => stream.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SlowStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
