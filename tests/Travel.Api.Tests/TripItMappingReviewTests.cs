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
public sealed class TripItMappingReviewTests
{
    [TestMethod]
    public void Complementary_airline_and_location_fields_merge_without_cross_field_conflicts()
    {
        var first = RootWith("""{"id":"111","marketing_airline_code":"UA","start_airport_code":"SFO","end_airport_code":"SEA"}""");
        var second = RootWith("""{"id":"111","marketing_airline":"United Airlines","start_city_name":"San Francisco","end_city_name":"Seattle"}""");
        var draft = Map(TripItDrafts.Merge(first, [second]));
        var flight = draft.Items.Single(item => item.Kind == "Flight");
        Assert.AreEqual("Synthetic flight (UA)", flight.Title.Value);
        Assert.AreEqual("SFO -> SEA", flight.Location.Value);
    }

    private const string Trip = "11111111-1111-1111-1111-111111111111";
    private const string User = "22222222-2222-2222-2222-222222222222";
    private const string Key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string Root = """{"Trip":{"id":"100","display_name":"Synthetic trip"}}""";

    [TestMethod]
    public void Equivalent_clocks_merge_and_keep_the_same_local_time_and_segment_identity()
    {
        foreach (var clocks in new[] { ("10:00", "10:00:00"), ("10:00:00", "10:00") })
        {
            var left = $$"""{"id":"111","StartDateTime":{"date":"2027-04-02","time":"{{clocks.Item1}}"},"start_airport_code":"A"}""";
            var right = $$"""{"id":"111","StartDateTime":{"date":"2027-04-02","time":"{{clocks.Item2}}"},"end_airport_code":"B"}""";
            var draft = Map(TripItDrafts.Merge(RootWith(left), [RootWith(right)]));
            var item = Flight(draft);
            Assert.AreEqual("2027-04-02T10:00", item.Time!.LocalStart);
            Assert.AreEqual("A -> B", item.Location.Value);
            Assert.AreEqual(1, draft.Items.Count(value => value.Kind == "Flight"));
            Assert.AreEqual(TripItDrafts.Key("101:segment:111"), item.Key);
        }

        var shortClock = Map(RootWith("""{"StartDateTime":{"date":"2027-04-02","time":"10:00"},"start_airport_code":"A"}"""));
        var longClock = Map(RootWith("""{"StartDateTime":{"date":"2027-04-02","time":"10:00:00"},"start_airport_code":"A"}"""));
        Assert.AreEqual(Flight(shortClock).Key, Flight(longClock).Key);
        Assert.AreEqual("2027-04-02T10:00", Flight(shortClock).Time!.LocalStart);
        Assert.AreEqual("2027-04-02T10:00:00", Flight(longClock).Time!.LocalStart);
        var duplicate = Map(RootWith("""[{"StartDateTime":{"date":"2027-04-02","time":"10:00"},"start_airport_code":"A"},{"StartDateTime":{"date":"2027-04-02","time":"10:00:00"},"start_airport_code":"A"}]"""));
        Assert.AreEqual(1, duplicate.Items.Count(item => item.Kind == "Flight"));
        Assert.IsTrue(duplicate.Warnings.Contains("duplicate_object_reference"));
        var seconds = Flight(Map(RootWith("""{"id":"111","StartDateTime":{"date":"2027-04-02","time":"10:00:30"}}""")));
        Assert.AreEqual("2027-04-02T10:00:30", seconds.Time!.LocalStart);
    }

    [TestMethod]
    public void Repeated_segment_ids_merge_complementary_fields_across_arrays_and_parent_pages()
    {
        var left = """{"id":"111","start_airport_code":"A","marketing_airline_code":"UA","StartDateTime":{"date":"2027-04-02","time":"10:00"},"is_cancelled":false}""";
        var right = """{"id":"111","end_airport_code":"B","marketing_flight_number":"24","StartDateTime":{"timezone":"UTC","utc_offset":"Z"},"EndDateTime":{"date":"2027-04-03","time":"12:00"}}""";
        foreach (var values in new[] { (left, right), (right, left) })
        {
            var merged = TripItDrafts.Merge(RootWith(values.Item1), [RootWith(values.Item2)]);
            var single = RootWith("[" + values.Item1 + "," + values.Item2 + "]");
            var repeatedParents = Json("""{"Trip":{"id":"100"},"AirObject":[{"id":"101","display_name":"Synthetic flight","Segment":""" + values.Item1 +
                """},{"id":"101","Segment":""" + values.Item2 + "}]}");
            foreach (var draft in new[] { Map(merged), Map(single), Map(repeatedParents) })
            {
                var item = Flight(draft);
                Assert.AreEqual("A -> B", item.Location.Value);
                Assert.AreEqual("Synthetic flight (UA 24)", item.Title.Value);
                Assert.AreEqual("2027-04-02T10:00:00Z", item.Time!.StartsAtUtc);
                Assert.AreEqual("2027-04-03T12:00", item.Time.LocalEnd);
                Assert.IsFalse(item.Cancelled);
                Assert.AreEqual(1, draft.Items.Count(value => value.Kind == "Flight"));
                Assert.IsFalse(draft.Warnings.Contains("duplicate_object_reference"));
            }
        }
    }

    [TestMethod]
    public void Repeated_segment_ids_reject_conflicts_and_keep_distinct_ids()
    {
        (string Left, string Right)[] cases =
        [
            ("""{"id":"111","start_airport_code":"A"}""", """{"id":"111","start_airport_code":"B"}"""),
            ("""{"id":"111","end_airport_code":"A"}""", """{"id":"111","end_airport_code":"B"}"""),
            ("""{"id":"111","marketing_flight_number":"24"}""", """{"id":"111","marketing_flight_number":"25"}"""),
            ("""{"id":"111","is_cancelled":true}""", """{"id":"111","is_canceled":false}"""),
            ("""{"id":"111","Status":{"flight_status":"400"}}""", """{"id":"111","is_cancelled":false}"""),
            ("""{"id":"111","StartDateTime":{"date":"2027-04-02","time":"10:00"}}""", """{"id":"111","StartDateTime":{"time":"11:00"}}"""),
            ("""{"id":"111","EndDateTime":{"timezone":"UTC"}}""", """{"id":"111","EndDateTime":{"timezone":"Europe/London"}}"""),
            ("""{"id":"111","StartDateTime":{"utc_offset":"+01:00"}}""", """{"id":"111","StartDateTime":{"utc_offset":"+02:00"}}"""),
            ("""{"id":"111","StartDateTime":{"date":"2027-04-02"}}""", """{"id":"111","StartDate":{"date":"2027-04-03"}}""")
        ];
        foreach (var (left, right) in cases)
        {
            foreach (var pair in new[] { (left, right), (right, left) })
            {
                Reject(() => Map(RootWith("[" + pair.Item1 + "," + pair.Item2 + "]")));
                Reject(() => Map(TripItDrafts.Merge(RootWith(pair.Item1), [RootWith(pair.Item2)])));
            }
        }
        var distinct = Map(RootWith("""[{"id":"111","start_airport_code":"A"},{"id":"112","start_airport_code":"B"}]"""));
        Assert.AreEqual(2, distinct.Items.Count(item => item.Kind == "Flight"));
    }

    [TestMethod]
    public void Repeated_segment_ids_merge_across_segment_field_aliases()
    {
        var left = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","Segment":{"id":"111","start_airport_code":"A"}}}""");
        var right = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","AirSegment":{"id":"111","end_airport_code":"B"}}}""");
        var direct = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","Segment":{"id":"111","start_airport_code":"A"},"AirSegment":{"id":"111","end_airport_code":"B"}}}""");
        foreach (var root in new[] { direct, TripItDrafts.Merge(left, [right]), TripItDrafts.Merge(right, [left]) })
        {
            var draft = Map(root);
            Assert.AreEqual("A -> B", Flight(draft).Location.Value);
            Assert.AreEqual(1, draft.Items.Count(item => item.Kind == "Flight"));
        }
    }

    [TestMethod]
    public void Segment_date_aliases_reject_contradictions_but_merge_complementary_parts()
    {
        (string Left, string Right)[] cases =
        [
            ("""{"StartDateTime":{"date":"2027-04-02"}}""", """{"StartDate":{"date":"2027-04-03"}}"""),
            ("""{"StartDateTime":{"time":"10:00"}}""", """{"DateTime":{"time":"11:00"}}"""),
            ("""{"EndDateTime":{"date":"2027-04-02"}}""", """{"EndDate":{"date":"2027-04-03"}}"""),
            ("""{"StartDateTime":{"timezone":"UTC"}}""", """{"StartDate":{"timezone":"Europe/London"}}"""),
            ("""{"date":"2027-04-02"}""", """{"start_date":"2027-04-03"}"""),
            ("""{"StartDateTime":{"date":"2027-04-02"}}""", """{"date":"2027-04-03"}""")
        ];
        foreach (var (left, right) in cases)
        {
            Reject(() => Map(RootWith(Fields(left, right))));
            Reject(() => Map(RootWith(Fields(right, left))));
        }

        var segment = """{"id":"111","StartDateTime":{"date":"2027-04-02"},"StartDate":{"time":"10:00","timezone":"UTC"},"DateTime":{"time":"10:00:00"},"EndDateTime":{"date":"2027-04-03"},"EndDate":{"time":"11:00"}}""";
        var time = Flight(Map(RootWith(segment))).Time!;
        Assert.AreEqual("2027-04-02T10:00:00Z", time.StartsAtUtc);
        Assert.AreEqual("2027-04-03T11:00", time.LocalEnd);
    }

    [TestMethod]
    public void Invalid_clocks_are_sanitized_errors_for_objects_and_segments()
    {
        foreach (var clock in new[] { "\"09:99\"", "\"24:00\"", "\"10:60\"", "\"10:00:99\"", "\"private-clock-sentinel\"", "true", "{}", "[]" })
        {
            var parent = Json("""{"Trip":{"id":"100"},"LodgingObject":{"id":"101","StartDateTime":{"date":"2027-04-02","time":""" + clock + "}}}");
            var segment = RootWith("""{"id":"111","StartDateTime":{"date":"2027-04-02","time":""" + clock + "}}");
            var alias = RootWith("""{"id":"111","StartDateTime":{"date":"2027-04-02"},"StartDate":{"time":""" + clock + "}}");
            foreach (var root in new[] { parent, segment, alias })
            {
                var exception = Reject(() => Map(root));
                Assert.IsFalse(exception.Message.Contains("private-clock-sentinel", StringComparison.Ordinal));
                Assert.IsFalse(exception.Message.Contains("09:99", StringComparison.Ordinal));
            }
            Reject(() => TripItDrafts.Merge(RootWith("""{"id":"111","StartDateTime":{"time":""" + clock + "}}"), [RootWith("""{"id":"111"}""")]));
        }
    }

    [TestMethod]
    public async Task Object_pagination_retains_the_maximum_when_later_pages_omit_it()
    {
        using var fixture = new Fixture(page => page switch
        {
            1 => """{"max_page":3,"AirObject":{"id":"101","Segment":{"id":"111","start_airport_code":"A"}}}""",
            2 => """{"AirObject":{"id":"101","Segment":{"id":"111","end_airport_code":"B"}}}""",
            3 => """{"max_page":"3","CarObject":{"id":"102"}}""",
            _ => throw new InvalidOperationException()
        });
        var result = await fixture.Invoke();
        Assert.AreEqual(201, result.Status, result.Raw);
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, fixture.Handler.Pages);
        var draft = TripItDrafts.Deserialize(fixture.Gateway.Payload!);
        Assert.AreEqual("A -> B", Flight(draft).Location.Value);
        Assert.AreEqual(3, draft.Items.Count);
    }

    [TestMethod]
    public async Task Object_pagination_rejects_contradictions_even_after_an_absent_maximum()
    {
        foreach (var maximum in new[] { "1", "3", "null", "\"private-page-sentinel\"" })
        {
            using var fixture = new Fixture(page => page switch
            {
                1 => """{"max_page":2}""",
                2 => """{"max_page":""" + maximum + "}",
                _ => throw new InvalidOperationException()
            });
            var result = await fixture.Invoke();
            Assert.AreEqual(502, result.Status);
            Assert.AreEqual("tripit_invalid_response", result.Body.GetProperty("error").GetProperty("code").GetString());
            Assert.IsFalse(result.Raw.Contains("private-page-sentinel", StringComparison.Ordinal));
            CollectionAssert.AreEqual(new[] { 1, 2 }, fixture.Handler.Pages);
            Assert.AreEqual(0, fixture.Gateway.Saves);
        }
        using var gap = new Fixture(page => page switch
        {
            1 => """{"max_page":3}""",
            2 => "{}",
            3 => """{"max_page":2}""",
            _ => throw new InvalidOperationException()
        });
        var contradiction = await gap.Invoke();
        Assert.AreEqual(502, contradiction.Status);
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, gap.Handler.Pages);
        Assert.AreEqual(0, gap.Gateway.Saves);
    }

    private static TripItItem Flight(TripItDraft draft) => draft.Items.Single(item => item.Kind == "Flight");
    private static TripItDraft Map(JsonElement root) => TripItDrafts.Map("100", root, DateTimeOffset.UnixEpoch);
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static JsonElement RootWith(string segment) => Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","display_name":"Synthetic flight","Segment":""" + segment + "}}");

    private static string Fields(string left, string right)
    {
        var fields = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement("111") };
        foreach (var value in new[] { left, right })
            foreach (var pair in Json(value).EnumerateObject()) fields[pair.Name] = pair.Value;
        return JsonSerializer.Serialize(fields);
    }

    private static TripItException Reject(Action action)
    {
        var exception = Assert.ThrowsExactly<TripItException>(action);
        Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
        Assert.AreEqual("tripit_invalid_response", exception.Code);
        return exception;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        private readonly HttpClient http;
        public Gateway Gateway { get; } = new();
        public Handler Handler { get; }

        public Fixture(Func<int, string> pages)
        {
            Handler = new(pages);
            http = new(Handler);
        }

        public async Task<(int Status, JsonElement Body, string Raw)> Invoke()
        {
            var options = Options.Create(new TravelOptions { TripIt = new() { Enabled = true, ConsumerKey = "consumer",
                ConsumerSecret = "consumer-secret", TokenProtectionKey = Key } });
            var service = new TripItService(Gateway, new(http, options, TimeProvider.System), options, TimeProvider.System);
            var context = new DefaultHttpContext { RequestServices = services };
            await using var stream = new MemoryStream();
            context.Response.Body = stream;
            await (await service.Select(Trip, User, "100", default)).ExecuteAsync(context);
            var raw = Encoding.UTF8.GetString(stream.ToArray());
            return (context.Response.StatusCode, JsonSerializer.Deserialize<JsonElement>(raw), raw);
        }

        public void Dispose() { http.Dispose(); services.Dispose(); }
    }

    private sealed class Handler(Func<int, string> pages) : HttpMessageHandler
    {
        public List<int> Pages { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/v1/get/trip/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Root) });
            var page = int.Parse(path.Split("/page_num/", StringSplitOptions.None)[1].Split('/')[0]);
            Pages.Add(page);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pages(page)) });
        }
    }

    private sealed class Gateway : IWorkerGateway
    {
        public int Saves { get; private set; }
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
                Saves++;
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
