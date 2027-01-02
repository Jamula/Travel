using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItDraftApiBatchTests
{
    private const string Trip = "11111111-1111-1111-1111-111111111111";
    private const string User = "22222222-2222-2222-2222-222222222222";
    private const string Key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string Root = """{"Trip":{"id":"100","display_name":"Synthetic trip"}}""";
    private const string Sentinel = "private-provider-sentinel";

    [TestMethod]
    public async Task Object_warning_is_fixed_and_keeps_the_provider_object()
    {
        foreach (var warning in new[] { """{"description":"private-provider-sentinel","extra":"private-provider-sentinel"}""",
                     """[{"description":"private-provider-sentinel"}]""", "\"private-provider-sentinel\"" })
        {
            using var fixture = new Fixture(_ => """{"NoteObject":{"id":"110","display_name":"Synthetic note"},"Warning":""" + warning + "}");
            var result = await fixture.Invoke(service => service.Object(Trip, User, "note", "110", default));
            Assert.AreEqual(200, result.Status);
            Assert.AreEqual("110", result.Body.GetProperty("NoteObject").Get("id"));
            Assert.AreEqual("Synthetic note", result.Body.GetProperty("NoteObject").Get("display_name"));
            Assert.AreEqual("provider_warning", result.Body.GetProperty("warnings")[0].GetString());
            Assert.IsFalse(result.Body.TryGetProperty("Warning", out _));
            Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
        }
        using var ordinary = new Fixture(_ => """{"NoteObject":{"id":"110"}}""");
        var clean = await ordinary.Invoke(service => service.Object(Trip, User, "note", "110", default));
        Assert.AreEqual("110", clean.Body.GetProperty("NoteObject").Get("id"));
        Assert.IsFalse(clean.Body.TryGetProperty("warnings", out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Nonselected_trip_stops_before_object_listing_and_is_never_saved(bool select)
    {
        foreach (var response in new[] { """{"Trip":{"id":"200","display_name":"private-provider-sentinel"}}""",
                     """{"Trip":[{"id":"200","display_name":"private-provider-sentinel"},{"id":"300"}]}""",
                     """{"Trip":[]}""", """{"Trip":null}""", """{"NoteObject":{"id":"110","trip_id":"100"}}""" })
        {
            using var fixture = new Fixture(_ => """{"NoteObject":{"id":"110","trip_id":"200"}}""", response);
            var result = await fixture.Invoke(service => select ? service.Select(Trip, User, "100", default) : service.Preview(Trip, User, "100", default));
            Assert.AreEqual(404, result.Status, result.Raw);
            Assert.AreEqual("tripit_not_found", result.Body.GetProperty("error").Get("code"));
            Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
            Assert.IsEmpty(fixture.Handler.Pages);
            Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Ambiguous_selected_trip_is_a_sanitized_provider_error_before_object_listing(bool select)
    {
        using var fixture = new Fixture(_ => """{"NoteObject":{"id":"110","trip_id":"100"}}""",
            """{"Trip":[{"id":"100","display_name":"private-provider-sentinel"},{"id":"100"}]}""");
        var result = await fixture.Invoke(service => select ? service.Select(Trip, User, "100", default) : service.Preview(Trip, User, "100", default));
        Assert.AreEqual(502, result.Status, result.Raw);
        Assert.AreEqual("tripit_invalid_response", result.Body.GetProperty("error").Get("code"));
        Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
        Assert.IsEmpty(fixture.Handler.Pages);
        Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
    }

    [TestMethod]
    public async Task Selection_keeps_only_the_selected_trip_and_excludes_nonselected_objects()
    {
        const string trip = """{"Trip":[{"id":"200","display_name":"private-provider-sentinel"},{"id":"100","display_name":"Synthetic selected"}],"NoteObject":{"id":"110","trip_id":"200","display_name":"private-provider-sentinel"}}""";
        const string page = """{"NoteObject":[{"id":"111","trip_id":"100","display_name":"Synthetic selected note"},{"id":"112","trip_id":"200","display_name":"private-provider-sentinel"}]}""";
        using var fixture = new Fixture(_ => page, trip);
        var result = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
        Assert.AreEqual(201, result.Status, result.Raw);
        var draft = result.Body.GetProperty("draft");
        Assert.AreEqual("100", draft.GetProperty("source").Get("reference"));
        var items = draft.GetProperty("items").EnumerateArray().ToArray();
        Assert.HasCount(2, items);
        Assert.AreEqual("Synthetic selected", items[0].GetProperty("title").Get("value"));
        Assert.AreEqual("111", items[1].GetProperty("reference").Get("value"));
        CollectionAssert.Contains(draft.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()).ToArray(), "trip_mismatch:note");
        Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
        Assert.IsFalse(result.Body.GetProperty("committed").GetBoolean());
        Assert.AreEqual(1, fixture.Gateway.SaveAttempts);
        Assert.IsFalse(fixture.Gateway.Payload!.Contains(Sentinel, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Nonselected_objects_with_reused_ids_cannot_change_the_selected_object(bool reverse)
    {
        const string selected = """{"id":"111","trip_id":"100","display_name":"Synthetic selected note"}""";
        const string other = """{"id":"111","trip_id":"200","display_name":"private-provider-sentinel"}""";
        var trip = """{"Trip":{"id":"100"},"NoteObject":""" + (reverse ? selected : other) + "}";
        var page = """{"NoteObject":""" + (reverse ? other : selected) + "}";
        using var fixture = new Fixture(_ => page, trip);
        var result = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
        Assert.AreEqual(201, result.Status, result.Raw);
        var draft = result.Body.GetProperty("draft");
        var items = draft.GetProperty("items").EnumerateArray().ToArray();
        Assert.HasCount(2, items);
        Assert.AreEqual("Synthetic selected note", items[1].GetProperty("title").Get("value"));
        CollectionAssert.Contains(draft.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()).ToArray(), "trip_mismatch:note");
        Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
        Assert.IsFalse(fixture.Gateway.Payload!.Contains(Sentinel, StringComparison.Ordinal));
        var direct = TripItDrafts.Map("100", JsonSerializer.Deserialize<JsonElement>(
            """{"Trip":{"id":"100"},"NoteObject":[{"id":"112","trip_id":"200"},""" + selected + "]}"), DateTimeOffset.UnixEpoch);
        Assert.AreEqual("Synthetic selected note", direct.Items.Single(item => item.Kind == "Unknown").Title.Value);
        CollectionAssert.Contains(direct.Warnings.ToArray(), "trip_mismatch:note");
    }

    [TestMethod]
    [DataRow(101)]
    [DataRow(10000)]
    public async Task Excessive_page_metadata_rejects_after_the_first_page(int maximum)
    {
        using var fixture = new Fixture(_ => """{"max_page":""" + maximum + "}");
        var result = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
        Assert.AreEqual(502, result.Status);
        Assert.AreEqual("tripit_invalid_response", result.Body.GetProperty("error").Get("code"));
        StringAssert.Contains(result.Body.GetProperty("error").Get("message"), "too many object pages");
        CollectionAssert.AreEqual(new[] { 1 }, fixture.Handler.Pages);
        Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
    }

    [TestMethod]
    public async Task Exactly_one_hundred_pages_are_allowed_and_duplicate_objects_merge_incrementally()
    {
        using var fixture = new Fixture(page => page == 100 ? """{"AirObject":{"id":"101","Segment":{"id":"112"}},"max_page":100}""" :
            """{"AirObject":{"id":"101","Segment":{"id":"111"}},"max_page":100,"Warning":{"description":"private-provider-sentinel"}}""");
        var result = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
        Assert.AreEqual(201, result.Status, result.Raw);
        var draft = result.Body.GetProperty("draft");
        Assert.AreEqual(3, draft.GetProperty("items").GetArrayLength());
        Assert.AreEqual(2, draft.GetProperty("items").EnumerateArray().Count(item => item.Get("kind") == "Flight"));
        Assert.AreEqual(1, draft.GetProperty("warnings").EnumerateArray().Count(item => item.GetString() == "provider_warning"));
        Assert.AreEqual(100, fixture.Handler.Pages.Count);
        Assert.AreEqual(1, fixture.Gateway.SaveAttempts);
        Assert.IsFalse(result.Raw.Contains(Sentinel, StringComparison.Ordinal));
        var saved = TripItDrafts.Deserialize(fixture.Gateway.Payload!);
        Assert.AreEqual(2, saved.Items.Count(item => item.Kind == "Flight"));
    }

    [TestMethod]
    public async Task Repeated_parent_cancellation_conflicts_are_rejected_in_either_page_order()
    {
        foreach (var reverse in new[] { false, true })
        {
            using var fixture = new Fixture(page => """{"AirObject":{"id":"101","is_cancelled":""" +
                ((page == 1) != reverse ? "false" : "true") + """},"max_page":2}""");
            var result = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
            Assert.AreEqual(502, result.Status);
            Assert.AreEqual("tripit_invalid_response", result.Body.GetProperty("error").Get("code"));
            CollectionAssert.AreEqual(new[] { 1, 2 }, fixture.Handler.Pages);
            Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
        }
    }

    [TestMethod]
    public async Task Aggregate_page_bytes_stop_preview_and_selection_before_a_third_call()
    {
        foreach (var select in new[] { false, true })
        {
            var padding = new string('x', 1_100_000);
            using var fixture = new Fixture(_ => "{\"max_page\":3,\"padding\":\"" + padding + "\"}");
            var result = await fixture.Invoke(service => select ? service.Select(Trip, User, "100", default) : service.Preview(Trip, User, "100", default));
            Assert.AreEqual(502, result.Status);
            Assert.AreEqual("tripit_draft_too_large", result.Body.GetProperty("error").Get("code"));
            StringAssert.Contains(result.Body.GetProperty("error").Get("message"), "too large");
            CollectionAssert.AreEqual(new[] { 1, 2 }, fixture.Handler.Pages);
            Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
        }
    }

    [TestMethod]
    public async Task Aggregate_object_and_segment_items_are_bounded()
    {
        foreach (var segments in new[] { false, true })
        {
            using var fixture = new Fixture(page => Page(page, segments));
            var result = await fixture.Invoke(service => service.Preview(Trip, User, "100", default));
            Assert.AreEqual(502, result.Status);
            Assert.AreEqual("tripit_draft_too_large", result.Body.GetProperty("error").Get("code"));
            StringAssert.Contains(result.Body.GetProperty("error").Get("message"), "too many items");
            CollectionAssert.AreEqual(new[] { 1, 2 }, fixture.Handler.Pages);
        }
    }

    [TestMethod]
    public async Task Segment_aliases_contribute_to_the_item_limit_without_counting_duplicate_ids_twice()
    {
        var first = Enumerable.Range(1, 1250).Select(index => new { id = index.ToString() }).ToArray();
        var second = Enumerable.Range(1251, 1251).Select(index => new { id = index.ToString() }).ToArray();
        using var overflow = new Fixture(_ => JsonSerializer.Serialize(new { AirObject = new { id = "101", Segment = first, AirSegment = second }, max_page = 1 }));
        var result = await overflow.Invoke(service => service.Preview(Trip, User, "100", default));
        Assert.AreEqual(502, result.Status);
        Assert.AreEqual("tripit_draft_too_large", result.Body.GetProperty("error").Get("code"));
        using var duplicate = new Fixture(_ => JsonSerializer.Serialize(new { AirObject = new { id = "101", Segment = first, AirSegment = first }, max_page = 1 }));
        var allowed = await duplicate.Invoke(service => service.Preview(Trip, User, "100", default));
        Assert.AreEqual(200, allowed.Status, allowed.Raw);
    }

    [TestMethod]
    public async Task Exactly_the_item_limit_is_allowed_and_later_invalid_pagination_is_immediate()
    {
        var objects = Enumerable.Range(10000, 2500).Select(index => new { id = index.ToString() }).ToArray();
        using var boundary = new Fixture(_ => JsonSerializer.Serialize(new { CarObject = objects, max_page = 1 }));
        var allowed = await boundary.Invoke(service => service.Preview(Trip, User, "100", default));
        Assert.AreEqual(200, allowed.Status, allowed.Raw);
        Assert.AreEqual(2501, allowed.Body.GetProperty("items").GetArrayLength());

        using var pagination = new Fixture(page => page == 1 ? """{"max_page":2}""" : """{"max_page":101}""");
        var rejected = await pagination.Invoke(service => service.Preview(Trip, User, "100", default));
        Assert.AreEqual(502, rejected.Status);
        Assert.AreEqual("tripit_invalid_response", rejected.Body.GetProperty("error").Get("code"));
        CollectionAssert.AreEqual(new[] { 1, 2 }, pagination.Handler.Pages);
    }

    [TestMethod]
    public async Task Escaped_cosmos_envelope_is_bounded_before_saving_even_when_payload_fits()
    {
        var description = new string('&', 4096);
        var objects = Enumerable.Range(1, 75).Select(index => new { id = index.ToString(), description }).ToArray();
        var page = JsonSerializer.Serialize(new { CarObject = objects, max_page = 1 });
        using var fixture = new Fixture(_ => page);
        var preview = await fixture.Invoke(service => service.Preview(Trip, User, "100", default));
        Assert.AreEqual(200, preview.Status, preview.Raw);
        var draft = preview.Body;
        var payload = TripItDrafts.Serialize(JsonSerializer.Deserialize<TripItDraft>(draft.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(payload) < 2_000_000);
        var data = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["id"] = TokenService.Hash(Trip + "\0" + User + "\0" + "100"), ["trip_id"] = Trip, ["owner_id"] = User, ["provider_trip_id"] = "100",
            ["payload"] = payload, ["created_at"] = "2026-12-21T00:00:00.0000000+00:00", ["updated_at"] = "2026-12-21T00:00:00.0000000+00:00", ["generation"] = 0
        });
        var envelope = new Dictionary<string, string>
        {
            ["id"] = "tripit-draft-" + new string('a', 64), ["partitionKey"] = "travel", ["type"] = "tripit-draft",
            ["data"] = data.GetRawText(), ["tripId"] = Trip
        };
        Assert.IsTrue(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope)) > 2_000_000);

        var selection = await fixture.Invoke(service => service.Select(Trip, User, "100", default));
        Assert.AreEqual(502, selection.Status, selection.Raw);
        Assert.AreEqual("tripit_draft_too_large", selection.Body.GetProperty("error").Get("code"));
        StringAssert.Contains(selection.Body.GetProperty("error").Get("message"), "too large");
        Assert.AreEqual(0, fixture.Gateway.SaveAttempts);
    }

    private static string Page(int page, bool segments)
    {
        if (segments)
            return JsonSerializer.Serialize(new { AirObject = new { id = page.ToString(), Segment = Enumerable.Range(1, page == 1 ? 1250 : 1251)
                .Select(index => new { id = (page * 10000 + index).ToString() }) }, max_page = 3 });
        return JsonSerializer.Serialize(new { CarObject = Enumerable.Range(1, page == 1 ? 1250 : 1251)
            .Select(index => new { id = (page * 10000 + index).ToString() }), max_page = 3 });
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        private readonly HttpClient http;
        public Gateway Gateway { get; } = new();
        public Handler Handler { get; }

        public Fixture(Func<int, string> pages, string trip = Root)
        {
            Handler = new(pages, trip);
            http = new(Handler) { Timeout = TimeSpan.FromSeconds(15) };
        }

        public async Task<(int Status, JsonElement Body, string Raw)> Invoke(Func<TripItService, Task<IResult>> operation)
        {
            var options = Options.Create(new TravelOptions { TripIt = new() { Enabled = true, ConsumerKey = "consumer",
                ConsumerSecret = "consumer-secret", TokenProtectionKey = Key } });
            var service = new TripItService(Gateway, new(http, options, TimeProvider.System), options, TimeProvider.System);
            var context = new DefaultHttpContext { RequestServices = services };
            await using var stream = new MemoryStream();
            context.Response.Body = stream;
            await (await operation(service)).ExecuteAsync(context);
            var raw = Encoding.UTF8.GetString(stream.ToArray());
            return (context.Response.StatusCode, JsonSerializer.Deserialize<JsonElement>(raw), raw);
        }

        public void Dispose() { http.Dispose(); services.Dispose(); }
    }

    private sealed class Handler(Func<int, string> pages, string trip) : HttpMessageHandler
    {
        public List<int> Pages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/v1/get/trip/", StringComparison.Ordinal)) return Task.FromResult(Text(trip));
            if (path.StartsWith("/v1/get/note/", StringComparison.Ordinal)) return Task.FromResult(Text(pages(0)));
            var page = int.Parse(path.Split("/page_num/", StringSplitOptions.None)[1].Split('/')[0]);
            Pages.Add(page);
            return Task.FromResult(Text(pages(page)));
        }

        private static HttpResponseMessage Text(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    }

    private sealed class Gateway : IWorkerGateway
    {
        public int SaveAttempts { get; private set; }
        public string? Payload { get; private set; }

        public Task<QueryResult> Query(string sql, object?[] args, CancellationToken token)
        {
            if (sql.Contains("trip_members", StringComparison.Ordinal) && sql.StartsWith("SELECT", StringComparison.Ordinal))
                return Task.FromResult(new QueryResult([JsonSerializer.SerializeToElement(new { role = "owner" })]));
            if (sql.Contains("tripit_generation", StringComparison.Ordinal) && sql.StartsWith("SELECT", StringComparison.Ordinal))
                return Task.FromResult(new QueryResult([JsonSerializer.SerializeToElement(new { generation = 0 })]));
            if (sql.Contains("FROM tripit_state", StringComparison.Ordinal) && !sql.Contains("INSERT INTO tripit_drafts", StringComparison.Ordinal))
            {
                var id = (string)args[0]!;
                return Task.FromResult(new QueryResult([JsonSerializer.SerializeToElement(new
                {
                    kind = "access", generation = 0, token = Encrypt("synthetic-token", id + ":token"),
                    secret = Encrypt("synthetic-secret", id + ":secret")
                })]));
            }
            if (sql.Contains("INSERT INTO tripit_drafts", StringComparison.Ordinal))
            {
                SaveAttempts++;
                Payload = (string)args[4]!;
                return Task.FromResult(new QueryResult([JsonSerializer.SerializeToElement(new { id = args[0] })]));
            }
            return Task.FromResult(new QueryResult([]));
        }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;

        private static string Encrypt(string value, string binding) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.TripItProtection")!
            .GetMethod("Encrypt", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [Key, value, binding])!;
    }
}
