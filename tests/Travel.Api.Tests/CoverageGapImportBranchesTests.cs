using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapImportBranchesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void Extract_PendingAliasesAndUnsupportedValues_DoNotInventFields()
    {
        var flight = Assert.ContainsSingle(PdfCandidates.Extract([new(1,
        [
            "Type: flight", "From: SIN", "To: JFK", "Flight: XY12",
            "Starts at UTC: 2027-04-02T09:30:00+08:00", "Arrival: 2027-04-02T18:00:00-05:00",
            "Ends at UTC: 2027-04-02T23:00:00Z", "Time zone: Asia/Singapore"
        ])]));
        Assert.AreEqual("flight", flight.Type);
        Assert.AreEqual("SIN", Value(flight, "origin"));
        Assert.AreEqual("JFK", Value(flight, "destination"));
        Assert.AreEqual("XY12", Value(flight, "flightNumber"));
        Assert.AreEqual("2027-04-02T01:30:00Z", Value(flight, "startsAtUtc"));
        Assert.AreEqual("2027-04-02T23:00:00Z", Value(flight, "endsAtUtc"));
        Assert.AreEqual("Asia/Singapore", Value(flight, "timeZone"));

        foreach (var word in new[] { "flight", "lodging", "hotel", "ground", "ground transport" })
        {
            var continued = PdfCandidates.Extract([new(1, ["Category", word, "Origin: SIN"])]);
            Assert.IsNotEmpty(continued, word);
            Assert.AreEqual(word is "flight" ? "flight" : word is "ground" or "ground transport" ? "ground" : "lodging", continued[0].Type, word);
        }

        var renamed = PdfCandidates.Extract([new(1, ["Category: flight", "Origin", "Flight", "Destination: JFK", "Check in date: 2027-04-02", "Checkout: 2027-04-04"])]);
        Assert.IsNotEmpty(renamed);
        Assert.IsNull(Value(renamed[0], "origin"));

        var ignored = PdfCandidates.Extract([new(1, ["Category", "Flight number: XY12", "Synthetic note"])]);
        Assert.IsEmpty(ignored);
        Assert.IsEmpty(PdfCandidates.Extract([new(1, ["Category:", "flight" + new string(' ', 180)])]));

        var lodging = Assert.ContainsSingle(PdfCandidates.Extract([new(1,
        [
            "Category: lodging", "Hotel: Synthetic-Hotel.Inn's", "CheckInDate: 2027-04-02", "CheckOutDate: 2027-04-04"
        ])]));
        Assert.AreEqual("Synthetic-Hotel.Inn's", Value(lodging, "property"));
        Assert.AreEqual("2027-04-02", Value(lodging, "checkInDate"));
        Assert.AreEqual("2027-04-04", Value(lodging, "checkOutDate"));

        var rejected = Assert.ContainsSingle(PdfCandidates.Extract([new(1,
        [
            "Category: lodging", "Property: bad!", "Check-in: 2027-04-02", "Check-out: 2027-04-04"
        ])]));
        Assert.IsNull(Value(rejected, "property"));

        var oversized = Assert.ContainsSingle(PdfCandidates.Extract([new(1,
        [
            "Category: flight", "Origin: " + new string('A', 181), "Destination: JFK", "Flight number: XY1",
            "Departure: 2027-04-02T01:30:00Z"
        ])]));
        Assert.IsNull(Value(oversized, "origin"));
        Assert.AreEqual("pdf_too_complex", Assert.ThrowsExactly<PdfImportException>(() => PdfCandidates.Extract([new(0, ["Category: flight"])])).Code);
        Assert.AreEqual("pdf_too_complex", Assert.ThrowsExactly<PdfImportException>(() => PdfCandidates.Extract([new(1, [new string('A', 513)])])).Code);
    }

    [TestMethod]
    public void Policy_AllowsOwnerPdf_AndDeniesOtherCallers()
    {
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("APPLICATION/PDF"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf; charset=binary"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType(null));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType(""));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("not a type"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("text/plain"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("; charset=utf-8"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("*/*"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("application/"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf "));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("application/pdf,"));
        Assert.IsTrue(PdfImportPolicy.AllowsMode(null));
        Assert.IsTrue(PdfImportPolicy.AllowsMode("local"));
        Assert.IsTrue(PdfImportPolicy.AllowsMode("azure"));
        Assert.IsFalse(PdfImportPolicy.AllowsMode(""));
        Assert.IsFalse(PdfImportPolicy.AllowsMode("LOCAL"));
        Assert.IsFalse(PdfImportPolicy.AllowsMode("cloud"));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider(null, approved: false, owner: false));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("local", approved: false, owner: false));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("azure", approved: true, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: true, owner: false));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: false, owner: true));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: false, owner: false));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("other", approved: true, owner: true));
        Assert.IsTrue(PdfImportPolicy.CanRead("owner"));
        Assert.IsFalse(PdfImportPolicy.CanRead(null));
        Assert.IsFalse(PdfImportPolicy.CanRead(""));
        Assert.IsFalse(PdfImportPolicy.CanRead("editor"));
        Assert.IsFalse(PdfImportPolicy.CanRead("viewer"));
        Assert.IsTrue(PdfImportPolicy.CanDelete("owner"));
        Assert.IsFalse(PdfImportPolicy.CanDelete(null));
        Assert.IsFalse(PdfImportPolicy.CanDelete("editor"));
        Assert.IsFalse(PdfImportPolicy.CanDelete("viewer"));
        Assert.IsTrue(PdfImportPolicy.HasPdfHeader("%PDF-1.7"u8));
        Assert.IsFalse(PdfImportPolicy.HasPdfHeader("%PDF"u8));
        Assert.IsFalse(PdfImportPolicy.HasPdfHeader(ReadOnlySpan<byte>.Empty));
    }

    [TestMethod]
    public async Task Azure_ReadOperation_RejectsMalformedPagesStatusesAndOversizedText()
    {
        var bytes = "%PDF-1.7"u8.ToArray();
        await AssertUnavailable("missing-result", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"analyzeResult":{}}""") });
        await AssertUnavailable("status-number", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":7}""") });
        await AssertUnavailable("no-analysis", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded"}""") });
        await AssertUnavailable("no-pages", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded","analyzeResult":{}}""") });
        await AssertUnavailable("pages-object", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded","analyzeResult":{"pages":{}}}""") });
        await AssertUnavailable("queued", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"queued"}""") });
        await AssertUnavailable("poll-redirect", static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new("https://pdf.test/elsewhere") } });
        await AssertUnavailable("missing-content", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("""[{"pageNumber":1,"lines":[{}]}]""")));
        await AssertUnavailable("content-number", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("""[{"pageNumber":1,"lines":[{"content":7}]}]""")));
        await AssertUnavailable("content-null", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("""[{"pageNumber":1,"lines":[{"content":null}]}]""")));
        await AssertUnavailable("content-empty", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("""[{"pageNumber":1,"lines":[{"content":""}]}]""")));
        await AssertUnavailable("content-long", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("[" + Page(1, new string('A', 513)) + "]")), "invalid text");
        await AssertUnavailable("too-many-lines", static (request, _) => request.Method == HttpMethod.Post ? Accepted() : Ok(Succeeded("[" + Page(1, Enumerable.Repeat("Synthetic", 401).ToArray()) + "]")), "invalid text");
        var tooManyPages = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await Provider(static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : Ok(Succeeded("[" + string.Join(',', Enumerable.Range(1, 26).Select(number => Page(number, "Synthetic"))) + "]"))).Read(bytes, default));
        Assert.AreEqual("pdf_provider_unavailable", tooManyPages.Code);

        var started = Provider(static (request, call) =>
        {
            if (request.Method == HttpMethod.Post) return Accepted();
            return call == 2
                ? Ok("""{"status":"notStarted"}""")
                : Ok(Succeeded("[" + Page(1, "Category: flight") + "]"));
        });
        var pages = await started.Read(bytes, default);
        Assert.AreEqual("Category: flight", Assert.ContainsSingle(pages).Lines[0]);

        var oversized = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await Provider(static (request, _) =>
        {
            if (request.Method == HttpMethod.Post) return Accepted();
            var content = new StreamContent(new HiddenLengthStream(new byte[2_097_153]));
            content.Headers.ContentType = new("application/json");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }).Read(bytes, default));
        Assert.AreEqual("pdf_provider_unavailable", oversized.Code);
        Assert.AreEqual(503, oversized.Status);
    }

    [TestMethod]
    public async Task Azure_ReadOperation_TimesOutWhenStatusKeepsRunning()
    {
        var provider = Provider(static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : Ok("""{"status":"running"}"""), TimeSpan.FromSeconds(30));
        var error = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read("%PDF-1.7"u8.ToArray(), default));
        Assert.AreEqual("pdf_provider_unavailable", error.Code);
        Assert.AreEqual(503, error.Status);
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DraftStore_GetDeleteAndSweep_StayInsideTripAndExpiry()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        Assert.IsNull(store.Get("SG-TEST-trip", "missing"));
        Assert.IsNull(store.Delete("SG-TEST-trip", "missing"));
        var expired = store.Create("SG-TEST-trip", [], ["synthetic"], clock.GetUtcNow());
        Assert.IsNotNull(expired);
        clock.Advance(TimeSpan.FromMinutes(10));
        var fresh = store.Create("SG-TEST-trip", [], [], clock.GetUtcNow());
        Assert.IsNotNull(fresh);
        Assert.IsNull(store.Get("other-trip", fresh.Id));
        Assert.IsNull(store.Delete("other-trip", fresh.Id));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.AreEqual(1, store.Sweep());
        Assert.IsNull(store.Get("SG-TEST-trip", expired.Id));
        Assert.IsNull(store.Delete("SG-TEST-trip", expired.Id));
        Assert.AreEqual(fresh.Id, store.Get("SG-TEST-trip", fresh.Id)?.Id);
        var receipt = store.Delete("SG-TEST-trip", fresh.Id);
        Assert.IsNotNull(receipt);
        Assert.AreEqual("deleted", receipt.State);
        Assert.AreEqual(fresh.Id, receipt.DraftId);
        Assert.IsNull(store.Get("SG-TEST-trip", fresh.Id));
        Assert.AreEqual(0, store.Sweep());

        var expiring = store.Create("SG-TEST-trip", [], ["synthetic"], clock.GetUtcNow());
        Assert.IsNotNull(expiring);
        clock.Advance(TimeSpan.FromMinutes(16));
        var sweepClock = new SweepClock();
        var swept = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sweeper = new PdfDraftSweeper(new SignalingSweep(store, swept), sweepClock);
        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            await sweepClock.Created.WaitAsync(TimeSpan.FromSeconds(5));
            sweepClock.Tick();
            Assert.AreEqual(1, await swept.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, store.Sweep());
        }
        finally
        {
            await sweeper.StopAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task UploadAndPreview_CoverPolicyFixtureConflictAndEmptySourceBranches()
    {
        var bare = WebApplication.CreateBuilder();
        bare.WebHost.UseTestServer();
        await using var bareApp = bare.Build();
        Assert.IsNotNull(((IEndpointRouteBuilder)bareApp).MapTripImport());

        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.Member(owner, "viewer");
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY12", "Departure: 2027-04-02T09:30+08:00"]]);
        var draftId = new string('a', 32);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.SendPdf("POST", "/api/v1/trips/not-a-guid/imports/pdf", owner, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/not-a-guid/imports/pdf/{draftId}", owner, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/trips/not-a-guid/imports/pdf/{draftId}", owner, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/imports/pdf/{draftId}", viewer, null)).StatusCode);

        var chunkedContent = new ChunkedPdf(PdfImportPolicy.MaxBytes + 1);
        chunkedContent.Headers.ContentType = new("application/pdf");
        var chunked = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, chunkedContent);
        var chunkedBody = await chunked.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, chunked.StatusCode, chunkedBody);
        Assert.Contains("pdf_too_large", chunkedBody);

        for (var index = 0; index < PdfDraftStore.Capacity; index++)
            Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var capacity = await host.SendPdf("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, pdf);
        var capacityBody = await capacity.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, capacity.StatusCode, capacityBody);
        Assert.Contains("pdf_capacity", capacityBody);

        using (var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        })
        {
            ActivitySource.AddActivityListener(listener);
            var matched = await host.SendJson("POST", $"/api/v1/trips/{owner.Trip}/import", owner, """{"fixture":"SG-TEST","fixtureId":"SG-TEST"}""");
            Assert.AreEqual(HttpStatusCode.Created, matched.StatusCode, await matched.Content.ReadAsStringAsync());
        }
        await AssertCode(host, "POST", $"/api/v1/trips/{owner.Trip}/import", owner, """{"fixture":"SG-TEST","fixtureId":"OTHER"}""", HttpStatusCode.BadRequest, "invalid_fixture");
        await AssertCode(host, "POST", $"/api/v1/trips/{owner.Trip}/import", owner, """{"fixture":""}""", HttpStatusCode.BadRequest, "invalid_fixture");
        await AssertCode(host, "POST", $"/api/v1/trips/{owner.Trip}/import", owner, """{}""", HttpStatusCode.BadRequest, "invalid_fixture");
        await AssertCode(host, "POST", $"/api/v1/trips/{owner.Trip}/sources", owner, """{"checkedAt":"2026-12-21T00:00:00Z"}""", HttpStatusCode.NotFound, "not_found");
        await AssertCode(host, "PATCH", "/api/v1/trips/not-a-guid/sources/hotel", owner, """{"checkedAt":"2026-12-21T00:00:00Z"}""", HttpStatusCode.NotFound, "not_found");
        await AssertCode(host, "DELETE", "/api/v1/trips/not-a-guid/sources/hotel", owner, null, HttpStatusCode.NotFound, "not_found");
        var metadata = await host.SendJson("GET", $"/api/v1/trips/{owner.Trip}/documents/sg-test-itinerary/metadata", owner, null);
        Assert.AreEqual(HttpStatusCode.OK, metadata.StatusCode, await metadata.Content.ReadAsStringAsync());
        await AssertCode(host, "GET", $"/api/v1/trips/{owner.Trip}/documents/missing/metadata", owner, null, HttpStatusCode.NotFound, "not_found");

        var preview = $"/api/v1/trips/{owner.Trip}/imports/preview";
        await AssertCode(host, "POST", preview, owner, """{"fixture":"SG-TEST","scenario":"conflict"}""", HttpStatusCode.Created, "conflict");
        await AssertCode(host, "POST", preview, owner, """{"fixtureId":"SG-TEST","scenario":"rollback"}""", HttpStatusCode.Created, "SG-TEST");
        await AssertCode(host, "POST", preview, owner, """{"source":"synthetic","fixture":"SG-TEST","fixtureId":"SG-TEST","scenario":"failure"}""", HttpStatusCode.Created, "SG-TEST");
        await AssertCode(host, "POST", preview, owner, """{"source":"synthetic","fixture":"SG-TEST","fixtureId":"OTHER"}""", HttpStatusCode.BadRequest, "invalid_fixture");
        await AssertCode(host, "POST", preview, owner, """{"source":"synthetic","fixture":"SG-TEST","content":"BEGIN:VCALENDAR"}""", HttpStatusCode.BadRequest, "invalid_fixture");
        await AssertCode(host, "POST", preview, owner, """{"fixture":"SG-TEST","extra":"synthetic"}""", HttpStatusCode.BadRequest, "invalid_import");
        await AssertCode(host, "POST", preview, owner, "null", HttpStatusCode.BadRequest, "invalid_import");
        await AssertCode(host, "POST", preview, owner, """{}""", HttpStatusCode.BadRequest, "invalid_source");
        await AssertCode(host, "POST", preview, owner, """{"source":""}""", HttpStatusCode.BadRequest, "invalid_source");
        await AssertCode(host, "POST", preview, owner, """{"source":"icalendar","content":"   "}""", HttpStatusCode.BadRequest, "invalid_calendar");
        await AssertCode(host, "POST", preview, owner, """{"source":"tripit-icalendar","content":"   ","fixture":"SG-TEST"}""", HttpStatusCode.BadRequest, "invalid_calendar");

        var duplicate = await host.SendJson("POST", preview, owner, JsonSerializer.Serialize(new { source = "tripit-icalendar", content = DuplicateCalendar }));
        var duplicateBody = await duplicate.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Created, duplicate.StatusCode, duplicateBody);
        using (var duplicateJson = JsonDocument.Parse(duplicateBody))
        {
            Assert.IsTrue(duplicateJson.RootElement.TryGetProperty("conflicts", out var conflicts) && conflicts.ValueKind == JsonValueKind.Array, duplicateBody);
            Assert.IsGreaterThan(0, conflicts.GetArrayLength());
            var duplicateKeys = duplicateJson.RootElement.TryGetProperty("duplicateKeys", out var keys)
                ? keys
                : duplicateJson.RootElement.GetProperty("duplicates");
            Assert.IsGreaterThan(0, duplicateKeys.GetArrayLength());
        }

        var conflict = await Body(await host.SendJson("POST", preview, owner, """{"fixture":"SG-TEST","scenario":"conflict"}"""));
        var confirm = await host.SendJson("POST", $"/api/v1/trips/{owner.Trip}/imports/{conflict.GetProperty("draftId").GetString()}/confirm", owner,
            """{"revision":1,"selections":[]}""");
        var confirmBody = await confirm.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, confirm.StatusCode, confirmBody);
        Assert.Contains("import_selection", confirmBody);
        var missing = await host.SendJson("POST", $"/api/v1/trips/{owner.Trip}/imports/{conflict.GetProperty("draftId").GetString()}/confirm", owner,
            """{"revision":1,"selections":[{"conflictId":null,"choice":"keep-existing"}]}""");
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("import_selection", await missing.Content.ReadAsStringAsync());

        var tooMany = await host.SendJson("POST", preview, owner, JsonSerializer.Serialize(new { source = "icalendar", content = ManyEvents(201) }));
        var tooManyBody = await tooMany.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, tooMany.StatusCode, tooManyBody);
        Assert.Contains("invalid_calendar", tooManyBody);
        var malformed = new string('x', 300_000);
        await AssertCode(host, "POST", preview, owner, malformed, HttpStatusCode.RequestEntityTooLarge, "calendar_too_large");
        var huge = new StringContent(new string('x', 2_097_153), Encoding.UTF8, "application/json");
        var hugeResponse = await host.Send("POST", preview, owner, huge);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, hugeResponse.StatusCode, await hugeResponse.Content.ReadAsStringAsync());

        await using var azure = await Host.Start(azure: true);
        var azureOwner = await azure.Bootstrap();
        var azurePath = $"/api/v1/trips/{azureOwner.Trip}/imports/pdf";
        await AssertCode(azure, "POST", azurePath + "?mode=azure&ownerApproved=true&dataClassification=restricted", azureOwner, pdf, HttpStatusCode.BadRequest, "pdf_provider_disabled");
        await AssertCode(azure, "POST", azurePath + "?mode=azure&ownerApproved=true", azureOwner, pdf, HttpStatusCode.BadRequest, "pdf_provider_disabled");
        await AssertCode(azure, "POST", azurePath + "?mode=azure&ownerApproved=false&dataClassification=synthetic", azureOwner, pdf, HttpStatusCode.BadRequest, "pdf_provider_disabled");
        await AssertCode(azure, "POST", azurePath + "?mode=azure&ownerApproved=true&dataClassification=owner-approved", azureOwner, pdf, HttpStatusCode.BadRequest, "pdf_provider_disabled");

        var emptyProvider = Provider(static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : Ok("""{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}]} }"""));
        await using var emptyHost = await Host.Start(azure: true, real: true, provider: emptyProvider);
        var emptyOwner = await emptyHost.Bootstrap();
        await AssertCode(emptyHost, "POST", $"/api/v1/trips/{emptyOwner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic",
            emptyOwner, pdf, HttpStatusCode.UnprocessableEntity, "pdf_no_supported_fields");
        var missingProvider = Provider(static (request, _) => request.Method == HttpMethod.Post
            ? Accepted()
            : Ok("""{"status":"succeeded","analyzeResult":{"pages":[]}}"""));
        await using var missingHost = await Host.Start(azure: true, real: true, provider: missingProvider);
        var missingOwner = await missingHost.Bootstrap();
        await AssertCode(missingHost, "POST", $"/api/v1/trips/{missingOwner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic",
            missingOwner, pdf, HttpStatusCode.ServiceUnavailable, "pdf_provider_unavailable");
    }

    [TestMethod]
    public void Validate_MalformedEmptyTimezoneAndMissingReferences_RejectSyntheticFixtures()
    {
        Assert.IsNull(Code(Fixture()));
        Assert.IsNull(Code(Fixture(reservationStarts: null, reservationEnds: null, reservationZone: null)));
        Assert.IsNull(Code(Fixture(itineraryDateOnly: true, itineraryLocalDate: "2027-04-02", itineraryStarts: null, itineraryEnds: null, itineraryZone: null)));
        Assert.IsNull(Code(Fixture(readinessSource: "src-hotel", readinessReference: "SG-TEST:hotel")));
        Assert.IsNull(Code(Fixture(conflict: true, reservationStatus: "conflicted")));

        Assert.AreEqual("malformed_record", Code(Fixture(sourceKey: "bad key")));
        Assert.AreEqual("malformed_record", Code(Fixture(sourceStatus: "bogus")));
        Assert.AreEqual("malformed_record", Code(Fixture(sourceCheckedAt: "yesterday")));
        Assert.AreEqual("malformed_record", Code(Fixture(sourceCheckedAt: "")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationKey: "")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationStatus: "cancelled")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationStarts: null, reservationEnds: "2027-04-02T01:30:00Z", reservationZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationStarts: null, reservationEnds: null, reservationZone: "Asia/Singapore")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationStarts: "yesterday")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationEnds: "not-a-time")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationZone: "Not/AZone")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationZone: "")));
        Assert.AreEqual("malformed_record", Code(Fixture(reservationEnds: "2027-04-01T00:00:00Z")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryKey: "bad key")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryTitle: " ")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryTitle: "")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryStatus: "bogus")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryDateOnly: true, itineraryLocalDate: null, itineraryStarts: null, itineraryEnds: null, itineraryZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryDateOnly: true, itineraryLocalDate: "04/02/2027", itineraryStarts: null, itineraryEnds: null, itineraryZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryDateOnly: true, itineraryLocalDate: "2027-04-02", itineraryStarts: "2027-04-02T01:30:00Z", itineraryEnds: null, itineraryZone: "Asia/Singapore")));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryDateOnly: true, itineraryLocalDate: "2027-04-02", itineraryStarts: null, itineraryEnds: "2027-04-02T02:00:00Z", itineraryZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryStarts: null, itineraryEnds: null, itineraryZone: null)));
        Assert.AreEqual("malformed_record", Code(Fixture(itineraryZone: "Not/AZone")));
        Assert.AreEqual("malformed_record", Code(Fixture(documentKey: "bad key")));
        Assert.AreEqual("malformed_record", Code(Fixture(documentStatus: "bogus")));
        Assert.AreEqual("malformed_record", Code(Fixture(transportKey: "bad key")));
        Assert.AreEqual("malformed_record", Code(Fixture(transportStatus: "bogus")));
        Assert.AreEqual("malformed_record", Code(Fixture(transportZone: "Not/AZone")));
        Assert.AreEqual("malformed_record", Code(Fixture(buffer: -1)));
        Assert.AreEqual("malformed_record", Code(Fixture(requiredBuffer: -1)));

        Assert.AreEqual("missing_reference", Code(Fixture(reservationSource: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(reservationReference: "SG-TEST:missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(itinerarySource: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(itineraryReservation: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(documentSource: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(transportSource: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(transportReservation: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(readinessSource: "missing", readinessReference: "SG-TEST:hotel")));
        Assert.AreEqual("missing_reference", Code(Fixture(readinessSource: "src-hotel", readinessReference: "SG-TEST:missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(conflict: true, conflictTarget: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(conflict: true, conflictSource: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(conflict: true, conflictOther: "missing")));
        Assert.AreEqual("missing_reference", Code(Fixture(conflict: true, conflictOther: "src-hotel")));

        Assert.AreEqual("source_conflict", Code(Fixture(conflict: true)));
        Assert.AreEqual("source_conflict", Code(Fixture(sourceStatus: "unverified")));
        Assert.AreEqual("source_conflict", Code(Fixture(itinerarySourceStatus: "suggested", reservationStatus: "unverified")));

        Assert.IsTrue(Timed(null, null, null));
        Assert.IsFalse(Timed(null, "2027-04-02T01:30:00Z", null));
        Assert.IsFalse(Timed(null, null, "Asia/Singapore"));
        Assert.IsFalse(Timed("yesterday", null, "Asia/Singapore"));
        Assert.IsFalse(Timed("2027-04-02T01:30:00Z", "not-a-time", "Asia/Singapore"));
        Assert.IsFalse(Timed("2027-04-02T01:30:00Z", null, null));
        Assert.IsFalse(Timed("2027-04-02T01:30:00Z", null, "Not/AZone"));
        Assert.IsTrue(Timed("2027-04-02T01:30:00Z", "2027-04-02T02:00:00Z", "Asia/Singapore"));
    }

    [TestMethod]
    public void LegView_NullEmptyMalformedAndTimezoneRows_DoNotConfirmTransfers()
    {
        var confirmed = Leg(new
        {
            id = "leg-confirmed", key = "transfer", title = "Synthetic airport transfer", source_id = "src",
            source_reference = "SG-TEST:hotel", source_matched_reference = "SG-TEST:hotel", source_status = "confirmed",
            source_checked_at = "2026-12-21T11:30:00.1234567Z", source_stale = 0, source_max_age_seconds = 31536000,
            reservation_id = "res", reservation_status = "confirmed", origin = "SIN", destination = "JFK",
            starts_at_utc = "2027-04-02T02:00:00Z", ends_at_utc = "2027-04-02T02:45:00Z", time_zone = "Asia/Singapore",
            buffer_minutes = 90, required_buffer_minutes = 30, status = "confirmed",
            source_url = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore"
        });
        Assert.AreEqual("confirmed", Prop(confirmed, "VerificationStatus"));
        Assert.AreEqual("sufficient", Prop(confirmed, "BufferStatus"));
        Assert.AreEqual("True", Prop(confirmed, "BookingConfirmed"));

        var insufficient = Leg(LegRow(buffer: 10, required: 90));
        Assert.AreEqual("confirmed", Prop(insufficient, "VerificationStatus"));
        Assert.AreEqual("insufficient", Prop(insufficient, "BufferStatus"));

        var optional = Leg(LegRow(status: "optional"));
        Assert.AreEqual("suggested", Prop(optional, "VerificationStatus"));
        var suggested = Leg(LegRow(sourceStatus: "suggested"));
        Assert.AreEqual("suggested", Prop(suggested, "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(status: null)), "Status"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(reservationStatus: "unverified")), "VerificationStatus"));
        Assert.AreEqual("conflicted", Prop(Leg(LegRow(reservationStatus: "conflicted")), "EvidenceStatus"));
        Assert.AreEqual("conflicted", Prop(Leg(LegRow(sourceStatus: "conflicted")), "EvidenceStatus"));
        Assert.AreEqual("conflicted", Prop(Leg(LegRow(reservationConflict: 1)), "EvidenceStatus"));
        Assert.AreEqual("confirmed", Prop(Leg(LegRow(reservationConflict: 0)), "EvidenceStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(starts: "", ends: "", zone: "")), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(starts: "yesterday", ends: "tomorrow", zone: "Asia/Singapore")), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(zone: "Not/AZone")), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(buffer: -1)), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(required: -5)), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(omitBuffer: true)), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(bufferText: "90")), "VerificationStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(sourceStatusNumber: true)), "EvidenceStatus"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(stale: true)), "VerificationStatus"));
        Assert.AreEqual("", Prop(Leg(LegRow(reference: null)), "SourceReference"));
        Assert.AreEqual("unverified", Prop(Leg(LegRow(reference: "SG-TEST:other")), "VerificationStatus"));
    }

    [TestMethod]
    public void ImportUtcConverter_Read_AcceptsOffsetAndRejectsInvalidTokens()
    {
        var plus = Read("""{"required":"2027-04-02T09:30:00+08:00","optional":"2027-04-02T01:30:00-05:00"}""");
        Assert.AreEqual(new DateTimeOffset(2027, 4, 2, 1, 30, 0, TimeSpan.Zero), plus.Required);
        Assert.AreEqual(new DateTimeOffset(2027, 4, 2, 6, 30, 0, TimeSpan.Zero), plus.Optional);
        var zulu = Read("""{"required":"2027-04-02T01:30:00Z","optional":null}""");
        Assert.AreEqual(new DateTimeOffset(2027, 4, 2, 1, 30, 0, TimeSpan.Zero), zulu.Required);
        Assert.IsNull(zulu.Optional);
        var fractional = new DateTimeOffset(2027, 4, 2, 1, 30, 0, TimeSpan.Zero).AddTicks(1);
        var written = JsonSerializer.Serialize(new Stamp(fractional, fractional), Json);
        Assert.Contains(".0000001Z", written);
        var restored = JsonSerializer.Deserialize<Stamp>(written, Json);
        Assert.IsNotNull(restored);
        Assert.AreEqual(fractional, restored.Required);

        foreach (var token in new[]
        {
            "1", "true", "{}", "[]", "null", "\"\"", "\"2027-04-02\"", "\"2027-04-02T09:30:00\"",
            "\"T+08\"", "\"2027-04-02T09:30:00+0800\"", "\"2027-04-02T09:30:00+08\"",
            "\"2027-13-40T99:99:99Z\"", "\"2027-04-02T09:30:00+08:00 \"", "\"not-a-timestamp\""
        })
        {
            var exception = Assert.ThrowsExactly<JsonException>(() => Read("{\"required\":" + token + ",\"optional\":null}"));
            Assert.Contains("explicit offset", exception.Message);
        }
    }

    private static string? Value(PdfCandidate candidate, string name) => candidate.Fields.SingleOrDefault(field => field.Name == name)?.Value;

    private static async Task AssertUnavailable(string name, Func<HttpRequestMessage, int, HttpResponseMessage> respond, string? detail = null)
    {
        var error = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await Provider(respond).Read("%PDF-1.7"u8.ToArray(), default));
        Assert.AreEqual("pdf_provider_unavailable", error.Code, name);
        Assert.AreEqual(503, error.Status, name);
        if (detail is not null) Assert.Contains(detail, error.Message, StringComparison.Ordinal, name);
    }

    private static AzurePdfLayoutProvider Provider(Func<HttpRequestMessage, int, HttpResponseMessage> respond, TimeSpan? timeout = null) =>
        new(new HttpClient(new ScriptHandler(respond)) { Timeout = TimeSpan.FromSeconds(30) },
            Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureRetentionApproved = true, AzureEndpoint = "https://pdf.test" } }),
            new FixedCredential(), timeout);

    private static HttpResponseMessage Accepted()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Accepted);
        response.Headers.Location = new("https://pdf.test/result");
        return response;
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static string Succeeded(string pages) => "{\"status\":\"succeeded\",\"analyzeResult\":{\"pages\":" + pages + "}}";

    private static string Page(int number, params string[] lines) =>
        "{\"pageNumber\":" + number + ",\"lines\":[" + string.Join(',', lines.Select(line => "{\"content\":" + JsonSerializer.Serialize(line) + "}")) + "]}";

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task AssertCode(Host host, string method, string path, Host.Session? session, object? body, HttpStatusCode status, string code)
    {
        var response = body is byte[] bytes
            ? await host.SendPdf(method, path, session, bytes)
            : await host.SendJson(method, path, session, body as string);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(status, response.StatusCode, method + " " + path + " " + text);
        Assert.Contains(code, text);
    }

    private static string ManyEvents(int count)
    {
        var builder = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Synthetic//EN\r\n");
        for (var index = 0; index < count; index++)
            builder.Append("BEGIN:VEVENT\r\nUID:synthetic-event-").Append(index).Append("\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T093000Z\r\nSUMMARY:Synthetic activity\r\nEND:VEVENT\r\n");
        return builder.Append("END:VCALENDAR\r\n").ToString();
    }

    private const string DuplicateCalendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Synthetic//EN\r\nBEGIN:VEVENT\r\nUID:synthetic-duplicate\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T093000Z\r\nSUMMARY:First synthetic\r\nX-TRIPIT-TYPE:activity\r\nEND:VEVENT\r\nBEGIN:VEVENT\r\nUID:synthetic-duplicate\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T103000Z\r\nSUMMARY:Second synthetic\r\nX-TRIPIT-TYPE:activity\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    private static string? Code(object fixture)
    {
        var method = typeof(TripImport).GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!;
        var args = new object?[] { fixture, null };
        var ok = (bool)method.Invoke(null, args)!;
        if (ok) return null;
        var error = args[1] ?? throw new AssertFailedException("Validate returned false without an error.");
        var type = error.GetType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
            error = type.GetProperty("Value")!.GetValue(error)!;
        return (string)error.GetType().GetField("Item1")!.GetValue(error)!;
    }

    private static bool Timed(string? starts, string? ends, string? zone) =>
        (bool)typeof(TripImport).GetMethod("ValidTimed", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [starts, ends, zone])!;

    private static object Leg(object row) =>
        typeof(TripImport).GetMethod("LegView", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [JsonSerializer.SerializeToElement(row), new TestClock()])!;

    private static string Prop(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value)?.ToString() ?? "";

    private static object LegRow(string? status = "confirmed", string? sourceStatus = "confirmed", string? reservationStatus = "confirmed",
        int? reservationConflict = null, string? starts = "2027-04-02T02:00:00Z", string? ends = "2027-04-02T02:45:00Z", string? zone = "Asia/Singapore",
        int? buffer = 90, int? required = 30, bool omitBuffer = false, string? bufferText = null, bool sourceStatusNumber = false, bool stale = false,
        string? reference = "SG-TEST:hotel")
    {
        var values = new Dictionary<string, object?>
        {
            ["id"] = "leg", ["key"] = "transfer", ["title"] = "Synthetic airport transfer", ["source_id"] = "src",
            ["source_reference"] = reference, ["source_matched_reference"] = "SG-TEST:hotel",
            ["source_status"] = sourceStatusNumber ? 1 : sourceStatus, ["source_checked_at"] = "2026-12-21T00:00:00Z",
            ["source_stale"] = stale ? 1 : 0, ["source_max_age_seconds"] = stale ? 1 : 31536000,
            ["reservation_id"] = "res", ["reservation_status"] = reservationStatus, ["origin"] = "SIN", ["destination"] = "JFK",
            ["starts_at_utc"] = starts, ["ends_at_utc"] = ends, ["time_zone"] = zone, ["status"] = status,
            ["source_url"] = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore"
        };
        if (reservationConflict is not null) values["reservation_conflict"] = reservationConflict;
        if (!omitBuffer) values["buffer_minutes"] = bufferText ?? (object?)buffer;
        if (required is not null) values["required_buffer_minutes"] = required;
        return values;
    }

    private static object Fixture(string sourceKey = "hotel", string sourceStatus = "confirmed", string? sourceCheckedAt = "2026-12-21T00:00:00Z",
        string reservationKey = "hotel", string reservationStatus = "confirmed", string? reservationStarts = "2027-04-02T14:00:00Z",
        string? reservationEnds = "2027-04-04T04:00:00Z", string? reservationZone = "Asia/Singapore", string reservationSource = "src-hotel",
        string reservationReference = "SG-TEST:hotel", string itineraryKey = "arrival", string itineraryTitle = "Synthetic arrival",
        string itineraryStatus = "confirmed", bool itineraryDateOnly = false, string? itineraryLocalDate = null,
        string? itineraryStarts = "2027-04-02T01:30:00Z", string? itineraryEnds = null, string? itineraryZone = "Asia/Singapore",
        string itinerarySource = "src-hotel", string? itineraryReservation = null, string itinerarySourceStatus = "confirmed",
        string documentKey = "sg-test-itinerary", string documentStatus = "unverified", string documentSource = "src-hotel",
        string transportKey = "transfer", string transportStatus = "unverified", string transportZone = "Asia/Singapore",
        string transportSource = "src-hotel", string? transportReservation = null, int buffer = 30, int requiredBuffer = 90,
        string? readinessSource = null, string? readinessReference = null, bool conflict = false, string conflictTarget = "res-hotel",
        string conflictSource = "src-hotel", string conflictOther = "src-other")
    {
        var sources = new List<object> { New("SourceData", "src-hotel", sourceKey, "SG-TEST:hotel", "synthetic-confirmation", sourceStatus, sourceCheckedAt, null) };
        if (itinerarySourceStatus != "confirmed")
            sources[0] = New("SourceData", "src-hotel", sourceKey, "SG-TEST:hotel", "synthetic-confirmation", itinerarySourceStatus, sourceCheckedAt, null);
        if (conflict || conflictOther != "src-other")
            sources.Add(New("SourceData", "src-other", "flight-conflict", "SG-TEST:flight-conflict", "synthetic-conflict", "conflicted", sourceCheckedAt, null));
        var reservations = new[] { New("ReservationData", "res-hotel", reservationKey, "Synthetic hotel", "hotel", "SG-TEST-R1", reservationStatus, reservationSource, reservationReference, reservationStarts, reservationEnds, reservationZone) };
        var itinerary = new[] { New("EntryData", "entry-arrival", itineraryKey, itineraryTitle, "arrival", itineraryStatus, itinerarySource, "SG-TEST:hotel", itineraryReservation, itineraryLocalDate, itineraryStarts, itineraryEnds, itineraryZone, itineraryDateOnly, 1) };
        var documents = new[] { New("DocumentData", "doc-itinerary", documentKey, "Synthetic itinerary metadata", "application/pdf", documentStatus, documentSource, "SG-TEST:hotel") };
        var transportation = new[] { New("LegData", "leg-transfer", transportKey, "Synthetic airport transfer", transportSource, "SG-TEST:hotel", transportReservation, "SIN", "JFK", "2027-04-02T02:00:00Z", "2027-04-02T02:45:00Z", transportZone, buffer, requiredBuffer, transportStatus) };
        var conflicts = conflict || conflictTarget != "res-hotel" || conflictSource != "src-hotel" || conflictOther != "src-other"
            ? new[] { New("ConflictData", "conflict-flight", conflictTarget, conflictSource, conflictOther, "Synthetic flight sources disagree; not confirmed.") }
            : Array.Empty<object>();
        var readiness = New("ReadinessData", "Asia/Singapore", "vegetarian", new[] { "Synthetic vegetarian set menu" }, "Synthetic entry requirement", "unverified", readinessSource, readinessReference, readinessSource is null ? null : "https://www.ica.gov.sg/enter-transit-depart/entering-singapore", readinessSource is null ? null : "2026-12-21T00:00:00Z");
        return New("FixtureData", Typed("SourceData", sources.ToArray()), Typed("ReservationData", reservations), Typed("EntryData", itinerary), Typed("DocumentData", documents), Typed("ConflictData", conflicts), Typed("LegData", transportation), readiness);
    }

    private static object New(string name, params object?[] args)
    {
        var type = typeof(TripImport).GetNestedType(name, BindingFlags.NonPublic)!;
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(item => item.GetParameters().Length == args.Length);
        return constructor.Invoke(args);
    }

    private static Array Typed(string name, object[] items)
    {
        var array = Array.CreateInstance(typeof(TripImport).GetNestedType(name, BindingFlags.NonPublic)!, items.Length);
        for (var index = 0; index < items.Length; index++) array.SetValue(items[index], index);
        return array;
    }

    private sealed record Stamp(
        [property: JsonConverter(typeof(ImportUtcConverter))] DateTimeOffset Required,
        [property: JsonConverter(typeof(ImportUtcConverter))] DateTimeOffset? Optional);

    private static Stamp Read(string json) => JsonSerializer.Deserialize<Stamp>(json, Json)!;

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("fixture-token", DateTimeOffset.MaxValue);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, Interlocked.Increment(ref calls)));
    }

    private sealed class SignalingSweep(IPdfDraftSweep inner, TaskCompletionSource<int> swept) : IPdfDraftSweep
    {
        public int Sweep()
        {
            var removed = inner.Sweep();
            swept.TrySetResult(removed);
            return removed;
        }
    }

    private sealed class SweepClock : TimeProvider
    {
        private SweepTimer? timer;
        private readonly TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Created => created.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new SweepTimer(callback, state);
            created.TrySetResult();
            return timer;
        }

        public void Tick() => (timer ?? throw new InvalidOperationException("Sweep timer was not created.")).Fire();

        private sealed class SweepTimer(TimerCallback callback, object? state) : ITimer
        {
            private int disposed;
            public void Fire()
            {
                if (disposed == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => disposed == 0;
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class HiddenLengthStream(byte[] data) : Stream
    {
        private int offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int bufferOffset, int count) => ReadBytes(buffer.AsSpan(bufferOffset, count));
        public override int Read(Span<byte> buffer) => ReadBytes(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(ReadBytes(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int bufferOffset, int count) => throw new NotSupportedException();
        private int ReadBytes(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, data.Length - offset);
            if (count <= 0) return 0;
            data.AsSpan(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }
    }

    private sealed class ChunkedPdf(int length) : HttpContent
    {
        protected override bool TryComputeLength(out long value) { value = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var header = "%PDF-1.7\n"u8.ToArray();
            await stream.WriteAsync(header, cancellationToken);
            var pad = new byte[8192];
            var remaining = length - header.Length;
            while (remaining > 0)
            {
                var count = Math.Min(pad.Length, remaining);
                await stream.WriteAsync(pad.AsMemory(0, count), cancellationToken);
                remaining -= count;
            }
        }
    }

    private sealed class Host(WebApplication app, TestClock clock, HttpClient client) : IAsyncDisposable
    {
        private const string Origin = "https://travel.test";
        private const string Secret = "synthetic-import-branch-test-only";
        public TestClock Clock { get; } = clock;
        public PdfDraftStore Store => app.Services.GetRequiredService<PdfDraftStore>();

        public static async Task<Host> Start(bool azure = false, bool real = false, AzurePdfLayoutProvider? provider = null)
        {
            var gateway = new TestGateway();
            var time = new TestClock();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            if (azure) builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:PdfImport:AzureEnabled"] = "true", ["Travel:PdfImport:AzureEndpoint"] = "https://pdf.test",
                ["Travel:PdfImport:AllowOwnerApprovedRealDocuments"] = real ? "true" : "false",
                ["Travel:PdfImport:AzureRetentionApproved"] = real ? "true" : "false"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            if (provider is not null) { builder.Services.RemoveAll<AzurePdfLayoutProvider>(); builder.Services.AddSingleton(provider); }
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(time);
            var application = builder.Build();
            application.UseTravelApi();
            await application.StartAsync();
            return new(application, time, application.GetTestClient());
        }

        public async Task<Session> Bootstrap()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/bootstrap") { Content = JsonContent.Create(new { displayName = "Synthetic owner" }) };
            request.Headers.Add(Http.BootstrapHeader, Secret);
            var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return await Auth(response);
        }

        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Body(await SendJson("POST", "/api/v1/auth/invites", owner, JsonSerializer.Serialize(new { tripId = owner.Trip, role })));
            var response = await SendJson("POST", "/api/v1/auth/accept-invite", null, JsonSerializer.Serialize(new { token = invite.GetProperty("token").GetString(), displayName = "Synthetic " + role }));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return await Auth(response);
        }

        public Task<HttpResponseMessage> SendPdf(string method, string path, Session? session, byte[] body) =>
            Send(method, path, session, new ByteArrayContent(body) { Headers = { ContentType = new("application/pdf") } });

        public Task<HttpResponseMessage> SendJson(string method, string path, Session? session, string? json) =>
            Send(method, path, session, json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"));

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session, HttpContent? content)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            return await client.SendAsync(request);
        }

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }

        public sealed record Session(string Trip, string Token, string Csrf);
    }
}
