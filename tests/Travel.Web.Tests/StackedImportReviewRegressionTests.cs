using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;
using Travel.Web.Pages;

namespace Travel.Web.Tests;

[TestClass]
public sealed class StackedImportReviewRegressionTests
{
    [TestMethod]
    public async Task Import_client_preserves_warnings_unknowns_dates_and_candidate_evidence()
    {
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => Response(Draft("draft"), HttpStatusCode.Created)))
            { BaseAddress = new Uri("https://travel.test/") });
        var preview = await api.PreviewCalendarImportAsync("trip", "synthetic");
        Assert.IsTrue(preview.IsSuccess);
        var value = preview.Value!;
        Assert.IsTrue(Has(value, "calendar-snapshot-one-time"), "top-level warning must survive deserialization");
        var change = value.Changes[0];
        Assert.IsTrue(Has(change, "X-STACKED"), "change unknowns must survive deserialization");
        Assert.IsTrue(Has(change, "2027-04-02T09:30:00Z") && Has(change, "2027-04-02T10:30:00Z") && Has(change, "Asia/Singapore"), "normalized dates must survive deserialization");
        Assert.IsTrue(Has(value, "Middle candidate"), "competing candidates must survive deserialization");
    }

    [TestMethod]
    public async Task Import_page_renders_dates_warnings_unknowns_and_alternatives_before_confirmation()
    {
        await using var host = new PageHost();
        await host.Render();
        await host.Invoke("PreviewImport");
        var html = await host.Render();
        foreach (var text in new[] { "2027-04-02T09:30:00Z", "2027-04-02T10:30:00Z", "Asia/Singapore",
                     "calendar-snapshot-one-time", "X-STACKED", "Middle candidate" })
            StringAssert.Contains(html, text);
        StringAssert.Contains(html, "Confirm import");
        Assert.IsFalse(host.Requests.Any(path => path.EndsWith("/commit")));
    }

    [TestMethod]
    public async Task Changing_trips_clears_private_calendar_input_and_import_source()
    {
        await using var host = new PageHost();
        await host.Render();
        host.Set("importInputSource", "icalendar");
        host.Set("calendarInput", "PRIVATE FIRST TRIP CALENDAR");
        await host.Invoke("PreviewImport");
        Assert.IsFalse(string.IsNullOrEmpty(host.Field<string>("calendarInput")));
        await host.Trip("second");
        Assert.AreEqual("", host.Field<string>("calendarInput"));
        Assert.AreEqual("synthetic", host.Field<string>("importInputSource"));
        Assert.IsNull(host.Field<object>("importDraft"));
        var html = await host.Render();
        Assert.IsFalse(html.Contains("PRIVATE FIRST TRIP CALENDAR", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Successful_commit_refreshes_itinerary_and_collaboration_history()
    {
        await using var host = new PageHost();
        var initial = await host.Render();
        Assert.IsFalse(initial.Contains("Committed itinerary entry", StringComparison.Ordinal));
        await host.Invoke("PreviewImport");
        await host.Invoke("ConfirmImport");
        var prior = host.Requests.Count(path => path.EndsWith("/itinerary"));
        await host.Invoke("CommitImport");
        var html = await host.Render();
        StringAssert.Contains(html, "Committed itinerary entry");
        StringAssert.Contains(html, "import.commit");
        Assert.IsTrue(host.Requests.Count(path => path.EndsWith("/itinerary")) > prior);
        Assert.IsTrue(host.Requests.Count(path => path.EndsWith("/history")) > 1);
    }

    [TestMethod]
    public async Task Itinerary_client_preserves_source_timezone_separately_from_editable_timezone()
    {
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => Response(
            """{"itinerary":[{"id":"entry","key":"entry","title":"Custom","kind":"activity","status":"unverified","timeZone":"UTC","sourceTimeZone":"Synthetic/Zone","position":1,"revision":1}]}""")))
            { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.ItineraryDetailsAsync("trip");
        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("UTC", result.Value!.Itinerary[0].TimeZone);
        Assert.AreEqual("Synthetic/Zone", result.Value.Itinerary[0].SourceTimeZone);
    }

    [TestMethod]
    public async Task Review_only_draft_keeps_restart_available_and_old_trip_responses_are_discarded()
    {
        await using var host = new PageHost();
        await host.Render();
        host.CanCommit = false;
        host.Set("importInputSource", "icalendar");
        host.Set("calendarInput", "synthetic");
        await host.Invoke("PreviewImport");
        var html = await host.Render();
        StringAssert.Contains(html, "Start a new preview");
        StringAssert.Contains(html, "import-calendar");
        var old = host.Field<ImportDraft>("importDraft")!;
        var generation = host.Field<int>("importGeneration");
        await host.Trip("second");
        await host.ApplyOld("trip", generation, old);
        Assert.IsNull(host.Field<ImportDraft>("importDraft"));
        Assert.IsFalse((await host.Render()).Contains("Draft: draft", StringComparison.OrdinalIgnoreCase));
    }

    private static bool Has(object value, string text)
    {
        if (value is JsonElement json) return json.GetRawText().Contains(text, StringComparison.OrdinalIgnoreCase);
        if (value is string single) return single.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (value is System.Collections.IEnumerable list)
            return list.Cast<object?>().Any(item => item is not null && Has(item, text));
        return value.GetType().GetProperties().Any(property => property.GetValue(value) is { } field && Has(field, text));
    }

    private static string Draft(string state, bool canCommit = true) => JsonSerializer.Serialize(new
    {
        draftId = "draft", tripId = "trip", revision = state == "draft" ? 1 : state == "confirmed" ? 2 : 3, state,
        imported = state == "committed", warnings = new[] { "calendar-snapshot-one-time" }, canCommit,
        sources = new[] { new { id = "source", key = "icalendar", reference = "tripit-calendar", type = "TripItCalendar", status = "unverified", unknowns = Array.Empty<string>() } },
        changes = new[]
        {
            new { kind = "itinerary", key = "key", title = "Dated activity", status = "unverified", sourceId = "source", action = "create",
                startsAtUtc = "2027-04-02T09:30:00Z", endsAtUtc = "2027-04-02T10:30:00Z", timeZone = "Asia/Singapore",
                localDate = "2027-04-02", unknowns = new[] { "X-STACKED" } }
        },
        candidates = new[] { new { candidateId = "middle", key = "key", title = "Middle candidate", startsAtUtc = "2027-04-02T11:30:00Z" } },
        alternatives = new[] { new { candidateId = "middle", key = "key", title = "Middle candidate", startsAtUtc = "2027-04-02T11:30:00Z" } },
        conflicts = Array.Empty<object>(),
        counts = new { sources = 1, itinerary = 1 }
    });
    private static HttpResponseMessage Response(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private sealed class PageHost : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private readonly Activator activator = new();
        private Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent? root;
        private bool committed;
        public List<string> Requests { get; } = [];
        public bool CanCommit { get; set; } = true;

        public PageHost()
        {
            var handler = new StubHandler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                Requests.Add(path);
                if (path == "/api/v1/auth/session") return Response("""{"userId":"owner","csrfToken":"synthetic"}""");
                if (path.EndsWith("/imports/capability")) return Response("""{"available":true}""");
                if (path.EndsWith("/preview")) return Response(Draft("draft", CanCommit), HttpStatusCode.Created);
                if (path.EndsWith("/confirm")) return Response(Draft("confirmed"));
                if (path.EndsWith("/commit")) { committed = true; return Response(Draft("committed")); }
                if (path.EndsWith("/itinerary")) return Response(committed ? """{"itinerary":[{"title":"Committed itinerary entry","kind":"activity","status":"unverified","day":"2027-04-02","position":1}]}""" : """{"itinerary":[]}""");
                if (path.EndsWith("/history")) return Response(committed ? """{"history":[{"id":"history","action":"import.commit","createdAt":"2026-12-21T12:00:00Z"}]}""" : """{"history":[]}""");
                if (path.EndsWith("/messages")) return Response("""{"messages":[],"suggestions":[]}""");
                if (path.EndsWith("/conflicts")) return Response("""{"conflicts":[]}""");
                var trip = path.Split('/').Last();
                return Response(JsonSerializer.Serialize(new { id = trip, title = "Synthetic", role = "owner", revision = 1 }));
            });
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<IJSRuntime>(new Runtime());
            collection.AddSingleton<IComponentActivator>(activator);
            collection.AddSingleton(new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }));
            services = collection.BuildServiceProvider();
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public Task<string> Render() => renderer.Dispatcher.InvokeAsync(async () =>
        {
            root ??= await renderer.RenderComponentAsync<Trip>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = "trip" }));
            return root.Value.ToHtmlString();
        });
        public Task Trip(string id) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            typeof(Trip).GetProperty("Id")!.SetValue(activator.Instance, id);
            await (Task)typeof(Trip).GetMethod("OnParametersSetAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null)!;
            typeof(Trip).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null);
        });
        public Task Invoke(string name) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = typeof(Trip).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null);
            if (result is Task task) await task;
            typeof(Trip).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null);
        });
        public T? Field<T>(string name) => (T?)typeof(Trip).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instance);
        public void Set(string name, string value) => typeof(Trip).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activator.Instance, value);
        public Task ApplyOld(string trip, int generation, ImportDraft draft) => renderer.Dispatcher.InvokeAsync(() =>
            (Task)typeof(Trip).GetMethod("ApplyImport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, [new ApiResult<ImportDraft>(200, draft, null), trip, "owner", generation, false])!);
        public async ValueTask DisposeAsync() { await renderer.DisposeAsync(); await services.DisposeAsync(); }
    }
    private sealed class Activator : IComponentActivator
    {
        public Trip? Instance { get; private set; }
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)System.Activator.CreateInstance(componentType)!;
            if (component is Trip trip) Instance = trip;
            return component;
        }
    }
    private sealed class Runtime : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(T)!);
    }
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request, cancellationToken));
    }
}
