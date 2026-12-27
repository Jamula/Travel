using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ObservabilityTests
{
    private const string Trace = "11111111111111111111111111111111";
    private const string Edge = "2222222222222222";
    private const string Private = "synthetic-private-sentinel";

    [TestMethod]
    public async Task Runtime_measurements_are_aggregate_and_never_include_private_tags()
    {
        var meter = Observability.Meter;
        var measurements = new ConcurrentDictionary<string, double>();
        var tags = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == meter && instrument.Name.StartsWith("travel.process.", StringComparison.Ordinal))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, attributes, _) =>
        {
            measurements[instrument.Name] = value;
            foreach (var tag in attributes) tags.Add(tag.Key);
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, attributes, _) =>
        {
            measurements[instrument.Name] = value;
            foreach (var tag in attributes) tags.Add(tag.Key);
        });
        listener.Start();
        listener.RecordObservableInstruments();

        CollectionAssert.AreEquivalent(new[] { "travel.process.working_set", "travel.process.managed_memory",
            "travel.process.cpu_time", "travel.process.threads" }, measurements.Keys.ToArray());
        Assert.IsTrue(measurements["travel.process.working_set"] > 0);
        Assert.IsTrue(measurements["travel.process.managed_memory"] > 0);
        Assert.IsTrue(measurements.Values.All(value => value >= 0));
        Assert.IsTrue(tags.IsEmpty);

        await Azure_api_and_cosmos_share_w3c_trace_without_exporting_private_sentinels();
        await Managed_boundary_preserves_an_existing_host_parent_and_ignores_invalid_headers();
        await Managed_boundary_distinguishes_unhandled_errors_and_cancellation();
        Activity_and_log_sanitizers_allow_only_fixed_values_and_clear_status_descriptions();
        Data_boundary_rejects_unapproved_operation_and_outcome_values();
        Export_destination_requires_explicit_remote_approval_and_rejects_sensitive_url_components();
        await Cosmos_sdk_emits_sanitized_operation_spans();
        Worker_exporter_uses_http_protobuf_and_signal_paths();
        New_fixed_operations_and_outcomes_are_preserved();
        await Trace_exporter_serializes_only_event_free_spans();
        Endpoint_validation_matches_runtime_rules();
    }

    private static async Task Azure_api_and_cosmos_share_w3c_trace_without_exporting_private_sentinels()
    {
        var spans = new ConcurrentQueue<Activity>();
        var logs = new ConcurrentQueue<string>();
        var metricValues = new ConcurrentQueue<(string Name, string Tags)>();
        using var tracer = Sdk.CreateTracerProviderBuilder().AddSource(Observability.Source, "Azure.Cosmos.Operation")
            .AddProcessor(new SafeActivityProcessor()).AddProcessor(new CaptureSpans(spans)).Build();
        using var meter = Sdk.CreateMeterProviderBuilder().AddMeter(Observability.Source)
            .AddReader(new BaseExportingMetricReader(new CaptureMetrics(metricValues))).Build();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.AddProcessor(new SafeLogProcessor());
            options.AddProcessor(new CaptureLogs(logs));
        }));
        var logger = loggerFactory.CreateLogger("Travel.Api.Observability");
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/v1/trips/" + Private;
        context.Request.QueryString = new QueryString("?booking=" + Private);
        context.Request.Headers["traceparent"] = $"00-{Trace}-{Edge}-01";
        context.Request.Headers["tracestate"] = "vendor=" + Private;
        context.Request.Headers["baggage"] = "private=" + Private;
        context.Request.Headers["Authorization"] = "Bearer " + Private;
        var gateway = new CosmosGateway(new CosmosGatewayTests.FakeCosmosStore());
        using var cosmos = new ActivitySource("Azure.Cosmos.Operation");
        await Observability.AzureRequest(context, async () =>
        {
            using var api = Observability.Activities.StartActivity("http.request", ActivityKind.Server);
            api?.SetTag("http.request.method", "GET");
            api?.SetTag("http.route", "/api/v1/trips/" + Private);
            api?.SetTag("url.full", "https://private.test/" + Private);
            api?.SetTag("operation", "trip.read");
            api?.SetTag("outcome", "ok");
            api?.SetTag("booking", Private);
            await gateway.Health(default);
            await gateway.PutDocument(Private, [1, 2], default);
            Assert.IsNotNull(await gateway.GetDocument(Private, default));
            Assert.IsNull(await gateway.GetDocument("missing", default));
            using (var sdk = cosmos.StartActivity(Private, ActivityKind.Client))
            {
                Assert.IsNotNull(sdk);
                sdk.SetTag("db.query.text", Private);
                sdk.SetTag("db.operation.name", Private);
                sdk.SetTag("url.full", "https://private.test/" + Private);
                sdk.SetStatus(ActivityStatusCode.Error, Private);
            }
            logger.LogInformation("Raw {Token} {Booking} {Document} {Operation} {Outcome} {Status}", Private, Private, Private, "trip.read", "ok", 200);
            logger.LogError(new Exception(Private), "Raw {Operation} {Outcome} {Token}", "trip.read", "failure", Private);
            context.Response.StatusCode = 200;
        });
        meter.ForceFlush();

        var managed = spans.Single(span => span.OperationName == "azure.request");
        var apiSpan = spans.Single(span => span.OperationName == "http.request");
        var data = spans.Where(span => span.OperationName == "data.gateway").ToArray();
        Assert.AreEqual(Trace, managed.TraceId.ToString());
        Assert.AreEqual(Edge, managed.ParentSpanId.ToString());
        Assert.AreEqual(managed.SpanId, apiSpan.ParentSpanId);
        Assert.AreEqual(Trace, apiSpan.TraceId.ToString());
        Assert.AreEqual(4, data.Length);
        Assert.IsTrue(data.All(span => span.TraceId == managed.TraceId && span.ParentSpanId == apiSpan.SpanId));
        Assert.IsTrue(data.All(span => span.GetTagItem("data.system") as string == "cosmos"));
        var sdkSpan = spans.Single(span => span.Source.Name == "Azure.Cosmos.Operation");
        Assert.AreEqual("cosmos.operation", sdkSpan.DisplayName);
        Assert.AreEqual("cosmos", sdkSpan.GetTagItem("data.system"));
        Assert.AreEqual(ActivityStatusCode.Error, sdkSpan.Status);
        Assert.IsNull(sdkSpan.StatusDescription);
        Assert.AreEqual(apiSpan.SpanId, sdkSpan.ParentSpanId);
        Assert.AreEqual("ok", managed.GetTagItem("outcome"));
        Assert.AreEqual(200, managed.GetTagItem("http.response.status_code"));
        Assert.IsTrue(data.Any(span => span.GetTagItem("outcome") as string == "not_found"));
        Assert.IsTrue(logs.Any(log => log.Contains("Operation=trip.read", StringComparison.Ordinal) &&
            log.Contains("Outcome=ok", StringComparison.Ordinal) && log.Contains("Status=200", StringComparison.Ordinal)));
        Assert.IsTrue(logs.Any(log => log.Contains("Outcome=failure", StringComparison.Ordinal)));
        Assert.IsTrue(logs.All(log => log.EndsWith("|formatted=", StringComparison.Ordinal)));
        Assert.IsTrue(metricValues.Any(metric => metric.Name == "travel.data.count" && metric.Tags.Contains("operation=health", StringComparison.Ordinal)));
        Assert.IsTrue(metricValues.Any(metric => metric.Name == "travel.data.duration" && metric.Tags.Contains("outcome=not_found", StringComparison.Ordinal)));
        var serialized = string.Join("\n", spans.Select(SpanText).Concat(logs).Concat(metricValues.Select(metric => $"{metric.Name}|{metric.Tags}")));
        Assert.IsFalse(serialized.Contains(Private, StringComparison.Ordinal), serialized);
        Assert.IsTrue(spans.All(span => span.TraceStateString is null));
    }

    private static async Task Managed_boundary_preserves_an_existing_host_parent_and_ignores_invalid_headers()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(listener);
        using var host = new Activity("host").SetIdFormat(ActivityIdFormat.W3C).Start();
        host.SetBaggage("private", Private);
        var context = new DefaultHttpContext();
        context.Request.Headers["traceparent"] = $"00-{Trace}-{Edge}-01";
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        var managed = spans.Last();
        Assert.AreEqual(Trace, managed.TraceId.ToString());
        Assert.AreEqual(Edge, managed.ParentSpanId.ToString());
        Assert.AreSame(host, Activity.Current);

        context.Request.Headers["traceparent"] = $"00-{host.TraceId}-{host.SpanId}-01";
        await Observability.AzureRequest(context, () =>
        {
            Assert.IsNull(Activity.Current?.GetBaggageItem("private"));
            return Task.CompletedTask;
        });
        managed = spans.Last();
        Assert.AreEqual(host.TraceId, managed.TraceId);
        Assert.AreEqual(host.SpanId, managed.ParentSpanId);
        Assert.AreEqual(Private, host.GetBaggageItem("private"));

        context.Request.Headers["traceparent"] = "invalid";
        context.Request.Headers["tracestate"] = "private=" + Private;
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        managed = spans.Last();
        Assert.AreEqual(host.TraceId, managed.TraceId);
        Assert.AreEqual(host.SpanId, managed.ParentSpanId);
        Assert.IsNull(managed.TraceStateString);

        context.Request.Headers["traceparent"] = new Microsoft.Extensions.Primitives.StringValues([$"00-{Trace}-{Edge}-01", $"00-{Trace}-{Edge}-01"]);
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        managed = spans.Last();
        Assert.AreEqual(host.TraceId, managed.TraceId);
        Assert.AreEqual(host.SpanId, managed.ParentSpanId);
    }

    private static async Task Managed_boundary_distinguishes_unhandled_errors_and_cancellation()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(listener);
        var context = new DefaultHttpContext();
        var failure = new InvalidOperationException(Private);
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            Observability.AzureRequest(context, () => Task.FromException(failure))));
        var span = spans.Last();
        Assert.AreEqual("failure", span.GetTagItem("outcome"));
        Assert.AreEqual(ActivityStatusCode.Error, span.Status);
        Assert.IsNull(span.StatusDescription);
        Assert.IsNull(span.GetTagItem("http.response.status_code"));
        Assert.IsFalse(SpanText(span).Contains(Private, StringComparison.Ordinal));

        context.Response.StatusCode = 503;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Observability.AzureRequest(context, () => Task.FromException(failure)));
        span = spans.Last();
        Assert.AreEqual("failure", span.GetTagItem("outcome"));
        Assert.AreEqual(503, span.GetTagItem("http.response.status_code"));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        context = new DefaultHttpContext { RequestAborted = cancellation.Token };
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
            Observability.AzureRequest(context, () => Task.FromCanceled(cancellation.Token)));
        span = spans.Last();
        Assert.AreEqual("cancelled", span.GetTagItem("outcome"));
        Assert.AreEqual(ActivityStatusCode.Unset, span.Status);
        Assert.IsNull(span.GetTagItem("http.response.status_code"));

        context = new DefaultHttpContext();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
            Observability.AzureRequest(context, () => Task.FromCanceled(cancellation.Token)));
        span = spans.Last();
        Assert.AreEqual("failure", span.GetTagItem("outcome"));
        Assert.AreEqual(ActivityStatusCode.Error, span.Status);
        Assert.IsNull(span.GetTagItem("http.response.status_code"));

        context.Response.StatusCode = 503;
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        span = spans.Last();
        Assert.AreEqual("unavailable", span.GetTagItem("outcome"));
        Assert.AreEqual(503, span.GetTagItem("http.response.status_code"));
        Assert.AreEqual(ActivityStatusCode.Error, span.Status);
        Assert.IsNull(span.StatusDescription);

        context.Response.StatusCode = 500;
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        span = spans.Last();
        Assert.AreEqual("failure", span.GetTagItem("outcome"));
        Assert.AreEqual(ActivityStatusCode.Error, span.Status);
        Assert.IsNull(span.StatusDescription);

        context.Response.StatusCode = 404;
        await Observability.AzureRequest(context, () => Task.CompletedTask);
        span = spans.Last();
        Assert.AreEqual("not_found", span.GetTagItem("outcome"));
        Assert.AreEqual(ActivityStatusCode.Unset, span.Status);
    }

    private static void Endpoint_validation_matches_runtime_rules()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var validator = new TravelOptionsValidator(builder.Environment, builder.Configuration);
        var valid = new[] { "https://approved.test/otel", "http://localhost:4318/", Observability.WorkerOtelEndpoint };
        var invalid = new[] { "http://remote.test:4318/", "http://travel-otel.internal:4318/", "http://travel-otel.internal/path",
            "https://approved.test/?private=sentinel", "https://approved.test/#private", "https://user:private@approved.test/" };
        foreach (var endpoint in valid)
        {
            Assert.IsTrue(Observability.ValidEndpoint(endpoint), endpoint);
            Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only", OtelEndpoint = endpoint }).Succeeded, endpoint);
        }
        foreach (var endpoint in invalid)
        {
            Assert.IsFalse(Observability.ValidEndpoint(endpoint), endpoint);
            Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only", OtelEndpoint = endpoint }).Failed, endpoint);
        }
    }

    private static void Activity_and_log_sanitizers_allow_only_fixed_values_and_clear_status_descriptions()
    {
        using var source = new ActivitySource("synthetic");
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source || candidate == Observability.Activities,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity(Private, ActivityKind.Client)!;
        activity.TraceStateString = "private=" + Private;
        activity.SetStatus(ActivityStatusCode.Error, Private);
        activity.SetTag("http.request.method", Private);
        activity.SetTag("http.response.status_code", 999);
        activity.SetTag("operation", Private);
        activity.SetTag("outcome", Private);
        activity.SetTag("data.system", Private);
        activity.SetTag("url.full", Private);
        var sanitizer = new SafeActivityProcessor();
        sanitizer.OnStart(activity);
        sanitizer.OnEnd(activity);
        Assert.AreEqual("http.client", activity.DisplayName);
        Assert.AreEqual(ActivityStatusCode.Error, activity.Status);
        Assert.IsNull(activity.StatusDescription);
        Assert.IsNull(activity.TraceStateString);
        Assert.IsFalse(activity.TagObjects.Any());
        activity.SetTag("http.request.method", "GET");
        activity.SetTag("http.response.status_code", 503);
        activity.SetTag("operation", "trip.read");
        activity.SetTag("outcome", "failure");
        activity.SetTag("data.system", "cosmos");
        sanitizer.OnEnd(activity);
        Assert.AreEqual(5, activity.TagObjects.Count());
        using var own = Observability.Activities.StartActivity("http.request")!;
        Assert.IsNotNull(own);
        own.DisplayName = Private;
        sanitizer.OnEnd(own);
        Assert.AreEqual("http.request", own.DisplayName);

        var logs = new ConcurrentQueue<string>();
        var categories = new ConcurrentQueue<string>();
        var eventIds = new ConcurrentQueue<EventId>();
        using (var factory = LoggerFactory.Create(logging => logging.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.AddProcessor(new SafeLogProcessor());
            options.AddProcessor(new CaptureLogs(logs, categories, eventIds));
        })))
        {
            var logger = factory.CreateLogger("Travel.Api.Observability");
            logger.LogInformation(new EventId(1, Private), "Raw {Operation} {Outcome} {Status} {Booking}", Private, Private, 999, Private);
            factory.CreateLogger("Travel.Api." + Private).LogInformation(new EventId(2, Private), "Raw {Token}", Private);
            factory.CreateLogger("Travel.ApiOther").LogInformation(new EventId(3, Private), "Raw {Token}", Private);
            factory.CreateLogger("Travel.ApiOther." + Private).LogInformation(new EventId(4, Private), "Raw {Token}", Private);
        }
        Assert.IsTrue(logs.Any(log => log == "request||formatted="));
        Assert.IsTrue(logs.Any(log => log == "||formatted="));
        Assert.IsTrue(logs.All(log => log.EndsWith("|formatted=", StringComparison.Ordinal)));
        Assert.IsFalse(logs.Any(log => log.Contains(Private, StringComparison.Ordinal)));
        Assert.IsTrue(categories.Contains("Travel.Api"));
        Assert.IsFalse(categories.Any(category => category.Contains(Private, StringComparison.Ordinal)));
        Assert.IsTrue(categories.All(category => category == "Travel.Api" || category == "Travel.Api.Observability"));
        Assert.AreEqual(4, eventIds.Count);
        Assert.IsTrue(eventIds.All(id => id.Id == 0 && id.Name is null));
    }

    private static async Task Trace_exporter_serializes_only_event_free_spans()
    {
        var sent = new ConcurrentQueue<(string Path, byte[] Body)>();
        var diagnostics = new ConcurrentQueue<string>();
        using var events = new ExportDiagnostics(diagnostics);
        var options = new OtlpExporterOptions
        {
            Protocol = OtlpExportProtocol.HttpProtobuf,
            Endpoint = new Uri("https://collector.test/v1/traces"),
            HttpClientFactory = () => new HttpClient(new TraceHandler(sent))
        };
        using var exporter = new EventFreeTraceExporter(options);
        using var source = new ActivitySource("synthetic-trace");
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var safe = source.StartActivity("safe-span")!;
        safe.SetTag("operation", "trip.read");
        safe.Stop();
        var unsafeSpan = source.StartActivity("unsafe-span")!;
        unsafeSpan.AddEvent(new ActivityEvent(Private, tags: new ActivityTagsCollection
        {
            ["booking"] = Private, ["document"] = Private
        }));
        unsafeSpan.Stop();
        var batch = new Batch<Activity>([safe, unsafeSpan], 2);
        Assert.AreEqual(ExportResult.Success, exporter.Export(batch), string.Join("\n", diagnostics));
        await Task.Yield();
        Assert.AreEqual(1, sent.Count, string.Join("\n", diagnostics));
        var wire = sent.Single();
        Assert.AreEqual("/v1/traces", wire.Path);
        var payload = Encoding.UTF8.GetString(wire.Body);
        Assert.IsTrue(payload.Contains("safe-span", StringComparison.Ordinal));
        Assert.IsFalse(payload.Contains("unsafe-span", StringComparison.Ordinal));
        Assert.IsFalse(payload.Contains(Private, StringComparison.Ordinal));
        Assert.IsFalse(payload.Contains("booking", StringComparison.Ordinal));
        Assert.IsFalse(payload.Contains("document", StringComparison.Ordinal));
        Assert.AreEqual(ExportResult.Success, exporter.Export(new Batch<Activity>(unsafeSpan)));
        Assert.AreEqual(1, sent.Count);
    }

    private static void Worker_exporter_uses_http_protobuf_and_signal_paths()
    {
        var worker = Observability.ResolveEndpoint(Observability.WorkerOtelEndpoint, null)!;
        foreach (var signal in new[] { "traces", "metrics", "logs" })
        {
            var options = new OtlpExporterOptions();
            Observability.ConfigureExporter(options, worker, signal);
            Assert.AreEqual(OtlpExportProtocol.HttpProtobuf, options.Protocol);
            Assert.AreEqual($"http://travel-otel.internal/v1/{signal}", options.Endpoint.AbsoluteUri);
        }
        var approved = new Uri("https://approved.test/custom");
        var explicitOptions = new OtlpExporterOptions();
        Observability.ConfigureExporter(explicitOptions, approved, "traces");
        Assert.AreEqual(approved, explicitOptions.Endpoint);
    }

    private static void New_fixed_operations_and_outcomes_are_preserved()
    {
        foreach (var operation in new[] { "document_exists", "identity.oidc.complete", "trip.pdf_import", "trip.pdf_import.read", "trip.pdf_import.delete", "pdf_import",
                     "auth.session.trips", "trip.import.capability", "trip.itinerary.create", "trip.itinerary.read", "trip.itinerary.edit" })
            Assert.IsTrue(Observability.AllowedTag("operation", operation), operation);
        Assert.IsTrue(Observability.AllowedTag("outcome", "superseded"));
        var activity = new Activity("data.gateway");
        var sanitizer = new SafeActivityProcessor();
        activity.SetTag("operation", "document_exists");
        activity.SetTag("outcome", "superseded");
        sanitizer.OnEnd(activity);
        Assert.AreEqual("document_exists", activity.GetTagItem("operation"));
        Assert.AreEqual("superseded", activity.GetTagItem("outcome"));
    }

    private static void Data_boundary_rejects_unapproved_operation_and_outcome_values()
    {
        var metrics = new ConcurrentQueue<(string Name, string Tags)>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(activityListener);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name.StartsWith("travel.data.", StringComparison.Ordinal))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => metrics.Enqueue((instrument.Name, string.Join("|", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => metrics.Enqueue((instrument.Name, string.Join("|", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")))));
        listener.Start();
        using var activity = Observability.Data(Private);
        Observability.DataResult(activity, Private, Private);
        Assert.IsNotNull(activity);
        Assert.IsNull(activity.GetTagItem("operation"));
        Assert.AreEqual("unknown", activity.GetTagItem("outcome"));
        Assert.IsTrue(metrics.Any(metric => metric.Name == "travel.data.count" && metric.Tags == "operation=unknown|outcome=unknown"));
        Assert.IsFalse(metrics.Any(metric => metric.Tags.Contains(Private, StringComparison.Ordinal)));
    }

    private static void Export_destination_requires_explicit_remote_approval_and_rejects_sensitive_url_components()
    {
        Assert.IsNull(Observability.ResolveEndpoint(null, null));
        Assert.IsNull(Observability.ResolveEndpoint(null, "https://remote.test"));
        Assert.IsNull(Observability.ResolveEndpoint(null, "http://remote.test:4317"));
        Assert.AreEqual("http://localhost:4317/", Observability.ResolveEndpoint(null, "http://localhost:4317")!.AbsoluteUri);
        Assert.AreEqual("http://travel-otel.internal/", Observability.ResolveEndpoint(Observability.WorkerOtelEndpoint, null)!.AbsoluteUri);
        Assert.AreEqual("http://travel-otel.internal/", Observability.ResolveEndpoint(null, Observability.WorkerOtelEndpoint)!.AbsoluteUri);
        Assert.AreEqual("https://approved.test/otel", Observability.ResolveEndpoint("https://approved.test/otel", "http://localhost:4317")!.AbsoluteUri);
        foreach (var invalid in new[] { "http://remote.test", "http://travel-otel.internal:4317", "http://travel-otel.internal/private",
                     "http://travel-otel.internal/?token=private", "http://travel-otel.internal/#private", "http://travel-otel.internal.evil.test",
                     "https://name:secret@approved.test", "https://approved.test/?token=private", "https://approved.test/#private", "relative", "ftp://approved.test" })
            Assert.ThrowsExactly<InvalidOperationException>(() => Observability.ResolveEndpoint(invalid, null));
    }

    private static async Task Cosmos_sdk_emits_sanitized_operation_spans()
    {
        var spans = new ConcurrentQueue<Activity>();
        var observed = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.Contains("Cosmos", StringComparison.OrdinalIgnoreCase),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => observed.Enqueue($"{activity.Source.Name}:{activity.OperationName}")
        };
        ActivitySource.AddActivityListener(listener);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:CosmosEndpoint"] = "https://localhost:8081/",
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var services = builder.Services.BuildServiceProvider();
        var configured = services.GetRequiredService<CosmosClient>().ClientOptions.CosmosClientTelemetryOptions;
        Assert.IsFalse(configured.DisableDistributedTracing);
        Assert.IsTrue(configured.DisableSendingMetricsToService);
        Assert.IsTrue(AppContext.TryGetSwitch("Azure.Experimental.EnableActivitySource", out var enabled) && enabled);

        using var provider = Sdk.CreateTracerProviderBuilder().AddSource(Observability.CosmosOperationSource)
            .AddProcessor(new SafeActivityProcessor()).AddProcessor(new CaptureSpans(spans)).Build();
        using var client = new CosmosClient("https://localhost:8081/", Convert.ToBase64String(new byte[64]), new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () => new HttpClient(new CosmosHandler()),
            CosmosClientTelemetryOptions = configured
        });
        using var parent = new Activity("synthetic-edge").SetIdFormat(ActivityIdFormat.W3C).Start();
        var key = "synthetic-private-document-" + Private;
        var exception = await Assert.ThrowsExactlyAsync<CosmosException>(() =>
            client.GetContainer("travel", "data").ReadItemAsync<Dictionary<string, string>>(key, new PartitionKey("travel"), cancellationToken: default));
        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        var span = spans.SingleOrDefault(activity => activity.Source.Name == Observability.CosmosOperationSource);
        Assert.IsNotNull(span, string.Join("|", observed));
        Assert.AreEqual("cosmos.operation", span.DisplayName);
        Assert.AreEqual("cosmos", span.GetTagItem("data.system"));
        Assert.AreEqual(parent.TraceId, span.TraceId);
        Assert.IsFalse(SpanText(span).Contains(Private, StringComparison.Ordinal), SpanText(span));
        Assert.IsFalse(SpanText(span).Contains(key, StringComparison.Ordinal), SpanText(span));
        Assert.IsFalse(span.Events.Any());
    }

    private static string SpanText(Activity activity) => $"{activity.DisplayName}|{activity.StatusDescription}|{activity.TraceStateString}|" +
        string.Join("|", activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"));

    private sealed class CaptureSpans(ConcurrentQueue<Activity> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity) => spans.Enqueue(activity);
    }

    private sealed class CaptureLogs(ConcurrentQueue<string> logs, ConcurrentQueue<string>? categories = null,
        ConcurrentQueue<EventId>? eventIds = null) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord log)
        {
            logs.Enqueue($"{log.Body}|{string.Join("|", (log.Attributes ?? []).Select(item => $"{item.Key}={item.Value}"))}|formatted={log.FormattedMessage}");
            if (log.CategoryName is not null) categories?.Enqueue(log.CategoryName);
            eventIds?.Enqueue(log.EventId);
        }
    }

    private sealed class TraceHandler(ConcurrentQueue<(string Path, byte[] Body)> sent) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Enqueue((request.RequestUri!.AbsolutePath, await request.Content!.ReadAsByteArrayAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Enqueue((request.RequestUri!.AbsolutePath, request.Content!.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult()));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ExportDiagnostics(ConcurrentQueue<string> messages) : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "OpenTelemetry-Exporter-OpenTelemetryProtocol") EnableEvents(source, EventLevel.Error);
        }
        protected override void OnEventWritten(EventWrittenEventArgs data) =>
            messages.Enqueue($"{data.EventName}|{string.Join("|", data.Payload ?? [])}");
    }

    private sealed class CosmosHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path == "/" ? """{"id":"synthetic","writableLocations":[{"name":"local","databaseAccountEndpoint":"https://localhost:8081/"}],"readableLocations":[{"name":"local","databaseAccountEndpoint":"https://localhost:8081/"}],"enableMultipleWriteLocations":false,"userConsistencyPolicy":{"defaultConsistencyLevel":"Session"}}""" :
                path is "/dbs/travel/colls/data" or "/dbs/travel/colls/data/" ?
                    """{"id":"data","_rid":"AAAAAAAAAAA=","partitionKey":{"paths":["/partitionKey"],"kind":"Hash","version":2}}""" :
                    """{"code":"NotFound","message":"synthetic-private-sentinel"}""";
            var response = new HttpResponseMessage(path == "/" || path is "/dbs/travel/colls/data" or "/dbs/travel/colls/data/" ?
                HttpStatusCode.OK : HttpStatusCode.NotFound)
            {
                Content = new StringContent(body)
            };
            response.Headers.Add("x-ms-activity-id", Guid.NewGuid().ToString());
            response.Headers.Add("x-ms-substatus", "0");
            return Task.FromResult(response);
        }
    }

    private sealed class CaptureMetrics(ConcurrentQueue<(string Name, string Tags)> metrics) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<string>();
                    foreach (var tag in point.Tags) tags.Add($"{tag.Key}={tag.Value}");
                    metrics.Enqueue((metric.Name, string.Join("|", tags)));
                }
            return ExportResult.Success;
        }
    }
}
