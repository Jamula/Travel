using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class TripItCleanupService(IWorkerGateway data, IOptions<TravelOptions> options, ILogger<TripItCleanupService> logger,
    TimeProvider? clock = null, IServiceScopeFactory? scopes = null) : BackgroundService
{
    private const int MaxBatches = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (scopes is not null)
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var gateway = scope.ServiceProvider.GetService<IWorkerGateway>() ?? data;
                        await Drain(gateway, logger, stoppingToken);
                        var client = scope.ServiceProvider.GetRequiredService<TripItClient>();
                        await TripItService.RetryRevocationsWithBackoff(gateway, client, options, stoppingToken, true);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                    catch (DataUnavailableException)
                    {
                        logger.LogWarning("TripIt revocation retry {Operation} {Outcome}", "tripit.revocation.retry", "unavailable");
                    }
                    catch (Exception)
                    {
                        logger.LogError("TripIt revocation retry {Operation} {Outcome}", "tripit.revocation.retry", "failed");
                    }
                }
                else await Drain(data, logger, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public static async Task Drain(IWorkerGateway data, ILogger logger, CancellationToken token)
    {
        try
        {
            var pending = await data.Query(TripItSql.PendingCleanup, [], token);
            foreach (var row in pending.Rows)
            {
                for (var batch = 0; batch < MaxBatches; batch++)
                {
                    try
                    {
                        var result = await data.Query(TripItSql.CleanupOwner, [row.Text("trip_id"), row.Text("owner_id"), row.Number("generation")], token);
                        if (result.Rows.Count == 0) break;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (DataUnavailableException)
                    {
                        logger.LogWarning("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "unavailable");
                        break;
                    }
                    catch (Exception)
                    {
                        logger.LogError("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "failed");
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (DataUnavailableException)
        {
            logger.LogWarning("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "unavailable");
        }
        catch (Exception)
        {
            logger.LogError("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "failed");
        }
    }
}
