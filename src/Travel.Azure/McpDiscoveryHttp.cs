using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Travel.Azure;

public sealed class McpDiscoveryHttp(TravelApiPipeline pipeline)
{
    [Function(nameof(McpDiscovery))]
    public async Task<IActionResult> McpDiscovery(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = ".well-known/oauth-protected-resource/{*path}")] HttpRequest request)
    {
        await pipeline.Invoke(request.HttpContext);
        return new EmptyResult();
    }
}
