using System.Net;
using System.Net.Http.Json;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
        Assert.AreEqual("2027-04-02T09:30+08:00", flight.Fields.Single(field => field.Name == "startsAtUtc").Value);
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
        var options = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } });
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
    public void Ambiguity_and_duplicate_fields_do_not_silently_choose_values()
    {
        var candidates = PdfCandidates.Extract([new(1, ["Category: flight", "Origin: SIN", "Origin: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00",
            "Category: flight", "Origin: JFK", "Flight number: XY123", "Departure: 2027-04-02T09:30+08:00"])]);
        Assert.AreEqual(1, candidates.Length);
        CollectionAssert.AreEqual(new[] { "origin", "destination" }, candidates[0].Unknowns);
        Assert.IsNull(candidates[0].Fields.Single(field => field.Name == "origin").Value);
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class Host(WebApplication app, TestGateway gateway, TestClock clock, HttpClient client) : IAsyncDisposable
    {
        public TestGateway Gateway { get; } = gateway;
        public TestClock Clock { get; } = clock;

        public static async Task<Host> Start()
        {
            var gateway = new TestGateway();
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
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

    private sealed class FakeHandler : HttpMessageHandler
    {
        public bool Unsafe { get; set; }
        public Uri? Request { get; private set; }
        public System.Net.Http.Headers.AuthenticationHeaderValue? Authorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization;
            if (request.Method == HttpMethod.Post)
            {
                Request = request.RequestUri;
                var response = new HttpResponseMessage(HttpStatusCode.Accepted);
                response.Headers.Add("Operation-Location", Unsafe ? "https://external.test/result" : "https://pdf.test/result");
                return Task.FromResult(response);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":2,"lines":[{"content":"Category: flight"},{"content":"Origin: SIN"}]}]}}""") });
        }
    }
}

public static class PdfFixtures
{
    public static byte[] Document(string[][] pages, bool encrypted = false)
    {
        var objects = new List<string> { "", "<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        var pageIds = new List<int>();
        foreach (var lines in pages)
        {
            var page = objects.Count;
            var content = page + 1;
            pageIds.Add(page);
            var commands = new StringBuilder("BT /F1 12 Tf 40 740 Td\n");
            foreach (var line in lines)
            {
                commands.Append('(').Append(line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj 0 -18 Td\n");
            }
            commands.Append("ET");
            var stream = commands.ToString();
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {content} 0 R >>");
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");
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
            bytes.AddRange(Encoding.ASCII.GetBytes($"{index} 0 obj\n{objects[index]}\nendobj\n"));
        }
        var xref = bytes.Count;
        bytes.AddRange(Encoding.ASCII.GetBytes($"xref\n0 {objects.Count}\n0000000000 65535 f \n"));
        foreach (var offset in offsets.Skip(1))
            bytes.AddRange(Encoding.ASCII.GetBytes($"{offset:D10} 00000 n \n"));
        bytes.AddRange(Encoding.ASCII.GetBytes($"trailer\n<< /Size {objects.Count} /Root 1 0 R{(encrypted ? $" /Encrypt {encryption} 0 R" : "")} >>\nstartxref\n{xref}\n%%EOF\n"));
        return bytes.ToArray();
    }
}
