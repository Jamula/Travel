using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Travel.Azure;

public sealed class TravelHttp(TravelApiPipeline pipeline)
{
    [Function(nameof(Api))]
    public Task<IActionResult> Api(
        [HttpTrigger(AuthorizationLevel.Anonymous, Route = "api/v1/{*path}")] HttpRequest request) => Forward(request);

    [Function(nameof(Mcp))]
    public Task<IActionResult> Mcp(
        [HttpTrigger(AuthorizationLevel.Anonymous, Route = "mcp/{*path}")] HttpRequest request) => Forward(request);

    [Function(nameof(AzureMcp))]
    public Task<IActionResult> AzureMcp(
        [HttpTrigger(AuthorizationLevel.Anonymous, Route = "api/mcp/{*path}")] HttpRequest request) => Forward(request);

    [Function(nameof(Readiness))]
    public Task<IActionResult> Readiness(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "healthz")] HttpRequest request) => Forward(request);

    private async Task<IActionResult> Forward(HttpRequest request)
    {
        await pipeline.Invoke(request.HttpContext);
        return new EmptyResult();
    }
}
