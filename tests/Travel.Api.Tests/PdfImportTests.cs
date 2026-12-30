using System.Net;
using System.Net.Http.Json;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class PdfImportTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-pdf-bootstrap-test-only-0001";

    [TestMethod]
    public async Task Local_pdf_parses_flight_lodging_and_ambiguous_tables_with_page_evidence()
    {
        var pdf = PdfFixtures.Document([
            ["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00", "Time zone: Asia/Singapore",
                "Passenger: PRIVATE-SENTINEL", "Booking reference: BOOKING-SENTINEL"],
            ["Category | lodging", "Property | Synthetic Hotel", "Check-in | 2027-04-02", "Check-out | not a date",
                "Time zone | Asia/Singapore", "Category: ground", "Origin:", "SIN", "Destination:", "JFK"]
        ]);
        var pages = await new LocalPdfLayoutProvider().Read(pdf, default);
        Assert.AreEqual(2, pages.Length);
        Assert.IsTrue(pages[0].Lines.Length > 0, string.Join(";", pages.Select(page => $"{page.Page}:{string.Join("|", page.Lines)}")));
        Assert.AreEqual("Category: flight", pages[0].Lines[0], string.Join(";", pages.Select(page => $"{page.Page}:{string.Join("|", page.Lines)}")));
        var candidates = PdfCandidates.Extract(pages);
        Assert.AreEqual(3, candidates.Length);
        var flight = candidates[0];
        Assert.AreEqual("flight", flight.Type);
        Assert.AreEqual("unverified", flight.Status);
        Assert.AreEqual("2027-04-02T01:30:00Z", flight.Fields.Single(field => field.Name == "startsAtUtc").Value);
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual(1, flight.Fields.Single(field => field.Name == "origin").Evidence?.Page);
        Assert.AreEqual("Origin: SIN", flight.Fields.Single(field => field.Name == "origin").Evidence?.Text);
        Assert.IsFalse(JsonSerializer.Serialize(flight).Contains("SENTINEL", StringComparison.Ordinal));
        var lodging = candidates[1];
        Assert.AreEqual("lodging", lodging.Type);
        Assert.AreEqual("Synthetic Hotel", lodging.Fields.Single(field => field.Name == "property").Value);
        Assert.IsNull(lodging.Fields.Single(field => field.Name == "checkOutDate").Value);
        Assert.IsNull(lodging.Fields.Single(field => field.Name == "checkOutDate").Confidence);
        CollectionAssert.AreEqual(new[] { "checkOutDate" }, lodging.Unknowns);
        Assert.AreEqual(2, lodging.Fields.Single(field => field.Name == "property").Evidence?.Page);
        var ground = candidates[2];
        Assert.AreEqual("SIN", ground.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", ground.Fields.Single(field => field.Name == "destination").Value);
        CollectionAssert.AreEqual(new[] { "startsAtUtc" }, ground.Unknowns);
    }

    [TestMethod]
    public async Task Local_pdf_rejects_corrupt_encrypted_and_oversized_files_visibly()
    {
        var local = new LocalPdfLayoutProvider();
        await Assert.ThrowsExactlyAsync<UglyToad.PdfPig.Core.PdfDocumentFormatException>(async () => await local.Read(Encoding.ASCII.GetBytes("%PDF-1.7\ninvalid"), default));
        await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await local.Read(PdfFixtures.Document(Enumerable.Repeat(new[] { "Category: flight" }, 26).ToArray()), default));
        var encrypted = PdfFixtures.Document([["Category: flight"]], encrypted: true);
        await Assert.ThrowsExactlyAsync<UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException>(async () => await local.Read(encrypted, default));
    }

    [TestMethod]
    public async Task Owner_only_drafts_and_deletion_are_scoped_expiring_and_never_store_raw_pdf()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.Member(owner, "viewer");
        var editor = await host.Member(owner, "editor");
        var other = Guid.NewGuid().ToString();
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00"]]);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", null, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", viewer, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", editor, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{other}/imports/pdf", owner, pdf)).StatusCode);
        var upload = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, pdf);
        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode, await upload.Content.ReadAsStringAsync());
        var body = await Body(upload);
        var id = body.GetProperty("id").GetString()!;
        Assert.AreEqual("draft", body.GetProperty("state").GetString());
        Assert.AreEqual("pdf", body.GetProperty("sourceType").GetString());
        Assert.AreEqual($"pdf:{id}", body.GetProperty("sourceReference").GetString());
        Assert.AreEqual("2026-12-21T12:00:00+00:00", body.GetProperty("checkedAt").GetString());
        Assert.AreEqual("no-store", upload.Headers.CacheControl?.ToString());
        Assert.AreEqual(1, body.GetProperty("candidates").GetArrayLength());
        Assert.IsFalse(body.GetRawText().Contains("objectKey", StringComparison.Ordinal));
        Assert.AreEqual(0, host.Gateway.Statements.Count(statement => statement.Contains("pdf", StringComparison.OrdinalIgnoreCase)));
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf/{id}";
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path, editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{other}/imports/pdf/{id}", owner)).StatusCode);
        var deleted = await Body(await host.Send("DELETE", path, owner));
        Assert.AreEqual("deleted", deleted.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", path, owner)).StatusCode);
        var expiring = await Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, pdf));
        var expiringPath = $"/api/v1/trips/{owner.Trip}/imports/pdf/{expiring.GetProperty("id").GetString()}";
        host.Clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", expiringPath, owner)).StatusCode);
        Assert.IsFalse(host.Gateway.Statements.Any(statement => statement.Contains("pdf", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Known_ids_do_not_cross_trips_or_survive_membership_loss()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var created = await host.Send("POST", "/api/v1/trips", editor, JsonContent.Create(new { title = "Separate trip", slug = "separate-trip" }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var separate = (await Body(created)).GetProperty("id").GetString()!;
        var separateOwner = editor with { Trip = separate };
        var viewer = await host.Member(separateOwner, "viewer");
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY123"]]);
        var upload = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, pdf);
        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode, await upload.Content.ReadAsStringAsync());
        var id = (await Body(upload)).GetProperty("id").GetString()!;
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf/{id}";
        var otherPath = $"/api/v1/trips/{separate}/imports/pdf/{id}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", otherPath, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", otherPath, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", otherPath, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", otherPath, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", path, owner)).StatusCode);

        var separateUpload = await host.Send("POST", $"/api/v1/trips/{separate}/imports/pdf", separateOwner, pdf);
        Assert.AreEqual(HttpStatusCode.Created, separateUpload.StatusCode, await separateUpload.Content.ReadAsStringAsync());
        var separateId = (await Body(separateUpload)).GetProperty("id").GetString()!;
        var separateDraft = $"/api/v1/trips/{separate}/imports/pdf/{separateId}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", separateDraft, viewer)).StatusCode);
        var member = (await Body(await host.Send("GET", "/api/v1/auth/session", viewer))).GetProperty("userId").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{separate}/members/{member}", separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", separateDraft, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", separateDraft, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", separateDraft, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", separateDraft, separateOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
    }

    [TestMethod]
    public async Task Upload_failures_are_redacted_and_azure_is_disabled_by_default()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var wrong = await host.Send("POST", path, owner, Encoding.UTF8.GetBytes("PRIVATE-SENTINEL"), "text/plain");
        Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.IsFalse((await wrong.Content.ReadAsStringAsync()).Contains("SENTINEL", StringComparison.Ordinal));
        var bad = await host.Send("POST", path, owner, Encoding.UTF8.GetBytes("%PDF-private-sentinel"));
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.IsFalse((await bad.Content.ReadAsStringAsync()).Contains("sentinel", StringComparison.Ordinal));
        var large = await host.Send("POST", path, owner, new byte[PdfImportPolicy.MaxBytes + 1]);
        Assert.AreEqual(HttpStatusCode.BadRequest, large.StatusCode);
        StringAssert.Contains(await large.Content.ReadAsStringAsync(), "pdf_too_large");
        var pdf = PdfFixtures.Document([["Category: flight"]]);
        var azure = await host.Send("POST", path + "?mode=azure&ownerApproved=true&dataClassification=synthetic", owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, azure.StatusCode);
        StringAssert.Contains(await azure.Content.ReadAsStringAsync(), "pdf_provider_disabled");
        var notApproved = await host.Send("POST", path + "?mode=azure&dataClassification=synthetic", owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, notApproved.StatusCode);
        var unsupported = await host.Send("POST", path + "?mode=other", owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, unsupported.StatusCode);
        var real = await host.Send("POST", path + "?mode=azure&ownerApproved=true&dataClassification=owner-approved", owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, real.StatusCode);
        var csrf = await host.Send("POST", path, owner, pdf, csrf: false);
        Assert.AreEqual(HttpStatusCode.Forbidden, csrf.StatusCode);
        var empty = await host.Send("POST", path, owner, PdfFixtures.Document([["Synthetic scanned page"]]));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        StringAssert.Contains(await empty.Content.ReadAsStringAsync(), "pdf_no_supported_fields");
    }

    [TestMethod]
    public async Task Default_calendar_and_pdf_fixtures_make_zero_provider_calls_and_reject_metered_opt_in()
    {
        var pdfHandler = new FakeHandler();
        var tripItHandler = new FakeHandler();
        var provider = new AzurePdfLayoutProvider(new HttpClient(pdfHandler), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" }
        }), new FakeCredential());
        await using var host = await Host.Start(provider: provider, tripItHandler: tripItHandler);
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}";

        var status = await host.Send("GET", $"{path}/integrations/tripit/status", owner);
        Assert.AreEqual(HttpStatusCode.OK, status.StatusCode, await status.Content.ReadAsStringAsync());
        Assert.IsFalse((await Body(status)).GetProperty("configured").GetBoolean());
        var calendar = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", "tripit-style-mixed.ics"));
        var preview = await host.Send("POST", $"{path}/imports/icalendar/preview", owner, new StringContent(calendar, Encoding.UTF8, "text/calendar"));
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode, await preview.Content.ReadAsStringAsync());
        Assert.AreEqual(4, (await Body(preview)).GetProperty("items").GetArrayLength());
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var extracted = await host.Send("POST", $"{path}/imports/pdf", owner, pdf);
        Assert.AreEqual(HttpStatusCode.Created, extracted.StatusCode, await extracted.Content.ReadAsStringAsync());
        Assert.AreEqual("flight", (await Body(extracted)).GetProperty("candidates")[0].Get("type"));
        Assert.AreEqual(0, pdfHandler.Calls);
        Assert.AreEqual(0, tripItHandler.Calls);

        var azure = await host.Send("POST", $"{path}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, azure.StatusCode);
        Assert.AreEqual("pdf_provider_disabled", (await Body(azure)).GetProperty("error").Get("code"));
        var tripIt = await host.Send("POST", $"{path}/integrations/tripit/authorization", owner);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tripIt.StatusCode);
        Assert.AreEqual("tripit_unconfigured", (await Body(tripIt)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, pdfHandler.Calls);
        Assert.AreEqual(0, tripItHandler.Calls);
    }

    [TestMethod]
    public async Task Pdf_metrics_are_allowlisted_and_never_include_document_or_candidate_content()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var samples = new List<(string Name, string[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.pdf_import.", StringComparison.Ordinal))
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            samples.Add((instrument.Name, tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            samples.Add((instrument.Name, tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").ToArray())));
        listener.Start();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var upload = await host.Send("POST", path, owner, PdfFixtures.Document([["Category: flight", "Origin: SIN", "Flight number: XY123"]]));
        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode);
        var bad = await host.Send("POST", path, owner, Encoding.UTF8.GetBytes("PRIVATE-SENTINEL"), "text/plain");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.IsTrue(samples.Any(item => item.Name == "travel.pdf_import.count" && item.Tags.Contains("outcome=extracted")));
        Assert.IsTrue(samples.Any(item => item.Name == "travel.pdf_import.duration" && item.Tags.Contains("outcome=invalid_pdf_type")));
        Assert.IsTrue(samples.All(item => item.Tags.All(tag => tag.StartsWith("operation=", StringComparison.Ordinal) || tag.StartsWith("outcome=", StringComparison.Ordinal))));
        Assert.IsFalse(samples.Any(item => item.Tags.Any(tag => tag.Contains("SENTINEL", StringComparison.Ordinal) || tag.Contains("XY123", StringComparison.Ordinal))));
    }

    [TestMethod]
    public async Task Azure_layout_contract_uses_provider_page_evidence_and_rejects_external_operation()
    {
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var handler = new FakeHandler();
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var pages = await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default);
        Assert.AreEqual(1, pages.Length);
        Assert.AreEqual(2, pages[0].Page);
        CollectionAssert.AreEqual(new[] { "Category: flight", "Origin: SIN" }, pages[0].Lines);
        Assert.AreEqual("Bearer", handler.Authorization?.Scheme);
        Assert.AreEqual("fixture-token", handler.Authorization?.Parameter);
        Assert.AreEqual("https://pdf.test/documentintelligence/documentModels/prebuilt-layout:analyze?api-version=2024-11-30", handler.Request?.AbsoluteUri);
        handler.Unsafe = true;
        await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
    }

    [TestMethod]
    public async Task Azure_structured_tables_preserve_row_associations_when_page_lines_are_column_ordered()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                  {"pageNumber":2,"lines":[{"content":"Category"},{"content":"Origin"},{"content":"Destination"},{"content":"flight"},{"content":"SIN"},{"content":"JFK"},
                    {"content":"Origin SIN","spans":[{"offset":0,"length":10}]}]}],
                  "tables":[{"rowCount":3,"columnCount":2,"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":7,"length":3}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Destination","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        };
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var pages = await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default);
        Assert.IsFalse(pages[0].Lines.Contains("Origin SIN"));
        var candidate = PdfCandidates.Extract(pages).Single();
        Assert.AreEqual("flight", candidate.Type);
        Assert.AreEqual("SIN", candidate.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", candidate.Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual(new PdfEvidence(2, "Origin: SIN"), candidate.Fields.Single(field => field.Name == "origin").Evidence);
    }

    [TestMethod]
    public async Task Azure_table_headers_and_page_regions_preserve_evidence_without_copying_unknown_cells()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1},{"pageNumber":3,"lines":[{"content":"Other"}]}],
                  "tables":[{"rowCount":2,"columnCount":4,"boundingRegions":[{"pageNumber":3}],"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category"},
                    {"rowIndex":0,"columnIndex":1,"content":"Hotel"},
                    {"rowIndex":0,"columnIndex":2,"content":"Check-in"},
                    {"rowIndex":0,"columnIndex":3,"content":"Passenger"},
                    {"rowIndex":1,"columnIndex":0,"content":"lodging"},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Hotel"},
                    {"rowIndex":1,"columnIndex":2,"content":"2027-04-02"},
                    {"rowIndex":1,"columnIndex":3,"content":"PRIVATE-SENTINEL"}
                  ]},{"rowCount":1,"columnCount":2,"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        };
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var pages = await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default);
        var candidates = PdfCandidates.Extract(pages);
        var lodging = candidates.Single();
        Assert.AreEqual("lodging", lodging.Type);
        Assert.AreEqual("Synthetic Hotel", lodging.Fields.Single(field => field.Name == "property").Value);
        Assert.AreEqual(new PdfEvidence(3, "Hotel: Synthetic Hotel"), lodging.Fields.Single(field => field.Name == "property").Evidence);
        Assert.AreEqual("2027-04-02", lodging.Fields.Single(field => field.Name == "checkInDate").Value);
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(candidates).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Azure_table_without_page_evidence_is_not_assigned_to_another_page()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin"},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN"}
                  ]}]}}
                """
        };
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var pages = await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default);
        Assert.IsFalse(PdfCandidates.Extract(pages).Single().Fields.Any(field => field.Name == "origin"));
        handler.Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":{}}}""";
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
        Assert.AreEqual(503, failure.Status);
        Assert.AreEqual("pdf_provider_unavailable", failure.Code);
    }

    [TestMethod]
    public void Split_fields_do_not_consume_the_next_recognized_label()
    {
        var candidates = PdfCandidates.Extract([new(1, ["Category: flight", "Origin:", "Flight number: XY123", "Destination:", "Flight number", "XY123"])]);
        var flight = candidates.Single();
        Assert.AreEqual("XY123", flight.Fields.Single(field => field.Name == "flightNumber").Value);
        Assert.IsFalse(flight.Fields.Any(field => field.Name == "origin"));
        Assert.IsFalse(flight.Fields.Any(field => field.Name == "destination"));
        CollectionAssert.AreEqual(new[] { "origin", "destination", "startsAtUtc" }, flight.Unknowns);
    }

    [TestMethod]
    public async Task Azure_layout_provider_does_not_send_unapproved_retention_data()
    {
        var handler = new FakeHandler();
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
        Assert.AreEqual("pdf_provider_retention_unapproved", failure.Code);
        Assert.AreEqual(0, handler.Calls);
        Assert.IsFalse(failure.Message.Contains("fixture-token", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Ambiguity_and_duplicate_fields_do_not_silently_choose_values()
    {
        var candidates = PdfCandidates.Extract([new(1, ["Category: flight", "Origin: SIN", "Origin: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00",
            "Category: flight", "Origin: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00"])]);
        Assert.AreEqual(2, candidates.Length);
        CollectionAssert.AreEqual(new[] { "origin", "destination" }, candidates[0].Unknowns);
        Assert.IsNull(candidates[0].Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public async Task Bounded_decoding_and_real_table_cells_are_safe()
    {
        var table = PdfFixtures.Document([["Category", "flight", "Origin", "SIN", "Destination", "JFK", "Flight number", "XY123"]], table: true);
        var rows = await new LocalPdfLayoutProvider().Read(table, default);
        Assert.AreEqual("flight", PdfCandidates.Extract(rows)[0].Type);
        Assert.AreEqual("SIN", PdfCandidates.Extract(rows)[0].Fields.Single(field => field.Name == "origin").Value);
        var compressed = PdfFixtures.Document([["Category: flight", "Origin: SIN"]], compressed: true);
        Assert.AreEqual("flight", PdfCandidates.Extract(await new LocalPdfLayoutProvider().Read(compressed, default))[0].Type);
        var bomb = PdfFixtures.Document([[new string('A', BoundedPdfFilters.MaxDecodedBytes + 1)]], compressed: true);
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await new LocalPdfLayoutProvider().Read(bomb, default));
        Assert.AreEqual("pdf_too_complex", failure.Code);
    }

    [TestMethod]
    public void Split_fields_and_distinct_complete_identities_preserve_source_and_routes()
    {
        var candidates = PdfCandidates.Extract([
            new(1, ["Category:", "lodging", "Property:", "Synthetic Hotel", "Check-in:", "2027-04-02", "Check-out:", "2027-04-04",
                "Category: flight", "Origin: SIN", "Origin:", "SIN", "Destination: JFK", "Flight number: XY123", "Departure:",
                "2027-04-02T09:30+08:00", "Departure: 2027-04-02T01:30Z", "Category: ground", "Origin: SIN", "Destination: JFK",
                "Departure: 2027-04-02T01:30Z", "Category: ground", "Origin: JFK", "Destination: SIN", "Departure: 2027-04-02T01:30Z",
                "Category: flight", "Flight number: ZZ999", "Category: flight", "Flight number: ZZ999"]),
            new(2, ["Category: flight", "Origin:", "JFK"])]);
        Assert.AreEqual(7, candidates.Length);
        Assert.AreEqual("lodging", candidates[0].Type);
        Assert.AreEqual("SIN", candidates[1].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("2027-04-02T01:30:00Z", candidates[1].Fields.Single(field => field.Name == "startsAtUtc").Value);
        Assert.AreEqual("SIN", candidates[2].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", candidates[3].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreNotEqual(candidates[2].Key, candidates[3].Key);
        Assert.AreNotEqual(candidates[4].Key, candidates[5].Key);
        Assert.AreEqual("JFK", candidates[6].Fields.Single(field => field.Name == "origin").Value);
        Assert.IsTrue(candidates[1].Fields.Single(field => field.Name == "startsAtUtc").Evidence!.Text.Contains("09:30+08:00", StringComparison.Ordinal));
        var separate = PdfCandidates.Extract([new(1, ["Category: flight", "Origin:"]), new(2, ["SIN"])]);
        Assert.IsFalse(separate[0].Fields.Any(field => field.Name == "origin"));
    }

    [TestMethod]
    public void Draft_expiry_purges_without_get_and_capacity_does_not_report_success()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        Assert.AreEqual(1, store.Sweep());
        Assert.IsNull(store.Get("trip", draft.Id));
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var index = 0; index < PdfDraftStore.Capacity; index++) Assert.IsNotNull(store.Create("trip", [], [], clock.GetUtcNow()));
        Assert.IsNull(store.Create("trip", [], [], clock.GetUtcNow()));
    }

    [TestMethod]
    public async Task Hosted_sweeper_purges_without_reads()
    {
        await using var host = await Host.Start();
        var store = host.Store;
        var draft = store.Create("trip", [], [], host.Clock.GetUtcNow())!;
        host.Clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        await Task.Delay(TimeSpan.FromMilliseconds(1400));
        Assert.AreEqual(0, store.Sweep());
        Assert.IsNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Failed_sweep_logs_only_fixed_fields_and_retries_without_reviving_expired_drafts()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        var failing = new FailingSweep(store);
        var logger = new SweepLogger();
        using var sweeper = new PdfDraftSweeper(failing, logger);
        await sweeper.StartAsync(default);
        try
        {
            Assert.AreEqual(1, await failing.Retried.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(sweeper.ExecuteTask!.IsCompleted);
            Assert.IsNull(store.Get("trip", draft.Id));
            Assert.AreEqual(1, logger.Entries.Count);
            var entry = logger.Entries.Single();
            Assert.AreEqual(LogLevel.Warning, entry.Level);
            Assert.AreEqual("pdf_import.sweep", entry.Operation);
            Assert.AreEqual("failed", entry.Outcome);
            Assert.IsTrue(Observability.AllowedTag("operation", entry.Operation));
            Assert.IsTrue(Observability.AllowedTag("outcome", entry.Outcome));
            Assert.IsNull(entry.Exception);
            Assert.IsFalse(entry.Message.Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        }
        finally { await sweeper.StopAsync(default); }
    }

    [TestMethod]
    public async Task Azure_endpoint_requires_server_gate_and_maps_provider_failures()
    {
        var handler = new FakeHandler();
        var fake = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } }), new FakeCredential());
        await using var host = await Host.Start(azure: true, real: false, provider: fake);
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic";
        var pdf = PdfFixtures.Document([["Category: flight"]]);
        var denied = await host.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        await using var unapproved = await Host.Start(azure: true, real: true, provider: fake);
        var unapprovedOwner = await unapproved.Bootstrap();
        var unapprovedResponse = await unapproved.Send("POST", $"/api/v1/trips/{unapprovedOwner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", unapprovedOwner, pdf);
        Assert.AreEqual(HttpStatusCode.BadRequest, unapprovedResponse.StatusCode);
        StringAssert.Contains(await unapprovedResponse.Content.ReadAsStringAsync(), "pdf_provider_retention_unapproved");
        Assert.AreEqual(0, handler.Calls);
        await using var approved = await Host.Start(azure: true, real: true, retention: true, provider: fake);
        owner = await approved.Bootstrap();
        path = $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic";
        Assert.AreEqual(HttpStatusCode.Created, (await approved.Send("POST", path, owner, pdf)).StatusCode);
        handler.Failure = "rejected";
        var rejected = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
        handler.Failure = "malformed";
        var malformed = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, malformed.StatusCode);
        handler.Failure = "status";
        var status = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, status.StatusCode);
        handler.Failure = "oversized";
        var oversized = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, oversized.StatusCode);
        handler.Failure = "failed";
        var failed = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        handler.Failure = "redirect";
        var redirect = await approved.Send("POST", path, owner, pdf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, redirect.StatusCode);
        handler.Failure = "timeout";
        fake = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } }), new FakeCredential(), TimeSpan.FromMilliseconds(100));
        var timeout = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await fake.Read(pdf, default));
        Assert.AreEqual(503, timeout.Status);
    }

    [TestMethod]
    public async Task Azure_draft_is_not_created_when_owner_role_is_lost_during_extraction()
    {
        var handler = new FakeHandler();
        var fake = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } }), new FakeCredential());
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: fake);
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var user = (await Body(await host.Send("GET", "/api/v1/auth/session", editor))).GetProperty("userId").GetString()!;
        var memberPath = $"/api/v1/trips/{owner.Trip}/members/{user}";
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", memberPath, owner, JsonContent.Create(new { role = "owner" }))).StatusCode);
        var demoted = false;
        handler.OnPost = async () =>
        {
            var response = await host.Send("PUT", memberPath, owner, JsonContent.Create(new { role = "editor" }));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            demoted = true;
        };
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var response = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", editor, pdf);
        Assert.IsTrue(demoted);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.AreEqual(0, host.Store.Sweep());
    }

    [TestMethod]
    public void Pdf_configuration_rejects_invalid_endpoints_and_real_gate_without_azure()
    {
        var validator = new TravelOptionsValidator(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" }, new ConfigurationBuilder().Build());
        foreach (var endpoint in new string?[] { null, "http://pdf.test", "https://user@pdf.test", "https://pdf.test/path", "https://pdf.test?query=1", "https://pdf.test/#fragment" })
            Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureEnabled = true, AzureEndpoint = endpoint } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AllowOwnerApprovedRealDocuments = true } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureRetentionApproved = true } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } }).Succeeded);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class Host(WebApplication app, TestGateway gateway, TestClock clock, HttpClient client) : IAsyncDisposable
    {
        public TestGateway Gateway { get; } = gateway;
        public TestClock Clock { get; } = clock;
        public PdfDraftStore Store => app.Services.GetRequiredService<PdfDraftStore>();

        public static async Task<Host> Start(bool azure = false, bool real = false, bool retention = false, AzurePdfLayoutProvider? provider = null, HttpMessageHandler? tripItHandler = null)
        {
            var gateway = new TestGateway();
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            if (azure) builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:PdfImport:AzureEnabled"] = "true", ["Travel:PdfImport:AzureEndpoint"] = "https://pdf.test",
                ["Travel:PdfImport:AllowOwnerApprovedRealDocuments"] = real ? "true" : "false",
                ["Travel:PdfImport:AzureRetentionApproved"] = retention ? "true" : "false"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            if (provider is not null) { builder.Services.RemoveAll<AzurePdfLayoutProvider>(); builder.Services.AddSingleton(provider); }
            if (tripItHandler is not null) builder.Services.AddHttpClient<TripItClient>().ConfigurePrimaryHttpMessageHandler(() => tripItHandler);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, clock, app.GetTestClient());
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
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, JsonContent.Create(new { tripId = owner.Trip, role })));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, JsonContent.Create(new { token = invite.GetProperty("token").GetString(), displayName = "Synthetic " + role }));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return await Auth(response);
        }

        public Task<HttpResponseMessage> Send(string method, string path, Session? session, byte[] body, string type = "application/pdf", bool csrf = true) =>
            Send(method, path, session, new ByteArrayContent(body) { Headers = { ContentType = new(type) } }, csrf);

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session, HttpContent? content = null, bool csrf = true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                if (csrf) request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            return await client.SendAsync(request);
        }

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); Gateway.Dispose(); }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("fixture-token", DateTimeOffset.MaxValue);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class FailingSweep(PdfDraftStore store) : IPdfDraftSweep
    {
        private int calls;
        private readonly TaskCompletionSource<int> retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Retried => retried.Task;

        public int Sweep()
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("PRIVATE-SENTINEL");
            var removed = store.Sweep();
            retried.TrySetResult(removed);
            return removed;
        }
    }

    private sealed class SweepLogger : ILogger<PdfDraftSweeper>
    {
        public List<(LogLevel Level, string? Operation, string? Outcome, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
            lock (Entries) Entries.Add((logLevel, fields.GetValueOrDefault("Operation")?.ToString(), fields.GetValueOrDefault("Outcome")?.ToString(),
                formatter(state, exception), exception));
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public bool Unsafe { get; set; }
        public string? Failure { get; set; }
        public string? Layout { get; set; }
        public Func<Task>? OnPost { get; set; }
        public int Calls { get; private set; }
        public Uri? Request { get; private set; }
        public System.Net.Http.Headers.AuthenticationHeaderValue? Authorization { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization;
            if (request.Method == HttpMethod.Post)
            {
                Request = request.RequestUri;
                if (OnPost is not null) await OnPost();
                if (Failure == "rejected") return new HttpResponseMessage(HttpStatusCode.BadRequest);
                if (Failure == "redirect") return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new("https://external.test") } };
                var response = new HttpResponseMessage(HttpStatusCode.Accepted);
                response.Headers.Add("Operation-Location", Unsafe ? "https://external.test/result" : Failure == "malformed" ? "not a uri" : "https://pdf.test/result");
                return response;
            }
            if (Failure == "timeout") { await Task.Delay(Timeout.Infinite, cancellationToken); return new HttpResponseMessage(HttpStatusCode.OK); }
            if (Failure == "oversized") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 2_097_153)) };
            if (Failure == "status") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":42}""") };
            if (Failure == "failed") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"failed"}""") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                Layout ?? """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":2,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""") };
        }
    }
}

public static class PdfFixtures
{
    public static byte[] Document(string[][] pages, bool encrypted = false, bool table = false, bool compressed = false)
    {
        var objects = new List<string> { "", "<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        var pageIds = new List<int>();
        foreach (var lines in pages)
        {
            var page = objects.Count;
            var content = page + 1;
            pageIds.Add(page);
            var commands = new StringBuilder("BT /F1 12 Tf 40 740 Td\n");
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (table && index % 2 == 1)
                    commands.Append("100 0 Td\n");
                commands.Append('(').Append(line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj\n");
                commands.Append(table && index % 2 == 0 ? "\n" : table ? " -100 -18 Td\n" : " 0 -18 Td\n");
            }
            commands.Append("ET");
            var stream = commands.ToString();
            var streamBytes = Encoding.ASCII.GetBytes(stream);
            if (compressed)
            {
                using var target = new MemoryStream();
                using (var zlib = new ZLibStream(target, CompressionLevel.SmallestSize, leaveOpen: true)) zlib.Write(streamBytes);
                streamBytes = target.ToArray();
            }
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {content} 0 R >>");
            objects.Add($"<< /Length {streamBytes.Length}{(compressed ? " /Filter /FlateDecode" : "")} >>\nstream\n{Encoding.Latin1.GetString(streamBytes)}\nendstream");
        }
        objects[2] = $"<< /Type /Pages /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] /Count {pages.Length} >>";
        var encryption = 0;
        if (encrypted)
        {
            encryption = objects.Count;
            objects.Add($"<< /Filter /Standard /V 1 /R 2 /O <{new string('0', 64)}> /U <{new string('0', 64)}> /P -4 >>");
        }
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("%PDF-1.7\n"));
        var offsets = new List<int> { 0 };
        for (var index = 1; index < objects.Count; index++)
        {
            offsets.Add(bytes.Count);
            bytes.AddRange(Encoding.Latin1.GetBytes($"{index} 0 obj\n{objects[index]}\nendobj\n"));
        }
        var xref = bytes.Count;
        bytes.AddRange(Encoding.ASCII.GetBytes($"xref\n0 {objects.Count}\n0000000000 65535 f \n"));
        foreach (var offset in offsets.Skip(1))
            bytes.AddRange(Encoding.ASCII.GetBytes($"{offset:D10} 00000 n \n"));
        bytes.AddRange(Encoding.ASCII.GetBytes($"trailer\n<< /Size {objects.Count} /Root 1 0 R{(encrypted ? $" /Encrypt {encryption} 0 R" : "")} >>\nstartxref\n{xref}\n%%EOF\n"));
        return bytes.ToArray();
    }
}
