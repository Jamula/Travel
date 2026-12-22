using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace Travel.Azure;

/// <summary>Reports whether the Azure Functions host can serve a request, without accessing trip data.</summary>
public sealed class Health
{
    /// <summary>Returns a liveness response. This does not indicate that the application or its database is ready.</summary>
    /// <param name="request">The HTTP request forwarded by Static Web Apps.</param>
    /// <param name="cancellationToken">The invocation cancellation token.</param>
    /// <returns>A non-cacheable JSON liveness response.</returns>
    [Function(nameof(Health))]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/live")] HttpRequestData request,
        CancellationToken cancellationToken)
    {
        var response = request.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Cache-Control", "no-store");
        await response.WriteAsJsonAsync(new { status = "alive" }, cancellationToken);
        return response;
    }
}
