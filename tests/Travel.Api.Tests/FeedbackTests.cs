using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class FeedbackTests
{
    private const string Origin = "https://travel.test";
    private const string Path = "/api/v1/feedback";
    private const string Token = "synthetic.challenge-token";
    private const string IssueUrl = "https://github.com/Jamula/Travel/issues/42";

    [TestMethod]
    public async Task Availability_fails_closed_and_never_exposes_secrets()
    {
        using var factory = new Factory(false);
        using var client = factory.Client();
        var response = await client.GetAsync(Path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var availability = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsFalse(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, availability.GetProperty("siteKey").ValueKind);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Post(client, Valid())).StatusCode);
        Assert.AreEqual(0, factory.Handler.Calls.Count);
    }

    [TestMethod]
    public async Task Origin_fields_size_and_verification_are_checked_before_GitHub()
    {
        using var factory = new Factory(true);
        using var client = factory.Client();
        var availability = await (await client.GetAsync(Path)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("synthetic-site-key", availability.GetProperty("siteKey").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Post(client, Valid(), "https://wrong.test")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Post(client, Valid(), "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Post(client, Valid(kind: "Other"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Post(client, Valid(title: "x"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Post(client, Valid(details: "short"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Post(client, Valid(token: "bad"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await Post(client, Valid(details: new string('a', 33000)))).StatusCode);
        Assert.AreEqual(0, factory.Handler.Calls.Count);
        factory.Handler.Verified = false;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Post(client, Valid())).StatusCode);
        Assert.AreEqual(1, factory.Handler.Calls.Count);
        Assert.IsFalse(factory.Handler.Calls.Any(call => call.Contains("github.com", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Verified_feedback_creates_only_a_public_issue_with_user_text()
    {
        using var factory = new Factory(true);
        using var client = factory.Client();
        var response = await Post(client, Valid());
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(IssueUrl, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("issueUrl").GetString());
        Assert.AreEqual("https://challenges.cloudflare.com/turnstile/v0/siteverify", factory.Handler.Calls[0]);
        Assert.AreEqual("https://api.github.com/repos/Jamula/Travel/issues", factory.Handler.Calls[1]);
        Assert.AreEqual("private-turnstile-secret", factory.Handler.Secret);
        Assert.AreEqual(Token, factory.Handler.Token);
        Assert.AreEqual("Bearer private-github-token", factory.Handler.Authorization);
        Assert.AreEqual("[User feedback] [Bug] Synthetic title", factory.Handler.Issue.GetProperty("title").GetString());
        var body = factory.Handler.Issue.GetProperty("body").GetString()!;
        StringAssert.Contains(body, "Synthetic feedback details");
        StringAssert.Contains(body, "Jamula Travel public feedback form");
        Assert.IsFalse(body.Contains("private", StringComparison.Ordinal));
        Assert.IsFalse(body.Contains("trip", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task GitHub_failures_are_generic_and_never_claim_success()
    {
        using var factory = new Factory(true);
        using var client = factory.Client();
        factory.Handler.GitHubStatus = HttpStatusCode.Forbidden;
        var rejected = await Post(client, Valid());
        Assert.AreEqual(HttpStatusCode.BadGateway, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private", StringComparison.Ordinal));
        factory.Handler.GitHubStatus = HttpStatusCode.Created;
        factory.Handler.IssueUrl = "https://github.com/other/repo/issues/1";
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Post(client, Valid())).StatusCode);
        factory.Handler.IssueUrl = IssueUrl;
        factory.Handler.Verified = true;
        factory.Handler.Hostname = "wrong.test";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Post(client, Valid())).StatusCode);
    }

    [TestMethod]
    public async Task Production_gateway_receives_no_feedback_credentials()
    {
        using var factory = new Factory(true, true);
        using var client = factory.Client();
        var response = await Post(client, Valid());
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("http://travel-feedback.internal/turnstile", factory.Handler.Calls[0]);
        Assert.AreEqual("http://travel-feedback.internal/issues", factory.Handler.Calls[1]);
        Assert.IsNull(factory.Handler.Secret);
        Assert.IsNull(factory.Handler.Authorization);
    }

    private static object Valid(string kind = "Bug", string title = "Synthetic title", string details = "Synthetic feedback details", string token = Token) =>
        new { kind, title, details, token };

    private static async Task<HttpResponseMessage> Post(HttpClient client, object value, string origin = Origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(value) };
        if (origin.Length > 0) request.Headers.Add("Origin", origin);
        return await client.SendAsync(request);
    }

    private sealed class Factory(bool configured, bool gateway = false) : WebApplicationFactory<Program>
    {
        public Handler Handler { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:FeedbackTurnstileSiteKey"] = configured ? "synthetic-site-key" : null,
                ["Travel:FeedbackTurnstileSecret"] = configured && !gateway ? "private-turnstile-secret" : null,
                ["Travel:FeedbackGitHubToken"] = configured && !gateway ? "private-github-token" : null,
                ["Travel:FeedbackGatewayUrl"] = gateway ? "http://travel-feedback.internal" : null,
                ["Travel:FeedbackConfigured"] = gateway ? "true" : null
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new ClientFactory(Handler));
            });
        }
        public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    private sealed class ClientFactory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string? Secret { get; private set; }
        public string? Token { get; private set; }
        public string? Authorization { get; private set; }
        public JsonElement Issue { get; private set; }
        public bool Verified { get; set; } = true;
        public string Hostname { get; set; } = "travel.test";
        public HttpStatusCode GitHubStatus { get; set; } = HttpStatusCode.Created;
        public string IssueUrl { get; set; } = FeedbackTests.IssueUrl;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.AbsolutePath.EndsWith("/turnstile", StringComparison.Ordinal) || request.RequestUri.Host == "challenges.cloudflare.com")
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                Secret = form.Split('&').FirstOrDefault(part => part.StartsWith("secret=", StringComparison.Ordinal))?.Split('=', 2)[1];
                Token = form.Split('&').Single(part => part.StartsWith("response=", StringComparison.Ordinal)).Split('=', 2)[1];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = Verified, action = "travel_feedback", hostname = Hostname }) };
            }
            Authorization = request.Headers.Authorization?.ToString();
            Issue = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return new(GitHubStatus) { Content = JsonContent.Create(new { html_url = IssueUrl }) };
        }
    }
}
