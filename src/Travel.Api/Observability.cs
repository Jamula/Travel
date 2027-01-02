using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Travel.Api;

public static class Observability
{
    public const string Source = "Travel.Api";
    public const string WorkerOtelEndpoint = "http://travel-otel.internal";
    public const string CosmosOperationSource = "Azure.Cosmos.Operation";
    private static readonly MethodInfo SdkFactoryMethod = new OtlpExporterOptions().HttpClientFactory.Method;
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

    public static async Task AzureRequest(HttpContext context, Func<Task> next)
    {
        var current = Activity.Current;
        var parent = current?.Context;
        var headers = context.Request.Headers["traceparent"];
        if (headers.Count == 1 && ActivityContext.TryParse(headers[0], null, true, out var incoming))
        {
            if (current is null || current.TraceId != incoming.TraceId)
                parent = incoming;
        }
        var activity = parent is { } value ? Activities.StartActivity("azure.request", ActivityKind.Server, value) :
            Activities.StartActivity("azure.request", ActivityKind.Server);
        using (activity)
        {
            if (activity is not null)
            {
                activity.SetTag("operation", "azure.request");
                activity.SetTag("http.request.method", context.Request.Method);
                activity.TraceStateString = null;
            }
            try
            {
                await next();
                var status = context.Response.StatusCode;
                activity?.SetTag("http.response.status_code", status);
                activity?.SetTag("outcome", StatusOutcome(status));
                if (status >= 500) activity?.SetStatus(ActivityStatusCode.Error);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                Escaped(activity, context, "cancelled");
                throw;
            }
            catch (Exception)
            {
                Escaped(activity, context, "failure");
                throw;
            }
        }
    }

    private static void Escaped(Activity? activity, HttpContext context, string outcome)
    {
        if (activity is null) return;
        activity.SetTag("outcome", outcome);
        if (context.Response.StatusCode is >= 400 and <= 599)
            activity.SetTag("http.response.status_code", context.Response.StatusCode);
        if (outcome == "failure") activity.SetStatus(ActivityStatusCode.Error);
    }

    public static Activity? Data(string operation)
    {
        var activity = Activities.StartActivity("data.gateway", ActivityKind.Client);
        if (SafeOperation(operation)) activity?.SetTag("operation", operation);
        activity?.SetTag("data.system", "cloudflare");
        return activity;
    }

    public static void DataResult(Activity? activity, string operation, string outcome)
    {
        var safeOperation = SafeOperation(operation) ? operation : "unknown";
        var safeOutcome = SafeOutcome(outcome) ? outcome : "unknown";
        activity?.SetTag("outcome", safeOutcome);
        DataRequests.Add(1, new("operation", safeOperation), new("outcome", safeOutcome));
        if (activity is not null)
            DataDuration.Record((DateTime.UtcNow - activity.StartTimeUtc).TotalMilliseconds,
                new("operation", safeOperation), new("outcome", safeOutcome));
    }

    public static void Configure(IServiceCollection services, ILoggingBuilder logging, TravelOptions options)
    {
        EnableCosmosTracing();
        foreach (var name in new[] { "OtlpTraceExporter", "OtlpMetricExporter", "OtlpLogExporter" })
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
        services.AddOptions<OtlpExporterOptions>();
        var endpoint = ResolveEndpoint(options.OtelEndpoint, Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));
        logging.ClearProviders();
        logging.AddFilter("Microsoft", LogLevel.None);
        logging.AddFilter("System", LogLevel.None);
        logging.AddFilter("Travel.Api", LogLevel.Information);
        services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("travel-api", serviceVersion: "1.0.0"))
            .WithTracing(tracing =>
            {
                tracing.AddSource(Source, CosmosOperationSource).AddAspNetCoreInstrumentation(o => o.RecordException = false)
                    .AddHttpClientInstrumentation(o => o.RecordException = false)
                    .AddProcessor(new SafeActivityProcessor());
                if (endpoint is not null)
                    tracing.AddProcessor(provider =>
                    {
                        var options = provider.GetRequiredService<IOptionsFactory<OtlpExporterOptions>>().Create(Options.DefaultName);
                        ConfigureExporter(options, endpoint, "traces");
                        if (options.HttpClientFactory.Method != SdkFactoryMethod)
                            throw new InvalidOperationException("Travel does not support a custom OTLP HttpClientFactory. Configure authentication through the named OtlpTraceExporter IHttpClientFactory or OTLP headers.");
                        var factory = provider.GetRequiredService<IHttpClientFactory>();
                        options.HttpClientFactory = () =>
                        {
                            var client = factory.CreateClient("OtlpTraceExporter");
                            client.Timeout = TimeSpan.FromMilliseconds(options.TimeoutMilliseconds);
                            return client;
                        };
                        var batching = new BatchExportActivityProcessorOptions();
                        return new BatchActivityExportProcessor(new EventFreeTraceExporter(options),
                            batching.MaxQueueSize, batching.ScheduledDelayMilliseconds, batching.ExporterTimeoutMilliseconds, batching.MaxExportBatchSize);
                    });
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(Source);
                if (endpoint is not null)
                    metrics.AddOtlpExporter(o => ConfigureExporter(o, endpoint, "metrics"));
            });
        logging.AddOpenTelemetry(logs =>
        {
            logs.IncludeScopes = false;
            logs.IncludeFormattedMessage = true;
            logs.ParseStateValues = true;
            logs.AddProcessor(new SafeLogProcessor());
            if (endpoint is not null)
                logs.AddOtlpExporter(o => ConfigureExporter(o, endpoint, "logs"));
        });
    }

    public static void ConfigureExporter(OtlpExporterOptions options, Uri endpoint, string signal)
    {
        if (signal is not ("traces" or "metrics" or "logs")) throw new ArgumentOutOfRangeException(nameof(signal));
        if (IsWorkerEndpoint(endpoint))
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri(endpoint, "/v1/" + signal);
        }
        else
        {
            options.Endpoint = endpoint;
        }
    }

    internal static void EnableCosmosTracing() => AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

    public static Uri? ResolveEndpoint(string? configured, string? ambient)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!TryEndpoint(configured, out var uri))
                throw new InvalidOperationException("Travel:OtelEndpoint must be an HTTPS endpoint, a loopback HTTP endpoint, or the fixed Worker collector without credentials, query or fragment.");
            return uri;
        }
        // Aspire may provide a loopback dashboard; platform-provided remote endpoints are not owner approval.
        return TryEndpoint(ambient, out var local) && (local!.IsLoopback || IsWorkerEndpoint(local)) ? local : null;
    }

    private static bool IsWorkerEndpoint(Uri uri) => uri.Scheme == "http" && uri.Host == "travel-otel.internal" &&
        uri.Port == 80 && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public static bool ValidEndpoint(string? value) => TryEndpoint(value, out _);

    private static bool TryEndpoint(string? value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var candidate) || candidate.Host.Length == 0 || candidate.UserInfo.Length != 0 ||
            candidate.Query.Length != 0 || candidate.Fragment.Length != 0 || candidate.AbsolutePath.Contains('\\') ||
            candidate.Scheme != "https" && (candidate.Scheme != "http" || !candidate.IsLoopback && !IsWorkerEndpoint(candidate)))
            return false;
        uri = candidate;
        return true;
    }

    private static bool SafeOperation(string? value) => value is not null && (Operations.Contains(value) ||
        value is "travel.get_trip" or "travel.update_trip" or "travel.suggest_itinerary" or "travel.approve_action" or "travel.external_action" or
            "travel.send_feedback" ||
        value.StartsWith("integration.", StringComparison.Ordinal) && value.Split('.') is [_, "email" or "calendar" or "travel" or "loyalty" or "credit-card",
            "ingest" or "fetch" or "revoke" or "fallback" or "suggest" or "plan"]);

    private static bool SafeOutcome(string? value) => value is not null && (Outcomes.Contains(value) || value == "unknown");

    private static string StatusOutcome(int status) => status < 400 ? "ok" : status switch
    {
        400 => "invalid", 401 => "unauthorized", 403 => "forbidden", 404 => "not_found", 409 => "conflict",
        429 => "limited", 503 => "unavailable", _ => "failure"
    };

    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "azure.request", "http.request", "query", "query_unsupported", "health", "document_get", "document_exists", "document_put", "unmatched",
        "archive.entry.create", "archive.export", "archive.lesson.create", "archive.lessons", "archive.memories", "archive.memory.create",
        "archive.read", "archive.restore", "auth.bootstrap", "auth.invite", "auth.invite.cancel", "auth.logout", "auth.recovery", "auth.recovery.rotate",
        "auth.redeem", "auth.revoke", "auth.session", "auth.session.trips", "collaboration.conflicts", "collaboration.history", "collaboration.message.create",
        "collaboration.message.edit", "collaboration.message.read", "collaboration.messages", "collaboration.purge", "collaboration.suggestions", "collaboration.trip.edit",
        "collaboration.backfill", "collaboration.backfill.item", "collaboration.scan",
        "document", "document.read", "document.write", "edit", "enrichment", "feedback.availability", "feedback.submit", "freshness.list", "freshness.read",
        "freshness.update", "identity.link", "identity.list", "identity.oidc.availability", "identity.oidc.callback", "identity.oidc.complete", "identity.oidc.link",
        "identity.oidc.signin", "identity.unlink", "import", "integration.fallback", "integration.fetch", "integration.loyalty.plan",
        "integration.revoke", "integration.state", "integration.suggest", "invite", "invite.cancel", "invite.redeem", "mcp.authorization", "mcp.authorization.binding",
        "mcp.authorization.revoke", "mcp.discovery", "mcp.protocol", "mcp.role", "mcp.scope", "mcp.transport", "mcp.unknown",
        "mcp.initialize", "mcp.ping", "mcp.tools.list", "mcp.tools.call", "mcp.initialized", "mcp.cancelled", "mcp.notification",
        "member.add", "member.change", "member.list", "member.remove", "membership", "recovery", "reminder.dispatch", "reminder.list",
        "reminder.read", "reminder.retry", "reminder.schedule", "revoke", "source", "template.clone", "template.create", "template.delete",
        "template.list", "template.read", "template.update", "trip.archive", "trip.create", "trip.dashboard", "trip.document.metadata",
        "trip.documents", "trip.edit", "trip.import", "trip.import.calendar.preview", "trip.import.capability", "trip.import.commit",
        "trip.import.confirm", "trip.import.draft", "trip.import.preview", "trip.import.rollback", "trip.itinerary", "trip.itinerary.create",
        "trip.itinerary.read", "trip.itinerary.edit", "trip.list", "trip.read", "trip.readiness", "trip.reservations",
        "trip.reservation.editor", "trip.reservation.create", "trip.reservation.edit", "trip.reservation.read", "reservation",
        "trip.pdf_import", "trip.pdf_import.read", "trip.pdf_import.delete", "pdf_import",
        "trip.restore", "trip.settings", "trip.source.delete", "trip.source.read", "trip.source.update", "trip.sources", "trip.template_entries",
        "tripit.authorize", "tripit.callback", "tripit.cleanup", "tripit.draft.delete", "tripit.draft.read", "tripit.draft.select",
        "tripit.oauth", "tripit.object", "tripit.preview", "tripit.read", "tripit.revocation.retry", "tripit.revoke", "tripit.status", "tripit.trips",
        "origin", "session", "schedule", "retry", "read", "update", "entry.create", "memories", "lessons", "export", "restore", "message.create", "message.edit",
        "delivery", "failure", "unknown", "cosmos.operation"
    };

    private static readonly HashSet<string> Outcomes = new(StringComparer.Ordinal)
    {
        "ok", "failure", "failed", "invalid", "unauthorized", "forbidden", "not_found", "conflict", "limited", "unavailable", "cancelled", "denied", "throttled",
        "out_of_order", "duplicate", "imported", "explicit", "accepted", "attempted", "rejected", "interrupted", "provider_failure",
        "invalid_request", "invalid_signature", "revoked", "credential_unavailable", "provider_unavailable", "rate_limited", "timeout",
        "server_error", "invalid_response", "sourced", "unverified", "superseded", "pending", "repaired", "retry", "exhausted"
    };

    public static bool AllowedTag(string key, object? value) => key switch
    {
        "http.request.method" => value is string method && method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS",
        "http.response.status_code" => value is int status && status is >= 100 and <= 599,
        "operation" => value is string operation && SafeOperation(operation),
        "outcome" => value is string outcome && SafeOutcome(outcome),
        "data.system" => value is "cloudflare" or "cosmos",
        _ => false
    };
}

public sealed class SafeActivityProcessor : BaseProcessor<Activity>
{
    private static readonly HashSet<string> OwnNames = new(StringComparer.Ordinal)
    {
        "azure.request", "http.request", "data.gateway", "mcp.request", "reliability.operation", "import.reconcile",
        "integration.ingest", "integration.fetch", "integration.revoke", "integration.fallback", "integration.suggest", "integration.plan", "tripit.request"
    };

    public override void OnStart(Activity activity) => activity.TraceStateString = null;

    public override void OnEnd(Activity activity)
    {
        var tags = activity.TagObjects.ToArray();
        foreach (var tag in tags)
            if (!Observability.AllowedTag(tag.Key, tag.Value)) activity.SetTag(tag.Key, null);
        activity.TraceStateString = null;
        if (activity.StatusDescription is not null) activity.SetStatus(activity.Status);
        if (activity.Source.Name == Observability.Source)
        {
            activity.DisplayName = OwnNames.Contains(activity.OperationName) ? activity.OperationName : "request";
        }
        else if (activity.Source.Name == Observability.CosmosOperationSource)
        {
            activity.DisplayName = "cosmos.operation";
            activity.SetTag("data.system", "cosmos");
        }
        else
            activity.DisplayName = activity.Kind == ActivityKind.Client ? "http.client" : "http.request";
    }
}

public sealed class SafeLogProcessor : BaseProcessor<OpenTelemetry.Logs.LogRecord>
{
    public override void OnEnd(OpenTelemetry.Logs.LogRecord data)
    {
        data.EventId = default;
        data.FormattedMessage = null;
        if (data.CategoryName is null || data.CategoryName != "Travel.Api" &&
            !data.CategoryName.StartsWith("Travel.Api.", StringComparison.Ordinal))
        {
            data.CategoryName = "Travel.Api";
            data.Body = null;
            data.Attributes = null;
            data.Exception = null;
            return;
        }
        if (data.CategoryName is not ("Travel.Api" or "Travel.Api.Observability" or "Travel.Api.McpService" or
            "Travel.Api.ReminderScheduler" or "Travel.Api.Integrations" or "Travel.Api.TripItCleanupService"))
            data.CategoryName = "Travel.Api";
        data.Exception = null;
        if (data.Attributes is not null)
            data.Attributes = data.Attributes.Where(item => item.Key switch
            {
                "Operation" => Observability.AllowedTag("operation", item.Value),
                "Outcome" => Observability.AllowedTag("outcome", item.Value),
                "Status" => Observability.AllowedTag("http.response.status_code", item.Value),
                _ => false
            }).ToArray();
        data.Body = "request";
    }
}

public sealed class EventFreeTraceExporter(OtlpExporterOptions options) : OtlpTraceExporter(options)
{
    public override ExportResult Export(in Batch<Activity> batch)
    {
        var safe = new List<Activity>();
        foreach (var activity in batch)
            if (!activity.Events.Any() && !activity.Links.Any()) safe.Add(activity);
        if (safe.Count == 0) return ExportResult.Success;
        return base.Export(new Batch<Activity>(safe.ToArray(), safe.Count));
    }
}
