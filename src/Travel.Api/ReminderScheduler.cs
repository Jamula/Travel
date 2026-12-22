using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class ReminderScheduler(IServiceScopeFactory scopes, IOptions<TravelOptions> options,
    ILogger<ReminderScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.ReminderSchedulingSeconds;
        if (seconds == 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ReliabilityService>();
                await service.DispatchDueAsync(null, 100, stoppingToken);
            }
            catch (DataUnavailableException)
            {
                logger.LogWarning("Reminder dispatch {Operation} {Outcome}", "reminder.dispatch", "unavailable");
            }
        }
    }
}
