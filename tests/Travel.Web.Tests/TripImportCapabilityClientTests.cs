using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;

namespace Travel.Web.Tests;

[TestClass]
public sealed class TripImportCapabilityClientTests
{
    [TestMethod]
    public async Task Capability_is_a_read_only_trip_scoped_check_and_never_falls_back_to_immediate_import()
    {
        var requests = new List<(string Path, string Method)>();
        var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, request.Method.Method));
            if (path.EndsWith("/capability", StringComparison.Ordinal))
                return Json("""{"available":false}""");
            if (path.EndsWith("/preview", StringComparison.Ordinal))
                return Json("""{"draftId":"draft","tripId":"trip","revision":1,"state":"draft"}""");
            return Json("""{"userId":"owner","csrfToken":"synthetic-csrf"}""");
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });

        var unavailable = await api.ImportCapabilityAsync("trip with space");
        Assert.AreEqual(200, unavailable.Status);
        Assert.IsFalse(unavailable.Value!.Available);
        CollectionAssert.AreEqual(new[] { ("/api/v1/trips/trip%20with%20space/imports/capability", "GET") }, requests);

        requests.Clear();
        var preview = await api.PreviewImportAsync("trip");
        Assert.AreEqual("draft", preview.Value!.DraftId);
        CollectionAssert.AreEqual(new[] { ("/api/v1/auth/session", "GET"), ("/api/v1/trips/trip/imports/preview", "POST") }, requests);
    }

    [TestMethod]
    public async Task Capability_preserves_not_found_and_unavailable_statuses_for_the_page_gate()
    {
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable })
        {
            var requests = 0;
            var handler = new Handler(_ =>
            {
                requests++;
                return new HttpResponseMessage(status);
            });
            var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
            var result = await api.ImportCapabilityAsync("trip");
            Assert.AreEqual((int)status, result.Status);
            Assert.IsNull(result.Value);
            Assert.AreEqual(1, requests);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
