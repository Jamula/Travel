using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapEdgeBranchesTests
{
    [TestMethod]
    public void Safe_mutation_covers_callback_origin_session_and_csrf_branches()
    {
        var options = new TravelOptions { AllowedOrigins = ["https://travel.test"] };
        Assert.IsTrue(Http.SafeMutation(Context("/api/v1/auth/oidc/callback"), options));
        Assert.IsFalse(Http.SafeMutation(Context("/api/v1/trips", origin: "https://evil.test"), options));
        Assert.IsTrue(Http.SafeMutation(Context("/api/v1/trips", origin: "https://travel.test"), options));
        Assert.IsTrue(Http.SafeMutation(Context("/api/v1/feedback", cookie: "present"), options));
        Assert.IsFalse(Http.SafeMutation(Context("/api/v1/trips", origin: "https://travel.test", cookie: "present", principal: true), options));

        var csrf = TokenService.NewToken();
        Assert.IsFalse(Http.SafeMutation(Context("/api/v1/trips", origin: "https://travel.test", cookie: "present", principal: true, csrf: "not-a-token"), options));
        Assert.IsTrue(Http.SafeMutation(Context("/api/v1/trips", origin: "https://travel.test", cookie: "present", principal: true, csrf: csrf, hash: TokenService.Hash(csrf)), options));
        Assert.IsFalse(Http.SafeMutation(Context("/api/v1/trips", origin: "https://travel.test", cookie: "present", principal: true, csrf: TokenService.NewToken(), hash: TokenService.Hash(csrf)), options));
    }

    [TestMethod]
    public async Task Feedback_submit_and_mcp_cover_gateway_verification_and_issue_branches()
    {
        var handler = new ScriptedHandler();
        var options = Options.Create(new TravelOptions
        {
            AllowedOrigins = ["https://travel.test"],
            FeedbackTurnstileSiteKey = "synthetic-site",
            FeedbackTurnstileSecret = "synthetic-secret",
            FeedbackGitHubToken = "synthetic-github-token",
            FeedbackOrigin = "https://travel.test"
        });
        var service = new FeedbackService(new Factory(handler), options);
        Assert.AreEqual(503, await Status(await new FeedbackService(new Factory(handler), Options.Create(new TravelOptions())).Submit(Request("https://travel.test", "{}"), default)));
        Assert.AreEqual(403, await Status(await service.Submit(Request("https://other.test", "{}"), default)));

        handler.Enqueue(HttpStatusCode.BadGateway, "");
        Assert.AreEqual(503, await Status(await service.Submit(Request("https://travel.test", Body()), default)));
        handler.Enqueue(HttpStatusCode.OK, """{"success":false,"action":"travel_feedback","hostname":"travel.test"}""");
        Assert.AreEqual(403, await Status(await service.Submit(Request("https://travel.test", Body()), default)));
        handler.Enqueue(HttpStatusCode.OK, """{"success":true,"action":"other","hostname":"travel.test"}""");
        Assert.AreEqual(403, await Status(await service.Submit(Request("https://travel.test", Body()), default)));
        handler.Enqueue(HttpStatusCode.OK, """{"success":true,"action":"travel_feedback","hostname":"travel.test"}""");
        handler.Enqueue(HttpStatusCode.Created, """{"html_url":"https://github.com/Jamula/Travel/issues/1"}""");
        Assert.AreEqual(201, await Status(await service.Submit(Request("https://travel.test", Body()), default)));
        handler.Enqueue(HttpStatusCode.OK, """{"success":true,"action":"travel_feedback","hostname":"travel.test"}""");
        handler.Enqueue(HttpStatusCode.Created, """{"html_url":"https://evil.test/issues/1"}""");
        Assert.AreEqual(502, await Status(await service.Submit(Request("https://travel.test", Body()), default)));
        handler.Enqueue(HttpStatusCode.OK, """{"success":true,"action":"travel_feedback","hostname":"travel.test"}""");
        handler.Enqueue(HttpStatusCode.BadGateway, "");
        Assert.AreEqual(502, await Status(await service.Submit(Request("https://travel.test", Body()), default)));

        var gateway = Options.Create(new TravelOptions
        {
            FeedbackTurnstileSiteKey = "synthetic-site",
            FeedbackGatewayUrl = "http://travel-feedback.internal",
            FeedbackConfigured = true,
            FeedbackGitHubConfigured = false
        });
        var mcp = new FeedbackService(new Factory(handler), gateway);
        Assert.AreEqual(400, (await mcp.SubmitMcp("Bug", "Synthetic title", "Synthetic details for coverage.", false, "actor", default)).Status);
        Assert.AreEqual(400, (await mcp.SubmitMcp("Other", "Synthetic title", "Synthetic details for coverage.", true, "actor-2", default)).Status);
        handler.Enqueue(HttpStatusCode.Created, """{"html_url":"https://github.com/Jamula/Travel/issues/2"}""");
        Assert.AreEqual(201, (await mcp.SubmitMcp("Bug", "Synthetic title", "Synthetic details for coverage.", true, "actor-3", default)).Status);
        var limited = new FeedbackService(new Factory(handler), Options.Create(new TravelOptions { FeedbackTurnstileSiteKey = "synthetic-site" }));
        for (var i = 0; i < 5; i++)
            Assert.AreEqual(503, (await limited.SubmitMcp("Bug", "Synthetic title", "Synthetic details for coverage.", true, "same-actor", default)).Status);
        Assert.AreEqual(429, (await limited.SubmitMcp("Bug", "Synthetic title", "Synthetic details for coverage.", true, "same-actor", default)).Status);
    }

    private static DefaultHttpContext Context(string path, string? origin = null, string? cookie = null, bool principal = false, string? csrf = null, string? hash = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (origin is not null) context.Request.Headers.Origin = origin;
        if (cookie is not null) context.Request.Headers.Cookie = $"{Http.SessionCookie}={cookie}";
        if (csrf is not null) context.Request.Headers[Http.CsrfHeader] = csrf;
        if (principal) context.Items[typeof(Principal)] = new Principal("user", "session", hash ?? "hash", false);
        return context;
    }

    private static DefaultHttpContext Request(string origin, string json)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Origin = origin;
        context.Request.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        return context;
    }

    private static string Body() => JsonSerializer.Serialize(new
    {
        kind = "Bug",
        title = "Synthetic title",
        details = "Synthetic details for coverage.",
        token = "synthetic-token"
    });

    private static Task<int> Status(IResult result) =>
        Task.FromResult(result is IStatusCodeHttpResult coded && coded.StatusCode is { } status ? status : 200);

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://feedback.test") };
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new();
        public void Enqueue(HttpStatusCode status, string body) =>
            responses.Enqueue(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responses.Dequeue());
    }
}
