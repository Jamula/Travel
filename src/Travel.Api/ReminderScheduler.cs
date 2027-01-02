using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class ReminderScheduler(IServiceScopeFactory scopes, IOptions<TravelOptions> options,
    ILogger<ReminderScheduler> logger, TimeProvider? clock = null, bool azureFunctions = false) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.ReminderSchedulingSeconds;
        if (seconds == 0 || options.Value.UnattendedRemindersEnabled == false ||
            azureFunctions && (options.Value.UnattendedRemindersEnabled != true ||
                options.Value.ReminderSchedulingHost != TravelOptions.AzureFunctionsSchedulingHost)) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds), clock ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetRequiredService<ReliabilityService>();
                    await service.DispatchDueAsync(null, 100, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (DataUnavailableException)
                {
                    logger.LogWarning("Reminder dispatch {Operation} {Outcome}", "reminder.dispatch", "unavailable");
                }
                catch (Exception)
                {
                    logger.LogError("Reminder dispatch {Operation} {Outcome}", "reminder.dispatch", "failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
