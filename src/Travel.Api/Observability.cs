using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Travel.Api;

public static class Observability
{
    public const string Source = "Travel.Api";
    public static readonly ActivitySource Activities = new(Source);
    public static readonly Meter Meter = new(Source);
    public static readonly Counter<long> Requests = Meter.CreateCounter<long>("travel.request.count");
    public static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>("travel.request.duration", "ms");
    public static readonly Counter<long> Denials = Meter.CreateCounter<long>("travel.auth.denied");
    public static readonly Counter<long> DataRequests = Meter.CreateCounter<long>("travel.data.count");
    public static readonly Histogram<double> DataDuration = Meter.CreateHistogram<double>("travel.data.duration", "ms");
    private static readonly ObservableGauge<long> WorkingSet = Meter.CreateObservableGauge("travel.process.working_set",
        () => Environment.WorkingSet, "By");
    private static readonly ObservableGauge<long> ManagedMemory = Meter.CreateObservableGauge("travel.process.managed_memory",
        () => GC.GetTotalMemory(false), "By");
    private static readonly ObservableGauge<double> ProcessorTime = Meter.CreateObservableGauge("travel.process.cpu_time",
        () => { using var process = Process.GetCurrentProcess(); return process.TotalProcessorTime.TotalSeconds; }, "s");
    private static readonly ObservableGauge<long> Threads = Meter.CreateObservableGauge("travel.process.threads",
        () => (long)ThreadPool.ThreadCount, "{thread}");

    public static Activity? Data(string operation)
    {
        var activity = Activities.StartActivity("data.gateway", ActivityKind.Client);
        activity?.SetTag("operation", operation);
        activity?.SetTag("data.system", "cloudflare");
        return activity;
    }

    public static void DataResult(Activity? activity, string operation, string outcome)
    {
        activity?.SetTag("outcome", outcome);
        DataRequests.Add(1, new("operation", operation), new("outcome", outcome));
        if (activity is not null)
            DataDuration.Record((DateTime.UtcNow - activity.StartTimeUtc).TotalMilliseconds,
                new("operation", operation), new("outcome", outcome));
    }

    public static void Configure(IServiceCollection services, ILoggingBuilder logging, TravelOptions options)
    {
        var endpoint = options.OtelEndpoint ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        logging.ClearProviders();
        logging.AddFilter("Microsoft", LogLevel.None);
        logging.AddFilter("System", LogLevel.None);
        logging.AddFilter("Travel.Api", LogLevel.Information);
        services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("travel-api", serviceVersion: "1.0.0"))
            .WithTracing(tracing =>
            {
                tracing.AddSource(Source).AddAspNetCoreInstrumentation(o => o.RecordException = false)
                    .AddHttpClientInstrumentation(o => o.RecordException = false)
                    .AddProcessor(new SafeActivityProcessor());
                if (endpoint is not null)
                    tracing.AddOtlpExporter(o => o.Endpoint = new Uri(endpoint));
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(Source);
                if (endpoint is not null)
                    metrics.AddOtlpExporter(o => o.Endpoint = new Uri(endpoint));
            });
        logging.AddOpenTelemetry(logs =>
        {
            logs.IncludeScopes = false;
            logs.IncludeFormattedMessage = true;
            logs.ParseStateValues = true;
            logs.AddProcessor(new SafeLogProcessor());
            if (endpoint is not null)
                logs.AddOtlpExporter(o => o.Endpoint = new Uri(endpoint));
        });
    }
}

public sealed class SafeActivityProcessor : BaseProcessor<Activity>
{
    private static readonly HashSet<string> Allowed = ["http.request.method", "http.response.status_code", "operation", "outcome", "data.system"];
    private static readonly HashSet<string> Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    public override void OnEnd(Activity activity)
    {
        var tags = activity.TagObjects.ToArray();
        foreach (var tag in tags)
        {
            if (!Allowed.Contains(tag.Key) || tag.Key == "http.request.method" && !Methods.Contains(tag.Value?.ToString() ?? "") ||
                tag.Key == "http.response.status_code" && tag.Value is not int)
                activity.SetTag(tag.Key, null);
        }
        if (activity.Source.Name != Observability.Source)
            activity.DisplayName = activity.Kind == ActivityKind.Client ? "http.client" : "http.request";
    }
}

public sealed class SafeLogProcessor : BaseProcessor<OpenTelemetry.Logs.LogRecord>
{
    public override void OnEnd(OpenTelemetry.Logs.LogRecord data)
    {
        if (data.CategoryName?.StartsWith("Travel.Api", StringComparison.Ordinal) != true)
        {
            data.Body = null;
            data.Attributes = null;
            data.Exception = null;
            return;
        }
        data.Exception = null;
        if (data.Attributes is not null)
            data.Attributes = data.Attributes.Where(item => item.Key is "Operation" or "Outcome" or "Status").ToArray();
        data.Body = "request";
    }
}
