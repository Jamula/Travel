using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace Travel.Azure;

/// <summary>Reports whether the Azure Functions host can serve a request, without accessing trip data.</summary>
public sealed class Health
{
    private static readonly string? BuildId = typeof(Health).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last() is string revision &&
        Regex.IsMatch(revision, "^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant) ? revision.ToLowerInvariant() : null;

    /// <summary>Returns liveness and the packaged build identifier, not application or database readiness.</summary>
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
        await response.WriteAsJsonAsync(new { status = "alive", buildId = BuildId }, cancellationToken);
        return response;
    }
}
