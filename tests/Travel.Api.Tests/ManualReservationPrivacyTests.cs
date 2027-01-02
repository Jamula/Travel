using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ManualReservationPrivacyTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-reservation-privacy-test-only";

    [TestMethod]
    public void Source_link_rejects_private_identifiers_in_path_segments()
    {
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/pnr/TEST12"));
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/booking_ref/TEST12"));
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/pnr/AB-12"));
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/passenger/name/Synthetic"));
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/private/document/abc"));
        Assert.IsNull(ManualReservations.SafeSourceUrl("https://example.test/pnr%252FTEST12"));
        Assert.AreEqual("https://example.test/booking/details", ManualReservations.SafeSourceUrl("https://example.test/booking/details"));
    }

    [TestMethod]
    public async Task Reference_labels_are_rejected_in_titles_and_categories_on_create_and_edit()
    {
        await using var host = await Host.Start();
        var owner = await host.Auth("/api/v1/auth/bootstrap", new { displayName = "Synthetic owner" }, Secret);
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var created = await host.Send("POST", path, owner, new { title = "Safe hotel", category = "hotel" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var key = (await Body(created)).GetProperty("key").GetString()!;

        string[] labels =
        [
            "PNR: TEST12", "booking ref: TEST12", "reservation code: TEST12", "ticket number: TEST12",
            "pnr=TEST12", "BOOKING REF=TEST12", "booking_ref: TEST12", "booking-ref=TEST12",
            "reservation_code=TEST12", "reservation-number: TEST12", "reservation reference: TEST12",
            "ticket_number=TEST12", "ticket-code: TEST12", "ticket ref: TEST12",
            "booking_reference=TEST12", "confirmation: TEST12", "record_locator=TEST12"
        ];
        foreach (var label in labels)
        {
            foreach (var inTitle in new[] { true, false })
            {
                var title = inTitle ? "Hotel " + label : "Safe hotel";
                var category = inTitle ? "hotel" : "Hotel " + label;
                var rejectedCreate = await host.Send("POST", path, owner, new { title, category });
                Assert.AreEqual(HttpStatusCode.BadRequest, rejectedCreate.StatusCode, $"create: {label}, title: {inTitle}");
                Assert.IsFalse((await rejectedCreate.Content.ReadAsStringAsync()).Contains("TEST12", StringComparison.Ordinal));
                var rejectedEdit = await host.Send("PATCH", path + "/" + key, owner, new { title, category, revision = 1 });
                Assert.AreEqual(HttpStatusCode.BadRequest, rejectedEdit.StatusCode, $"edit: {label}, title: {inTitle}");
                Assert.IsFalse((await rejectedEdit.Content.ReadAsStringAsync()).Contains("TEST12", StringComparison.Ordinal));
            }
        }

        var invite = await Body(await host.Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer" }));
        var viewer = await host.Auth("/api/v1/auth/accept-invite", new { token = invite.GetProperty("token").GetString(), displayName = "Synthetic viewer" });
        var rows = (await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", viewer))).GetProperty("reservations");
        Assert.AreEqual(1, rows.GetArrayLength());
        Assert.AreEqual("Safe hotel", rows[0].GetProperty("title").GetString());
        Assert.AreEqual("hotel", rows[0].GetProperty("category").GetString());
        var read = await Body(await host.Send("GET", path + "/" + key, viewer));
        Assert.AreEqual(1, read.GetProperty("revision").GetInt32());
        Assert.AreEqual("Safe hotel", read.GetProperty("title").GetString());
    }

    [TestMethod]
    public async Task Reference_shapes_are_rejected_in_titles_and_categories_on_create_and_edit()
    {
        await using var host = await Host.Start();
        var owner = await host.Auth("/api/v1/auth/bootstrap", new { displayName = "Synthetic owner" }, Secret);
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var created = await host.Send("POST", path, owner, new { title = "Safe hotel", category = "hotel" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var key = (await Body(created)).GetProperty("key").GetString()!;

        string[] references =
        [
            "PNR TEST12", "reservation code TEST12", "booking ABC123", "confirmation ABCDEF",
            "ticket ABC123", "booking-ABC123", "booking_ABC123", "reservation ABC-123",
            "confirmation #ABC", "ticket=ABC", "PNR_ABC123", "record_locator ABC123"
        ];
        foreach (var reference in references)
        {
            foreach (var inTitle in new[] { true, false })
            {
                var title = inTitle ? "Hotel " + reference : "Safe hotel";
                var category = inTitle ? "hotel" : reference;
                var rejectedCreate = await host.Send("POST", path, owner, new { title, category });
                Assert.AreEqual(HttpStatusCode.BadRequest, rejectedCreate.StatusCode, $"create: {reference}, title: {inTitle}");
                var createError = await rejectedCreate.Content.ReadAsStringAsync();
                Assert.IsFalse(createError.Contains(reference, StringComparison.Ordinal), reference);
                var rejectedEdit = await host.Send("PATCH", path + "/" + key, owner, new { title, category, revision = 1 });
                Assert.AreEqual(HttpStatusCode.BadRequest, rejectedEdit.StatusCode, $"edit: {reference}, title: {inTitle}");
                var editError = await rejectedEdit.Content.ReadAsStringAsync();
                Assert.IsFalse(editError.Contains(reference, StringComparison.Ordinal), reference);
            }
        }

        var rows = (await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner))).GetProperty("reservations");
        Assert.AreEqual(1, rows.GetArrayLength());
        Assert.AreEqual("Safe hotel", rows[0].GetProperty("title").GetString());
        Assert.AreEqual("hotel", rows[0].GetProperty("category").GetString());
        Assert.AreEqual(1, rows[0].GetProperty("revision").GetInt32());
    }

    [TestMethod]
    public async Task Harmless_text_and_unset_reference_labels_remain_editable()
    {
        await using var host = await Host.Start();
        var owner = await host.Auth("/api/v1/auth/bootstrap", new { displayName = "Synthetic owner" }, Secret);
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var created = await host.Send("POST", path, owner, new { title = "Museum tickets and booking details", category = "confirmation email" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var key = (await Body(created)).GetProperty("key").GetString()!;
        var edited = await host.Send("PATCH", path + "/" + key, owner, new { title = "Reservation details and ticket counter", category = "ticket number", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        var row = await Body(edited);
        Assert.AreEqual("Reservation details and ticket counter", row.GetProperty("title").GetString());
        Assert.AreEqual("ticket number", row.GetProperty("category").GetString());
        var bare = await host.Send("PATCH", path + "/" + key, owner, new { title = "PNR", category = "reservation code", revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, bare.StatusCode, await bare.Content.ReadAsStringAsync());
        var revision = (await Body(bare)).GetProperty("revision").GetInt32();
        foreach (var (title, category) in new[] { ("Booking FAQ", "booking-notes"), ("Reservation at hotel", "ticket pickup"),
            ("Booking details", "confirmation email"), ("Ticket counter", "booking ABC") })
        {
            var harmless = await host.Send("PATCH", path + "/" + key, owner, new { title, category, revision });
            Assert.AreEqual(HttpStatusCode.OK, harmless.StatusCode, await harmless.Content.ReadAsStringAsync());
            row = await Body(harmless);
            Assert.AreEqual(title, row.GetProperty("title").GetString());
            Assert.AreEqual(category, row.GetProperty("category").GetString());
            revision = row.GetProperty("revision").GetInt32();
        }
    }

    private static Task<JsonElement> Body(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);
    private sealed class Host(WebApplication app, TestGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Host> Start()
        {
            var gateway = new TestGateway();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }

        public async Task<Session> Auth(string path, object body, string? secret = null)
        {
            var response = await Send("POST", path, null, body, secret);
            Assert.AreEqual(secret is null ? HttpStatusCode.OK : HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var row = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(row.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], row.GetProperty("csrfToken").GetString()!);
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session, object? body = null)
            => await Send(method, path, session, body, null);

        private async Task<HttpResponseMessage> Send(string method, string path, Session? session, object? body, string? secret)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); gateway.Dispose(); }
    }
}
