using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure;

public static class TravelAzureHosting
{
    public static IServiceCollection AddTravelApiPipeline(this IServiceCollection services)
    {
        services.TryAddSingleton<TravelApiPipeline>();
        services.AddHostedService<TravelCollaborationIndex>();
        services.AddHostedService<TravelBackgroundServices>();
        return services;
    }

    private sealed class TravelBackgroundServices(TravelApiPipeline pipeline) : IHostedService
    {
        public Task StartAsync(CancellationToken token) => pipeline.StartBackgroundServicesAsync(token);
        public Task StopAsync(CancellationToken token) => pipeline.StopBackgroundServicesAsync(token);
    }

    private sealed class TravelCollaborationIndex(TravelApiPipeline pipeline) : IHostedService
    {
        public Task StartAsync(CancellationToken token) => pipeline.StartCollaborationIndexAsync(token);
        public Task StopAsync(CancellationToken token) => pipeline.StopCollaborationIndexAsync(token);
    }
}

/// <summary>Runs the shared API pipeline without starting a second HTTP server.</summary>
public sealed class TravelApiPipeline : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly RequestDelegate pipeline;
    private bool schedulerStarted;
    private bool collaborationIndexStarted;
    private bool cleanupStarted;
    private bool pdfSweepStarted;

    public TravelApiPipeline(IConfiguration configuration, IHostEnvironment environment) : this(configuration, environment, null) { }

    public TravelApiPipeline(IConfiguration configuration, IHostEnvironment environment, Action<IServiceCollection>? configureServices)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name,
            EnvironmentName = environment.EnvironmentName
        });
        builder.Configuration.AddConfiguration(configuration);
        if (string.IsNullOrWhiteSpace(configuration["Travel:BootstrapSecret"]))
        {
            // A process-local secret keeps public endpoints usable without enabling bootstrap for an unconfigured host.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = TokenService.NewToken()
            });
        }
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment, azureFunctions: true);
        builder.Services.AddMcp();
        configureServices?.Invoke(builder.Services);
        app = builder.Build();
        _ = app.Services.GetRequiredService<TracerProvider>();
        _ = app.Services.GetRequiredService<MeterProvider>();
        app.UseTravelApi();
        app.MapMcp();
        app.UseEndpoints(_ => { });
        pipeline = ((IApplicationBuilder)app).Build();
    }

    internal async Task StartBackgroundServicesAsync(CancellationToken token)
    {
        var options = app.Services.GetRequiredService<IOptions<TravelOptions>>().Value;
        if (options.UnattendedRemindersEnabled == true && options.ReminderSchedulingSeconds != 0 &&
            options.ReminderSchedulingHost != TravelOptions.AzureFunctionsSchedulingHost)
            throw new OptionsValidationException(TravelOptions.SectionName, typeof(TravelOptions),
                ["Travel:ReminderSchedulingHost must be azure-functions when enabling unattended reminders in the Functions adapter; managed Static Web Apps must remain disabled."]);
        if (!cleanupStarted)
        {
            await Cleanup.StartAsync(token);
            cleanupStarted = true;
        }
        if (!pdfSweepStarted)
        {
            await PdfSweep.StartAsync(token);
            pdfSweepStarted = true;
        }
        if (options.UnattendedRemindersEnabled != true) return;
        if (options.ReminderSchedulingSeconds == 0 || schedulerStarted) return;
        await Scheduler.StartAsync(token);
        schedulerStarted = true;
    }
    internal async Task StopBackgroundServicesAsync(CancellationToken token)
    {
        try
        {
            if (schedulerStarted)
            {
                await Scheduler.StopAsync(token);
                schedulerStarted = false;
            }
        }
        finally
        {
            try
            {
                if (pdfSweepStarted)
                {
                    await PdfSweep.StopAsync(token);
                    pdfSweepStarted = false;
                }
            }
            finally
            {
                if (cleanupStarted)
                {
                    await Cleanup.StopAsync(token);
                    cleanupStarted = false;
                }
            }
        }
    }
    private ReminderScheduler Scheduler => app.Services.GetServices<IHostedService>().OfType<ReminderScheduler>().Single();
    private TripItCleanupService Cleanup => app.Services.GetRequiredService<TripItCleanupService>();
    private PdfDraftSweeper PdfSweep => app.Services.GetServices<IHostedService>().OfType<PdfDraftSweeper>().Single();

    internal async Task StartCollaborationIndexAsync(CancellationToken token)
    {
        if (collaborationIndexStarted) return;
        try
        {
            var service = app.Services.GetServices<IHostedService>().OfType<CosmosCollaborationIndexService>().SingleOrDefault();
            if (service is null) return;
            await service.StartAsync(token);
            collaborationIndexStarted = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            app.Services.GetRequiredService<ILogger<TravelApiPipeline>>().LogWarning("Collaboration index maintenance unavailable; API liveness is unchanged.");
        }
    }

    internal async Task StopCollaborationIndexAsync(CancellationToken token)
    {
        if (!collaborationIndexStarted) return;
        var service = app.Services.GetServices<IHostedService>().OfType<CosmosCollaborationIndexService>().Single();
        await service.StopAsync(token);
        collaborationIndexStarted = false;
    }

    public Task Invoke(HttpContext outer) => Observability.AzureRequest(outer, () => InvokePipeline(outer));

    private async Task InvokePipeline(HttpContext outer)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var features = new FeatureCollection(outer.Features);
        features.Set<IServiceProvidersFeature>(new ServiceProvidersFeature { RequestServices = scope.ServiceProvider });
        features.Set<IEndpointFeature>(new EndpointFeature());
        features.Set<IRouteValuesFeature>(new RouteValuesFeature());
        features.Set<IItemsFeature>(new ItemsFeature());
        features.Set<IResponseCookiesFeature>(new ResponseCookiesFeature(features));
        if (features.Get<IHttpRequestBodyDetectionFeature>() is null)
            features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature(
                outer.Request.ContentLength is > 0 || outer.Request.Headers.ContainsKey("Transfer-Encoding") ||
                !string.IsNullOrEmpty(outer.Request.ContentType)));
        var context = new DefaultHttpContext(features);
        context.RequestAborted = outer.RequestAborted;
        try
        {
            await pipeline(context);
        }
        catch (Exception exception) when (exception is CollaborationScanPendingException or InvitationScanPendingException && !context.Response.HasStarted)
        {
            context.Response.Headers.Remove("Set-Cookie");
            context.Response.Headers.RetryAfter = "1";
            await Http.Error(Http.Unavailable).ExecuteAsync(context);
        }
        catch (DataUnavailableException) when (!context.Response.HasStarted)
        {
            context.Response.Headers.Remove("Set-Cookie");
            await Http.Error(Http.Unavailable).ExecuteAsync(context);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopBackgroundServicesAsync(CancellationToken.None); }
        finally
        {
            try { await StopCollaborationIndexAsync(CancellationToken.None); }
            finally { await app.DisposeAsync(); }
        }
    }

    private sealed class EndpointFeature : IEndpointFeature
    {
        public Endpoint? Endpoint { get; set; }
    }

    private sealed class RequestBodyDetectionFeature(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }
}
