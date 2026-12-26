using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class TripItCleanupService(IWorkerGateway data, IOptions<TravelOptions> options, ILogger<TripItCleanupService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.DataProvider != "cosmos") return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await Drain(data, logger, stoppingToken);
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
                var trip = row.Text("trip_id");
                var owner = row.Text("owner_id");
                var generation = row.Number("generation");
                while ((await data.Query(TripItSql.CleanupOwner, [trip, owner, generation], token)).Rows.Count > 0) { }
            }
        }
        catch (DataUnavailableException)
        {
            logger.LogWarning("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "unavailable");
        }
    }
}
