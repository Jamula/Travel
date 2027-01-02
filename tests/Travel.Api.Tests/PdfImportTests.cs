using System.Collections.Concurrent;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;
using UglyToad.PdfPig.Tokens;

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
    public async Task Import_privacy_denies_non_owners_and_drops_private_text()
    {
        var logs = new List<string>();
        var samples = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.pdf_import.", StringComparison.Ordinal))
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => samples.Add(string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => samples.Add(string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))));
        listener.Start();
        await using var host = await Host.Start(logs: logs);
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var viewer = await host.Member(owner, "viewer");
        var separate = await host.Send("POST", "/api/v1/trips", editor, JsonContent.Create(new { title = "Separate trip", slug = "separate-trip" }));
        Assert.AreEqual(HttpStatusCode.Created, separate.StatusCode, await separate.Content.ReadAsStringAsync());
        var other = (await Body(separate)).GetProperty("id").GetString()!;
        var otherOwner = editor with { Trip = other };
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY123",
            "Booking reference: BOOKING-SENTINEL", "Passenger: PRIVATE-SENTINEL", "Token: synthetic-provider-token"]]);
        var uploadPath = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", uploadPath, null, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", uploadPath, editor, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", uploadPath, viewer, pdf)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{other}/imports/pdf", owner, pdf)).StatusCode);
        var before = (await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/documents", owner))).GetProperty("documents").GetArrayLength();
        var upload = await host.Send("POST", uploadPath, owner, pdf);
        Assert.AreEqual(HttpStatusCode.Created, upload.StatusCode, await upload.Content.ReadAsStringAsync());
        var draft = await Body(upload);
        var id = draft.GetProperty("id").GetString()!;
        var raw = draft.GetRawText();
        Assert.AreEqual("SIN", draft.GetProperty("candidates")[0].GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("name").GetString() == "origin").GetProperty("value").GetString());
        AssertNoPrivate(raw);
        var path = $"{uploadPath}/{id}";
        var otherPath = $"/api/v1/trips/{other}/imports/pdf/{id}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path, editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path, otherOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, otherOwner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", otherPath, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", otherPath, otherOwner)).StatusCode);
        var documents = await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/documents", viewer));
        Assert.AreEqual(before, documents.GetProperty("documents").GetArrayLength());
        AssertNoPrivate(documents.GetRawText());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/documents/pdf-import/metadata", editor)).StatusCode);
        var receipt = await Body(await host.Send("DELETE", path, owner));
        CollectionAssert.AreEquivalent(new[] { "id", "draftId", "state", "expiresAt" }, receipt.EnumerateObject().Select(item => item.Name).ToArray());
        Assert.AreEqual("deleted", receipt.GetProperty("state").GetString());
        AssertNoPrivate(receipt.GetRawText());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", path, owner)).StatusCode);
        var expiring = await Body(await host.Send("POST", uploadPath, owner, pdf));
        AssertNoPrivate(expiring.GetRawText());
        host.Clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        var expired = await host.Send("GET", $"{uploadPath}/{expiring.GetProperty("id").GetString()}", owner);
        Assert.AreEqual(HttpStatusCode.NotFound, expired.StatusCode);
        AssertNoPrivate(await expired.Content.ReadAsStringAsync());
        var persisted = string.Join("\n", host.Gateway.Statements);
        AssertNoPrivate(persisted);
        Assert.IsFalse(persisted.Contains("pdf", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(samples.Count > 0);
        Assert.IsTrue(samples.All(sample => sample.Split(' ').All(tag => tag.StartsWith("operation=", StringComparison.Ordinal) || tag.StartsWith("outcome=", StringComparison.Ordinal))));
        Assert.IsTrue(samples.All(AssertNoPrivate));
        Assert.IsTrue(logs.All(AssertNoPrivate));
    }

    [TestMethod]
    public void Captured_logs_include_structured_state_and_full_exception_text()
    {
        var logs = new List<string>();
        ILogger logger = new CapturingLogger(logs).CreateLogger("privacy");
        var state = new KeyValuePair<string, object?>[] { new("booking", "BOOKING-SENTINEL") };
        var error = new InvalidOperationException("outer", new InvalidOperationException("PRIVATE-SENTINEL"));
        logger.Log(LogLevel.Error, new EventId(1, "pdf.import"), state, error, static (_, _) => "redacted");
        using (logger.BeginScope(new Dictionary<string, object?> { ["token"] = "synthetic-provider-token" })) { }
        Assert.IsTrue(logs.Contains("redacted"));
        Assert.IsTrue(logs.Any(line => line.Contains("booking=BOOKING-SENTINEL", StringComparison.Ordinal)));
        Assert.IsTrue(logs.Any(line => line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal) && line.Contains("PRIVATE-SENTINEL", StringComparison.Ordinal) && line.Contains("outer", StringComparison.Ordinal)));
        Assert.IsTrue(logs.Any(line => line.Contains("token=synthetic-provider-token", StringComparison.Ordinal)));
    }

    private static bool AssertNoPrivate(string value)
    {
        Assert.IsFalse(value.Contains("BOOKING-SENTINEL", StringComparison.Ordinal));
        Assert.IsFalse(value.Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        Assert.IsFalse(value.Contains("synthetic-provider-token", StringComparison.Ordinal));
        return true;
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
    [DoNotParallelize]
    public async Task Handler_owned_upload_buffers_are_cleared_on_every_exit()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var seen = new List<byte[]>();
        PdfImportPolicy.ObserveAllocated = seen.Add;
        try
        {
            seen.Clear();
            var created = await host.Send("POST", path, owner, PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
            AssertCleared(seen, content: true);

            seen.Clear();
            var header = await host.Send("POST", path, owner, Encoding.ASCII.GetBytes("not-a-pdf"));
            Assert.AreEqual(HttpStatusCode.BadRequest, header.StatusCode);
            AssertCleared(seen, content: true);

            seen.Clear();
            var oversized = await host.Send("POST", path, owner, new UnmeasuredContent(PdfImportPolicy.MaxBytes + 1, "application/pdf"));
            Assert.AreEqual(HttpStatusCode.BadRequest, oversized.StatusCode);
            StringAssert.Contains(await oversized.Content.ReadAsStringAsync(), "pdf_too_large");
            AssertCleared(seen, content: false);

            seen.Clear();
            var corrupt = await host.Send("POST", path, owner, Encoding.ASCII.GetBytes("%PDF-1.7\ninvalid"));
            Assert.AreEqual(HttpStatusCode.BadRequest, corrupt.StatusCode);
            AssertCleared(seen, content: true);

            seen.Clear();
            using var cancel = new CancellationTokenSource();
            var allocated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PdfImportPolicy.ObserveAllocated = buffer =>
            {
                seen.Add(buffer);
                if (buffer.Length == PdfImportPolicy.MaxBytes) allocated.TrySetResult();
            };
            var slow = new HoldContent("%PDF-"u8.ToArray(), new TaskCompletionSource().Task, "application/pdf");
            var pending = host.Send("POST", path, owner, slow, token: cancel.Token);
            await allocated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await pending);
            AssertCleared(seen, content: false);
        }
        finally
        {
            PdfImportPolicy.ObserveAllocated = null;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Third_upload_does_not_allocate_until_a_slot_is_free()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var seen = new List<byte[]>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PdfImportPolicy.ObserveAllocated = buffer =>
        {
            int reserved;
            lock (seen)
            {
                seen.Add(buffer);
                reserved = seen.Count(item => item.Length == PdfImportPolicy.MaxBytes);
            }
            if (reserved == 1) first.TrySetResult();
            if (reserved == 2) second.TrySetResult();
        };
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThird = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var one = host.Send("POST", path, owner, new HoldContent(pdf, releaseFirst.Task, "application/pdf"));
            var two = host.Send("POST", path, owner, new HoldContent(pdf, releaseSecond.Task, "application/pdf"));
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var three = host.Send("POST", path, owner, new HoldContent(pdf, releaseThird.Task, "application/pdf"));
            await Task.Delay(200);
            lock (seen) Assert.AreEqual(2, seen.Count(item => item.Length == PdfImportPolicy.MaxBytes));
            releaseFirst.TrySetResult();
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                lock (seen) if (seen.Count(item => item.Length == PdfImportPolicy.MaxBytes) == 3) break;
                await Task.Delay(20);
            }
            lock (seen) Assert.AreEqual(3, seen.Count(item => item.Length == PdfImportPolicy.MaxBytes));
            releaseSecond.TrySetResult();
            releaseThird.TrySetResult();
            Assert.AreEqual(HttpStatusCode.Created, (await one).StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, (await two).StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, (await three).StatusCode);
            lock (seen) Assert.IsTrue(seen.All(buffer => buffer.All(value => value == 0)));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            releaseThird.TrySetResult();
            PdfImportPolicy.ObserveAllocated = null;
        }
    }

    private static void AssertCleared(List<byte[]> seen, bool content)
    {
        Assert.IsTrue(seen.Any(buffer => buffer.Length == PdfImportPolicy.MaxBytes), "storage");
        Assert.IsTrue(seen.Any(buffer => buffer.Length == 8192), "chunk");
        Assert.AreEqual(content, seen.Any(buffer => buffer.Length is not PdfImportPolicy.MaxBytes and not 8192), "content");
        Assert.IsTrue(seen.All(buffer => buffer.All(value => value == 0)));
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
        var handler = new FakeHandler { Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":2,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""" };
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
    public async Task Azure_table_headers_carry_to_the_value_page()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                  {"pageNumber":1,"lines":[
                    {"content":"Category","polygon":[0,10,2,10,2,11,0,11]},
                    {"content":"Origin","polygon":[3,10,5,10,5,11,3,11]},
                    {"content":"Destination","polygon":[6,10,8,10,8,11,6,11]}]},
                  {"pageNumber":2,"lines":[
                    {"content":"flight","polygon":[0,0,2,0,2,1,0,1]},
                    {"content":"SIN","polygon":[3,0,5,0,5,1,3,1]},
                    {"content":"JFK","polygon":[6,0,8,0,8,1,6,1]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1,"polygon":[0,10,2,10,2,11,0,11]}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1,"polygon":[3,10,5,10,5,11,3,11]}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1,"polygon":[6,10,8,10,8,11,6,11]}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":2,"polygon":[0,0,2,0,2,1,0,1]}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2,"polygon":[3,0,5,0,5,1,3,1]}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2,"polygon":[6,0,8,0,8,1,6,1]}]}
                  ]}]}}
                """
        };
        var pages = await ReadLayout(handler);
        Assert.AreEqual(2, pages.Length);
        Assert.IsFalse(pages[1].Lines.Contains("flight"));
        var flight = PdfCandidates.Extract(pages).Single();
        Assert.AreEqual("flight", flight.Type);
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flight.Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual(2, flight.Fields.Single(field => field.Name == "origin").Evidence?.Page);
        Assert.AreEqual("Origin: SIN", flight.Fields.Single(field => field.Name == "origin").Evidence?.Text);
    }

    [TestMethod]
    public async Task Azure_alternating_label_rows_are_values_not_headers()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category","spans":[{"offset":0,"length":8}]},
                    {"content":"flight","spans":[{"offset":9,"length":6}]},
                    {"content":"Origin","spans":[{"offset":16,"length":6}]},
                    {"content":"SIN","spans":[{"offset":23,"length":3}]},
                    {"content":"Destination","spans":[{"offset":27,"length":11}]},
                    {"content":"JFK","spans":[{"offset":39,"length":3}]},
                    {"content":"Notes"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":9,"length":6}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":16,"length":6}]},
                    {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":23,"length":3}]},
                    {"rowIndex":0,"columnIndex":4,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":27,"length":11}]},
                    {"rowIndex":0,"columnIndex":5,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":39,"length":3}]}
                  ]}]}}
                """
        };
        var pages = await ReadLayout(handler);
        Assert.IsTrue(pages[0].Lines.Contains("Notes"));
        Assert.IsFalse(pages[0].Lines.Contains("Category"));
        var flight = PdfCandidates.Extract(pages).Single();
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flight.Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual(1, flight.Fields.Single(field => field.Name == "destination").Evidence?.Page);
    }

    [TestMethod]
    public async Task Azure_repeated_bookings_use_cell_spans_and_keep_unrelated_lines()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Origin SIN","spans":[{"offset":0,"length":10}]},
                    {"content":"Destination","spans":[{"offset":11,"length":11}]},
                    {"content":"JFK","spans":[{"offset":23,"length":3}]},
                    {"content":"Category","spans":[{"offset":100,"length":8}]},
                    {"content":"flight","spans":[{"offset":109,"length":6}]},
                    {"content":"Origin","spans":[{"offset":120,"length":6}]},
                    {"content":"JFK","spans":[{"offset":127,"length":3}]},
                    {"content":"Destination","spans":[{"offset":131,"length":11}]},
                    {"content":"NRT","spans":[{"offset":143,"length":3}]},
                    {"content":"Origin","spans":[{"offset":200,"length":6}]},
                    {"content":"PRIVATE-SENTINEL","spans":[{"offset":300,"length":16}]}]}],
                  "tables":[
                    {"cells":[
                      {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                      {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                      {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                      {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":7,"length":3}]},
                      {"rowIndex":1,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":11,"length":11}]},
                      {"rowIndex":1,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":23,"length":3}]}
                    ]},
                    {"cells":[
                      {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":8}]},
                      {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":109,"length":6}]},
                      {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":120,"length":6}]},
                      {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":127,"length":3}]},
                      {"rowIndex":1,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":131,"length":11}]},
                      {"rowIndex":1,"columnIndex":3,"content":"NRT","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":143,"length":3}]},
                      {"rowIndex":1,"columnIndex":4,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":300,"length":16}]},
                      {"rowIndex":1,"columnIndex":5,"content":"PRIVATE-SENTINEL","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":300,"length":16}]}
                    ]}]}}
                """
        };
        var pages = await ReadLayout(handler);
        Assert.IsFalse(pages[0].Lines.Contains("Origin SIN"));
        Assert.AreEqual(1, pages[0].Lines.Count(line => line == "Origin"));
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        var flights = PdfCandidates.Extract(pages);
        Assert.AreEqual(2, flights.Length);
        Assert.AreEqual("SIN", flights[0].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flights[0].Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual("JFK", flights[1].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("NRT", flights[1].Fields.Single(field => field.Name == "destination").Value);
        Assert.IsFalse(JsonSerializer.Serialize(flights).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        Assert.AreEqual(1, pages[0].Lines.Count(line => line == "Origin: SIN"));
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
        var pages = await ReadLayout(handler);
        Assert.IsFalse(PdfCandidates.Extract(pages).Single().Fields.Any(field => field.Name == "origin"));
        handler.Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]}],"tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","spans":"bad"},{"rowIndex":0,"columnIndex":1,"content":"SIN"}]}]}}""";
        var skipped = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(handler));
        Assert.AreEqual("pdf_provider_unavailable", skipped.Code);
        foreach (var spans in new[] { "\"bad\"", """[{"offset":-1,"length":3}]""", """[{"offset":0}]""" })
        {
            handler.Layout = "{\"status\":\"succeeded\",\"analyzeResult\":{\"pages\":[{\"pageNumber\":1,\"lines\":[{\"content\":\"Origin\",\"spans\":[{\"offset\":0,\"length\":6}]}]}],\"tables\":[{\"cells\":[{\"rowIndex\":0,\"columnIndex\":0,\"content\":\"Origin\",\"boundingRegions\":[{\"pageNumber\":1}],\"spans\":" + spans + "},{\"rowIndex\":0,\"columnIndex\":1,\"content\":\"SIN\",\"boundingRegions\":[{\"pageNumber\":1}]}]}]}}";
            var malformed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(handler));
            Assert.AreEqual("pdf_provider_unavailable", malformed.Code);
        }
        handler.Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]}],"tables":{}}}""";
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(handler));
        Assert.AreEqual(503, failure.Status);
        Assert.AreEqual("pdf_provider_unavailable", failure.Code);
    }

    [TestMethod]
    public void Recognized_labels_are_not_invented_as_field_values()
    {
        var candidates = PdfCandidates.Extract([new(1, ["Category: flight", "Origin:", "Flight number: XY123", "Destination:", "Flight number", "XY123",
            "Category:", "lodging", "Property:", "Synthetic Hotel"])]);
        var flight = candidates[0];
        Assert.AreEqual("XY123", flight.Fields.Single(field => field.Name == "flightNumber").Value);
        Assert.IsFalse(flight.Fields.Any(field => field.Name is "origin" or "destination"));
        Assert.AreEqual("lodging", candidates[1].Type);
        Assert.AreEqual("Synthetic Hotel", candidates[1].Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(flight.Fields.Any(field => field.Name == "origin" || field.Name == "destination"));
    }

    [TestMethod]
    public async Task Azure_retention_approval_blocks_provider_calls()
    {
        var handler = new FakeHandler();
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
        Assert.AreEqual("pdf_provider_retention_unapproved", failure.Code);
        Assert.AreEqual(0, handler.Calls);
        Assert.IsFalse(failure.Message.Contains("fixture-token", StringComparison.Ordinal));
        await using var host = await Host.Start(azure: true, real: true, retention: false, provider: provider);
        var owner = await host.Bootstrap();
        var denied = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        StringAssert.Contains(await denied.Content.ReadAsStringAsync(), "pdf_provider_retention_unapproved");
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    public async Task Owner_loss_during_extraction_does_not_store_a_draft()
    {
        var handler = new FakeHandler();
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider);
        var owner = await host.Bootstrap();
        handler.OnResponse = async () => await host.Gateway.Query("UPDATE trip_members SET role='viewer' WHERE role='owner'", [], default);
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN", "Destination: JFK", "Flight number: XY123"]]);
        handler.Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""";
        var denied = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner, pdf);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        Assert.IsFalse((await denied.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.IsTrue(handler.Calls > 0);
    }

    [TestMethod]
    public async Task Owner_loss_before_azure_does_not_send_the_document()
    {
        var handler = new FakeHandler();
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        var local = new RevokingLocal();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider, local: local);
        local.Gateway = host.Gateway;
        var owner = await host.Bootstrap();
        var denied = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        Assert.AreEqual(0, host.Store.Count);
    }

    [TestMethod]
    public async Task Pre_send_authorization_rejects_without_posting_the_document()
    {
        var handler = new FakeHandler();
        TestGateway? gateway = null;
        PdfDraftStore? store = null;
        var credential = new DemotingCredential(() => gateway!, () => store!, "viewer");
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), credential);
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider);
        gateway = host.Gateway;
        store = host.Store;
        var owner = await host.Bootstrap();
        var denied = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        Assert.IsFalse((await denied.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));

        credential.Mode = "missing";
        await host.Gateway.Query("UPDATE trip_members SET role='owner' WHERE role='viewer'", [], default);
        var missing = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual(0, handler.Calls);

        credential.Mode = "fail";
        await host.Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) SELECT t.id, s.user_id, 'owner', t.created_at FROM trips t JOIN sessions s ON s.revoked_at IS NULL WHERE NOT EXISTS (SELECT 1 FROM trip_members m WHERE m.trip_id=t.id AND m.user_id=s.user_id)", [], default);
        var ownerUser = (await host.Gateway.Query("SELECT user_id FROM sessions WHERE revoked_at IS NULL", [], default)).First!.Value.Text("user_id");
        var second = host.Store.Pin(owner.Trip, ownerUser, "other-session");
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "unavailable");
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("pdf_provider_unavailable", StringComparison.Ordinal));
        Assert.IsTrue(host.Store.Admit(owner.Trip, [], [], host.Clock.GetUtcNow(), second).Superseded);

        credential.Mode = "pin";
        host.Store.Unpin(owner.Trip, ownerUser, second);
        var superseded = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.Conflict, superseded.StatusCode);
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    public async Task Internal_pre_send_timeout_fences_other_uploads()
    {
        var handler = new FakeHandler();
        var credential = new FakeCredential();
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), credential);
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider);
        var owner = await host.Bootstrap();
        var user = (await host.Gateway.Query("SELECT user_id FROM sessions WHERE revoked_at IS NULL", [], default)).First!.Value.Text("user_id");
        var second = host.Store.Pin(owner.Trip, user, "other");
        var failed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => provider.Read([1], default, token =>
        {
            host.Store.PurgeIfCurrent(owner.Trip, user, second);
            throw new OperationCanceledException(token);
        }));
        Assert.AreEqual("pdf_provider_unavailable", failed.Code);
        host.Store.PurgeIfCurrent(owner.Trip, user, second);
        Assert.IsTrue(host.Store.Admit(owner.Trip, [], [], host.Clock.GetUtcNow(), second).Superseded);
    }

    [TestMethod]
    public async Task Azure_cell_spanning_pages_is_rejected()
    {
        var handler = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Origin"}]},{"pageNumber":2,"lines":[{"content":"SIN"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1},{"pageNumber":2}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        };
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(handler));
        Assert.AreEqual("pdf_unsupported_layout", failure.Code);
        Assert.AreEqual(422, failure.Status);
    }

    [TestMethod]
    public async Task Upload_logs_omit_private_document_text()
    {
        var logs = new CaptureLoggerProvider();
        await using var host = await Host.Start(logger: logs);
        var owner = await host.Bootstrap();
        var bad = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, Encoding.UTF8.GetBytes("PRIVATE-SENTINEL"), "text/plain");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        var uploadLogs = logs.Messages.ToArray();
        Assert.IsTrue(uploadLogs.Any(message => message.Contains("trip.pdf_import", StringComparison.Ordinal)), string.Join(" | ", uploadLogs));
        Assert.IsFalse(string.Join("\n", uploadLogs).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Failed_sweep_logs_only_fixed_fields_and_retries_without_reviving_expired_drafts()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        clock.Advance(TimeSpan.FromMinutes(PdfImportPolicy.RetentionMinutes));
        var failing = new FailingThenRealSweep(store);
        var logs = new CaptureLoggerProvider();
        var sweeper = new PdfDraftSweeper(failing, logs.CreateLogger<PdfDraftSweeper>());
        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            Assert.IsTrue(await failing.Retried.Task.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.IsNull(store.Get("trip", draft.Id));
            var sweepLogs = logs.Messages.ToArray();
            Assert.IsTrue(sweepLogs.Any(message => message.Contains("pdf_import.sweep", StringComparison.Ordinal) && message.Contains("failed", StringComparison.Ordinal)));
            Assert.IsFalse(string.Join("\n", sweepLogs).Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        }
        finally { await sweeper.StopAsync(CancellationToken.None); }
    }

    [TestMethod]
    public async Task Sweep_cancellation_is_not_logged_as_a_cleanup_failure()
    {
        var cancelling = new CancellingSweep();
        var logs = new CaptureLoggerProvider();
        var sweeper = new PdfDraftSweeper(cancelling, logs.CreateLogger<PdfDraftSweeper>());
        await sweeper.StartAsync(CancellationToken.None);
        Assert.IsTrue(await cancelling.Entered.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        await sweeper.StopAsync(CancellationToken.None);
        Assert.IsFalse(logs.Messages.Any(message => message.Contains("pdf_import.sweep", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Local_page_with_too_many_rows_is_rejected()
    {
        var lines = Enumerable.Range(0, 401).Select(index => $"R{index}").ToArray();
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () =>
            await new LocalPdfLayoutProvider().Read(PdfFixtures.Document([lines], leading: 4, pageHeight: 2000), default));
        Assert.AreEqual("pdf_too_complex", failure.Code);
    }

    [TestMethod]
    public async Task Table_regions_ignore_a_degenerate_box_and_ambiguous_header_text()
    {
        var pages = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category","polygon":[1,1,20,1,20,8,1,8]},
                    {"content":"Category"},
                    {"content":"Notes","polygon":[1,1,2,true,3,3,4,4]},
                    {"content":"lodging","polygon":[0,0,0,0,0,0,0,0]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1,"polygon":[1,1,20,1,20,8,1,8]}]},
                    {"rowIndex":1,"columnIndex":0,"content":"lodging","boundingRegions":[{"pageNumber":1,"polygon":[1,10,20,10,20,18,1,18]}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(pages[0].Lines.Contains("Category"));
        Assert.IsTrue(pages[0].Lines.Contains("Notes"));
        Assert.IsTrue(pages[0].Lines.Contains("lodging"));
    }

    [TestMethod]
    public async Task Visible_rejections_cover_unsafe_provider_and_capacity_paths()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var classified = await host.Send("POST", path + "?ownerApproved=true", owner, PdfFixtures.Document([["Category: flight"]]));
        Assert.AreEqual(HttpStatusCode.BadRequest, classified.StatusCode);
        StringAssert.Contains(await classified.Content.ReadAsStringAsync(), "invalid_pdf_mode");
        var header = await host.Send("POST", path, owner, Encoding.ASCII.GetBytes("not-a-pdf"));
        Assert.AreEqual(HttpStatusCode.BadRequest, header.StatusCode);
        StringAssert.Contains(await header.Content.ReadAsStringAsync(), "invalid_pdf");
        var encrypted = await host.Send("POST", path, owner, PdfFixtures.Document([["Category: flight"]], encrypted: true));
        Assert.AreEqual(HttpStatusCode.BadRequest, encrypted.StatusCode);
        StringAssert.Contains(await encrypted.Content.ReadAsStringAsync(), "pdf_encrypted");
        for (var index = 0; index < PdfDraftStore.Capacity; index++) Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var full = await host.Send("POST", path, owner, PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        StringAssert.Contains(await full.Content.ReadAsStringAsync(), "pdf_capacity");
        Assert.IsFalse((await full.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Azure_provider_failures_are_visible_and_do_not_leak_document_text()
    {
        var disabled = new AzurePdfLayoutProvider(new HttpClient(new FakeHandler()), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), new FakeCredential());
        var unavailable = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await disabled.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
        Assert.AreEqual("pdf_provider_disabled", unavailable.Code);
        foreach (var failure in new[] { "missing-operation", "duplicate-operation", "unbounded", "missing-analysis", "unknown-status", "canceled" })
        {
            var handler = new FakeHandler { Failure = failure };
            var provider = ApprovedProvider(handler);
            var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
            Assert.AreEqual(503, rejected.Status, failure);
            Assert.IsFalse(rejected.Message.Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
        }
        var running = new AzurePdfLayoutProvider(new HttpClient(new FakeHandler { Failure = "running" }), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), new FakeCredential(), TimeSpan.FromMilliseconds(300));
        var timedOut = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await running.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
        Assert.AreEqual("pdf_provider_unavailable", timedOut.Code);
        StringAssert.Contains(timedOut.Message, "timed out");
        foreach (var layout in new[]
        {
            """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1},{"pageNumber":1,"lines":[]}]}}""",
            """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":{"content":"Origin"}}]}}""",
            """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":""}]}]}}""",
            """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":0,"lines":[{"content":"Origin"}]}]}}"""
        })
        {
            var handler = new FakeHandler { Layout = layout };
            var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ApprovedProvider(handler).Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default));
            Assert.AreEqual("pdf_provider_unavailable", failure.Code);
        }
        var transport = new FakeHandler { Failure = "transport" };
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(transport));
        var owner = await host.Bootstrap();
        var transported = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, transported.StatusCode);
        StringAssert.Contains(await transported.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
        Assert.IsFalse((await transported.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Ownership_loss_purges_an_existing_draft_before_and_after_azure()
    {
        var handler = new FakeHandler();
        var local = new RevokingLocal();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler), local: local);
        local.Gateway = host.Gateway;
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var denied = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight"]]));
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        Assert.AreEqual(1, host.Store.Count);
        await host.Gateway.Query("UPDATE trip_members SET role='owner'", [], default);
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        handler.Failure = "rejected";
        handler.OnResponse = async () => await host.Gateway.Query("DELETE FROM trip_members", [], default);
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
        Assert.AreEqual(2, host.Store.Count);
        await host.Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) SELECT t.id, s.user_id, 'owner', t.created_at FROM trips t JOIN sessions s ON s.revoked_at IS NULL", [], default);
        handler.Failure = null;
        handler.OnResponse = async () => await host.Gateway.Query("DELETE FROM trip_members", [], default);
        var missing = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.IsFalse((await missing.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Provider_json_failure_and_local_complexity_are_rejected_safely()
    {
        var local = new ThrowingLocal();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(new FakeHandler()), local: local);
        var owner = await host.Bootstrap();
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
        var dense = string.Join(' ', Enumerable.Repeat("A", 10_001));
        var complex = await Assert.ThrowsExactlyAsync<PdfImportException>(async () =>
            await new LocalPdfLayoutProvider().Read(PdfFixtures.Document([[dense]]), default));
        Assert.AreEqual("pdf_too_complex", complex.Code);
    }

    [TestMethod]
    public void Local_filters_reject_unsupported_compression_and_accept_flate()
    {
        var filters = new BoundedPdfFilters();
        Assert.AreEqual(0, filters.GetFilters(new DictionaryToken(new Dictionary<NameToken, IToken>())).Count);
        var flate = filters.GetFilters(new DictionaryToken(new Dictionary<NameToken, IToken> { [NameToken.Filter] = NameToken.Create("FlateDecode") }));
        Assert.IsTrue(flate[0].IsSupported);
        var alias = filters.GetFilters(new DictionaryToken(new Dictionary<NameToken, IToken> { [NameToken.Filter] = new ArrayToken([NameToken.Create("Fl")]) }));
        Assert.AreEqual(1, alias.Count);
        Assert.ThrowsExactly<PdfImportException>(() => filters.GetFilters(new DictionaryToken(new Dictionary<NameToken, IToken> { [NameToken.Filter] = BooleanToken.True })));
        Assert.ThrowsExactly<PdfImportException>(() => filters.GetNamedFilters([NameToken.Create("ASCII85Decode")]));
        Assert.IsTrue(filters.GetAllFilters()[0].IsSupported);
    }

    [TestMethod]
    public async Task Table_edges_and_arrival_labels_do_not_invent_fields()
    {
        var pages = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Notes","spans":[{"offset":0,"length":5}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":19,"length":7}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":8}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":39,"length":5}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(pages[0].Lines.Contains("Notes"));
        var lodging = PdfCandidates.Extract(pages).Single(item => item.Type == "lodging");
        Assert.AreEqual("lodging", lodging.Type);
        Assert.AreEqual("Hotel", lodging.Fields.Single(field => field.Name == "property").Value);
        var arrival = PdfCandidates.Extract([new(1, ["Category: flight", "Arrival: 2027-04-02T11:00Z", "Origin: SIN"])]);
        Assert.AreEqual("2027-04-02T11:00:00Z", arrival[0].Fields.Single(field => field.Name == "endsAtUtc").Value);
    }

    [TestMethod]
    public async Task Table_reconstruction_keeps_row_identity_and_does_not_invent_fields()
    {
        var pages = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                    {"content":"Origin: SIN","spans":[{"offset":17,"length":11}]},
                    {"content":"Other note"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":24,"length":3}]},
                    {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":47,"length":3}]},
                    {"rowIndex":3,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":8}]},
                    {"rowIndex":3,"columnIndex":1,"content":"hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":69,"length":5}]},
                    {"rowIndex":3,"columnIndex":2,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":75,"length":9}]},
                    {"rowIndex":3,"columnIndex":3,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":85,"length":15}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(pages[0].Lines.Contains("Other note"));
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("Synthetic Person", StringComparison.Ordinal));
        var candidates = PdfCandidates.Extract(pages);
        Assert.AreEqual(2, candidates.Count(item => item.Type == "flight"));
        Assert.AreEqual("SIN", candidates[0].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", candidates[1].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("lodging", candidates.Last().Type);
        Assert.IsFalse(candidates.Last().Fields.Any(field => field.Name == "property"));
        var spanned = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":3,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"NRT","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var flights = PdfCandidates.Extract(spanned);
        Assert.AreEqual(2, flights.Length);
        Assert.AreEqual("JFK", flights[0].Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual("NRT", flights[1].Fields.Single(field => field.Name == "origin").Value);
        Assert.IsFalse(JsonSerializer.Serialize(flights).Contains("Synthetic Person", StringComparison.Ordinal));
        var unmatched = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual(1, PdfCandidates.Extract(unmatched).Length);
        var inline = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},{"content":"Origin: SIN","spans":[{"offset":17,"length":11}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":16}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Origin: SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":17,"length":11}]}
                  ]}]}}
                """
        });
        var preserved = PdfCandidates.Extract(inline).Single();
        Assert.AreEqual("flight", preserved.Type);
        Assert.AreEqual("SIN", preserved.Fields.Single(field => field.Name == "origin").Value);
        var boundary = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"cruise","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var separated = PdfCandidates.Extract([new(1, ["Category: flight"]), .. boundary]);
        Assert.IsFalse(separated[0].Fields.Any(field => field.Name == "destination" && field.Value == "JFK"));
        var gapped = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual(0, PdfCandidates.Extract(gapped).Length);
    }

    [TestMethod]
    public async Task Table_rows_keep_headers_identity_and_page_evidence()
    {
        var hotel = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"Later Name","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var lodging = PdfCandidates.Extract(hotel).Single(item => item.Type == "lodging");
        Assert.AreEqual("Synthetic Hotel", lodging.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(lodging).Contains("Later Name", StringComparison.Ordinal));
        var named = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Grand Plaza","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Later Name","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Grand Plaza", PdfCandidates.Extract([new(1, ["Category: lodging"]), .. named]).Single().Fields.Single(field => field.Name == "property").Value);
        var headed = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Property","spans":[{"offset":0,"length":8}]},{"content":"Passenger","spans":[{"offset":9,"length":9}]},{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":9,"length":9}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":15}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(headed[0].Lines.Contains("Property"));
        Assert.IsFalse(headed[0].Lines.Contains("Passenger"));
        Assert.AreEqual("Synthetic Hotel", PdfCandidates.Extract(headed).Single().Fields.Single(field => field.Name == "property").Value);
        var columnRouted = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"Flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":3,"content":"XY123","boundingRegions":[{"pageNumber":1}]}
                  ]},
                  {"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Check-in","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Departure","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"2027-04-02","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var flight = PdfCandidates.Extract(columnRouted).Single(item => item.Type == "flight");
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flight.Fields.Single(field => field.Name == "destination").Value);
        Assert.AreEqual("XY123", flight.Fields.Single(field => field.Name == "flightNumber").Value);
        Assert.IsTrue(columnRouted[0].Lines.Contains("Check-in: 2027-04-02"));
        Assert.IsFalse(columnRouted[0].Lines.Contains("Departure: 2027-04-02"));
        var paired = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":4,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":5,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":6,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":7,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var pairs = PdfCandidates.Extract(paired);
        Assert.AreEqual(2, pairs.Count(item => item.Type == "flight"));
        Assert.AreEqual("SIN", pairs[0].Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", pairs[1].Fields.Single(field => field.Name == "origin").Value);
        var split = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category","spans":[{"offset":0,"length":8}]},{"content":"flight","spans":[{"offset":9,"length":6}]},{"content":"SIN","spans":[{"offset":16,"length":3}]}]},
                    {"pageNumber":2,"lines":[{"content":"Notes","polygon":[0,0,2,0,2,1,0,1]},{"content":"JFK","polygon":[4,0,6,0,6,1,4,1]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1,"polygon":[0,0,2,0,2,1,0,1]}],"spans":[{"offset":9,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":16,"length":3}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2,"polygon":[4,0,6,0,6,1,4,1]}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Notes", split[1].Lines[0]);
        var continued = PdfCandidates.Extract(split).Single();
        Assert.AreEqual(1, continued.Fields.Single(field => field.Name == "category").Evidence?.Page);
        Assert.AreEqual(2, continued.Fields.Single(field => field.Name == "destination").Evidence?.Page);
        var spanned = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"NRT","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        });
        var spannedFlights = PdfCandidates.Extract(spanned);
        Assert.AreEqual(2, spannedFlights.Length);
        Assert.IsTrue(spannedFlights.All(item => item.Fields.Single(field => field.Name == "category").Evidence?.Page == 1));
        Assert.AreEqual("NRT", spannedFlights[1].Fields.Single(field => field.Name == "origin").Value);
        var passengerHeader = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Origin"},{"content":"Passenger"},{"content":"SIN","spans":[{"offset":20,"length":3}]},{"content":"Synthetic Person"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":24,"length":15}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("SIN", PdfCandidates.Extract([new(1, ["Category: flight"]), .. passengerHeader]).Single().Fields.Single(field => field.Name == "origin").Value);
        Assert.IsFalse(passengerHeader[0].Lines.Contains("Origin: Passenger"));
        var titled = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"XY123","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var routed = PdfCandidates.Extract([new(1, ["Category: flight"]), .. titled]).Single();
        Assert.AreEqual("SIN", routed.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("XY123", routed.Fields.Single(field => field.Name == "flightNumber").Value);
        Assert.IsFalse(JsonSerializer.Serialize(routed).Contains("Synthetic Person", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Upload_admission_limits_buffers_before_allocation()
    {
        var local = new BlockingLocal();
        await using var host = await Host.Start(local: local);
        var owner = await host.Bootstrap();
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var first = host.Send("POST", path, owner, pdf);
        var second = host.Send("POST", path, owner, pdf);
        Assert.IsTrue(await local.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        var third = host.Send("POST", path, owner, pdf);
        await Task.Delay(200);
        Assert.AreEqual(PdfImportPolicy.MaxConcurrentUploads, local.Entered);
        local.Release.TrySetResult(true);
        var responses = await Task.WhenAll(first, second, third);
        Assert.IsTrue(responses.All(response => response.StatusCode == HttpStatusCode.Created));
    }

    [TestMethod]
    public async Task Upload_queue_rejects_when_full_and_releases_after_blocking()
    {
        var local = new BlockingLocal();
        await using var host = await Host.Start(local: local);
        var owner = await host.Bootstrap();
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var active = new[] { host.Send("POST", path, owner, pdf), host.Send("POST", path, owner, pdf) };
        Task<HttpResponseMessage>[] queued = [];
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.IsTrue(await local.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            PdfImportPolicy.ObserveQueue = depth => { if (depth == PdfImportPolicy.MaxQueuedUploads) observed.TrySetResult(); };
            queued = Enumerable.Range(0, PdfImportPolicy.MaxQueuedUploads).Select(_ => host.Send("POST", path, owner, pdf)).ToArray();
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var rejected = await host.Send("POST", path, owner, pdf).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "pdf_capacity");
        }
        finally
        {
            PdfImportPolicy.ObserveQueue = null;
            local.Release.TrySetResult(true);
            await Task.WhenAll(active.Concat(queued));
        }
    }

    [TestMethod]
    public async Task Ownership_check_failure_purges_without_hiding_the_provider_error()
    {
        var seen = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name is "travel.pdf_import.count" or "travel.pdf_import.access.count")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            string? operation = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation") operation = tag.Value as string;
                if (tag.Key == "outcome") outcome = tag.Value as string;
            }
            if (operation is not null) seen.Add(instrument.Name + ":" + operation + ":" + outcome);
        });
        listener.Start();
        var handler = new FakeHandler { Failure = "rejected" };
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler));
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        handler.OnResponse = () => { host.Gateway.Available = false; return Task.CompletedTask; };
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.AreEqual(1, host.Store.Count);
        Assert.IsTrue(seen.Contains("travel.pdf_import.access.count:pdf_import.access:failed"));
        Assert.IsFalse(seen.Contains("travel.pdf_import.count:pdf_import:failed"));
        Assert.IsTrue(seen.Contains("travel.pdf_import.count:azure:pdf_provider_unavailable"));
    }

    [TestMethod]
    public async Task Transient_post_success_access_failure_still_purges_and_is_counted()
    {
        var seen = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name == "travel.pdf_import.access.count")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? operation = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation") operation = tag.Value as string;
                if (tag.Key == "outcome") outcome = tag.Value as string;
            }
            if (operation is not null) seen.Add(operation + ":" + outcome);
        });
        listener.Start();
        var handler = new FakeHandler();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler));
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        handler.OnResponse = () => { host.Gateway.FailNextQueries = 1; return Task.CompletedTask; };
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.AreEqual(1, host.Store.Count);
        Assert.IsTrue(seen.Contains("pdf_import.access:failed"));
    }

    [TestMethod]
    public async Task Pre_provider_access_failure_purges_and_records_unavailable()
    {
        var seen = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name == "travel.pdf_import.count")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? operation = null, outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "operation") operation = tag.Value as string;
                if (tag.Key == "outcome") outcome = tag.Value as string;
            }
            if (operation is not null) seen.Add(operation + ":" + outcome);
        });
        listener.Start();
        var handler = new FakeHandler();
        var local = new FailingAccessLocal();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler), local: local);
        local.Gateway = host.Gateway;
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        Assert.AreEqual(1, host.Store.Count);
        Assert.IsTrue(seen.Contains("azure:unavailable"));
        Assert.AreEqual(1, host.Store.TrackedTrips);
        host.Gateway.FailSql = Sql.SessionMember;
        var initial = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, initial.StatusCode);
        Assert.IsTrue(seen.Contains("local:unavailable"));
        Assert.IsFalse(seen.Contains("local:invalid"));
        seen.Clear();
        var azureInitial = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, azureInitial.StatusCode);
        Assert.IsTrue(seen.Contains("azure:unavailable"));
        Assert.IsFalse(seen.Contains("local:unavailable"));
        Assert.IsFalse(seen.Contains("local:invalid"));
    }

    [TestMethod]
    [Timeout(5000)]
    public async Task Huge_row_span_is_rejected_from_existing_rows_only()
    {
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":2147483647,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":3,"columnIndex":1,"content":"NRT","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
        Assert.AreEqual(422, rejected.Status);
    }

    [TestMethod]
    public async Task Unplaced_passenger_and_category_value_keep_the_booking_boundary()
    {
        var isolated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Hotel:"},{"content":"Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(isolated).Contains("Alice Smith", StringComparison.Ordinal));
        var named = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var stay = PdfCandidates.Extract(named).Single();
        Assert.AreEqual("lodging", stay.Type);
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        var spanned = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","columnSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"flight","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("flight", PdfCandidates.Extract(spanned).Single().Type);
        var kept = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category"},{"content":"flight"},{"content":"Origin: SIN"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(kept[0].Lines.Contains("Category"));
        Assert.AreEqual("SIN", PdfCandidates.Extract(kept).Single().Fields.Single(field => field.Name == "origin").Value);
        var retired = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":1,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var bookings = PdfCandidates.Extract(retired);
        Assert.IsTrue(bookings.Any(item => item.Type == "flight" && item.Fields.Any(field => field.Value == "SIN")));
        Assert.IsTrue(bookings.Any(item => item.Type == "lodging" && item.Fields.Any(field => field.Name == "property" && field.Value == "Synthetic Hotel")));
        var numbered = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"XY123","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"ZZ456","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual(2, PdfCandidates.Extract(numbered).Count(item => item.Type == "flight"));
        var form = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":0,"content":"Flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":1,"content":"XY123","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var formed = PdfCandidates.Extract(form).Single();
        Assert.AreEqual("flight", formed.Type);
        Assert.AreEqual("SIN", formed.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("XY123", formed.Fields.Single(field => field.Name == "flightNumber").Value);
        var hotelForm = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var hotel = PdfCandidates.Extract(hotelForm).Single();
        Assert.AreEqual("lodging", hotel.Type);
        Assert.AreEqual("Hilton", hotel.Fields.Single(field => field.Name == "property").Value);
        var titled = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var titledFlight = PdfCandidates.Extract(titled).Single();
        Assert.AreEqual("flight", titledFlight.Type);
        Assert.AreEqual("SIN", titledFlight.Fields.Single(field => field.Name == "origin").Value);
        Assert.IsFalse(JsonSerializer.Serialize(titledFlight).Contains("ABC123", StringComparison.Ordinal));
        var repeated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Hotel:"},{"content":"Alice Smith"},{"content":"Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(repeated).Contains("Alice Smith", StringComparison.Ordinal));
        var reference = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"ABC123"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(reference).Contains("ABC123", StringComparison.Ordinal));
        var replaced = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":3,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(replaced).Single(item => item.Type == "lodging").Fields.Single(field => field.Name == "property").Value);
        var namedProperty = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(namedProperty).Single().Fields.Single(field => field.Name == "property").Value);
        var overflow = new StringBuilder("""{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[""");
        for (var index = 0; index < 250; index++) overflow.Append($"{{\"rowIndex\":{index},\"columnIndex\":0,\"content\":\"A\",\"boundingRegions\":[{{\"pageNumber\":1}}]}},");
        overflow.Append("""{"rowIndex":250,"columnIndex":0,"content":"A","boundingRegions":[{"pageNumber":1}]}]},{"cells":[""");
        for (var index = 0; index < 150; index++) overflow.Append($"{{\"rowIndex\":{index},\"columnIndex\":0,\"content\":\"B\",\"boundingRegions\":[{{\"pageNumber\":1}}]}},");
        overflow.Append("""{"rowIndex":150,"columnIndex":0,"content":"B","boundingRegions":[{"pageNumber":1}]}]}]}}""");
        var tooWide = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = overflow.ToString() }));
        Assert.AreEqual("pdf_too_complex", tooWide.Code);
        var farPage = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category"}]}],
                  "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":26}]}]}]}}
                """
        }));
        Assert.AreEqual("pdf_provider_unavailable", farPage.Code);
    }

    [TestMethod]
    public async Task Review_boundaries_keep_supported_fields_and_drop_private_text()
    {
        var ordered = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                    {"content":"Category: lodging","spans":[{"offset":80,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":3}]}
                  ]}]}}
                """
        });
        var bookings = PdfCandidates.Extract(ordered);
        Assert.AreEqual("SIN", bookings.Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value);
        Assert.IsFalse(bookings.Any(item => item.Type == "lodging" && item.Fields.Any(field => field.Value == "SIN")));
        var labeled = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Origin","spans":[{"offset":0,"length":6}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("SIN", PdfCandidates.Extract([new(1, ["Category: flight"]), .. labeled]).Single().Fields.Single(field => field.Name == "origin").Value);
        var keptBoundary = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category"},{"content":"lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(keptBoundary[0].Lines.Contains("Category"));
        Assert.AreEqual("lodging", PdfCandidates.Extract(keptBoundary).Single(item => item.Fields.Any(field => field.Value == "lodging")).Type);
        var hotelName = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":15}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":16}]}
                  ]}]}}
                """
        });
        var namedStay = PdfCandidates.Extract(hotelName).Single(item => item.Type == "lodging");
        Assert.AreEqual("Synthetic Hotel", namedStay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(namedStay).Contains("Synthetic Person", StringComparison.Ordinal));
        var mapped = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":3,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var mappedStay = PdfCandidates.Extract(mapped).Single();
        Assert.AreEqual("lodging", mappedStay.Type);
        Assert.AreEqual("Hilton", mappedStay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(mappedStay).Contains("ABC123", StringComparison.Ordinal));
        var extra = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Check-in","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"2027-04-02","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":2,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":3,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var extended = PdfCandidates.Extract(extra).Single(item => item.Type == "lodging");
        Assert.AreEqual("2027-04-02", extended.Fields.Single(field => field.Name == "checkInDate").Value);
        var repeated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Alice Smith","spans":[{"offset":0,"length":11}]},
                    {"content":"Category: lodging"},{"content":"Hotel:"},{"content":"Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":11}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":11}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(repeated).Contains("Alice Smith", StringComparison.Ordinal));
        var paired = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"Passenger Alice Smith"},{"content":"Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(paired).Contains("Alice Smith", StringComparison.Ordinal));
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        Assert.AreEqual(422, crossed.Status);
        var inverted = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", inverted.Code);
        Assert.AreEqual(422, inverted.Status);
        var laterPage = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category: lodging"},{"content":"Hotel:"},{"content":"Passenger"}]},
                    {"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Synthetic Hotel","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Person","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(laterPage).Contains("Passenger", StringComparison.Ordinal));
        Assert.AreEqual("Synthetic Hotel", PdfCandidates.Extract(laterPage).Single(item => item.Type == "lodging").Fields.Single(field => field.Name == "property").Value);
        var claimed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight"},
                    {"content":"Category: lodging"},
                    {"content":"Origin: SIN","spans":[{"offset":40,"length":11}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":48,"length":3}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", claimed.Code);
        var spanRows = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                    {"content":"Category: flight","spans":[{"offset":80,"length":16}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":8}]},
                    {"rowIndex":1,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":6}]}
                  ]}]}}
                """
        });
        var spanOrdered = PdfCandidates.Extract(spanRows);
        Assert.IsTrue(spanOrdered.Any(item => item.Type == "flight" && item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
        Assert.IsFalse(spanOrdered.Any(item => item.Type == "lodging" && item.Fields.Any(field => field.Value == "SIN")));
        var piped = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Origin: SIN"},{"content":"Category|lodging"},
                    {"content":"Category: flight","spans":[{"offset":80,"length":16}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":6}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", piped.Code);
        var headerValue = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"Passenger Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(headerValue).Contains("Alice Smith", StringComparison.Ordinal));
        var copies = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Alice Smith","spans":[{"offset":0,"length":11}]},
                    {"content":"Category: lodging"},{"content":"Hotel:"},
                    {"content":"Alice Smith","spans":[{"offset":40,"length":11}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":11}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":11}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(copies).Contains("Alice Smith", StringComparison.Ordinal));
        var hotelColumns = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":5}]}
                  ]}]}}
                """
        });
        var hotelStay = PdfCandidates.Extract(hotelColumns).Single(item => item.Type == "lodging");
        Assert.AreEqual("Hilton", hotelStay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(hotelStay).Contains("Alice", StringComparison.Ordinal));
        var lowered = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight","polygon":[0,10,2,10,2,11,0,11]},
                    {"content":"Category: lodging","polygon":[0,20,2,20,2,21,0,21]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1,"polygon":[0,14,2,14,2,15,0,15]}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1,"polygon":[4,14,6,14,6,15,4,15]}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("SIN", PdfCandidates.Extract(lowered).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value);
        var unplaced = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", unplaced.Code);
        Assert.AreEqual(422, unplaced.Status);
    }

    [TestMethod]
    public async Task Revoked_session_and_membership_change_do_not_return_a_draft()
    {
        var handler = new FakeHandler();
        var local = new RevokingSessionLocal();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler), local: local);
        local.Gateway = host.Gateway;
        var owner = await host.Bootstrap();
        var session = (await host.Gateway.Query("SELECT id FROM sessions WHERE revoked_at IS NULL", [], default)).First;
        local.SessionId = session!.Value.Text("id");
        var revoked = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.AreEqual(0, handler.Calls);
        Assert.IsFalse((await revoked.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Page_only_headers_and_spaced_pairs_do_not_become_supported_values()
    {
        var skipped = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Property"},{"content":"Passenger"},{"content":"Hilton"},{"content":"Alice"},{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(skipped[0].Lines.Contains("Property"));
        Assert.IsFalse(skipped[0].Lines.Contains("Passenger"));
        Assert.IsFalse(PdfCandidates.Extract(skipped).Any(item => item.Fields.Any(field => field.Value == "Passenger")));
        var spaced = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var lodging = PdfCandidates.Extract(spaced).Single(item => item.Type == "lodging");
        Assert.AreEqual("Hilton", lodging.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(spaced).Contains("Synthetic Person", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(spaced).Contains("Guest", StringComparison.Ordinal));
        var copied = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Passenger\tAlice Smith"},{"content":"Hotel: Alice Smith"},
                    {"content":"Alice  Smith","spans":[{"offset":0,"length":12}]},
                    {"content":"Category: lodging"},{"content":"Property: Hilton"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":5}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":12}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(copied).Contains("Alice", StringComparison.Ordinal));
        Assert.AreEqual("Hilton", PdfCandidates.Extract(copied).Single().Fields.Single(field => field.Name == "property").Value);
        var columns = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":5}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(columns).Single(item => item.Type == "lodging").Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Targeted_redemption_and_session_revocation_purge_pdf_drafts()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var listed = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/members", owner);
        var editorId = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() != "owner").GetProperty("userId").GetString();
        var promoted = await host.Send("POST", "/api/v1/auth/invites", owner, JsonContent.Create(new { tripId = owner.Trip, role = "owner", targetUserId = editorId }));
        Assert.AreEqual(HttpStatusCode.Created, promoted.StatusCode);
        var promotedToken = (await promoted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var accepted = await host.Send("POST", "/api/v1/auth/accept-invite", editor, JsonContent.Create(new { token = promotedToken }));
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var demoted = await host.Send("POST", "/api/v1/auth/invites", owner, JsonContent.Create(new { tripId = owner.Trip, role = "editor", targetUserId = editorId }));
        Assert.AreEqual(HttpStatusCode.Created, demoted.StatusCode);
        var demotedToken = (await demoted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var acceptedDemotion = await host.Send("POST", "/api/v1/auth/accept-invite", editor, JsonContent.Create(new { token = demotedToken }));
        Assert.AreEqual(HttpStatusCode.OK, acceptedDemotion.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var session = (await host.Gateway.Query("SELECT id FROM sessions WHERE token_hash=?", [TokenService.Hash(editor.Token)], default)).First;
        var revoked = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/sessions/{session!.Value.Text("id")}/revoke", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoked.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var loggedOut = await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.OK, loggedOut.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
    }

    [TestMethod]
    public async Task Logout_purges_only_owned_drafts_and_retries_after_a_membership_failure()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var editorLogout = await host.Send("POST", "/api/v1/auth/logout", editor);
        Assert.AreEqual(HttpStatusCode.OK, editorLogout.StatusCode);
        Assert.AreEqual(1, host.Store.Count);
        host.Gateway.FailSql = Sql.PdfMember;
        var loggedOut = await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.OK, loggedOut.StatusCode);
        Assert.AreEqual(1, host.Store.Count);
        host.Gateway.FailSql = null;
        await host.Store.RetryCleanup(CancellationToken.None);
        Assert.AreEqual(0, host.Store.Count);
    }

    [TestMethod]
    public async Task Logout_revokes_when_both_membership_reads_fail_and_retries_owner_cleanup()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var separate = await host.Send("POST", "/api/v1/trips", editor, JsonContent.Create(new { title = "Separate trip", slug = "separate-trip" }));
        Assert.AreEqual(HttpStatusCode.Created, separate.StatusCode);
        var other = (await Body(separate)).GetProperty("id").GetString()!;
        var owned = host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow())!;
        var unowned = host.Store.Create(other, [], [], host.Clock.GetUtcNow())!;
        host.Gateway.FailSqls[Sql.PdfMember] = 0;
        var logout = await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode, await logout.Content.ReadAsStringAsync());
        Assert.IsTrue(logout.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=;", StringComparison.Ordinal)));
        var session = (await host.Gateway.Query("SELECT revoked_at FROM sessions WHERE token_hash=?", [TokenService.Hash(owner.Token)], default)).First;
        Assert.IsNotNull(session!.Value.OptionalText("revoked_at"));
        Assert.IsNotNull(host.Store.Get(owner.Trip, owned.Id));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(async () => await host.Store.RetryCleanup(default));
        host.Gateway.FailSqls.Clear();
        await host.Store.RetryCleanup(default);
        Assert.IsNull(host.Store.Get(owner.Trip, owned.Id));
        Assert.IsNotNull(host.Store.Get(other, unowned.Id));
    }

    [TestMethod]
    public async Task Logout_invalidates_a_pinned_upload_even_without_cached_drafts()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var user = (await host.Gateway.Query("SELECT user_id FROM sessions WHERE token_hash=?", [TokenService.Hash(owner.Token)], default)).First!.Value.Text("user_id");
        var generation = host.Store.Pin(owner.Trip, user);
        Assert.AreEqual(0, host.Store.Count);
        var logout = await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.OK, logout.StatusCode);
        var admission = host.Store.Admit(owner.Trip, [], [], host.Clock.GetUtcNow(), generation);
        Assert.IsTrue(admission.Superseded);
        host.Store.Unpin(owner.Trip, user);
    }

    [TestMethod]
    public async Task Reversed_and_ambiguous_layouts_do_not_attach_fields_to_another_booking()
    {
        var reversed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", reversed.Code);
        Assert.AreEqual(422, reversed.Status);
        var laterCategory = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","rowSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", laterCategory.Code);
        var sameRow = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("SIN", PdfCandidates.Extract(sameRow).Single().Fields.Single(field => field.Name == "origin").Value);
        var ambiguous = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight"},{"content":"Category: lodging"},{"content":"Notes","spans":[{"offset":100,"length":5}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguous.Code);
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},{"content":"Category: lodging","spans":[{"offset":80,"length":17}]}]},
                    {"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":3}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        var continued = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
                    {"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":3}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        });
        var flight = PdfCandidates.Extract(continued).Single(item => item.Type == "flight");
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flight.Fields.Single(field => field.Name == "destination").Value);
    }

    [TestMethod]
    public async Task Unsupported_copies_and_form_labels_do_not_become_booking_fields()
    {
        var copied = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight"},
                    {"content":"Origin: SIN","spans":[{"offset":80,"length":11}]},
                    {"content":"Guest Alice Smith"},
                    {"content":"Hotel: Alice  Smith"},
                    {"content":"Category: lodging"},
                    {"content":"Property: Hilton"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":17}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":18,"length":3}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var serialized = JsonSerializer.Serialize(copied);
        Assert.IsFalse(serialized.Contains("Alice", StringComparison.Ordinal));
        Assert.AreEqual("SIN", PdfCandidates.Extract(copied).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("Hilton", PdfCandidates.Extract(copied).Single(item => item.Type == "lodging").Fields.Single(field => field.Name == "property").Value);
        var offset = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(offset).Contains("Alice", StringComparison.Ordinal));
        var guestHeader = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":5}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":26,"length":6}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":5}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":46,"length":5}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(guestHeader).Single(item => item.Type == "lodging").Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(guestHeader).Contains("Guest", StringComparison.Ordinal));
        var named = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var stay = PdfCandidates.Extract([new(1, ["Category: lodging"]), .. named]).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Passenger", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Alice", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Split_rows_and_unsupported_fragments_do_not_cross_bookings()
    {
        var laterCategory = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
                    {"pageNumber":2,"lines":[{"content":"Category: lodging","spans":[{"offset":80,"length":17}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":3}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":90,"length":3}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", laterCategory.Code);
        var secondFlight = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},{"content":"Category: flight","spans":[{"offset":40,"length":16}]}]},
                    {"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", secondFlight.Code);
        var ambiguous = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Notes","spans":[{"offset":0,"length":5}]},{"content":"Category: flight"},{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguous.Code);
        var spanned = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","rowSpan":2,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", spanned.Code);
        var ordered = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":3,"content":"flight","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", ordered.Code);
        var unplaceable = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                    {"pageNumber":1,"lines":[]},
                    {"pageNumber":2,"lines":[{"content":"Category: lodging"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", unplaceable.Code);
        var earlierRow = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"lodging","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", earlierRow.Code);
        var secondRow = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", secondRow.Code);
        var separated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                    {"content":"Flight: ABC123","spans":[{"offset":80,"length":14}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":17}]},
                    {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]}
                  ]}]}}
                """
        });
        Assert.AreEqual("ABC123", PdfCandidates.Extract(separated).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "flightNumber").Value);
        Assert.AreEqual(1, separated[0].Lines.Count(line => line.Contains("ABC123", StringComparison.Ordinal)));
        var unrelated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property: Hilton"},{"content":"Notes"},{"content":"Alice"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Bob Jones","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(unrelated[0].Lines.Contains("Alice"));
        Assert.IsFalse(JsonSerializer.Serialize(PdfCandidates.Extract(unrelated)).Contains("Bob", StringComparison.Ordinal));
        var orphanFragment = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", orphanFragment.Code);
        var fragments = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice"},{"content":"Smith"},
                    {"content":"Booking  reference   Alice Smith"},{"content":"Flight: ABC123"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var serialized = JsonSerializer.Serialize(fragments);
        Assert.IsFalse(serialized.Contains("Alice", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("Smith", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("ABC123", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Membership_removal_purges_pdf_drafts()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        await host.Member(owner, "editor");
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var listed = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/members", owner);
        var userId = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() != "owner").GetProperty("userId").GetString();
        var removed = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{userId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        await host.Member(owner, "editor");
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        var again = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/members", owner);
        var promoted = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("members").EnumerateArray()
            .Single(item => item.GetProperty("role").GetString() != "owner").GetProperty("userId").GetString();
        var changed = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{promoted}", owner, JsonContent.Create(new { role = "owner" }));
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        Assert.AreEqual(0, host.Store.Count);
        var preserved = host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow())!;
        var unchanged = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{promoted}", owner, JsonContent.Create(new { role = "owner" }));
        Assert.AreEqual(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.IsNotNull(host.Store.Get(owner.Trip, preserved.Id));
    }

    [TestMethod]
    public async Task Concurrent_purge_cannot_repopulate_a_draft_after_an_earlier_access_check()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        host.Store.BeforeAdmit = trip => host.Store.DeleteTrip(trip);
        var rejected = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.IsTrue((await rejected.Content.ReadAsStringAsync()).Contains("conflict", StringComparison.Ordinal));
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.AreEqual(0, host.Store.Count);
    }

    [TestMethod]
    public async Task Owner_recovery_invalidates_uploads_between_access_and_admission()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        Assert.IsNotNull(owner.Recovery);
        var existing = host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow())!;
        var other = host.Store.Pin(owner.Trip, "other");
        host.Store.BeforeAdmit = _ =>
        {
            host.Store.BeforeAdmit = null;
            var recovery = Task.Run(() => host.Send("POST", "/api/v1/auth/recovery", null,
                JsonContent.Create(new { token = owner.Recovery }))).GetAwaiter().GetResult();
            Assert.AreEqual(HttpStatusCode.OK, recovery.StatusCode);
        };
        var rejected = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
        Assert.IsNotNull(host.Store.Get(owner.Trip, existing.Id));
        Assert.IsTrue(host.Store.IsCurrent(owner.Trip, "other", other));
    }

    [TestMethod]
    public async Task Successful_provider_read_purges_when_the_following_ownership_query_fails()
    {
        var handler = new FakeHandler();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler));
        var owner = await host.Bootstrap();
        Assert.IsNotNull(host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow()));
        handler.OnResponse = () => { host.Gateway.Available = false; return Task.CompletedTask; };
        var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("SIN", StringComparison.Ordinal));
        Assert.AreEqual(1, host.Store.Count);
    }

    [TestMethod]
    public async Task Table_headers_keep_unsupported_columns_and_do_not_merge_later_rows()
    {
        var hotels = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"hotel","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"Westin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":2,"content":"Bob","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var stays = PdfCandidates.Extract(hotels);
        Assert.AreEqual(2, stays.Count(item => item.Type == "lodging"));
        Assert.AreEqual("Hilton", stays[0].Fields.Single(field => field.Name == "property").Value);
        Assert.AreEqual("Westin", stays[1].Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(stays).Contains("Alice", StringComparison.Ordinal));
        var named = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":0,"content":"Check-in","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"2027-04-02","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var stay = PdfCandidates.Extract(named).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        Assert.AreEqual("2027-04-02", stay.Fields.Single(field => field.Name == "checkInDate").Value);
        var stub = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"kind":"stubHead","content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        });
        var stubbed = PdfCandidates.Extract(stub).Single();
        Assert.AreEqual("flight", stubbed.Type);
        Assert.AreEqual("SIN", stubbed.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", stubbed.Fields.Single(field => field.Name == "destination").Value);
        var duplicate = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":9,"length":6}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":27,"length":3}]}
                  ]}]}}
                """
        });
        Assert.AreEqual(1, PdfCandidates.Extract(duplicate).Length);
        var isolated = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category: lodging"},{"content":"Hotel:"},{"content":"Synthetic Person","spans":[{"offset":40,"length":15}]}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"Synthetic Person","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":15}]}
                  ]}]}}
                """
        });
        Assert.IsFalse(JsonSerializer.Serialize(isolated).Contains("Synthetic Person", StringComparison.Ordinal));
        var external = await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                    {"content":"Category","spans":[{"offset":0,"length":8}]},
                    {"content":"Origin","spans":[{"offset":9,"length":6}]},
                    {"content":"flight","spans":[{"offset":20,"length":6}]},
                    {"content":"SIN","spans":[{"offset":27,"length":3}]},
                    {"content":"Category"},
                    {"content":"lodging"},
                    {"content":"Property: Synthetic Hotel"}]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":9,"length":6}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":27,"length":3}]}
                  ]}]}}
                """
        });
        Assert.IsTrue(external[0].Lines.Contains("Category"));
        var separated = PdfCandidates.Extract(external);
        Assert.IsTrue(separated.Any(item => item.Type == "flight" && item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
        Assert.IsTrue(separated.Any(item => item.Type == "lodging" && item.Fields.Any(field => field.Name == "property" && field.Value == "Synthetic Hotel")));
        var splitSpan = new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":3,"boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]},
                    {"rowIndex":3,"columnIndex":1,"content":"NRT","boundingRegions":[{"pageNumber":2}]}
                  ]}]}}
                """
        };
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(splitSpan));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
        Assert.AreEqual(422, rejected.Status);
    }

    [TestMethod]
    public async Task Split_rows_reject_intervening_bookings_even_when_categories_repeat()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]},{"content":"JFK","spans":[{"offset":20,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":20,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = split }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        Assert.AreEqual(422, crossed.Status);

        const string repeated = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},{"content":"Category: flight","spans":[{"offset":50,"length":16}]}]},
                {"pageNumber":2,"lines":[{"content":"JFK","spans":[{"offset":20,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":2,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]}
              ]}]}}
            """;
        var sameCategory = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = repeated }));
        Assert.AreEqual("pdf_unsupported_layout", sameCategory.Code);

        const string unpositioned = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[{"content":"Category: flight"}]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"JFK"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
              ]}]}}
            """;
        var unplaced = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = unpositioned }));
        Assert.AreEqual("pdf_unsupported_layout", unplaced.Code);
    }

    [TestMethod]
    public async Task Eof_and_form_categories_and_wrapped_private_values_are_safe()
    {
        const string eof = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Notes","spans":[{"offset":0,"length":5}]},{"content":"Category: flight"},{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}
              ]}]}}
            """;
        var ambiguous = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = eof }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguous.Code);

        const string form = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":8}]},
                {"rowIndex":0,"columnIndex":3,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":70,"length":6}]}
              ]}]}}
            """;
        var reversedForm = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = form }));
        Assert.AreEqual("pdf_unsupported_layout", reversedForm.Code);

        const string wrapped = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice"},{"content":"Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var raw = await ReadLayout(new FakeHandler { Layout = wrapped });
        Assert.IsFalse(JsonSerializer.Serialize(raw).Contains("Alice", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(raw).Contains("Smith", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(raw).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        var alternate = await ReadLayout(new FakeHandler { Layout = wrapped.Replace("Alice\"},{\"content\":\"Smith", "Booking reference Alice Smith", StringComparison.Ordinal) });
        Assert.IsFalse(JsonSerializer.Serialize(alternate).Contains("Alice", StringComparison.Ordinal));

        const string reference = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight"},{"content":"Flight: ABC123"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var flight = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = reference })).Single();
        Assert.IsFalse(flight.Fields.Any(field => field.Name == "flightNumber"));
        var separate = await ReadLayout(new FakeHandler { Layout = reference
            .Replace("\"content\":\"Flight: ABC123\"", "\"content\":\"Flight: ABC123\",\"spans\":[{\"offset\":80,\"length\":13}]", StringComparison.Ordinal)
            .Replace("\"content\":\"ABC123\",\"boundingRegions\"", "\"content\":\"ABC123\",\"spans\":[{\"offset\":20,\"length\":6}],\"boundingRegions\"", StringComparison.Ordinal) });
        Assert.AreEqual("ABC123", PdfCandidates.Extract(separate).Single().Fields.Single(field => field.Name == "flightNumber").Value);
    }

    [TestMethod]
    public async Task Mixed_page_rows_count_as_later_values_for_a_spanned_category()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":3,"boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]},
                {"rowIndex":2,"columnIndex":2,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":3,"columnIndex":1,"content":"NRT","boundingRegions":[{"pageNumber":2}]},
                {"rowIndex":3,"columnIndex":2,"content":"Bob","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = layout }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
        Assert.AreEqual(422, rejected.Status);
    }

    [TestMethod]
    public async Task Unsupported_values_stay_excluded_across_pages_and_reconstructed_fields()
    {
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var cross = await ReadLayout(new FakeHandler { Layout = raw });
        Assert.IsFalse(JsonSerializer.Serialize(cross).Contains("Alice Smith", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(cross).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string structured = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var reconstructed = await ReadLayout(new FakeHandler { Layout = structured });
        Assert.IsFalse(JsonSerializer.Serialize(reconstructed).Contains("Alice Smith", StringComparison.Ordinal));
        var separate = await ReadLayout(new FakeHandler { Layout = structured
            .Replace("\"content\":\"Category: lodging\"", "\"content\":\"Category: lodging\",\"spans\":[{\"offset\":0,\"length\":17}]", StringComparison.Ordinal)
            .Replace("\"content\":\"Passenger\",\"boundingRegions\"", "\"content\":\"Passenger\",\"spans\":[{\"offset\":0,\"length\":9}],\"boundingRegions\"", StringComparison.Ordinal)
            .Replace("\"rowIndex\":0,\"columnIndex\":1,\"content\":\"Alice Smith\"", "\"rowIndex\":0,\"columnIndex\":1,\"spans\":[{\"offset\":30,\"length\":11}],\"content\":\"Alice Smith\"", StringComparison.Ordinal)
            .Replace("\"rowIndex\":1,\"columnIndex\":1,\"content\":\"Alice Smith\"", "\"rowIndex\":1,\"columnIndex\":1,\"spans\":[{\"offset\":80,\"length\":11}],\"content\":\"Alice Smith\"", StringComparison.Ordinal) });
        Assert.IsTrue(PdfCandidates.Extract(separate).Single().Fields.Any(field => field.Name == "property"), JsonSerializer.Serialize(separate));
        Assert.AreEqual("Alice Smith", PdfCandidates.Extract(separate).Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Mixed_insertions_and_overlimit_cells_reject_before_mapping()
    {
        const string mixed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                {"content":"Notes","spans":[{"offset":100,"length":5}],"polygon":[0,0,2,0,2,1,0,1]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"polygon":[3,0,4,0,4,1,3,1]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"polygon":[5,0,6,0,6,1,5,1]},
                {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}
              ]}]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = mixed }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);

        var cells = Enumerable.Range(0, 401).Select(index =>
            $$"""{"rowIndex":{{index}},"columnIndex":0,"content":"Synthetic","boundingRegions":[{"pageNumber":1}]{{(index == 400 ? ",\"spans\":\"bad\"" : "")}}}""");
        var over = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[""" +
            string.Join(',', cells) + """]}]}}""";
        var overflow = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = over }));
        Assert.AreEqual("pdf_too_complex", overflow.Code);
        Assert.AreEqual(400, overflow.Status);
    }

    [TestMethod]
    public async Task Exclusions_require_comparable_occurrences_and_keep_positioned_fields_on_other_pages()
    {
        const string structured = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":11}]},
                {"rowIndex":1,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":11}]},
                {"rowIndex":2,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":22,"length":11}]}
              ]}]}}
            """;
        var overlap = await ReadLayout(new FakeHandler { Layout = structured });
        Assert.IsFalse(PdfCandidates.Extract(overlap).Single().Fields.Any(field => field.Name == "property"));

        const string foreign = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},{"content":"Origin: SIN","spans":[{"offset":80,"length":11}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]}
              ]}]}}
            """;
        var separate = await ReadLayout(new FakeHandler { Layout = foreign });
        Assert.AreEqual("SIN", PdfCandidates.Extract(separate).Single().Fields.Single(field => field.Name == "origin").Value);
        var mixed = await ReadLayout(new FakeHandler { Layout = foreign
            .Replace("{\"pageNumber\":1,\"lines\":[]},", "", StringComparison.Ordinal)
            .Replace("\"pageNumber\":2", "\"pageNumber\":1", StringComparison.Ordinal)
            .Replace("\"content\":\"Origin: SIN\",\"spans\":[{\"offset\":80,\"length\":11}]", "\"content\":\"Hotel: SIN\",\"polygon\":[0,0,2,0,2,1,0,1]", StringComparison.Ordinal) });
        Assert.IsFalse(JsonSerializer.Serialize(mixed).Contains("Hotel: SIN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Multiword_fragments_and_confirmed_unknown_headers_are_excluded()
    {
        const string fragments = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Mary"},{"content":"Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger name","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Mary Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var raw = await ReadLayout(new FakeHandler { Layout = fragments });
        Assert.IsFalse(JsonSerializer.Serialize(raw).Contains("Alice", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(raw).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string unknown = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[{"content":"Property: Synthetic Private"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Unrecognized title","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Synthetic Private","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var header = await ReadLayout(new FakeHandler { Layout = unknown });
        Assert.IsFalse(JsonSerializer.Serialize(header).Contains("Synthetic Private", StringComparison.Ordinal));

        const string columnar = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Check-in","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"2027-04-02","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = columnar })).Single();
        Assert.AreEqual("2027-04-02", stay.Fields.Single(field => field.Name == "checkInDate").Value);

        var longName = string.Join(' ', Enumerable.Range(0, 32).Select(index => "Synthetic" + index));
        var words = longName.Split(' ');
        var longLayout = JsonSerializer.Serialize(new
        {
            status = "succeeded",
            analyzeResult = new
            {
                pages = new[] { new { pageNumber = 1, lines = new[] { new { content = "Category: lodging" }, new { content = "Property:" }, new { content = string.Join(' ', words.Take(16)) }, new { content = string.Join(' ', words.Skip(16)) } } } },
                tables = new[] { new { cells = new object[] {
                    new { rowIndex = 0, columnIndex = 0, content = "Passenger", boundingRegions = new[] { new { pageNumber = 1 } } },
                    new { rowIndex = 0, columnIndex = 1, content = longName, boundingRegions = new[] { new { pageNumber = 1 } } }
                } } }
            }
        });
        var bounded = await ReadLayout(new FakeHandler { Layout = longLayout });
        Assert.IsFalse(JsonSerializer.Serialize(bounded).Contains("Synthetic0", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(bounded).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Duplicate_columns_and_document_wide_continuation_boundaries_fail_closed()
    {
        const string duplicate = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var invalid = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = duplicate }));
        Assert.AreEqual("pdf_provider_unavailable", invalid.Code);
        Assert.AreEqual(503, invalid.Status);

        const string separate = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}]},
                  {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":2}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}]}
              ]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = separate }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        const string unsupported = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
                {"pageNumber":2,"lines":[{"content":"Category"},{"content":"cruise"},{"content":"JFK","spans":[{"offset":40,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":40,"length":3}]}
              ]}]}}
            """;
        var split = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = unsupported }));
        Assert.AreEqual("pdf_unsupported_layout", split.Code);
    }

    [TestMethod]
    public async Task New_pdf_review_boundaries_and_private_pairs_fail_closed()
    {
        const string page = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":26,"lines":[]}]}}
            """;
        var invalid = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = page }));
        Assert.AreEqual("pdf_provider_unavailable", invalid.Code);

        const string samePage = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":1,"columnIndex":2,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = samePage }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);

        const string fragments = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property: Alice"},{"content":"Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var wrapped = await ReadLayout(new FakeHandler { Layout = fragments });
        Assert.IsFalse(JsonSerializer.Serialize(wrapped).Contains("Alice", StringComparison.Ordinal));

        const string unpaged = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Guest"},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith"}
              ]}]}}
            """;
        var unknown = await ReadLayout(new FakeHandler { Layout = unpaged });
        Assert.IsFalse(JsonSerializer.Serialize(unknown).Contains("Alice", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Multi_pair_forms_and_known_multiword_headers_stay_distinct()
    {
        const string form = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Bob","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":2,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":3,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var mapped = await ReadLayout(new FakeHandler { Layout = form });
        Assert.IsFalse(JsonSerializer.Serialize(mapped).Contains("Guest", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(mapped).Contains("ABC123", StringComparison.Ordinal));

        const string headers = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var titled = await ReadLayout(new FakeHandler { Layout = headers });
        var stay = PdfCandidates.Extract([new(1, ["Category: lodging"]), .. titled]).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("ABC123", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Suppressed_fragments_do_not_invent_following_fields_or_reuse_status_values()
    {
        const string dangling = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice"},{"content":"Smith"},{"content":"Notes"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var clean = await ReadLayout(new FakeHandler { Layout = dangling });
        Assert.IsFalse(PdfCandidates.Extract(clean).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string incomplete = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Mary"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger name","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Mary Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = incomplete }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);

        const string status = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: Flight"},{"content":"Notes"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":3,"content":"SQ 31","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var retained = await ReadLayout(new FakeHandler { Layout = status });
        Assert.IsTrue(PdfCandidates.Extract(retained).Any(item => item.Type == "flight"));
        Assert.IsTrue(retained[0].Lines.Contains("Category: Flight"));
    }

    [TestMethod]
    public async Task Provider_page_order_and_overlapping_boundaries_are_fail_closed()
    {
        const string unordered = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":2,"lines":[{"content":"Destination: JFK"}]},
                {"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}
            """;
        var ordered = await ReadLayout(new FakeHandler { Layout = unordered });
        CollectionAssert.AreEqual(new[] { 1, 2 }, ordered.Select(page => page.Page).ToArray());
        Assert.AreEqual("JFK", PdfCandidates.Extract(ordered).Single().Fields.Single(field => field.Name == "destination").Value);

        const string overlap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":90,"length":8}]},
                  {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":7}]}]}
              ]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = overlap }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);

        const string categoryOnly = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight"},{"content":"Origin: SIN","spans":[{"offset":40,"length":11}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"cruise","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var unplaced = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler { Layout = categoryOnly }));
        Assert.AreEqual("pdf_unsupported_layout", unplaced.Code);
    }

    [TestMethod]
    public async Task Sparse_headers_and_unsupported_labels_never_become_property_values()
    {
        const string sparse = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property:"},{"content":"Property"},{"content":"Passenger"},{"content":"Alice"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var sparsePages = await ReadLayout(new FakeHandler { Layout = sparse });
        Assert.IsFalse(JsonSerializer.Serialize(sparsePages).Contains("Passenger", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(sparsePages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        const string source = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property:"},{"content":"Passenger"},{"content":"Alice"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var sourcePages = await ReadLayout(new FakeHandler { Layout = source });
        Assert.IsFalse(JsonSerializer.Serialize(sourcePages).Contains("Passenger", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(sourcePages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Unsupported_pairs_consume_their_values_without_hiding_recognized_labels()
    {
        const string positioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":9}]},
                {"rowIndex":0,"columnIndex":2,"content":"Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":5}]},
                {"rowIndex":0,"columnIndex":3,"content":"Booking reference","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":17}]},
                {"rowIndex":0,"columnIndex":4,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]}
              ]}]}}
            """;
        var mapped = await ReadLayout(new FakeHandler { Layout = positioned });
        Assert.IsFalse(JsonSerializer.Serialize(mapped).Contains("Booking reference", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(mapped).Contains("ABC123", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract([new(1, ["Category: lodging"]), .. mapped]).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        const string prefixed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var prefixedPages = await ReadLayout(new FakeHandler { Layout = prefixed });
        Assert.IsFalse(JsonSerializer.Serialize(prefixedPages).Contains("Alice Smith", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(prefixedPages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Unsupported_form_rows_do_not_confirm_headers_and_blank_gaps_exclude_values()
    {
        const string form = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = form })).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        const string gap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var privatePages = await ReadLayout(new FakeHandler { Layout = gap });
        Assert.IsFalse(JsonSerializer.Serialize(privatePages).Contains("Alice", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(privatePages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Missing_header_columns_and_positioned_values_keep_their_boundaries()
    {
        const string merged = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},
              {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"Property: Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Passenger","columnSpan":2,"boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var privatePages = await ReadLayout(new FakeHandler { Layout = merged });
        Assert.IsFalse(JsonSerializer.Serialize(privatePages).Contains("Smith", StringComparison.Ordinal));
        const string earlier = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":10,"length":16}]},
              {"content":"SIN","spans":[{"offset":20,"length":3}]},
              {"content":"Category: lodging","spans":[{"offset":50,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = earlier }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
    }

    [TestMethod]
    public async Task Category_free_reconstructed_rows_validate_the_whole_interval_and_region_fallback()
    {
        const string form = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"SIN","spans":[{"offset":20,"length":3}]},
              {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
              {"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":11}]},
                {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = form }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        const string region = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","polygon":[0,0,2,0,2,1,0,1]},
              {"content":"Notes","polygon":[0,20,2,20,2,21,0,21]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}],"polygon":[0,8,2,8,2,9,0,9]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}],"polygon":[0,10,2,10,2,11,0,11]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = region });
        Assert.AreEqual("SIN", PdfCandidates.Extract(pages).Single().Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public async Task Inline_categories_and_header_only_rows_do_not_leak_or_move_fields()
    {
        const string marker = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight"},{"content":"Category:"},{"content":"Alice"},{"content":"Origin: SIN"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var candidates = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = marker }));
        Assert.IsFalse(candidates.Any(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
        const string headers = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property"},{"content":"Passenger"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var headerPages = await ReadLayout(new FakeHandler { Layout = headers });
        Assert.IsFalse(headerPages[0].Lines.Contains("Passenger"));
        Assert.IsFalse(PdfCandidates.Extract(headerPages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        const string inline = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = inline })).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Provider_boundaries_cover_cross_page_pairs_and_same_page_positioning()
    {
        const string source = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Origin","spans":[{"offset":10,"length":6}]},
                {"content":"Category: ground","spans":[{"offset":50,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"SIN","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var cross = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = source }));
        Assert.AreEqual("pdf_unsupported_layout", cross.Code);
        var safe = source.Replace("Category: ground", "Notes", StringComparison.Ordinal);
        var pages = await ReadLayout(new FakeHandler { Layout = safe });
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("ground", StringComparison.Ordinal));
        const string middle = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Origin","spans":[{"offset":10,"length":6}]}]},
              {"pageNumber":2,"lines":[{"content":"Category: ground","spans":[{"offset":50,"length":16}]}]},
              {"pageNumber":3,"lines":[{"content":"SIN","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":3}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var intervening = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = middle }));
        Assert.AreEqual("pdf_unsupported_layout", intervening.Code);
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","polygon":[0,50,2,50,2,51,0,51]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"polygon":[0,20,2,20,2,21,0,21]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"polygon":[0,100,2,100,2,101,0,101]}
              ]}]}}
            """;
        var polygon = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = raw }));
        Assert.AreEqual("pdf_unsupported_layout", polygon.Code);
    }

    [TestMethod]
    public async Task Independent_supported_fields_are_kept_for_all_allowed_kinds()
    {
        var fields = new (string Label, string Value)[]
        {
            ("Origin","SIN"), ("Destination","JFK"), ("Flight number","XY123"),
            ("Departure","2027-04-02T09:30+08:00"), ("Arrival","2027-04-02T12:30+08:00"),
            ("Check-in","2027-04-02"), ("Check-out","2027-04-03"), ("Time zone","Asia/Singapore"), ("Property","Hilton")
        };
        foreach (var (label, value) in fields)
        {
            var layout = JsonSerializer.Serialize(new
            {
                status = "succeeded",
                analyzeResult = new
                {
                    pages = new object[] { new { pageNumber = 1, lines = Array.Empty<object>() }, new { pageNumber = 2, lines = new object[] {
                        new { content = label == "Property" || label.StartsWith("Check-", StringComparison.Ordinal) ? "Category: lodging" : "Category: flight", spans = new[] { new { offset = 0, length = 16 } } },
                        new { content = $"{label}: {value}", spans = new[] { new { offset = 80, length = label.Length + value.Length + 2 } } } } } },
                    tables = new[] { new { cells = new object[] {
                        new { rowIndex = 0, columnIndex = 0, content = "Booking reference", boundingRegions = new[] { new { pageNumber = 1 } } },
                        new { rowIndex = 0, columnIndex = 1, content = value, boundingRegions = new[] { new { pageNumber = 1 } }, spans = new[] { new { offset = 20, length = value.Length } } }
                    } } }
                }
            });
            var result = await ReadLayout(new FakeHandler { Layout = layout });
            Assert.IsTrue(result[1].Lines.Contains($"{label}: {value}"), label);
        }
    }

    [TestMethod]
    public async Task Structured_split_values_are_preserved_only_when_independently_positioned()
    {
        var fields = new (string Label, string Value)[]
        {
            ("Destination","JFK"), ("Flight number","XY123"), ("Departure","2027-04-02T09:30+08:00"),
            ("Arrival","2027-04-02T12:30+08:00"), ("Check-in","2027-04-02"), ("Check-out","2027-04-03"),
            ("Time zone","Asia/Singapore"), ("Property","Hilton")
        };
        foreach (var (label, value) in fields)
        {
            var layout = JsonSerializer.Serialize(new
            {
                status = "succeeded",
                analyzeResult = new
                {
                    pages = new object[] { new { pageNumber = 1, lines = Array.Empty<object>() }, new { pageNumber = 2, lines = new object[] {
                        new { content = label == "Property" || label.StartsWith("Check-", StringComparison.Ordinal) ? "Category: lodging" : "Category: flight", spans = new[] { new { offset = 0, length = 16 } } },
                        new { content = label + ":", spans = new[] { new { offset = 70, length = label.Length + 1 } } },
                        new { content = value, spans = new[] { new { offset = 90, length = value.Length } } } } } },
                    tables = new[] { new { cells = new object[] {
                        new { rowIndex = 0, columnIndex = 0, content = "Booking reference", boundingRegions = new[] { new { pageNumber = 1 } } },
                        new { rowIndex = 0, columnIndex = 1, content = value, boundingRegions = new[] { new { pageNumber = 1 } }, spans = new[] { new { offset = 20, length = value.Length } } }
                    } } }
                }
            });
            var result = await ReadLayout(new FakeHandler { Layout = layout });
            Assert.IsTrue(result[1].Lines.Contains(value), label);
        }
    }

    [TestMethod]
    public async Task Overlapping_private_values_and_raw_fragments_do_not_become_properties()
    {
        const string overlap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":6}]},
                {"rowIndex":0,"columnIndex":2,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":8}]},
                {"rowIndex":0,"columnIndex":3,"content":"Hilton Booking reference ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":6}]}
              ]}]}}
            """;
        var overlapPages = await ReadLayout(new FakeHandler { Layout = overlap });
        Assert.IsFalse(JsonSerializer.Serialize(overlapPages).Contains("ABC123", StringComparison.Ordinal));
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: Hilton Booking reference ABC123"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var rawPages = await ReadLayout(new FakeHandler { Layout = raw });
        Assert.IsFalse(JsonSerializer.Serialize(rawPages).Contains("ABC123", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Structured_private_suffixes_are_excluded_without_dropping_independent_properties()
    {
        const string suffix = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton Booking reference ABC123","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton Passenger 1 Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = suffix });
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("ABC123", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("Alice Smith", StringComparison.Ordinal));
        const string independent = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
              {"content":"Hilton","spans":[{"offset":90,"length":6}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":6}]}
              ]}]}}
            """;
        var safe = await ReadLayout(new FakeHandler { Layout = independent });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(safe).Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Embedded_private_suffixes_only_suppress_overlapping_or_unplaced_copies()
    {
        const string overlap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton Booking reference ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]}
              ]}]}}
            """;
        var overlapPages = await ReadLayout(new FakeHandler { Layout = overlap });
        Assert.IsFalse(JsonSerializer.Serialize(overlapPages).Contains("ABC123", StringComparison.Ordinal));
        const string separate = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
              {"content":"Hilton","spans":[{"offset":100,"length":6}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":6}]}
              ]}]}}
            """;
        var safe = await ReadLayout(new FakeHandler { Layout = separate });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(safe).Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Private_region_copies_are_excluded_only_when_their_boxes_overlap()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging","polygon":[0,20,2,20,2,21,0,21]},
              {"content":"Hilton","polygon":[0,0,2,0,2,1,0,1]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1,"polygon":[0,0,2,0,2,1,0,1]}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1,"polygon":[0,0,2,0,2,1,0,1]}]}
              ]}]}}
            """;
        var overlap = await ReadLayout(new FakeHandler { Layout = layout });
        Assert.IsFalse(PdfCandidates.Extract(overlap).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        var separate = layout.Replace("\"rowIndex\":1,\"columnIndex\":1,\"content\":\"Hilton\",\"boundingRegions\":[{\"pageNumber\":1,\"polygon\":[0,0,2,0,2,1,0,1]}]",
            "\"rowIndex\":1,\"columnIndex\":1,\"content\":\"Hilton\",\"boundingRegions\":[{\"pageNumber\":1,\"polygon\":[10,10,12,10,12,11,10,11]}]", StringComparison.Ordinal);
        var independent = await ReadLayout(new FakeHandler { Layout = separate.Replace("\"content\":\"Hilton\",\"polygon\":[0,0,2,0,2,1,0,1]",
            "\"content\":\"Hilton\",\"polygon\":[10,10,12,10,12,11,10,11]", StringComparison.Ordinal) });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(independent).Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Odd_offset_pairs_and_cross_table_categories_keep_their_identity()
    {
        const string pairs = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":3,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":4,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":5,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var flight = PdfCandidates.Extract([new(1, ["Category: flight"]), .. await ReadLayout(new FakeHandler { Layout = pairs })]).Single();
        Assert.AreEqual("SIN", flight.Fields.Single(field => field.Name == "origin").Value);
        Assert.AreEqual("JFK", flight.Fields.Single(field => field.Name == "destination").Value);
        const string cross = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]}]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                  {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":3}]},
                  {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":11}]},
                  {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":92,"length":3}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":8}]},
                  {"rowIndex":0,"columnIndex":1,"content":"ground","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":6}]}]}
              ]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = cross }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
    }

    [TestMethod]
    public async Task Invalid_provider_shapes_and_unrelated_form_rows_stay_explicit()
    {
        const string invalid = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":2}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}]}]}]}}
            """;
        var missing = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = invalid }));
        Assert.AreEqual("pdf_provider_unavailable", missing.Code);
        const string unsupported = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Synthetic","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var raw = await ReadLayout(new FakeHandler { Layout = unsupported });
        Assert.IsFalse(PdfCandidates.Extract(raw).Any(item => item.Fields.Any(field => field.Value == "Confirmed")));
    }

    [TestMethod]
    public async Task Split_booking_tables_keep_intervening_categories_and_independent_fields()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"Category: ground","spans":[{"offset":50,"length":16}]}]},
              {"pageNumber":3,"lines":[{"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","rowSpan":3,"boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":3}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var cross = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = split }));
        Assert.AreEqual("pdf_unsupported_layout", cross.Code);
        const string separate = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[{"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                {"content":"Hilton","spans":[{"offset":80,"length":6}]}]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":2}]},
                  {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":80,"length":6}]}]}
              ]}}
            """;
        var independent = await ReadLayout(new FakeHandler { Layout = separate });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(independent).Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Header_mapping_and_private_pair_variants_keep_supported_fields_distinct()
    {
        const string header = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
              {"content":"Hilton","spans":[{"offset":20,"length":6}]},
              {"content":"Alice Smith","spans":[{"offset":30,"length":11}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":11}]},
                {"rowIndex":2,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract([new(1, ["Category: lodging"]), .. await ReadLayout(new FakeHandler { Layout = header
            .Replace("\"content\":\"Property\",\"boundingRegions\"", "\"kind\":\"columnHeader\",\"content\":\"Property\",\"boundingRegions\"", StringComparison.Ordinal)
            .Replace("\"content\":\"Passenger\",\"boundingRegions\"", "\"kind\":\"columnHeader\",\"content\":\"Passenger\",\"boundingRegions\"", StringComparison.Ordinal) })]).Single(item => item.Fields.Any(field => field.Name == "property" && field.Value == "Hilton"));
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Alice", StringComparison.Ordinal));
        const string unsupported = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: Hilton"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Synthetic","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var supported = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = unsupported })).Single();
        Assert.AreEqual("Hilton", supported.Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Malformed_table_shapes_and_page_spans_fail_before_mapping()
    {
        const string valid = """{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]}""";
        var malformed = new[]
        {
            valid.Replace("\"rowIndex\":0", "\"rowIndex\":-1", StringComparison.Ordinal),
            valid.Replace("\"columnIndex\":0", "\"columnIndex\":-1", StringComparison.Ordinal),
            valid.Replace("\"content\":\"Origin\"", "\"content\":null", StringComparison.Ordinal),
            valid.Replace("\"content\":\"Origin\"", "\"content\":\"" + new string('x', 513) + "\"", StringComparison.Ordinal),
            valid.Replace("\"rowIndex\":0", "\"rowIndex\":0,\"rowSpan\":0", StringComparison.Ordinal),
            valid.Replace("\"rowIndex\":0", "\"rowIndex\":0,\"columnSpan\":0", StringComparison.Ordinal),
            valid.Replace("\"columnIndex\":0", "\"columnIndex\":1,\"columnSpan\":2147483647", StringComparison.Ordinal)
        };
        foreach (var cell in malformed)
        {
            var layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[""" + cell + """]}]}}""";
            var exception = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = layout }));
            Assert.AreEqual("pdf_provider_unavailable", exception.Code);
        }
    }

    [TestMethod]
    public async Task Dense_provider_span_resolution_stays_within_work_budget()
    {
        var lines = Enumerable.Range(0, 400).Select(index => new { content = $"Synthetic {index}", spans = new[] { new { offset = index * 10, length = 5 } } }).ToArray();
        var cells = Enumerable.Range(0, 1000).Select(index => new
        {
            rowIndex = index,
            columnIndex = 0,
            content = "Synthetic",
            spans = new[] { new { offset = index % 400 * 10, length = 5 } }
        }).ToArray();
        var layout = JsonSerializer.Serialize(new
        {
            status = "succeeded",
            analyzeResult = new { pages = new[] { new { pageNumber = 1, lines } }, tables = new[] { new { cells } } }
        });
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = layout }));
        Assert.AreEqual("pdf_too_complex", failure.Code);
    }

    [TestMethod]
    public async Task Continued_values_reject_overlaps_and_preserve_source_page_categories()
    {
        const string overlap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"JFK","spans":[{"offset":50,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":50,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = overlap }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        const string same = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var safe = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = same })).Single();
        Assert.AreEqual("JFK", safe.Fields.Single(field => field.Name == "destination").Value);
    }

    [TestMethod]
    public async Task Split_booking_tables_validate_later_rows_and_effective_category_labels()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]},
                {"rowIndex":2,"columnIndex":0,"content":"ground","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]}
              ]}]}}
            """;
        var cross = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = split }));
        Assert.AreEqual("pdf_unsupported_layout", cross.Code);
        const string later = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                  {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":50,"length":8}]},
                  {"rowIndex":0,"columnIndex":1,"content":"ground","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":60,"length":6}]}]}
              ]}}
            """;
        var effective = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = later }));
        Assert.AreEqual("pdf_unsupported_layout", effective.Code);
    }

    [TestMethod]
    public async Task Multi_category_segments_reject_intervening_bookings_and_preserve_safe_segments()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: ground","spans":[{"offset":50,"length":16}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]},
                {"rowIndex":0,"columnIndex":4,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":8}]},
                {"rowIndex":0,"columnIndex":5,"content":"lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":110,"length":7}]},
                {"rowIndex":0,"columnIndex":6,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":120,"length":8}]},
                {"rowIndex":0,"columnIndex":7,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":130,"length":6}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = split }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        var safeLayout = split.Replace("Category: ground", "Notes", StringComparison.Ordinal);
        var safe = await ReadLayout(new FakeHandler { Layout = safeLayout });
        Assert.IsTrue(PdfCandidates.Extract(safe).Any(item => item.Type == "flight"));
        Assert.IsTrue(PdfCandidates.Extract(safe).Any(item => item.Type == "lodging"));
    }

    [TestMethod]
    public async Task Raw_categories_before_a_positioned_value_and_unpositioned_pairs_are_fenced()
    {
        const string positioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
              {"content":"SIN","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = positioned }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        const string unpositioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var ambiguous = await ReadLayout(new FakeHandler { Layout = unpositioned });
        Assert.IsFalse(PdfCandidates.Extract(ambiguous).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Header_followers_and_unsupported_pair_rows_keep_their_data_distinct()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Synthetic","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":3,"columnIndex":0,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":3,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = layout });
        var flight = PdfCandidates.Extract([new(1, ["Category: flight"]), .. pages]).Single(item => item.Type == "flight");
        Assert.IsFalse(JsonSerializer.Serialize(flight).Contains("Confirmed", StringComparison.Ordinal));
        const string pair = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Synthetic","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract([new(1, ["Category: lodging"]), .. await ReadLayout(new FakeHandler { Layout = pair })]).Single(item => item.Type == "lodging");
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Synthetic", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Earlier_raw_fields_are_claimed_only_in_supported_formats()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight"},{"content":"Origin:"},{"content":"SIN"},
              {"content":"Origin","spans":[{"offset":50,"length":6}]},
              {"content":"SIN","spans":[{"offset":60,"length":3}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":3}]}]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = split });
        Assert.AreEqual("SIN", PdfCandidates.Extract(pages).Single().Fields.Single(field => field.Name == "origin").Value);
        const string duplicate = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight"},{"content":"Origin | SIN"},
              {"content":"Origin","spans":[{"offset":50,"length":6}]},
              {"content":"SIN","spans":[{"offset":60,"length":3}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":60,"length":3}]}]}]}}
            """;
        var repeated = await ReadLayout(new FakeHandler { Layout = duplicate });
        Assert.AreEqual("SIN", PdfCandidates.Extract(repeated).Single().Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public async Task Positioned_and_unpositioned_private_copies_preserve_independent_properties()
    {
        const string positioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
              {"content":"Hilton","spans":[{"offset":100,"length":6}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":6}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = positioned });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(pages).Single().Fields.Single(field => field.Name == "property").Value);
        const string unpositioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var ambiguous = await ReadLayout(new FakeHandler { Layout = unpositioned });
        Assert.IsFalse(PdfCandidates.Extract(ambiguous).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Provider_page_set_must_match_local_pages()
    {
        var handler = new FakeHandler { Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":2,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""" };
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler));
        var owner = await host.Bootstrap();
        var response = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "pdf_provider_unavailable");
    }

    [TestMethod]
    public async Task Empty_category_cells_and_mixed_anchor_rows_fail_closed()
    {
        const string empty = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = empty });
        Assert.IsFalse(PdfCandidates.Extract(pages).Any(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
        const string mixed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = mixed }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
    }

    [TestMethod]
    public void Raw_private_property_values_and_blank_category_continuations_close_bookings()
    {
        var privateValue = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Booking reference ABC123"])]);
        Assert.IsFalse(JsonSerializer.Serialize(privateValue).Contains("ABC123", StringComparison.Ordinal));
        var blank = PdfCandidates.Extract([new(1, ["Category: flight", "Category:", "   ", "Origin: SIN"])]);
        Assert.IsFalse(blank.Any(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
    }

    [TestMethod]
    public async Task Numeric_and_hyphenated_private_labels_exclude_values_without_dropping_guest_houses()
    {
        var raw = PdfCandidates.Extract([new(1, ["Category: flight", "Booking reference: XY123", "Flight number: XY123",
            "Category: lodging", "Property: Seaside Guest House", "Property: Guest-name Alice Smith"])]);
        var flight = raw.Single(item => item.Type == "flight");
        Assert.IsFalse(flight.Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var stay = raw.Single(item => item.Type == "lodging");
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Alice", StringComparison.Ordinal));
        var named = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Seaside Guest House"])]);
        Assert.AreEqual("Seaside Guest House", named.Single().Fields.Single(field => field.Name == "property").Value);
        var numeric = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Booking reference 123456"])]);
        Assert.IsFalse(JsonSerializer.Serialize(numeric).Contains("123456", StringComparison.Ordinal));
        const string empty = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var result = await ReadLayout(new FakeHandler { Layout = empty });
        Assert.IsFalse(PdfCandidates.Extract(result).Any(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
    }

    [TestMethod]
    public async Task Numeric_inline_private_references_are_excluded_but_passenger_occurrences_keep_names()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: 123456"},{"content":"Property: 654321"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Booking reference 123456","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Passport number 654321","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = layout });
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("123456", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("654321", StringComparison.Ordinal));
        const string passenger = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Passenger 1 Alice Smith","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var privatePages = await ReadLayout(new FakeHandler { Layout = passenger });
        Assert.IsFalse(JsonSerializer.Serialize(privatePages).Contains("Alice Smith", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Raw_split_hyphenated_and_fragment_private_values_are_not_supported_fields()
    {
        var split = PdfCandidates.Extract([new(1, ["Category: flight", "Booking reference", "XY123", "Flight number: XY123"])]);
        Assert.IsFalse(split.Any(item => item.Fields.Any(field => field.Name == "flightNumber" && field.Value is not null)));
        var fragment = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Synthetic Person", "Property: Synthetic"])]);
        Assert.IsFalse(fragment.Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        var hyphen = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Guest-name Alice", "Property: Booking-reference 123456"])]);
        Assert.IsFalse(JsonSerializer.Serialize(hyphen).Contains("Alice", StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(hyphen).Contains("123456", StringComparison.Ordinal));
        const string inline = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: 123456"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Booking reference 123456","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = inline });
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("123456", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Table_and_single_field_boundaries_reject_crossings_and_inline_private_values()
    {
        const string table = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":17}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                  {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                  {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":11}]},
                  {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}]}
              ]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = table }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);
        const string single = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Category: lodging","spans":[{"offset":50,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var singleError = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = single }));
        Assert.AreEqual("pdf_unsupported_layout", singleError.Code);
        const string privateCell = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight"},{"content":"Flight: ABC123"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Booking reference: ABC123","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var privatePages = await ReadLayout(new FakeHandler { Layout = privateCell });
        Assert.IsFalse(JsonSerializer.Serialize(privatePages).Contains("ABC123", StringComparison.Ordinal));
        const string numeric = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Passenger 1","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var numericPages = await ReadLayout(new FakeHandler { Layout = numeric });
        Assert.IsFalse(JsonSerializer.Serialize(numericPages).Contains("Alice", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Unlocated_spans_resolve_uniquely_and_reject_ambiguous_or_overlimit_cells()
    {
        const string unique = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Origin","spans":[{"offset":20,"length":6}]},
              {"content":"SIN","spans":[{"offset":30,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","spans":[{"offset":30,"length":3}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = unique });
        Assert.AreEqual("SIN", PdfCandidates.Extract(pages).Single().Fields.Single(field => field.Name == "origin").Value);
        const string ambiguous = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"SIN","spans":[{"offset":20,"length":3}]}]},
              {"pageNumber":2,"lines":[{"content":"SIN","spans":[{"offset":20,"length":3}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"SIN","spans":[{"offset":20,"length":3}]}]}]}}
            """;
        var ambiguousError = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = ambiguous }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguousError.Code);
        var cells = Enumerable.Range(0, 401).Select(index =>
            $$"""{"rowIndex":{{index}},"columnIndex":0,"content":"Synthetic"{{(index == 400 ? ",\"spans\":\"bad\"" : "")}}}""");
        var overflow = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[""" +
            string.Join(',', cells) + """]}]}}""";
        var complex = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = overflow }));
        Assert.AreEqual("pdf_too_complex", complex.Code);
    }

    [TestMethod]
    public async Task Embedded_private_labels_are_excluded_from_reconstructed_property_fields()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":3}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":2,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":8}]},
                {"rowIndex":0,"columnIndex":3,"content":"Booking reference ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = layout });
        Assert.IsFalse(JsonSerializer.Serialize(pages).Contains("ABC123", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(pages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Category_free_rows_reject_a_boundary_before_mapping_and_space_only_raw_does_not_claim()
    {
        const string crossed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"SIN","spans":[{"offset":20,"length":3}]},
              {"content":"Category: ground","spans":[{"offset":50,"length":16}]},
              {"content":"JFK","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":11}]},
                {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var crossedError = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = crossed }));
        Assert.AreEqual("pdf_unsupported_layout", crossedError.Code);
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight"},{"content":"Origin SIN"},
              {"content":"Origin","spans":[{"offset":40,"length":6}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = raw });
        Assert.AreEqual("SIN", PdfCandidates.Extract(pages).Single().Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public void An_overlong_value_clears_the_pending_field()
    {
        var candidates = PdfCandidates.Extract([new(1, ["Category: lodging", "Property:", new string('A', 181), "Notes"])]);
        Assert.IsFalse(candidates.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
    }

    [TestMethod]
    public async Task An_invalidated_pin_stops_before_azure_transfer()
    {
        var local = new BlockingLocal();
        var handler = new FakeHandler();
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: ApprovedProvider(handler), local: local);
        var owner = await host.Bootstrap();
        var upload = host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        try
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (local.Entered == 0 && DateTime.UtcNow < until) await Task.Delay(10);
            Assert.AreEqual(1, local.Entered);
            host.Store.DeleteTrip(owner.Trip);
            local.Release.TrySetResult(true);
            Assert.AreEqual(HttpStatusCode.Conflict, (await upload).StatusCode);
            Assert.AreEqual(0, handler.Calls);
        }
        finally { local.Release.TrySetResult(true); }
    }

    [TestMethod]
    public async Task An_invalidated_pin_cancels_credentials_before_the_azure_post()
    {
        var handler = new FakeHandler();
        var credential = new BlockingCredential();
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), credential);
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider);
        var owner = await host.Bootstrap();
        var upload = host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            PdfFixtures.Document([["Category: flight", "Origin: SIN"]]));
        await credential.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Store.DeleteTrip(owner.Trip);
        Assert.AreEqual(HttpStatusCode.Conflict, (await upload.WaitAsync(TimeSpan.FromSeconds(5))).StatusCode);
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task A_third_upload_is_pinned_before_waiting_for_a_slot()
    {
        var local = new BlockingLocal();
        await using var host = await Host.Start(local: local);
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/pdf";
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var first = host.Send("POST", path, owner, pdf);
        var second = host.Send("POST", path, owner, pdf);
        try
        {
            await local.BothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var third = host.Send("POST", path, owner, pdf);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (host.Store.ActivePins(owner.Trip) < 3 && DateTime.UtcNow < until) await Task.Delay(10);
            Assert.AreEqual(3, host.Store.ActivePins(owner.Trip));
            host.Store.DeleteTrip(owner.Trip);
            local.Release.TrySetResult(true);
            var results = await Task.WhenAll(first, second, third);
            Assert.IsTrue(results.All(result => result.StatusCode == HttpStatusCode.Conflict));
        }
        finally { local.Release.TrySetResult(true); }
    }

    [TestMethod]
    public async Task Ambiguous_private_label_rows_reject_but_confirmed_headers_stay_valid()
    {
        const string ambiguous = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var rejected = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = ambiguous }));
        Assert.AreEqual("pdf_unsupported_layout", rejected.Code);
        const string confirmed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Hilton","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var stay = PdfCandidates.Extract([new(1, ["Category: lodging"]), .. await ReadLayout(new FakeHandler { Layout = confirmed })]).Single();
        Assert.AreEqual("Hilton", stay.Fields.Single(field => field.Name == "property").Value);
        Assert.IsFalse(JsonSerializer.Serialize(stay).Contains("Alice", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Cross_page_unsupported_source_labels_only_suppress_their_own_page()
    {
        const string layout = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Category: lodging","polygon":[0,10,2,10,2,11,0,11]},
                {"content":"Guest","polygon":[0,0,2,0,2,1,0,1]}]},
              {"pageNumber":2,"lines":[{"content":"Category: flight","polygon":[0,10,2,10,2,11,0,11]},
                {"content":"Origin: SIN","polygon":[0,0,2,0,2,1,0,1]},
                {"content":"Alice","polygon":[0,20,2,20,2,21,0,21]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1,"polygon":[0,0,2,0,2,1,0,1]}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":2,"polygon":[0,20,2,20,2,21,0,21]}]}
              ]}]}}
            """;
        var pages = await ReadLayout(new FakeHandler { Layout = layout });
        Assert.IsFalse(pages[0].Lines.Contains("Guest"));
        Assert.IsTrue(pages[1].Lines.Contains("Origin: SIN"));
        Assert.IsFalse(pages[1].Lines.Contains("Alice"));
        Assert.AreEqual("SIN", PdfCandidates.Extract(pages).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public async Task Positioned_split_fields_and_embedded_private_copies_keep_independent_values()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                  {"content":"Origin:","spans":[{"offset":30,"length":7}]},{"content":"SIN","spans":[{"offset":50,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]}
              ]}]}}
            """;
        var separate = await ReadLayout(new FakeHandler { Layout = split });
        Assert.AreEqual("SIN", PdfCandidates.Extract(separate).Single().Fields.Single(field => field.Name == "origin").Value);
        const string embedded = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight"},{"content":"Property: Booking reference ABC123"},{"content":"Flight: ABC123"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var privateCopy = await ReadLayout(new FakeHandler { Layout = embedded });
        Assert.IsFalse(JsonSerializer.Serialize(privateCopy).Contains("ABC123", StringComparison.Ordinal));
        Assert.IsFalse(PdfCandidates.Extract(privateCopy).Any(item => item.Fields.Any(field => field.Name == "flightNumber" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Raw_and_inline_boundaries_block_same_page_or_split_bookings()
    {
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"SIN","spans":[{"offset":100,"length":3}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var samePage = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = raw }));
        Assert.AreEqual("pdf_unsupported_layout", samePage.Code);
        const string inline = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category: lodging","boundingRegions":[{"pageNumber":2}]}]},
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}]}
                ]}]}}
            """;
        var split = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = inline }));
        Assert.AreEqual("pdf_unsupported_layout", split.Code);
        const string standalone = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}]}]}]}}
            """;
        var stay = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = standalone })).Single();
        Assert.AreEqual("lodging", stay.Type);
        const string partial = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                {"content":"Category: flight Origin: SIN","spans":[{"offset":30,"length":28}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":28}]}
              ]}]}}
            """;
        var ambiguous = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = partial }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguous.Code);
    }

    [TestMethod]
    public async Task Review_mapping_keeps_explicit_placement_and_drops_private_values()
    {
        const string explicitPlacement = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","spans":[{"offset":10,"length":16}]},
                {"content":"SIN","spans":[{"offset":20,"length":3}]},
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"Notes","spans":[{"offset":120,"length":5}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var missed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = explicitPlacement }));
        Assert.AreEqual("pdf_unsupported_layout", missed.Code);
        Assert.AreEqual(422, missed.Status);

        const string sparse = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property"},{"content":"Passenger"},{"content":"Alice"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var sparsePages = await ReadLayout(new FakeHandler { Layout = sparse });
        Assert.IsFalse(PdfCandidates.Extract(sparsePages).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)), JsonSerializer.Serialize(sparsePages));

        const string consumed = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                {"content":"Hotel","spans":[{"offset":40,"length":5}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Hotel","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":5}]},
                {"rowIndex":0,"columnIndex":3,"content":"Booking reference","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":4,"content":"ABC123","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var consumedPages = await ReadLayout(new FakeHandler { Layout = consumed });
        Assert.IsFalse(JsonSerializer.Serialize(consumedPages).Contains("ABC123", StringComparison.Ordinal), JsonSerializer.Serialize(consumedPages));
        Assert.IsFalse(PdfCandidates.Extract(consumedPages).Any(item => item.Fields.Any(field => field.Value == "Booking reference")), JsonSerializer.Serialize(consumedPages));

        const string sourceLabel = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property:"},{"content":"Passenger"},{"content":"Alice"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var labeled = await ReadLayout(new FakeHandler { Layout = sourceLabel });
        Assert.IsFalse(PdfCandidates.Extract(labeled).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)), JsonSerializer.Serialize(labeled));

        const string formHeaders = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category","spans":[{"offset":0,"length":8}]},
                {"content":"lodging","spans":[{"offset":9,"length":7}]},
                {"content":"Property","spans":[{"offset":20,"length":8}]},
                {"content":"Hilton","spans":[{"offset":29,"length":6}]},
                {"content":"Status","spans":[{"offset":40,"length":6}]},
                {"content":"Confirmed","spans":[{"offset":47,"length":9}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":9,"length":7}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":8}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":29,"length":6}]},
                {"rowIndex":2,"columnIndex":0,"content":"Status","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":6}]},
                {"rowIndex":2,"columnIndex":1,"content":"Confirmed","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":47,"length":9}]}
              ]}]}}
            """;
        var form = await ReadLayout(new FakeHandler { Layout = formHeaders });
        Assert.AreEqual("Hilton", PdfCandidates.Extract(form).Single().Fields.Single(field => field.Name == "property").Value, JsonSerializer.Serialize(form));
        Assert.IsFalse(form[0].Lines.Any(line => line.Contains("Status", StringComparison.Ordinal)), JsonSerializer.Serialize(form));

        const string gap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property:"},{"content":"Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var gapped = await ReadLayout(new FakeHandler { Layout = gap });
        Assert.IsFalse(JsonSerializer.Serialize(gapped).Contains("Alice", StringComparison.Ordinal), JsonSerializer.Serialize(gapped));
        Assert.IsFalse(PdfCandidates.Extract(gapped).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string merged = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"Property: Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","columnSpan":2,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var crossPage = await ReadLayout(new FakeHandler { Layout = merged });
        Assert.IsFalse(JsonSerializer.Serialize(crossPage).Contains("Smith", StringComparison.Ordinal), JsonSerializer.Serialize(crossPage));
        Assert.IsFalse(PdfCandidates.Extract(crossPage).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string between = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                {"content":"Origin: SIN","spans":[{"offset":20,"length":11}]},
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"Destination: JFK","spans":[{"offset":80,"length":16}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":27,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":11}]},
                {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":92,"length":3}]}
              ]}]}}
            """;
        var moved = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = between }));
        Assert.AreEqual("pdf_unsupported_layout", moved.Code);
        Assert.AreEqual(422, moved.Status);

        const string prefixed = """
            {"status":"succeeded","analyzeResult":{"pages":[
                {"pageNumber":1,"lines":[]},
                {"pageNumber":2,"lines":[{"content":"Category: lodging"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var prefix = await ReadLayout(new FakeHandler { Layout = prefixed });
        Assert.IsFalse(JsonSerializer.Serialize(prefix).Contains("Alice", StringComparison.Ordinal), JsonSerializer.Serialize(prefix));
        Assert.IsFalse(PdfCandidates.Extract(prefix).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));

        const string region = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","polygon":[0,0,2,0,2,1,0,1]},
                {"content":"Notes","polygon":[0,4,2,4,2,5,0,5]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":6}],"polygon":[0,2,1,2,1,3,0,3]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":110,"length":3}],"polygon":[1,2,2,2,2,3,1,3]}
              ]}]}}
            """;
        var placed = await ReadLayout(new FakeHandler { Layout = region });
        Assert.AreEqual("SIN", PdfCandidates.Extract(placed).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value, JsonSerializer.Serialize(placed));

        const string spannedGap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]},
                {"content":"Notes","spans":[{"offset":200,"length":5}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":11}]},
                {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":92,"length":3}]}
              ]}]}}
            """;
        var spanned = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = spannedGap }));
        Assert.AreEqual("pdf_unsupported_layout", spanned.Code);

        const string regionGap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","polygon":[0,0,2,0,2,1,0,1]},
                {"content":"Category: lodging","polygon":[0,4,2,4,2,5,0,5]},
                {"content":"Notes","polygon":[0,8,2,8,2,9,0,9]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"polygon":[0,2,1,2,1,3,0,3]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"polygon":[1,2,2,2,2,3,1,3]},
                {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"polygon":[0,6,1,6,1,7,0,7]},
                {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"polygon":[1,6,2,6,2,7,1,7]}
              ]}]}}
            """;
        var regional = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = regionGap }));
        Assert.AreEqual("pdf_unsupported_layout", regional.Code);

        const string ambiguousGap = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: lodging"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Alice","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":3,"content":"Smith","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var ambiguousGapFailure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = ambiguousGap }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguousGapFailure.Code);
        Assert.AreEqual(422, ambiguousGapFailure.Status);
    }

    [TestMethod]
    public async Task Review_boundaries_keep_split_categories_and_headers_out_of_candidates()
    {
        var split = PdfCandidates.Extract([new(1, ["Category: flight", "Category:", "Origin: SIN"])]);
        Assert.IsFalse(split.Any(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));

        const string tableBoundary = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Notes"}]}],
              "tables":[
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                  {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                  {"rowIndex":0,"columnIndex":2,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":11}]},
                  {"rowIndex":0,"columnIndex":3,"content":"JFK","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":110,"length":3}]}
                ]},
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":17}]}
                ]}
              ]}}
            """;
        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = tableBoundary }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);

        const string headerOnly = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging"},{"content":"Property"},{"content":"Passenger"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var headers = await ReadLayout(new FakeHandler { Layout = headerOnly });
        Assert.IsFalse(PdfCandidates.Extract(headers).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value == "Passenger")), JsonSerializer.Serialize(headers));

        const string inline = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":16}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":90,"length":6}]},
                {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var inlineCross = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = inline }));
        Assert.AreEqual("pdf_unsupported_layout", inlineCross.Code);

        const string singleField = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight"},
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Ada","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var single = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = singleField }));
        Assert.AreEqual("pdf_unsupported_layout", single.Code);

        const string unanchored = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":50,"length":17}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
              ]}]}}
            """;
        var missingAnchor = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = unanchored }));
        Assert.AreEqual("pdf_unsupported_layout", missingAnchor.Code);
    }

    [TestMethod]
    public async Task Private_raw_labels_wrap_and_exclude_only_token_bounded_fragments()
    {
        var bare = PdfCandidates.Extract([new(1, ["Category: lodging", "Property:", "Passenger", "Alice Smith", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(bare.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var inlineLabel = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Passenger"])]);
        Assert.IsFalse(inlineLabel.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var wrapped = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger", "Alice", "Smith", "Property: Smith"])]);
        Assert.IsFalse(wrapped.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var occurrence = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger 1", "Alice Smith", "Property: Alice", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(occurrence.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var embedded = PdfCandidates.Extract([new(1, ["Category: flight", "Property: Booking reference XY123", "Flight number: XY123"])]);
        Assert.IsFalse(embedded.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        Assert.IsFalse(embedded.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var shortName = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Ada Lovelace", "Property: Ada"])]);
        Assert.IsFalse(shortName.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var unrelated = PdfCandidates.Extract([new(1, ["Category: lodging", "Guest: Lee", "Property: Sleep Inn"])]);
        Assert.AreEqual("Sleep Inn", unrelated.Single().Fields.Single(field => field.Name == "property").Value);
        var guestHouse = PdfCandidates.Extract([new(1, ["Category: lodging", "Guest: Ada", "Property: Seaside Guest House"])]);
        Assert.AreEqual("Seaside Guest House", guestHouse.Single().Fields.Single(field => field.Name == "property").Value);
        var phrase = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Ada Lovelace", "Property: Ada Lovelace Hotel"])]);
        Assert.IsFalse(phrase.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var whitespace = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Alice Smith", "Property: Room Alice  Smith"])]);
        Assert.IsFalse(whitespace.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var amy = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Amy Smith", "Property: Amy"])]);
        Assert.IsFalse(amy.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var hyphen = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger - name Alice Smith", "Property: Smith"])]);
        Assert.IsFalse(hyphen.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var bareHyphen = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger - name", "Alice Smith", "Property: Smith"])]);
        Assert.IsFalse(bareHyphen.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var reference = PdfCandidates.Extract([new(1, ["Category: flight", "Passport-number ABCD1234", "Flight number: ABCD1234"])]);
        Assert.IsFalse(reference.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var spacedReference = PdfCandidates.Extract([new(1, ["Category: flight", "Passport - number ABCD1234", "Flight number: ABCD1234"])]);
        Assert.IsFalse(spacedReference.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var airport = PdfCandidates.Extract([new(1, ["Category: flight", "Passenger: SIN", "Origin: SIN"])]);
        Assert.IsFalse(airport.Single().Fields.Any(field => field.Name == "origin" && field.Value is not null));
        const string structured = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                {"content":"Property: Booking reference XY123","spans":[{"offset":20,"length":32}]},
                {"content":"Flight number: XY123","spans":[{"offset":80,"length":20}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"Booking reference XY123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":29,"length":23}]},
                {"rowIndex":0,"columnIndex":2,"content":"Flight number","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":13}]},
                {"rowIndex":0,"columnIndex":3,"content":"XY123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":95,"length":5}]}
              ]}]}}
            """;
        var table = await ReadLayout(new FakeHandler { Layout = structured });
        Assert.AreEqual("XY123", PdfCandidates.Extract(table).Single().Fields.Single(field => field.Name == "flightNumber").Value);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => Task.Run(() => PdfCandidates.Extract([new(1, ["Category: flight"])], canceled.Token)));
    }

    [TestMethod]
    public async Task Table_boundary_registry_checks_bare_markers_multi_categories_and_single_pairs()
    {
        const string row = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                  {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]}
                ]},
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":8}]}
                ]}
              ]}}
            """;
        var single = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = row }));
        Assert.AreEqual("pdf_unsupported_layout", single.Code);
        const string multi = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":16}]},
                  {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                  {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]},
                  {"rowIndex":0,"columnIndex":3,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":120,"length":17}]}
                ]},
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Category: ground","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":16}]}
                ]}
              ]}}
            """;
        var categories = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = multi }));
        Assert.AreEqual("pdf_unsupported_layout", categories.Code);
        const string overlaps = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"first","spans":[{"offset":0,"length":100}]},{"content":"overlap","spans":[{"offset":20,"length":10}]}]},
              {"pageNumber":2,"lines":[{"content":"second","spans":[{"offset":50,"length":10}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","spans":[{"offset":50,"length":10}]}]}]}}
            """;
        var ambiguity = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = overlaps }));
        Assert.AreEqual("pdf_unsupported_layout", ambiguity.Code);
        var nested = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = overlaps
            .Replace("\"offset\":20,\"length\":10", "\"offset\":10,\"length\":1", StringComparison.Ordinal) }));
        Assert.AreEqual("pdf_unsupported_layout", nested.Code);
        const string closing = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var closed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = closing }));
        Assert.AreEqual("pdf_unsupported_layout", closed.Code);
        const string standaloneClosing = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var standalone = await ReadLayout(new FakeHandler { Layout = standaloneClosing });
        Assert.IsTrue(standalone.Single().Lines.Contains("Category: [unknown]"));
    }

    [TestMethod]
    public async Task Continued_rows_accept_later_categories_and_reject_overlapping_crossings()
    {
        const string split = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]}]},
              {"pageNumber":2,"lines":[{"content":"JFK","spans":[{"offset":50,"length":3}]},
                {"content":"Category: ground","spans":[{"offset":100,"length":16}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":50,"length":3}]}
              ]}]}}
            """;
        var valid = await ReadLayout(new FakeHandler { Layout = split });
        Assert.AreEqual("JFK", PdfCandidates.Extract(valid).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "destination").Value);
        var invalid = split.Replace("\"content\":\"JFK\",\"spans\":[{\"offset\":50,\"length\":3}]", "\"content\":\"Category: lodging\",\"spans\":[{\"offset\":50,\"length\":17}]", StringComparison.Ordinal);
        var crossing = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = invalid }));
        Assert.AreEqual("pdf_unsupported_layout", crossing.Code);
    }

    [TestMethod]
    public async Task Private_exclusions_respect_placement_fragments_and_wrapped_values()
    {
        var table = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"Alice","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """;
        var unplaced = await ReadLayout(new FakeHandler { Layout = table });
        Assert.IsFalse(PdfCandidates.Extract(unplaced).Any(item => item.Fields.Any(field => field.Name == "property" && field.Value == "Alice")));
        const string placed = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"Property: Booking reference SIN","spans":[{"offset":0,"length":28}]}]},
              {"pageNumber":2,"lines":[{"content":"Category: flight","spans":[{"offset":100,"length":16}]},
                {"content":"Origin: SIN","spans":[{"offset":150,"length":11}]}]}],
              "tables":[
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                  {"rowIndex":0,"columnIndex":1,"content":"Booking reference SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":21}]}]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":150,"length":6}]},
                  {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":158,"length":3}]}]}
              ]}}
            """;
        var independent = await ReadLayout(new FakeHandler { Layout = placed });
        Assert.AreEqual("SIN", PdfCandidates.Extract(independent).Single(item => item.Type == "flight").Fields.Single(field => field.Name == "origin").Value);
        var spaced = PdfCandidates.Extract([new(1, ["Category: lodging", "Guest - name: Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(spaced.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var wrapped = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Alice", "Smith", "Property: Smith"])]);
        Assert.IsFalse(wrapped.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var closed = PdfCandidates.Extract([new(1, ["Category: flight", "Origin: SIN", "Category:", "Guest: Alice Smith", "Destination: JFK"])]);
        Assert.IsFalse(closed.Any(item => item.Fields.Any(field => field.Name == "destination" && field.Value == "JFK")));
        var same = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: ABC123", "Booking reference: ABC123", "Property: HotelABC123"])]);
        Assert.IsFalse(same.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var shortReference = PdfCandidates.Extract([new(1, ["Category: lodging", "Booking reference: 123", "Property: Ocean 123"])]);
        Assert.IsFalse(shortReference.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var fragment = PdfCandidates.Extract([new(1, ["Category: flight", "PNR: AB1234", "Flight number: AB1"])]);
        Assert.IsFalse(fragment.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var whitespace = PdfCandidates.Extract([new(1, ["Category: flight", "Booking reference: XY 123", "Flight number: XY123"])]);
        Assert.IsFalse(whitespace.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var leading = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Guest House Lisbon"])]);
        Assert.AreEqual("Guest House Lisbon", leading.Single().Fields.Single(field => field.Name == "property").Value);
        var independentName = PdfCandidates.Extract([new(1, ["Category: lodging", "Guest: Lee", "Property: Sleep Inn"])]);
        Assert.AreEqual("Sleep Inn", independentName.Single().Fields.Single(field => field.Name == "property").Value);
        var flightReference = PdfCandidates.Extract([new(1, ["Category: flight", "Flight number: PNR 123"])]);
        Assert.IsFalse(flightReference.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var suffix = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Alice Mary Smith", "Property: Mary Smith"])]);
        Assert.IsFalse(suffix.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var property = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Alice Mary Smith", "Property: Smith Hotel"])]);
        Assert.IsFalse(property.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var sharedPrefix = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Synthetic Person", "Property: Synthetic Hotel"])]);
        Assert.AreEqual("Synthetic Hotel", sharedPrefix.Single().Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Mapping_large_positioned_tables_observes_the_work_budget()
    {
        var json = new StringBuilder("""{"status":"succeeded","analyzeResult":{"pages":[""");
        for (var page = 1; page <= 25; page++)
        {
            if (page > 1) json.Append(',');
            json.Append($"{{\"pageNumber\":{page},\"lines\":[");
            for (var line = 0; line < 400; line++)
            {
                if (line > 0) json.Append(',');
                json.Append($"{{\"content\":\"N\",\"spans\":[{{\"offset\":{page * 100000 + line},\"length\":1}}]}}");
            }
            json.Append("]}");
        }
        json.Append("""],"tables":[{"cells":[""");
        for (var row = 0; row < 5000; row++)
        {
            if (row > 0) json.Append(',');
            var page = row / 200 + 1;
            var offset = page * 100000 + 50000 + row * 10;
            json.Append($"{{\"rowIndex\":{row},\"columnIndex\":0,\"content\":\"Origin\",\"boundingRegions\":[{{\"pageNumber\":{page}}}],\"spans\":[{{\"offset\":{offset},\"length\":6}}]}},");
            json.Append($"{{\"rowIndex\":{row},\"columnIndex\":1,\"content\":\"SIN\",\"boundingRegions\":[{{\"pageNumber\":{page}}}],\"spans\":[{{\"offset\":{offset + 6},\"length\":3}}]}}");
        }
        json.Append("]}]}}");
        var failure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = json.ToString() }));
        Assert.AreEqual("pdf_too_complex", failure.Code);
    }

    [TestMethod]
    public async Task Same_table_category_boundaries_and_raw_closing_markers_stay_visible()
    {
        const string same = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":16}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]},
                {"rowIndex":0,"columnIndex":3,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":120,"length":17}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category: ground","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":16}]}
              ]}]}}
            """;
        var crossing = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = same }));
        Assert.AreEqual("pdf_unsupported_layout", crossing.Code);
        const string raw = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Category","spans":[{"offset":50,"length":8}]},
              {"content":"Origin: SIN","spans":[{"offset":100,"length":11}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]}
              ]}]}}
            """;
        var rawCrossing = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = raw }));
        Assert.AreEqual("pdf_unsupported_layout", rawCrossing.Code);
        var eof = await ReadLayout(new FakeHandler { Layout = raw.Replace("\"offset\":50,\"length\":8", "\"offset\":150,\"length\":8", StringComparison.Ordinal) });
        Assert.IsTrue(eof.Single().Lines.Contains("Category"));
        var occurrence = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger - name 2 Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(occurrence.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var prefix = PdfCandidates.Extract([new(1, ["Category: flight", "Booking reference: ABC123", "Origin: ABC"])]);
        Assert.IsFalse(prefix.Single().Fields.Any(field => field.Name == "origin" && field.Value is not null));
    }

    [TestMethod]
    public async Task Raw_private_occurrences_fragments_and_positioned_fields_stay_distinct()
    {
        foreach (var label in new[] { "Passenger-1", "Guest-name-1", "Passenger - name 2" })
        {
            var value = PdfCandidates.Extract([new(1, ["Category: lodging", $"Property: {label} Alice Smith", "Property: Alice Smith"])]);
            Assert.IsFalse(value.Single().Fields.Any(field => field.Name == "property" && field.Value is not null), label);
        }
        var separatorFree = PdfCandidates.Extract([new(1, ["Category: lodging", "Property:", "Hilton Passenger Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(separatorFree.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var continuation = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Passenger", "Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(continuation.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var splitGuest = PdfCandidates.Extract([new(1, ["Category: lodging", "Property:", "Guest House Lisbon"])]);
        Assert.AreEqual("Guest House Lisbon", splitGuest.Single().Fields.Single(field => field.Name == "property").Value);
        var origin = PdfCandidates.Extract([new(1, ["Category: flight", "Passenger: SIN Smith", "Origin: SIN"])]);
        Assert.IsFalse(origin.Single().Fields.Any(field => field.Name == "origin" && field.Value is not null));
        var shortReference = PdfCandidates.Extract([new(1, ["Category: flight", "Booking reference: AB", "Flight number: AB1"])]);
        Assert.IsFalse(shortReference.Single().Fields.Any(field => field.Name == "flightNumber" && field.Value is not null));
        var shortFragment = PdfCandidates.Extract([new(1, ["Category: lodging", "PNR: AB1234", "Property: AB"])]);
        Assert.IsFalse(shortFragment.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        const string positioned = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Passenger: SIN","spans":[{"offset":20,"length":14}]},
              {"content":"Origin: SIN","spans":[{"offset":80,"length":11}]}]}]}}
            """;
        var samePage = await ReadLayout(new FakeHandler { Layout = positioned });
        Assert.AreEqual("SIN", PdfCandidates.Extract(samePage).Single().Fields.Single(field => field.Name == "origin").Value);
        var reference = await ReadLayout(new FakeHandler { Layout = positioned.Replace("Passenger: SIN", "Booking reference: SIN", StringComparison.Ordinal) });
        Assert.AreEqual("SIN", PdfCandidates.Extract(reference).Single().Fields.Single(field => field.Name == "origin").Value);
    }

    [TestMethod]
    public async Task A_purge_while_the_body_is_pinned_cannot_repopulate_the_draft()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var pdf = PdfFixtures.Document([["Category: flight", "Origin: SIN"]]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = new HoldContent(pdf, release.Task, "application/pdf");
        var upload = host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, body);
        try
        {
            await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var until = DateTime.UtcNow.AddSeconds(5);
            while (host.Store.TrackedTrips == 0 && DateTime.UtcNow < until) await Task.Delay(10);
            Assert.AreEqual(1, host.Store.TrackedTrips);
            host.Store.DeleteTrip(owner.Trip);
            release.SetResult();
            var rejected = await upload;
            Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
            Assert.AreEqual(0, host.Store.Count);
            Assert.AreEqual(0, host.Store.TrackedTrips);
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    public void Whitespace_and_short_private_fragments_are_not_supported_properties()
    {
        var spaced = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Alice Smith", "Property: Room Alice  Smith", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(spaced.Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
        var shortName = PdfCandidates.Extract([new(1, ["Category: lodging", "Passenger: Amy Smith", "Property: Amy", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(shortName.Any(item => item.Fields.Any(field => field.Name == "property" && field.Value is not null)));
    }

    [TestMethod]
    public async Task Nested_spans_and_unpaired_categories_do_not_cross_bookings()
    {
        const string nested = """
            {"status":"succeeded","analyzeResult":{"pages":[
              {"pageNumber":1,"lines":[{"content":"wide","spans":[{"offset":0,"length":100}]},{"content":"inner","spans":[{"offset":10,"length":1}]}]},
              {"pageNumber":2,"lines":[{"content":"later","spans":[{"offset":50,"length":1}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":50,"length":1}]}]}]}}
            """;
        var nestedFailure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = nested }));
        Assert.AreEqual("pdf_unsupported_layout", nestedFailure.Code);

        const string unpaired = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":8}]},
                {"rowIndex":2,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":70,"length":6}]},
                {"rowIndex":2,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]}
              ]}]}}
            """;
        var unpairedFailure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = unpaired }));
        Assert.AreEqual("pdf_unsupported_layout", unpairedFailure.Code);

        const string segments = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[
                {"cells":[
                  {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]},
                  {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":10,"length":6}]},
                  {"rowIndex":0,"columnIndex":2,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":70,"length":6}]},
                  {"rowIndex":0,"columnIndex":3,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]}
                ]},
                {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category: ground","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":16}]}]}
              ]}}
            """;
        var segmentFailure = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = segments }));
        Assert.AreEqual("pdf_unsupported_layout", segmentFailure.Code);
    }

    [TestMethod]
    public async Task Delimited_private_labels_repeated_placements_and_reference_fragments_stay_out_of_drafts()
    {
        foreach (var line in new[]
        {
            "Notes: Hilton Booking reference: XY123",
            "Property: Hilton Booking reference:XY123",
            "Property: Hilton Booking reference|XY123",
            "Property: Hilton Booking reference\tXY123"
        })
        {
            var copied = PdfCandidates.Extract([new(1, ["Category: flight", line, "Flight number: XY123"])]);
            Assert.IsFalse(copied.Single().Fields.Any(field => field.Value == "XY123"), line);
            Assert.IsFalse(JsonSerializer.Serialize(copied).Contains("XY123", StringComparison.Ordinal), line);
        }
        var fragment = PdfCandidates.Extract([new(1, ["Category: lodging", "PNR: ABC123", "Property: Ocean ABC", "Check-in: 2027-04-02", "Check-out: 2027-04-04"])]);
        Assert.IsFalse(fragment.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var positioned = new PdfPage(1, ["Guest: Alice Smith", "Guest: Alice Smith", "Category: lodging", "Property: Alice", "Check-in: 2027-04-02", "Check-out: 2027-04-04"])
        {
            LinePlacements =
            [
                new(1, [(0, 18)], null),
                new(1, [(100, 118)], null),
                new(1, [(200, 217)], null),
                new(1, [(100, 115)], null),
                new(1, [(220, 240)], null),
                new(1, [(250, 271)], null)
            ]
        };
        Assert.IsFalse(PdfCandidates.Extract([positioned]).Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var unpositioned = new PdfPage(1, ["Guest: Alice Smith", "Guest: Alice Smith", "Category: lodging", "Property: Alice"])
        {
            LinePlacements =
            [
                new(1, [(0, 18)], null),
                new(1, [], null),
                new(1, [(200, 217)], null),
                new(1, [(400, 415)], null)
            ]
        };
        Assert.IsFalse(PdfCandidates.Extract([unpositioned]).Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        const string table = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"PNR: ABC123","spans":[{"offset":0,"length":11}]},
              {"content":"Category: lodging","spans":[{"offset":40,"length":17}]},
              {"content":"Property: Ocean ABC123","spans":[{"offset":4,"length":22}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"PNR","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":3}]},
                {"rowIndex":0,"columnIndex":1,"content":"ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":4,"length":8}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":4,"length":8}]},
                {"rowIndex":1,"columnIndex":1,"content":"Ocean ABC123","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":4,"length":12}]}
              ]}]}}
            """;
        var forwarded = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = table }));
        Assert.IsFalse(forwarded.Any(item => item.Fields.Any(field => field.Value is not null && field.Value.Contains("ABC", StringComparison.Ordinal))));
        const string repeated = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Guest: Alice Smith","spans":[{"offset":0,"length":18}]},
              {"content":"Guest: Alice Smith","spans":[{"offset":100,"length":18}]},
              {"content":"Category: lodging","spans":[{"offset":200,"length":17}]},
              {"content":"Property: Alice","spans":[{"offset":100,"length":15}]},
              {"content":"Check-in: 2027-04-02","spans":[{"offset":220,"length":20}]},
              {"content":"Check-out: 2027-04-04","spans":[{"offset":250,"length":21}]}]}]}}
            """;
        var second = PdfCandidates.Extract(await ReadLayout(new FakeHandler { Layout = repeated }));
        Assert.IsFalse(second.Single().Fields.Any(field => field.Name == "property" && field.Value is not null));
        var overlong = new string('A', 181);
        var marker = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Category: PLACEHOLDER","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"JFK","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """.Replace("PLACEHOLDER", overlong, StringComparison.Ordinal) }));
        Assert.AreEqual("pdf_unsupported_layout", marker.Code);
        var sibling = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":16}]},
                {"rowIndex":0,"columnIndex":1,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":11}]},
                {"rowIndex":0,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":100,"length":3}]},
                {"rowIndex":0,"columnIndex":3,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":17}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", sibling.Code);
        var leading = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Destination","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":11}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":3}]},
                {"rowIndex":0,"columnIndex":2,"content":"Category: flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":16}]},
                {"rowIndex":0,"columnIndex":3,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":17}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", leading.Code);
        var annotated = Enumerable.Range(0, 400).Select(index =>
            new AzurePdfLayoutProvider.PdfPrivateValue("PNR", $"REF{index:000}XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX", new(0, [], null))).ToArray();
        var pages = Enumerable.Range(1, 25).Select(page => new PdfPage(page, ["Category: flight", "Origin: SIN"]) { PrivateValues = annotated }).ToArray();
        var extracted = PdfCandidates.Extract(pages);
        Assert.AreEqual(25, extracted.Length);
        Assert.IsTrue(extracted.All(item => item.Fields.Any(field => field.Name == "origin" && field.Value == "SIN")));
    }

    [TestMethod]
    public async Task Review_private_continuations_page_spans_and_aliases_stay_unconfirmed()
    {
        var continued = PdfCandidates.Extract(await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                  {"content":"Category: lodging"},{"content":"Passenger: Alice"},{"content":"Smith"},{"content":"Property: Smith"}]}],
                  "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Notes","boundingRegions":[{"pageNumber":1}]},
                  {"rowIndex":0,"columnIndex":1,"content":"unrelated","boundingRegions":[{"pageNumber":1}]}]}]}}
                """
        }));
        Assert.IsFalse(continued.Any(candidate => Leaks(candidate, "Smith")));

        var crossed = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[
                  {"pageNumber":1,"spans":[{"offset":0,"length":100}],"lines":[]},
                  {"pageNumber":2,"spans":[{"offset":100,"length":100}],"lines":[]}],
                  "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],
                  "spans":[{"offset":95,"length":13}]}]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", crossed.Code);

        var trailing = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
                  "tables":[{"cells":[
                    {"rowIndex":0,"columnIndex":0,"content":"Category: flight","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                    {"rowIndex":1,"columnIndex":2,"content":"Category: ground","boundingRegions":[{"pageNumber":1}]}
                  ]}]}}
                """
        }));
        Assert.AreEqual("pdf_unsupported_layout", trailing.Code);

        var closed = PdfCandidates.Extract(await ReadLayout(new FakeHandler
        {
            Layout = """
                {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                  {"content":"Category: flight","spans":[{"offset":20,"length":16}]},
                  {"content":"Origin: SIN","spans":[{"offset":40,"length":11}]},
                  {"content":"Category","spans":[{"offset":60,"length":8}]},
                  {"content":"Destination: LHR","spans":[{"offset":80,"length":16}]}]}],
                  "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category",
                  "boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":8}]}]}]}}
                """
        }));
        Assert.IsFalse(closed.Any(candidate => candidate.Fields.Any(field => field.Value == "LHR")));

        var pages = string.Join(',', Enumerable.Range(1, 26).Select(number =>
            "{\"pageNumber\":" + number + ",\"lines\":[{\"content\":\"Category: flight\"}]}"));
        var invalidPage = await Assert.ThrowsExactlyAsync<PdfImportException>(async () =>
            await ReadLayout(new FakeHandler { Layout = "{\"status\":\"succeeded\",\"analyzeResult\":{\"pages\":[" + pages + "]}}" }));
        Assert.AreEqual("pdf_provider_unavailable", invalidPage.Code);

        var reference = PdfCandidates.Extract(await new LocalPdfLayoutProvider().Read(PdfFixtures.Document([
            ["Category: lodging", "Property: Hilton Booking ref ABC123", "Check-in: 2027-04-02", "Check-out: 2027-04-04", "Time zone: Asia/Singapore"]
        ]), default));
        Assert.IsFalse(reference.Any(candidate => Leaks(candidate, "ABC123")));

        var numbered = PdfCandidates.Extract(await new LocalPdfLayoutProvider().Read(PdfFixtures.Document([
            ["Category: flight", "Booking reference 1: XY123", "Passport number 1: AB123", "Origin: SIN", "Destination: JFK",
                "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00", "Time zone: Asia/Singapore"]
        ]), default));
        Assert.IsFalse(numbered.Any(candidate => Leaks(candidate, "XY123") || Leaks(candidate, "AB123")));
    }

    private static bool Leaks(PdfCandidate candidate, string token) =>
        candidate.Fields.Any(field => field.Value?.Contains(token, StringComparison.OrdinalIgnoreCase) == true ||
            field.Evidence?.Text.Contains(token, StringComparison.OrdinalIgnoreCase) == true);

    [TestMethod]
    public async Task Review_private_aliases_split_headers_and_ambiguous_cross_page_boundaries()
    {
        foreach (var label in new[] { "Passenger #1", "Confirmation code", "Passport-1", "PNR-1" })
        {
            var value = label.StartsWith("Passenger", StringComparison.Ordinal) ? "Alice Smith" : "XY123";
            var field = label.StartsWith("Passenger", StringComparison.Ordinal) ? "Property" : "Flight number";
            var category = field == "Property" ? "lodging" : "flight";
            var raw = await new LocalPdfLayoutProvider().Read(PdfFixtures.Document([[
                "Category: " + category, label + (label.EndsWith('1') && !label.Contains('#') ? " " : ": ") + value, field + ": " + value]]), default);
            Assert.IsFalse(PdfCandidates.Extract(raw).Any(candidate => Leaks(candidate, value)), label);
        }
        var structured = await ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging"},{"content":"Passenger"},{"content":"Alice Smith"},{"content":"Property: Alice Smith"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]}]}]}}
            """ });
        Assert.IsFalse(PdfCandidates.Extract(structured).Any(candidate => Leaks(candidate, "Alice Smith")));
        var names = PdfCandidates.Extract([new(1, ["Category: lodging", "Name: Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(names.Any(candidate => Leaks(candidate, "Alice Smith")));
        var numeric = PdfCandidates.Extract([new(1, ["Category: lodging", "Booking reference 123456 XY", "Property: 123456"])]);
        Assert.IsFalse(numeric.Any(candidate => Leaks(candidate, "123456")));
        var confirmation = await ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Flight number: XY123"}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Confirmation code","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":0,"columnIndex":1,"content":"XY123","boundingRegions":[{"pageNumber":1}]}]}]}}
            """ });
        Assert.IsFalse(PdfCandidates.Extract(confirmation).Any(candidate => Leaks(candidate, "XY123")));
        var crossing = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}]}]},
              {"cells":[{"rowIndex":0,"columnIndex":0,"content":"Category: ground","boundingRegions":[{"pageNumber":2}]}]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", crossing.Code);
        var blank = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Category","spans":[{"offset":20,"length":8}]},
              {"content":"   ","spans":[{"offset":30,"length":3}]},
              {"content":"Origin: SIN","spans":[{"offset":50,"length":11}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
              {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":3}]}]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", blank.Code);
        var positioned = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","spans":[{"offset":0,"length":17}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":6}]},
              {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":30,"length":3}]},
              {"rowIndex":0,"columnIndex":2,"content":"Category","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":40,"length":8}]},
              {"rowIndex":0,"columnIndex":3,"content":"flight","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":50,"length":6}]}]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", positioned.Code);
        var header = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight","spans":[{"offset":0,"length":16}]},
              {"content":"Destination: LHR","spans":[{"offset":80,"length":16}]}]}],"tables":[{"cells":[
              {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Category","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":1,"columnIndex":0,"content":"ground"},
              {"rowIndex":1,"columnIndex":1,"content":"LHR","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":80,"length":3}]}]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", header.Code);
        var mixed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[
              {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":1,"columnIndex":0,"content":"Guest","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":1,"columnIndex":1,"content":"Category:","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":2,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":2,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]}]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", mixed.Code);
        foreach (var label in new[] { "Passport-123456", "PNR-123456", "Booking reference-123456" })
        {
            var value = PdfCandidates.Extract([new(1, ["Category: lodging", label, "Property: 123456"])]);
            Assert.IsFalse(value.Any(candidate => Leaks(candidate, "123456")), label);
        }
        foreach (var label in new[] { "Booking reference #1", "Passport #1", "PNR #1" })
        {
            var value = PdfCandidates.Extract([new(1, ["Category: flight", label + ": AB123", "Flight number: AB12"])]);
            Assert.IsFalse(value.Any(candidate => Leaks(candidate, "AB12")), label);
        }
        var adjacent = await ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
              {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
              {"content":"Passenger","spans":[{"offset":20,"length":9}]},
              {"content":"Alice Smith","spans":[{"offset":30,"length":11}]},
              {"content":"Property: Alice Smith","spans":[{"offset":30,"length":21}]}]}],
              "tables":[{"cells":[{"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":20,"length":9}]}]}]}}
            """ });
        Assert.IsFalse(PdfCandidates.Extract(adjacent).Any(candidate => Leaks(candidate, "Alice Smith")));
        var compound = PdfCandidates.Extract([new(1, ["Category: flight", "Notes: Passenger: Alice Smith | Booking reference: AB12345", "Flight number: AB123"])]);
        Assert.IsFalse(compound.Any(candidate => Leaks(candidate, "AB123")));
        var guest = await ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],"tables":[{"cells":[
              {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":0,"columnIndex":1,"content":"lodging","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":1,"columnIndex":0,"content":"Guest # 1","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":1,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":2,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
              {"rowIndex":2,"columnIndex":1,"content":"Alice Smith","boundingRegions":[{"pageNumber":1}]}]}]}}
            """ });
        Assert.IsFalse(PdfCandidates.Extract(guest).Any(candidate => Leaks(candidate, "Alice Smith")));
        var splitName = PdfCandidates.Extract([new(1, ["Category: lodging", "Name", "Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(splitName.Any(candidate => Leaks(candidate, "Alice Smith")));
        var dotted = PdfCandidates.Extract([new(1, ["Category: flight", "Booking ref.: XY123", "Flight number: XY123"])]);
        Assert.IsFalse(dotted.Any(candidate => Leaks(candidate, "XY123")));
        foreach (var raw in new[] { "Notes: Passenger: Alice Smith\tBooking reference: AB12345", "Notes: Passenger: Alice Smith Booking reference: AB12345" })
        {
            var multiple = PdfCandidates.Extract([new(1, ["Category: flight", raw, "Flight number: AB123"])]);
            Assert.IsFalse(multiple.Any(candidate => Leaks(candidate, "AB123")), raw);
        }
        var delimited = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Guest | Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(delimited.Any(candidate => Leaks(candidate, "Alice Smith")));
        var spacedName = PdfCandidates.Extract([new(1, ["Category: lodging", "Name Alice Smith", "Property: Alice Smith"])]);
        Assert.IsFalse(spacedName.Any(candidate => Leaks(candidate, "Alice Smith")));
    }

    [TestMethod]
    public async Task Caller_cancellation_during_provider_read_does_not_purge_other_drafts()
    {
        var handler = new UnavailableAfterCancel();
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), Options.Create(new TravelOptions
        {
            PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
        }), new FakeCredential());
        await using var host = await Host.Start(azure: true, real: true, retention: true, provider: provider);
        var owner = await host.Bootstrap();
        var draft = host.Store.Create(owner.Trip, [], [], host.Clock.GetUtcNow());
        using var cancel = new CancellationTokenSource();
        var upload = host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner,
            new ByteArrayContent(PdfFixtures.Document([["Category: flight", "Origin: SIN"]])) { Headers = { ContentType = new("application/pdf") } }, token: cancel.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        try { await upload; Assert.Fail(); }
        catch (OperationCanceledException) { }
        Assert.IsNotNull(host.Store.Get(owner.Trip, draft!.Id));
    }

    private static AzurePdfLayoutProvider ApprovedProvider(FakeHandler handler) => new(new HttpClient(handler), Options.Create(new TravelOptions
    {
        PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true }
    }), new FakeCredential());

    private static async Task<PdfPage[]> ReadLayout(FakeHandler handler)
    {
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test", AzureRetentionApproved = true } });
        var provider = new AzurePdfLayoutProvider(new HttpClient(handler), options, new FakeCredential());
        return await provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default);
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
    public void Pdf_configuration_rejects_invalid_endpoints_and_real_gate_without_azure()
    {
        var validator = new TravelOptionsValidator(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Production" }, new ConfigurationBuilder().Build());
        foreach (var endpoint in new string?[] { null, "http://pdf.test", "https://user@pdf.test", "https://pdf.test/path", "https://pdf.test?query=1", "https://pdf.test/#fragment" })
            Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureEnabled = true, AzureEndpoint = endpoint } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AllowOwnerApprovedRealDocuments = true } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureRetentionApproved = true } }).Failed);
        Assert.IsTrue(validator.Validate(null, new TravelOptions { BootstrapSecret = Secret, PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } }).Succeeded);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf, string? Recovery = null);

    [TestMethod]
    public void Private_aliases_delimiters_and_dates_do_not_leak_into_supported_fields()
    {
        var passport = PdfCandidates.Extract([new(1, ["Category: lodging", "Passport: AB12345", "Property: AB12345", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(JsonSerializer.Serialize(passport).Contains("AB12345", StringComparison.Ordinal));
        var booking = PdfCandidates.Extract([new(1, ["Category: flight", "Booking number: XY123", "Origin: SIN", "Destination: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00"])]);
        Assert.IsFalse(JsonSerializer.Serialize(booking).Contains("XY123", StringComparison.Ordinal));
        Assert.AreEqual("SIN", booking[0].Fields.Single(field => field.Name == "origin").Value);
        var numbered = PdfCandidates.Extract([new(1, ["Category: lodging", "Notes: Hilton Passenger-1: Alice Smith", "Property: Alice Smith", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(JsonSerializer.Serialize(numbered).Contains("Alice", StringComparison.Ordinal));
        var piped = PdfCandidates.Extract([new(1, ["Category: lodging", "Guest-name-1|Alice Smith", "Property: Alice Smith", "Check-in: 2027-04-02"])]);
        Assert.IsFalse(JsonSerializer.Serialize(piped).Contains("Alice", StringComparison.Ordinal));
        var house = PdfCandidates.Extract([new(1, ["Category: lodging", "Property: Seaside Guest House", "Check-in: 2027-04-02"])]);
        Assert.AreEqual("Seaside Guest House", house[0].Fields.Single(field => field.Name == "property").Value);
        var dated = PdfCandidates.Extract([new(1, ["Category: lodging", "Confirmation number: 05839201", "Property: Synthetic Hotel", "Check-in: 2027-01-05"])]);
        Assert.AreEqual("2027-01-05", dated[0].Fields.Single(field => field.Name == "checkInDate").Value);
        Assert.AreEqual("Synthetic Hotel", dated[0].Fields.Single(field => field.Name == "property").Value);
    }

    [TestMethod]
    public async Task Review_layout_gaps_reject_unsafe_mappings_and_keep_explicit_pairs()
    {
        var sameTable = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","spans":[{"offset":0,"length":16}]},
                {"rowIndex":1,"columnIndex":0,"content":"Origin","spans":[{"offset":20,"length":6}]},
                {"rowIndex":1,"columnIndex":1,"content":"SIN","spans":[{"offset":80,"length":3}]},
                {"rowIndex":2,"columnIndex":0,"content":"Category: ground","spans":[{"offset":50,"length":16}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", sameTable.Code);
        var crossPage = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]},{"pageNumber":2,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}],"spans":[{"offset":0,"length":6}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":100,"length":3}]}
              ]},{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: ground","boundingRegions":[{"pageNumber":2}],"spans":[{"offset":50,"length":16}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", crossPage.Code);
        var unlocated = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Property | Hilton"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: lodging"},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Hilton","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", unlocated.Code);
        var reversed = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Origin"},{"content":"SIN"},{"content":"Category"},{"content":"flight"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"SIN","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":3,"content":"flight","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", reversed.Code);
        var inline = await ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"content":"flight","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"Property","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Category: lodging","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":0,"content":"Check-in","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":2,"columnIndex":1,"content":"2027-04-02","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """ });
        var lodging = PdfCandidates.Extract(inline).Single(item => item.Type == "lodging");
        Assert.AreEqual("2027-04-02", lodging.Fields.Single(field => field.Name == "checkInDate").Value);
        Assert.IsFalse(lodging.Fields.Any(field => field.Name == "property" && field.Value == "Category: lodging"));
        var conflict = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[
                {"content":"Category: lodging","spans":[{"offset":0,"length":17}]},
                {"content":"Property: Hilton","spans":[{"offset":20,"length":15}]}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"content":"Category: flight","spans":[{"offset":0,"length":17}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", conflict.Code);
        var odd = await Assert.ThrowsExactlyAsync<PdfImportException>(() => ReadLayout(new FakeHandler { Layout = """
            {"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Passenger"},{"content":"Origin"},{"content":"Destination"},{"content":"Origin"},{"content":"SIN"}]}],
              "tables":[{"cells":[
                {"rowIndex":0,"columnIndex":0,"kind":"columnHeader","content":"Passenger","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":1,"kind":"columnHeader","content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":0,"columnIndex":2,"kind":"columnHeader","content":"Destination","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":0,"content":"","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":1,"content":"Origin","boundingRegions":[{"pageNumber":1}]},
                {"rowIndex":1,"columnIndex":2,"content":"SIN","boundingRegions":[{"pageNumber":1}]}
              ]}]}}
            """ }));
        Assert.AreEqual("pdf_unsupported_layout", odd.Code);
        var handler = new FakeHandler { Layout = """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]}]}}""" };
        var provider = ApprovedProvider(handler);
        var denied = await Assert.ThrowsExactlyAsync<PdfImportException>(() => provider.Read(Encoding.ASCII.GetBytes("%PDF-1.7"), default, _ => throw new PdfImportException("forbidden", "PDF import requires permission to read this trip.", 403)));
        Assert.AreEqual("forbidden", denied.Code);
        Assert.AreEqual(0, handler.Calls);
    }

    private sealed class Host(WebApplication app, TestGateway gateway, TestClock clock, HttpClient client) : IAsyncDisposable
    {
        public TestGateway Gateway { get; } = gateway;
        public TestClock Clock { get; } = clock;
        public PdfDraftStore Store => app.Services.GetRequiredService<PdfDraftStore>();

        public static async Task<Host> Start(bool azure = false, bool real = false, bool retention = false, AzurePdfLayoutProvider? provider = null, List<string>? logs = null, ILoggerProvider? logger = null, LocalPdfLayoutProvider? local = null)
        {
            var gateway = new TestGateway();
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            if (azure) builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:PdfImport:AzureEnabled"] = "true",
                ["Travel:PdfImport:AzureEndpoint"] = "https://pdf.test",
                ["Travel:PdfImport:AllowOwnerApprovedRealDocuments"] = real ? "true" : "false",
                ["Travel:PdfImport:AzureRetentionApproved"] = retention ? "true" : "false"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            if (logs is not null) builder.Logging.AddProvider(new CapturingLogger(logs));
            if (logger is not null) builder.Logging.AddProvider(logger);
            if (provider is not null) { builder.Services.RemoveAll<AzurePdfLayoutProvider>(); builder.Services.AddSingleton(provider); }
            if (local is not null) { builder.Services.RemoveAll<LocalPdfLayoutProvider>(); builder.Services.AddSingleton(local); }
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

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session, HttpContent? content = null, bool csrf = true, CancellationToken token = default)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content };
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                if (csrf) request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            return await client.SendAsync(request, token);
        }

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!,
                body.TryGetProperty("recoveryToken", out var recovery) ? recovery.GetString() : null);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); Gateway.Dispose(); }
    }

    private sealed class CapturingLogger(List<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(logs);
        public void Dispose() { }

        private sealed class Logger(List<string> logs) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                Capture(state, logs);
                return NullScope.Instance;
            }

            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                logs.Add(formatter(state, exception));
                Capture(state, logs);
                if (exception is not null) logs.Add(exception.ToString());
            }
        }

        private static void Capture(object? state, List<string> logs)
        {
            if (state is null) return;
            if (state is System.Collections.IEnumerable pairs and not string)
            {
                var captured = false;
                foreach (var pair in pairs)
                {
                    if (pair is KeyValuePair<string, object?> value)
                    {
                        logs.Add($"{value.Key}={value.Value}");
                        captured = true;
                    }
                }
                if (captured) return;
            }
            logs.Add(state.ToString() ?? "");
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class DemotingCredential(Func<TestGateway> gateway, Func<PdfDraftStore> store, string mode) : TokenCredential
    {
        public string Mode { get; set; } = mode;

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            var data = gateway();
            if (Mode == "viewer")
                await data.Query("UPDATE trip_members SET role='viewer' WHERE role='owner'", [], cancellationToken);
            else if (Mode == "missing")
                await data.Query("DELETE FROM trip_members", [], cancellationToken);
            else if (Mode == "fail")
                data.FailNextQueries = 1;
            else if (Mode == "pin")
            {
                var user = (await data.Query("SELECT user_id FROM sessions WHERE revoked_at IS NULL", [], cancellationToken)).First?.Text("user_id");
                var trip = (await data.Query("SELECT id FROM trips", [], cancellationToken)).First?.Text("id");
                if (user is not null && trip is not null) store().Unpin(trip, user);
            }
            return new AccessToken("fixture-token", DateTimeOffset.UtcNow.AddMinutes(5));
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("fixture-token", DateTimeOffset.MaxValue);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class BlockingCredential : TokenCredential
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("fixture-token", DateTimeOffset.MaxValue);
        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return GetToken(requestContext, cancellationToken);
        }
    }

    private sealed class UnmeasuredContent(int length) : HttpContent
    {
        public UnmeasuredContent(int length, string type) : this(length) => Headers.ContentType = new(type);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var sent = 0;
            var block = new byte[8192];
            block[0] = (byte)'%';
            while (sent <= length)
            {
                var count = Math.Min(block.Length, length - sent + 1);
                await stream.WriteAsync(block.AsMemory(0, count), cancellationToken);
                sent += count;
            }
        }

        protected override bool TryComputeLength(out long value)
        {
            value = 0;
            return false;
        }
    }

    private sealed class HoldContent(byte[] body, Task? release = null) : HttpContent
    {
        public HoldContent(byte[] body, Task? release, string type) : this(body, release) => Headers.ContentType = new(type);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var first = Math.Min(8, body.Length);
            await stream.WriteAsync(body.AsMemory(0, first), cancellationToken);
            Started.TrySetResult();
            if (release is not null) await release.WaitAsync(cancellationToken);
            if (body.Length > first) await stream.WriteAsync(body.AsMemory(first), cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public bool Unsafe { get; set; }
        public string? Failure { get; set; }
        public string? Layout { get; set; }
        public Func<Task>? OnResponse { get; set; }
        public int Calls { get; private set; }
        public Uri? Request { get; private set; }
        public System.Net.Http.Headers.AuthenticationHeaderValue? Authorization { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization;
            if (OnResponse is not null) await OnResponse();
            if (request.Method == HttpMethod.Post)
            {
                Request = request.RequestUri;
                if (Failure == "rejected") return new HttpResponseMessage(HttpStatusCode.BadRequest);
                if (Failure == "transport") throw new HttpRequestException("synthetic transport");
                if (Failure == "redirect") return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new("https://external.test") } };
                if (Failure == "missing-operation") return new HttpResponseMessage(HttpStatusCode.Accepted);
                var response = new HttpResponseMessage(HttpStatusCode.Accepted);
                response.Headers.Add("Operation-Location", Unsafe ? "https://external.test/result" : Failure == "malformed" ? "not a uri" : "https://pdf.test/result");
                if (Failure == "duplicate-operation") response.Headers.Add("Operation-Location", "https://pdf.test/other");
                return response;
            }
            if (Failure == "timeout") return await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => new HttpResponseMessage(HttpStatusCode.OK), cancellationToken);
            if (Failure == "running") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"running"}""") };
            if (Failure == "canceled") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"canceled"}""") };
            if (Failure == "unknown-status") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"paused"}""") };
            if (Failure == "missing-analysis") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded"}""") };
            if (Failure == "unbounded")
            {
                var content = new ByteArrayContent(new byte[2_097_153]);
                content.Headers.ContentLength = null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (Failure == "oversized") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 2_097_153)) };
            if (Failure == "status") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":42}""") };
            if (Failure == "failed") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"failed"}""") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Layout ?? """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""")
            };
        }
    }
}

file sealed class CaptureLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(Messages);
    public ILogger<T> CreateLogger<T>() => new CaptureLogger<T>(Messages);
    public void Dispose() { }

    private sealed class CaptureLogger(ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null) message += " " + exception.Message;
            messages.Enqueue(message);
        }
    }

    private sealed class CaptureLogger<T>(ConcurrentQueue<string> messages) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (exception is not null) message += " " + exception.Message;
            messages.Enqueue(message);
        }
    }
}

file sealed class UnavailableAfterCancel : HttpMessageHandler
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, cancellationToken); }
        catch (OperationCanceledException) { throw new DataUnavailableException(); }
        throw new DataUnavailableException();
    }
}

file sealed class BlockingLocal : LocalPdfLayoutProvider
{
    private int entered;
    public int Entered => Volatile.Read(ref entered);
    public TaskCompletionSource<bool> BothEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async Task<PdfPage[]> Read(byte[] bytes, CancellationToken token)
    {
        if (Interlocked.Increment(ref entered) >= PdfImportPolicy.MaxConcurrentUploads) BothEntered.TrySetResult(true);
        await Release.Task.WaitAsync(token);
        return [new(1, ["Category: flight", "Origin: SIN"])];
    }
}

file sealed class ThrowingLocal : LocalPdfLayoutProvider
{
    public override Task<PdfPage[]> Read(byte[] bytes, CancellationToken token) => throw new JsonException("PRIVATE-SENTINEL");
}

file sealed class RevokingSessionLocal : LocalPdfLayoutProvider
{
    public TestGateway? Gateway { get; set; }
    public string? SessionId { get; set; }
    public override async Task<PdfPage[]> Read(byte[] bytes, CancellationToken token)
    {
        await Gateway!.Query("UPDATE sessions SET revoked_at=? WHERE id=?", [DateTime.UtcNow.ToString("O"), SessionId], token);
        return await base.Read(bytes, token);
    }
}

file sealed class FailingAccessLocal : LocalPdfLayoutProvider
{
    public TestGateway? Gateway { get; set; }
    public override Task<PdfPage[]> Read(byte[] bytes, CancellationToken token)
    {
        Gateway!.FailNextQueries = 1;
        return base.Read(bytes, token);
    }
}

file sealed class RevokingLocal : LocalPdfLayoutProvider
{
    public TestGateway? Gateway { get; set; }
    public int Calls { get; private set; }
    public override async Task<PdfPage[]> Read(byte[] bytes, CancellationToken token)
    {
        if (++Calls == 1) await Gateway!.Query("UPDATE trip_members SET role='viewer' WHERE role='owner'", [], token);
        return await base.Read(bytes, token);
    }
}

file sealed class CancellingSweep : IPdfDraftSweep
{
    public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Sweep()
    {
        Entered.TrySetResult(true);
        Thread.Sleep(300);
        throw new OperationCanceledException();
    }
}

file sealed class FailingThenRealSweep(PdfDraftStore store) : IPdfDraftSweep
{
    private int calls;
    public TaskCompletionSource<bool> Retried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Sweep()
    {
        if (++calls == 1) throw new InvalidOperationException("PRIVATE-SENTINEL");
        var removed = store.Sweep();
        Retried.TrySetResult(true);
        return removed;
    }
}

public static class PdfFixtures
{
    public static byte[] Document(string[][] pages, bool encrypted = false, bool table = false, bool compressed = false, int leading = 18, int pageHeight = 792)
    {
        var objects = new List<string> { "", "<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        var pageIds = new List<int>();
        foreach (var lines in pages)
        {
            var page = objects.Count;
            var content = page + 1;
            pageIds.Add(page);
            var commands = new StringBuilder($"BT /F1 12 Tf 40 {pageHeight - 52} Td\n");
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (table && index % 2 == 1)
                    commands.Append("100 0 Td\n");
                commands.Append('(').Append(line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj\n");
                commands.Append(table && index % 2 == 0 ? "\n" : table ? $" -100 -{leading} Td\n" : $" 0 -{leading} Td\n");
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
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 {pageHeight}] /Resources << /Font << /F1 3 0 R >> >> /Contents {content} 0 R >>");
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
