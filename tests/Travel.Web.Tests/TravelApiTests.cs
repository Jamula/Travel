using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;

namespace Travel.Web.Tests;

[TestClass]
public sealed class TravelApiTests
{
    [TestMethod]
    public async Task TripFailureIsNotPresentedAsAuthenticated()
    {
        var handler = new StubHandler((request, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task ApiContractsUseVersionedPathsAndSafeTraceContext()
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHandler((request, _) =>
        {
            requests.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await api.SessionAsync();
        await api.AcceptInviteAsync("synthetic-token", "Synthetic");
        await api.TripsAsync();
        await api.TripAsync("id with space");

        CollectionAssert.AreEqual(new[] { "/api/v1/auth/session", "/api/v1/auth/session", "/api/v1/auth/accept-invite", "/api/v1/trips", "/api/v1/trips/id%20with%20space" }, requests.Select(x => x.RequestUri!.AbsolutePath).ToArray());
        Assert.AreEqual("pwa", requests[2].Headers.GetValues("X-Travel-Client").Single());
        Assert.AreEqual("TravelPwa", requests[2].Headers.GetValues("X-Requested-With").Single());
        foreach (var request in requests)
        {
            var trace = request.Headers.GetValues("traceparent").Single();
            StringAssert.Matches(trace, new System.Text.RegularExpressions.Regex("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$"));
        }
    }

    [TestMethod]
    public async Task MalformedErrorDoesNotLeakResponseContent()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("private sentinel", Encoding.UTF8, "text/plain") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripsAsync();
        Assert.AreEqual(400, result.Status);
        Assert.AreEqual("The request could not be completed.", result.Error);
    }

    [TestMethod]
    public async Task TripsAreUnwrappedFromTheApiEnvelope()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"trips\":[{\"id\":\"synthetic\",\"title\":\"Synthetic\",\"role\":\"viewer\"}]}", Encoding.UTF8, "application/json") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripsAsync();
        Assert.AreEqual("Synthetic", result.Value!.Single().Name);
        Assert.AreEqual("viewer", result.Value!.Single().Role);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request, cancellationToken));
    }
}
