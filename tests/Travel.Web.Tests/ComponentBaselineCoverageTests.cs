using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;
using Travel.Web.Pages;

namespace Travel.Web.Tests;

[TestClass]
public sealed class ComponentBaselineCoverageTests
{
    [TestMethod]
    public void Reservation_editor_renders_status_source_original_and_role_specific_actions()
    {
        using var fixture = new Fixture();
        fixture.Reservations =
        [
            Reservation("confirmed") with { Confirmed = true, Status = "conflicted", StartsAtUtc = "2027-04-02T09:30:00Z", EndsAtUtc = "2027-04-02T10:30:00Z", TimeZone = "UTC", SourceCheckedAt = "2027-04-01", SourceUrl = "https://example.test/source", Original = new("Imported title", "flight", "conflicted", "2027-04-01T09:30:00Z", "2027-04-01T10:30:00Z", "UTC") },
            Reservation("optional") with { Status = "optional", SourceStale = true, SourceUrl = "https://user:private@example.test/source" },
            Reservation("unverified") with { Status = "unverified" },
            Reservation("unknown") with { Status = "unknown" },
            Reservation("conflict") with { Status = "conflicted" }
        ];
        fixture.Conflicts = [new("conflict", "reservation", "confirmed", "source", "other", "Synthetic conflict detail")];
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor"));

        Assert.AreEqual(5, component.FindAll("li").Count(item => item.TextContent.Contains("reservation", StringComparison.Ordinal)));
        Assert.AreEqual(1, component.FindAll("a[href]").Count);
        Assert.AreEqual("https://example.test/source", component.Find("a").GetAttribute("href"));
        Assert.IsTrue(component.Markup.Contains("Imported title — flight — conflicted"));
        Assert.IsTrue(component.Markup.Contains("Synthetic conflict detail"));
        Assert.IsTrue(component.Markup.Contains("Freshness not recorded"));
        Assert.IsTrue(component.Markup.Contains("Stale"));
        Assert.IsTrue(component.Markup.Contains("Checked 2027-04-01"));
        Assert.IsTrue(component.Markup.Contains("to 2027-04-02T10:30:00Z"));
        Assert.IsTrue(component.Markup.Contains("to 2027-04-01T10:30:00Z"));
        Assert.IsTrue(component.Markup.Contains("Not confirmed"));
        Assert.IsTrue(component.Markup.Contains("Optional"));
        Assert.IsTrue(component.Markup.Contains("Unverified"));
        Assert.IsTrue(component.Markup.Contains("Conflicted"));
        Assert.IsTrue(component.Markup.Contains("Confirmed"));
        Assert.AreEqual(5, component.FindAll("li button").Count);
        Assert.IsTrue(component.FindAll("option").Any(option => option.GetAttribute("value") == "hotel"));

        component.Render(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "viewer"));
        Assert.AreEqual(0, component.FindAll("li button").Count);
        Assert.AreEqual(0, component.FindAll("form").Count);
        Assert.IsNotNull(component.Find("button"));
        component.Render(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "owner"));
        Assert.AreEqual(5, component.FindAll("li button").Count);
    }

    [TestMethod]
    public void Reservation_editor_rejects_blank_drafts_and_reuses_failed_create_token_until_cancel()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [];
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor"));
        Assert.IsTrue(component.Markup.Contains("No reservations are recorded."));
        component.Find("form").Submit();
        component.Find("#reservation-title").Change(" ");
        component.Find("#reservation-category").Change("hotel");
        component.Find("form").Submit();
        component.Find("#reservation-title").Change("Synthetic reservation");
        component.Find("#reservation-category").Change(" ");
        component.Find("form").Submit();
        Assert.AreEqual(0, fixture.Requests.Count(request => request.Method == HttpMethod.Post));

        component.Find("#reservation-category").Change("hotel");
        component.Find("#reservation-status").Change("optional");
        component.Find("#reservation-start").Change(" 2027-04-02T09:30:00Z ");
        component.Find("#reservation-end").Change(" ");
        component.Find("#reservation-zone").Change(" UTC ");
        fixture.ReservationMutation = (409, """{"error":{"message":"synthetic conflict"}}""");
        component.Find("form").Submit();
        var first = fixture.Requests.Single(request => request.Method == HttpMethod.Post);
        Assert.AreEqual("optional", first.Body!.Value.GetProperty("status").GetString());
        Assert.AreEqual("2027-04-02T09:30:00Z", first.Body.Value.GetProperty("startsAtUtc").GetString());
        Assert.AreEqual(JsonValueKind.Null, first.Body.Value.GetProperty("endsAtUtc").ValueKind);
        Assert.AreEqual("UTC", first.Body.Value.GetProperty("timeZone").GetString());
        Assert.IsTrue(Guid.TryParse(first.Body.Value.GetProperty("idempotencyKey").GetString(), out _));
        Assert.IsTrue(component.Markup.Contains("no reservation was added by this retry"));
        component.Find("form").Submit();
        var retry = fixture.Requests.Last(request => request.Method == HttpMethod.Post);
        Assert.AreEqual(first.Body.Value.GetProperty("idempotencyKey").GetString(), retry.Body!.Value.GetProperty("idempotencyKey").GetString());
        component.FindAll("button").Single(button => button.TextContent == "Cancel add").Click();
        Assert.AreEqual("", component.Find("#reservation-title").GetAttribute("value") ?? "");
        fixture.ReservationMutation = (200, JsonSerializer.Serialize(Reservation("saved")));
        component.Find("#reservation-title").Change("Synthetic saved");
        component.Find("#reservation-category").Change("hotel");
        component.Find("form").Submit();
        var fresh = fixture.Requests.Last(request => request.Method == HttpMethod.Post);
        Assert.AreNotEqual(first.Body.Value.GetProperty("idempotencyKey").GetString(), fresh.Body!.Value.GetProperty("idempotencyKey").GetString());
        Assert.IsTrue(component.Markup.Contains("Reservation metadata added; it is not a booking."));
    }

    [TestMethod]
    public void Reservation_editor_failed_edit_retains_draft_and_success_reports_a_failed_refresh()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [Reservation("locked") with { Status = "confirmed", EditableStatus = false }];
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "owner"));
        component.Find("li button").Click();
        Assert.AreEqual("locked reservation", component.Find("#reservation-title").GetAttribute("value"));
        Assert.AreEqual(0, component.FindAll("#reservation-status").Count);
        component.Find("#reservation-title").Change("Synthetic edit");
        fixture.ReservationMutation = (503, """{"error":{"message":"Synthetic edit failure"}}""");
        component.Find("form").Submit();
        Assert.AreEqual("Synthetic edit", component.Find("#reservation-title").GetAttribute("value"));
        Assert.IsTrue(component.Markup.Contains("Synthetic edit failure"));
        fixture.ReservationMutation = (200, JsonSerializer.Serialize(fixture.Reservations[0]));
        fixture.ReservationList = (503, """{"error":{"message":"Synthetic refresh failure"}}""");
        component.Find("form").Submit();
        var request = fixture.Requests.Last(request => request.Method == HttpMethod.Patch);
        Assert.AreEqual("/api/v1/trips/trip/reservations/locked", request.Path);
        Assert.AreEqual(7, request.Body!.Value.GetProperty("revision").GetInt64());
        Assert.AreEqual(JsonValueKind.Null, request.Body.Value.GetProperty("status").ValueKind);
        Assert.IsFalse(request.Body.Value.TryGetProperty("idempotencyKey", out _));
        Assert.IsTrue(component.Markup.Contains("Synthetic refresh failure"));
        Assert.IsTrue(component.Markup.Contains("Reservation metadata saved"));
        Assert.AreEqual("", component.Find("#reservation-title").GetAttribute("value") ?? "");
    }

    [TestMethod]
    public void Reservation_editor_successful_edit_refreshes_list_and_resets_the_editable_status()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [Reservation("editable") with { Status = "optional" }];
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor"));
        component.Find("li button").Click();
        Assert.AreEqual("optional", component.Find("#reservation-status").GetAttribute("value") ?? component.Find("#reservation-status option[value='optional']").GetAttribute("value"));
        component.Find("#reservation-title").Change("Updated reservation");
        component.Find("#reservation-status").Change("unverified");
        fixture.ReservationMutation = (200, JsonSerializer.Serialize(Reservation("editable") with { Title = "Updated reservation", Revision = 8 }, Json));
        fixture.Reservations = [Reservation("editable") with { Title = "Updated reservation", Revision = 8 }];
        component.Find("form").Submit();
        var edit = fixture.Requests.Single(request => request.Method == HttpMethod.Patch);
        Assert.AreEqual("/api/v1/trips/trip/reservations/editable", edit.Path);
        Assert.AreEqual(7, edit.Body!.Value.GetProperty("revision").GetInt64());
        Assert.AreEqual("unverified", edit.Body.Value.GetProperty("status").GetString());
        Assert.IsTrue(component.Markup.Contains("Updated reservation"));
        Assert.IsTrue(component.Markup.Contains("Reservation metadata saved; the external booking was not changed."));
        Assert.AreEqual("", component.Find("#reservation-title").GetAttribute("value") ?? "");
        Assert.AreEqual("unverified", component.Find("#reservation-status").GetAttribute("value") ?? component.Find("#reservation-status option[value='unverified']").GetAttribute("value"));
        Assert.AreEqual("Add reservation", component.Find("button[type='submit']").TextContent);
    }

    [TestMethod]
    public async Task Reservation_editor_refresh_discards_superseded_responses_and_denies_only_current_access()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [Reservation("initial")];
        var denied = new List<(string Trip, int Status)>();
        Func<string, int, Task> accessDenied = (trip, status) => { denied.Add((trip, status)); return Task.CompletedTask; };
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor").Add(p => p.AccessDenied, accessDenied));
        var old = new TaskCompletionSource<(int Status, string Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ReservationListGate = () => { entered.TrySetResult(); return old.Task; };
        var pending = component.InvokeAsync(() => Invoke(component.Instance, "Refresh"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.ReservationListGate = null;
        fixture.Reservations = [Reservation("latest")];
        await component.InvokeAsync(() => Invoke(component.Instance, "Refresh"));
        old.SetResult((401, """{"error":{"message":"old denial"}}"""));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(component.Markup.Contains("latest reservation"));
        Assert.IsFalse(component.Markup.Contains("initial reservation"));
        CollectionAssert.AreEqual(new[] { ("trip", 401) }, denied);

        fixture.ReservationList = (403, """{"error":{"message":"current denial"}}""");
        await component.InvokeAsync(() => Invoke(component.Instance, "Refresh"));
        CollectionAssert.AreEqual(new[] { ("trip", 401), ("trip", 403) }, denied);
        Assert.IsFalse(component.Markup.Contains("latest reservation"));
        Assert.IsFalse(component.Markup.Contains("current denial"));
    }

    [TestMethod]
    public async Task Reservation_editor_denied_mutation_clears_selection_without_displaying_private_data()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [Reservation("initial")];
        var denied = new List<int>();
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor").Add(p => p.AccessDenied, (Func<string, int, Task>)((_, status) => { denied.Add(status); return Task.CompletedTask; })));
        component.Find("li button").Click();
        component.Find("#reservation-title").Change("Synthetic draft");
        fixture.ReservationMutation = (404, """{"error":{"message":"not found"}}""");
        await component.InvokeAsync(() => Invoke(component.Instance, "Save"));
        CollectionAssert.AreEqual(new[] { 404 }, denied);
        Assert.IsFalse(component.Markup.Contains("initial reservation"));
        Assert.IsFalse(component.Markup.Contains("not found"));
        Assert.AreEqual("", component.Find("#reservation-title").GetAttribute("value") ?? "");
        Assert.IsFalse(component.Find("fieldset").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task Reservation_editor_refresh_and_save_ignore_an_old_trip_or_authorization_generation()
    {
        using var fixture = new Fixture();
        fixture.Reservations = [Reservation("initial")];
        var component = fixture.Context.Render<ReservationEditor>(parameters => parameters.Add(p => p.Trip, "trip").Add(p => p.Role, "editor"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<(int Status, string Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ReservationListGate = () => { entered.TrySetResult(); return release.Task; };
        var pending = component.InvokeAsync(() => Invoke(component.Instance, "Refresh"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.ReservationListGate = null;
        fixture.Reservations = [Reservation("other")];
        component.Render(parameters => parameters.Add(p => p.Trip, "other").Add(p => p.Role, "editor"));
        release.SetResult((401, """{"error":{"message":"old trip denial"}}"""));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(component.Markup.Contains("other reservation"));
        Assert.IsFalse(component.Markup.Contains("initial reservation"));
        Assert.IsFalse(component.Markup.Contains("old trip denial"));

        component.Find("#reservation-title").Change("Synthetic other");
        component.Find("#reservation-category").Change("hotel");
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<(int Status, string Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ReservationMutationGate = () => { saving.TrySetResult(); return complete.Task; };
        var mutation = component.Find("form").SubmitAsync(EventArgs.Empty);
        await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Context.Services.GetRequiredService<TravelApi>().ClearPrivateAsync();
        complete.SetResult((200, JsonSerializer.Serialize(Reservation("saved"), Json)));
        await mutation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(component.Markup.Contains("other reservation"));
        Assert.IsFalse(component.Markup.Contains("Reservation metadata added"));
        Assert.AreEqual("", component.Find("#reservation-title").GetAttribute("value") ?? "");
    }

    [TestMethod]
    public void Login_provider_list_and_empty_fallback_render_the_appropriate_actions()
    {
        using var fixture = new Fixture();
        fixture.Session = (200, """{"userId":"synthetic","csrfToken":"synthetic-csrf","isOwner":false}""");
        fixture.Oidc = (200, """{"enabled":true,"provider":"legacy","providers":[{"id":"google","name":"Google"},{"id":"other","name":"Other"}]}""");
        fixture.Identities = (200, """{"identities":[{"id":"identity","provider":"google","linkedAt":"2027-04-01"}]}""");
        var component = fixture.Context.Render<Login>();
        Assert.AreEqual("Google is linked.", component.FindAll("p").Single(item => item.TextContent == "Google is linked.").TextContent);
        Assert.AreEqual("Unlink Google", component.FindAll("button").Single(button => button.TextContent == "Unlink Google").TextContent);
        Assert.AreEqual("Link Other", component.FindAll("button").Single(button => button.TextContent == "Link Other").TextContent);
        Assert.AreEqual(0, component.FindAll("h2").Count(item => item.TextContent == "Invite a traveler"));
        Assert.AreEqual(1, fixture.Requests.Count(request => request.Path == "/api/v1/auth/external-identities"));
        Assert.AreEqual(0, fixture.Requests.Count(request => request.Path == "/api/v1/trips"));

        using var fallback = new Fixture();
        fallback.Session = (401, """{"error":{"message":"anonymous"}}""");
        fallback.Oidc = (200, """{"enabled":true,"provider":"legacy","providers":[]}""");
        var guest = fallback.Context.Render<Login>();
        Assert.AreEqual("Sign in with an external account", guest.Find("a.button").TextContent);
        Assert.AreEqual("/api/v1/auth/oidc/signin/legacy", guest.Find("a.button").GetAttribute("href")!.Replace("https://travel.test", ""));
        Assert.AreEqual(0, fallback.Requests.Count(request => request.Path == "/api/v1/auth/external-identities"));

        using var empty = new Fixture();
        empty.Session = (401, """{"error":{"message":"anonymous"}}""");
        empty.Oidc = (200, """{"enabled":true,"providers":[]}""");
        var noProvider = empty.Context.Render<Login>();
        Assert.AreEqual(0, noProvider.FindAll("a.button").Count);
    }

    [TestMethod]
    public void Login_fragment_precedes_storage_and_recovery_rotates_the_displayed_token()
    {
        using var fixture = new Fixture();
        fixture.Session = (401, """{"error":{"message":"anonymous"}}""");
        fixture.StoredInvitation = "stored invitation";
        fixture.Navigation.NavigateTo("/login#other=ignore&token=synthetic+invite%2Btail");
        var component = fixture.Context.Render<Login>();
        Assert.AreEqual("synthetic invite+tail", component.Find("#invite").GetAttribute("value"));
        Assert.AreEqual("synthetic invite+tail", fixture.Remembered.Last());
        component.Find("#recovery").Change("synthetic-old");
        fixture.Recovery = (200, """{"userId":"synthetic","sessionId":"synthetic-session","csrfToken":"synthetic-csrf","recoveryToken":"synthetic-new"}""");
        fixture.Trips = (200, """{"trips":[{"id":"viewer","title":"Viewer","role":"viewer"},{"id":"owner","title":"Owner","role":"owner"}]}""");
        component.FindAll("form")[2].Submit();
        var recovery = fixture.Requests.Single(request => request.Path == "/api/v1/auth/recovery");
        Assert.AreEqual("synthetic-old", recovery.Body!.Value.GetProperty("token").GetString());
        Assert.AreEqual("synthetic-new", component.Find("code").TextContent);
        Assert.IsTrue(component.Markup.Contains("Save this recovery token now"));
        Assert.IsTrue(component.Markup.Contains("Invite a traveler"));
        Assert.AreEqual("owner", component.Find("#trip").GetAttribute("value") ?? component.Find("#trip option").GetAttribute("value"));
        Assert.AreEqual(0, component.FindAll("#recovery").Count);

        using var stored = new Fixture();
        stored.Session = (401, """{"error":{"message":"anonymous"}}""");
        stored.StoredInvitation = "stored invitation";
        var restored = stored.Context.Render<Login>();
        Assert.AreEqual("stored invitation", restored.Find("#invite").GetAttribute("value"));
        Assert.AreEqual(0, stored.Remembered.Count);
    }

    [TestMethod]
    public void Login_bootstrap_denial_preserves_key_and_success_shows_once_only_recovery()
    {
        using var fixture = new Fixture();
        fixture.Session = (401, """{"error":{"message":"anonymous"}}""");
        fixture.Bootstrap = (409, """{"error":{"message":"Synthetic bootstrap conflict"}}""");
        var component = fixture.Context.Render<Login>();
        component.Find("#owner-name").Change("Synthetic owner");
        component.Find("#bootstrap-key").Change("synthetic-key");
        component.FindAll("form")[1].Submit();
        Assert.IsTrue(component.Find("[role=alert]").TextContent.Contains("An owner is already configured"));
        Assert.AreEqual("synthetic-key", component.Find("#bootstrap-key").GetAttribute("value"));
        Assert.IsFalse(component.Markup.Contains("Synthetic bootstrap conflict"));
        var failed = fixture.Requests.Single(request => request.Path == "/api/v1/auth/bootstrap");
        Assert.AreEqual("Synthetic owner", failed.Body!.Value.GetProperty("displayName").GetString());
        Assert.AreEqual("synthetic-key", failed.BootstrapKey);
        Assert.AreEqual(0, fixture.Requests.Count(request => request.Path == "/api/v1/trips"));

        fixture.Bootstrap = (200, """{"userId":"synthetic","sessionId":"synthetic-session","csrfToken":"synthetic-csrf","recoveryToken":"synthetic-once"}""");
        component.FindAll("form")[1].Submit();
        Assert.AreEqual("synthetic-once", component.Find("code").TextContent);
        Assert.IsTrue(component.Markup.Contains("Save this recovery token now"));
        Assert.IsTrue(component.Markup.Contains("You are signed in."));
        Assert.AreEqual(0, component.FindAll("#bootstrap-key").Count);
        Assert.AreEqual(1, fixture.Requests.Count(request => request.Path == "/api/v1/trips"));
        Assert.IsFalse(fixture.Remembered.Contains("synthetic-key"));
    }

    [TestMethod]
    public void Login_failed_recovery_clears_input_and_acceptance_keeps_non_owner_guidance()
    {
        using var fixture = new Fixture();
        fixture.Session = (401, """{"error":{"message":"anonymous"}}""");
        var component = fixture.Context.Render<Login>();
        component.Find("#recovery").Change("synthetic-old");
        fixture.Recovery = (503, """{"error":{"message":"Synthetic recovery failure"}}""");
        component.FindAll("form")[2].Submit();
        Assert.AreEqual("Synthetic recovery failure", component.Find("[role=alert]").TextContent);
        Assert.AreEqual("", component.Find("#recovery").GetAttribute("value") ?? "");
        component.Find("#invite").Change("synthetic-invite");
        component.Find("#name").Change("Synthetic traveler");
        fixture.Accept = (403, """{"error":{"code":"invite_wrong_account","message":"Synthetic account failure"}}""");
        component.FindAll("form")[0].Submit();
        Assert.IsTrue(component.Find("[role=alert]").TextContent.Contains("another Travel account"));
        var request = fixture.Requests.Single(request => request.Path == "/api/v1/auth/accept-invite");
        Assert.AreEqual("Synthetic traveler", request.Body!.Value.GetProperty("displayName").GetString());
        Assert.IsTrue(request.Body.Value.GetProperty("consent").GetBoolean());
        Assert.IsTrue(fixture.Remembered.Contains("synthetic-invite"));
    }

    [TestMethod]
    public void Templates_unauthorized_and_empty_states_do_not_expose_management()
    {
        using var fixture = new Fixture();
        fixture.Templates = (401, """{"error":{"message":"Synthetic denied"}}""");
        var denied = fixture.Context.Render<Templates>();
        Assert.AreEqual("Sign in to manage templates.", denied.Find("a[href='/login']").TextContent);
        Assert.AreEqual(0, denied.FindAll("form").Count);
        Assert.IsFalse(denied.Markup.Contains("Synthetic denied"));

        fixture.Templates = (200, """{"templates":[]}""");
        var empty = fixture.Context.Render<Templates>();
        Assert.IsTrue(empty.Markup.Contains("No templates yet."));
        Assert.AreEqual(1, empty.FindAll("form").Count);
    }

    [TestMethod]
    public void Templates_failed_and_successful_mutations_preserve_or_clear_the_selected_draft()
    {
        using var fixture = new Fixture();
        fixture.Templates = (200, """{"templates":[{"id":"template","name":"Synthetic template"},{"id":"other","name":"Other template"}]}""");
        fixture.Template = (200, """{"id":"template","name":"Synthetic template","entries":[{"id":"entry","title":"Synthetic entry","dayOffset":2,"sortOrder":0}]}""");
        var component = fixture.Context.Render<Templates>();
        component.FindAll("li button")[0].Click();
        Assert.IsTrue(component.Markup.Contains("Day 2: Synthetic entry"));
        component.Find("#rename").Change(" ");
        component.FindAll("form")[2].Submit();
        Assert.AreEqual(0, fixture.Requests.Count(request => request.Method == HttpMethod.Patch));
        component.Find("#rename").Change("Synthetic renamed");
        fixture.TemplateMutation = (503, """{"error":{"message":"Synthetic template failure"}}""");
        component.FindAll("form")[2].Submit();
        Assert.IsTrue(component.Markup.Contains("Synthetic template failure"));
        Assert.AreEqual("Synthetic renamed", component.Find("#rename").GetAttribute("value"));
        fixture.TemplateMutation = (200, """{"id":"template","name":"Synthetic template"}""");
        component.FindAll("form")[2].Submit();
        var rename = fixture.Requests.Last(request => request.Method == HttpMethod.Patch);
        Assert.AreEqual("Synthetic renamed", rename.Body!.Value.GetProperty("name").GetString());
        Assert.AreEqual("synthetic-csrf", rename.Csrf);

        component.Find("#title").Change("Synthetic independent");
        component.Find("#slug").Change("independent");
        fixture.Clone = (409, """{"error":{"message":"Synthetic clone conflict"}}""");
        component.FindAll("form")[1].Submit();
        Assert.IsTrue(component.Markup.Contains("Synthetic clone conflict"));
        Assert.AreEqual("Synthetic independent", component.Find("#title").GetAttribute("value"));
        fixture.Clone = (200, """{"id":"trip","slug":"independent","title":"Synthetic independent","revision":1,"role":"owner","state":"unscheduled"}""");
        component.FindAll("form")[1].Submit();
        var clone = fixture.Requests.Last(request => request.Path.EndsWith("/trips"));
        Assert.AreEqual("independent", clone.Body!.Value.GetProperty("slug").GetString());
        Assert.AreEqual(JsonValueKind.Null, clone.Body.Value.GetProperty("startDate").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, clone.Body.Value.GetProperty("endDate").ValueKind);
        Assert.IsTrue(component.Markup.Contains("Independent trip created."));
        Assert.AreEqual("", component.Find("#title").GetAttribute("value") ?? "");

        fixture.TemplateMutation = (503, """{"error":{"message":"Synthetic delete failure"}}""");
        component.FindAll("li button")[1].Click();
        Assert.IsTrue(component.Markup.Contains("Synthetic delete failure"));
        Assert.IsTrue(component.Markup.Contains("Create a trip from Synthetic template"));
        fixture.TemplateMutation = (200, """{}""");
        fixture.Templates = (200, """{"templates":[]}""");
        component.FindAll("li button")[1].Click();
        Assert.IsFalse(component.Markup.Contains("Create a trip from"));
        Assert.IsTrue(component.Markup.Contains("No templates yet."));
    }

    [TestMethod]
    public void Help_grant_and_revoke_failures_keep_the_current_grant_and_empty_trips_disable_actions()
    {
        using var fixture = new Fixture();
        fixture.Trips = (503, """{"error":{"message":"Synthetic trips failure"}}""");
        var failed = fixture.Context.Render<Help>();
        Assert.IsTrue(failed.Markup.Contains("Synthetic trips failure"));
        Assert.IsTrue(failed.Find("button").HasAttribute("disabled"));
        Assert.AreEqual(0, failed.FindAll("#mcp-trip option").Count);

        fixture.Trips = (200, """{"trips":[]}""");
        var empty = fixture.Context.Render<Help>();
        Assert.IsTrue(empty.Find("button").HasAttribute("disabled"));
        Assert.AreEqual(0, empty.FindAll("#mcp-token").Count);

        using var owner = new Fixture();
        owner.Trips = (200, """{"trips":[{"id":"trip","title":"Synthetic trip","role":"owner"}]}""");
        owner.Grant = (503, """{"error":{"message":"Synthetic grant failure"}}""");
        var component = owner.Context.Render<Help>();
        Assert.AreEqual("trip", component.Find("#mcp-trip").GetAttribute("value") ?? component.Find("#mcp-trip option").GetAttribute("value"));
        component.Find("form").Submit();
        Assert.IsTrue(component.Markup.Contains("Synthetic grant failure"));
        Assert.AreEqual(0, component.FindAll("#mcp-token").Count);
        owner.Grant = (200, """{"id":"grant","token":"synthetic-token","tripId":"trip","scope":"write","expiresAt":"2027-04-01"}""");
        component.Find("#mcp-scope").Change("write");
        component.Find("form").Submit();
        var grant = owner.Requests.Last(request => request.Path == "/api/v1/mcp/authorizations");
        Assert.AreEqual("write", grant.Body!.Value.GetProperty("scope").GetString());
        Assert.AreEqual(3600, grant.Body.Value.GetProperty("expiresInSeconds").GetInt32());
        Assert.AreEqual("synthetic-token", component.Find("#mcp-token").GetAttribute("value"));
        owner.Revoke = (503, """{"error":{"message":"Synthetic revoke failure"}}""");
        component.FindAll("button")[1].Click();
        Assert.IsTrue(component.Markup.Contains("Synthetic revoke failure"));
        Assert.AreEqual("synthetic-token", component.Find("#mcp-token").GetAttribute("value"));
        owner.Revoke = (200, """{"id":"grant","revoked":true}""");
        component.FindAll("button")[1].Click();
        Assert.IsTrue(component.Markup.Contains("MCP token revoked."));
        Assert.AreEqual(0, component.FindAll("#mcp-token").Count);
        Assert.AreEqual(2, owner.Requests.Count(request => request.Path == "/api/v1/mcp/authorizations/grant" && request.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public void Help_guest_and_owner_initialization_keep_mcp_url_and_grant_visibility_separate()
    {
        using var fixture = new Fixture();
        fixture.Session = (401, """{"error":{"message":"anonymous"}}""");
        var guest = fixture.Context.Render<Help>();
        Assert.IsTrue(guest.Markup.Contains("https://travel.test/mcp"));
        Assert.AreEqual("Sign in with an invitation", guest.FindAll("a[href='/login']").Single(link => link.TextContent == "Sign in with an invitation").TextContent);
        Assert.AreEqual(0, guest.FindAll("form").Count);
        Assert.AreEqual(0, fixture.Requests.Count(request => request.Path == "/api/v1/trips"));

        using var owner = new Fixture();
        owner.Trips = (200, """{"trips":[{"id":"trip","title":"Synthetic trip","role":"owner"}]}""");
        owner.Grant = (200, """{"token":"synthetic-token"}""");
        var component = owner.Context.Render<Help>();
        component.Find("form").Submit();
        Assert.AreEqual("synthetic-token", component.Find("#mcp-token").GetAttribute("value"));
        Assert.AreEqual("Revoke this token", component.FindAll("button")[1].TextContent);
        component.FindAll("button")[1].Click();
        Assert.AreEqual(0, owner.Requests.Count(request => request.Method == HttpMethod.Delete));
        Assert.AreEqual("synthetic-token", component.Find("#mcp-token").GetAttribute("value"));

        owner.Grant = (200, """{"id":"grant","token":"synthetic-token"}""");
        component.Find("form").Submit();
        component.FindAll("button")[1].Click();
        var revocation = owner.Requests.Single(request => request.Method == HttpMethod.Delete);
        Assert.AreEqual("/api/v1/mcp/authorizations/grant", revocation.Path);
        Assert.AreEqual(0, component.FindAll("#mcp-token").Count);
        Assert.IsTrue(component.Markup.Contains("MCP token revoked."));
    }

    [TestMethod]
    public void Dietary_transfer_labels_sources_and_expired_booking_are_evidence_not_confirmation()
    {
        using var fixture = new Fixture();
        fixture.Readiness = (200, JsonSerializer.Serialize(Readiness("confirmed", [
            Transfer("safe") with { BufferStatus = "sufficient", BufferMinutes = 90, RequiredBufferMinutes = 60, VerificationStatus = "confirmed", BookingConfirmed = true, SourceUrl = "https://example.test/safe", SourceReference = "Synthetic source", CheckedAt = "2027-04-01" },
            Transfer("expired") with { BufferStatus = "sufficient", VerificationStatus = "confirmed", BookingConfirmed = true, ExpiresAt = "2000-01-01T00:00:00Z", EvidenceStatus = "confirmed" },
            Transfer("conflicted") with { EvidenceStatus = "conflicted", Stale = true, SourceUrl = "https://user:private@example.test/unsafe" }
        ]), Json));
        var component = fixture.Context.Render<DietaryTransferReadiness>(parameters => parameters.Add(p => p.TripId, "trip"));
        Assert.IsTrue(component.Markup.Contains("Confirmed evidence"));
        Assert.IsTrue(component.Markup.Contains("Synthetic dietary option"));
        Assert.IsTrue(component.Markup.Contains("buffer meets the stated requirement"));
        Assert.IsTrue(component.Markup.Contains("Booking: confirmed"));
        Assert.IsTrue(component.Markup.Contains("Booking: unverified"));
        Assert.IsTrue(component.Markup.Contains("Transfer source evidence is stale"));
        Assert.IsTrue(component.Markup.Contains("Transfer or linked reservation sources conflict"));
        Assert.IsTrue(component.Markup.Contains("safe transfer"));
        Assert.IsFalse(component.Markup.Contains("unsafe"));
        Assert.AreEqual(1, component.FindAll("a[href='https://example.test/safe']").Count);
        Assert.AreEqual(2, component.FindAll("li").Count(item => item.TextContent.Contains("Source: unavailable")));
    }

    [TestMethod]
    public async Task Dietary_transfer_retry_retains_evidence_after_refresh_failure_and_discards_it_on_access_denial()
    {
        using var fixture = new Fixture();
        fixture.Readiness = (200, JsonSerializer.Serialize(Readiness("suggested", []), Json));
        var denied = new List<int>();
        var component = fixture.Context.Render<DietaryTransferReadiness>(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.AccessDenied, (Func<string, int, Task>)((_, status) => { denied.Add(status); return Task.CompletedTask; })));
        Assert.IsTrue(component.Markup.Contains("Synthetic dietary option"), component.Markup + " requests=" + fixture.Requests.Count(request => request.Path.EndsWith("/readiness")));
        fixture.Readiness = (503, """{"error":{"message":"Synthetic readiness failure"}}""");
        component.Render(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.RefreshGeneration, 1));
        Assert.IsFalse(component.Markup.Contains("Synthetic dietary option"));
        Assert.IsTrue(component.Markup.Contains("Dietary and transfer options could not be loaded"));
        fixture.Readiness = (200, JsonSerializer.Serialize(Readiness("suggested", []), Json));
        await component.Find("button").ClickAsync(new MouseEventArgs());
        component.WaitForAssertion(() => Assert.IsTrue(component.Markup.Contains("Synthetic dietary option"), component.Markup + " requests=" + fixture.Requests.Count(request => request.Path.EndsWith("/readiness"))));
        fixture.Readiness = (503, """{"error":{"message":"Synthetic readiness failure"}}""");
        await component.InvokeAsync(() => Invoke(component.Instance, "Refresh"));
        Assert.IsTrue(component.Markup.Contains("Synthetic dietary option"), component.Markup);
        Assert.IsTrue(component.Markup.Contains("Previously shown evidence has not expired"));
        fixture.Readiness = (403, """{"error":{"message":"Synthetic denied"}}""");
        await component.Find("button").ClickAsync(new MouseEventArgs());
        CollectionAssert.AreEqual(new[] { 403 }, denied);
        Assert.IsFalse(component.Markup.Contains("Synthetic dietary option"));
        Assert.IsTrue(component.Markup.Contains("unavailable for this session"));
    }

    [TestMethod]
    public void Dietary_transfer_missing_endpoint_distinguishes_parent_access_and_retry_delegates_offline()
    {
        using var fixture = new Fixture();
        fixture.Readiness = (404, """{"error":{"message":"Synthetic missing readiness"}}""");
        fixture.Parent = (503, """{"error":{"message":"Synthetic parent failure"}}""");
        var component = fixture.Context.Render<DietaryTransferReadiness>(parameters => parameters.Add(p => p.TripId, "trip"));
        Assert.IsTrue(component.Markup.Contains("trip access could not be verified"));
        fixture.Parent = (200, """{"id":"trip"}""");
        component.Find("button").Click();
        Assert.IsTrue(component.Markup.Contains("Your trip access is unchanged"));
        fixture.Parent = (404, """{"error":{"message":"Synthetic parent missing"}}""");
        component.Find("button").Click();
        Assert.IsTrue(component.Markup.Contains("unavailable for this session"));
        Assert.IsFalse(component.Markup.Contains("Your trip access is unchanged"));
        var calls = 0;
        component.Render(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.Unavailable, true).Add(p => p.RetryTrip, (Func<Task>)(() => { calls++; return Task.CompletedTask; })));
        Assert.IsTrue(component.Markup.Contains("unavailable offline"));
        component.Find("button").Click();
        Assert.AreEqual(1, calls);
        component.Render(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.Unavailable, false).Add(p => p.RetryTrip, (Func<Task>)(() => { calls++; return Task.CompletedTask; })));
        Assert.IsTrue(component.Markup.Contains("unavailable for this session"));
    }

    [TestMethod]
    public void Dietary_transfer_empty_unreadable_and_offline_states_keep_evidence_hidden()
    {
        using var fixture = new Fixture();
        fixture.Readiness = (200, JsonSerializer.Serialize(Readiness("unverified", []) with { SuitableOptions = [], DietaryRequirement = null, DietaryEvidenceStatus = "conflicted", DietaryStale = true }, Json));
        var component = fixture.Context.Render<DietaryTransferReadiness>(parameters => parameters.Add(p => p.TripId, "trip"));
        Assert.IsTrue(component.Markup.Contains("Dietary sources conflict"));
        Assert.IsTrue(component.Markup.Contains("Dietary source evidence is stale"));
        Assert.IsTrue(component.Markup.Contains("No suitable dietary options are verified"));
        Assert.IsTrue(component.Markup.Contains("No transfer buffer evidence is available"));
        fixture.Readiness = (200, "null");
        component.Render(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.RefreshGeneration, 1));
        Assert.IsTrue(component.Markup.Contains("Dietary and transfer options could not be loaded"));
        Assert.IsFalse(component.Markup.Contains("Synthetic dietary source"));
        fixture.Readiness = (0, "");
        var retries = 0;
        component.Render(parameters => parameters.Add(p => p.TripId, "trip").Add(p => p.RefreshGeneration, 2).Add(p => p.RetryTrip, (Func<Task>)(() => { retries++; return Task.CompletedTask; })));
        Assert.IsTrue(component.Markup.Contains("unavailable offline"));
        component.Find("button").Click();
        Assert.AreEqual(1, retries);
    }

    [TestMethod]
    public void Dietary_transfer_expired_dietary_evidence_clears_options_and_missing_transfer_boundaries_stay_unverified()
    {
        using var fixture = new Fixture();
        fixture.Readiness = (200, JsonSerializer.Serialize(Readiness("confirmed", [
            Transfer("missing") with { Origin = null, Destination = null, BufferMinutes = null, RequiredBufferMinutes = null, BufferStatus = "sufficient", VerificationStatus = "suggested" },
            Transfer("below") with { BufferStatus = "insufficient", BufferMinutes = 20, RequiredBufferMinutes = 60, EvidenceStatus = "stale", Stale = true }
        ]) with { DietaryExpiresAt = "2000-01-01T00:00:00Z", DietarySourceUrl = "http://unsafe.test/source" }, Json));
        var component = fixture.Context.Render<DietaryTransferReadiness>(parameters => parameters.Add(p => p.TripId, "trip"));
        Assert.IsTrue(component.Markup.Contains("Dietary source evidence is stale"));
        Assert.IsFalse(component.Markup.Contains("Synthetic dietary option"));
        Assert.IsTrue(component.Markup.Contains("No suitable dietary options are verified"));
        Assert.IsTrue(component.Markup.Contains("Suggested — unverified"));
        Assert.IsTrue(component.Markup.Contains("40 minutes below the requirement"));
        Assert.IsTrue(component.Markup.Contains("buffer is below the stated requirement"));
        Assert.IsFalse(component.Markup.Contains("unsafe.test"));
        Assert.IsFalse(component.FindAll("li").Single(item => item.TextContent.Contains("missing transfer")).TextContent.Contains("Origin to Destination"));
        Assert.IsTrue(component.FindAll("li").Single(item => item.TextContent.Contains("below transfer")).TextContent.Contains("Origin to Destination"));
        Assert.IsTrue(component.Markup.Contains("Available buffer: 20 minutes; required buffer: 60 minutes."));
    }

    private static async Task Invoke(object component, string method)
    {
        await (Task)component.GetType().GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(component, null)!;
        typeof(ComponentBase).GetMethod("StateHasChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(component, null);
    }
    private static ManualReservation Reservation(string key) => new(key, key, $"{key} reservation", "hotel", "unverified", "source", "synthetic:manual", "unverified", null, false, null, null, null, null, 7, true, false);
    private static TripReadiness Readiness(string dietary, TransferBuffer[] transfers) => new("trip", null, null, null, null, null, null, null, null,
        DietaryRequirement: "Synthetic dietary requirement", SuitableOptions: ["Synthetic dietary option"], DietaryStatus: dietary, DietaryEvidenceStatus: "suggested",
        DietarySourceReference: "Synthetic dietary source", TransferStatus: "suggested", TransferBuffers: transfers);
    private static TransferBuffer Transfer(string key) => new(key, key, $"{key} transfer", "source", null, null, null, "Origin", "Destination", null, null, "UTC",
        20, 60, "insufficient", "unverified", "unverified", "unverified", false, null, false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Fixture : IDisposable
    {
        public BunitContext Context { get; } = new();
        public NavigationManager Navigation => Context.Services.GetRequiredService<NavigationManager>();
        public List<Request> Requests { get; } = [];
        public List<string> Remembered { get; } = [];
        public string? StoredInvitation { get; set; }
        public ManualReservation[] Reservations { get; set; } = [];
        public ManualReservationConflict[] Conflicts { get; set; } = [];
        public (int Status, string Body)? ReservationList { get; set; }
        public Func<Task<(int Status, string Body)>>? ReservationListGate { get; set; }
        public (int Status, string Body)? ReservationMutation { get; set; }
        public Func<Task<(int Status, string Body)>>? ReservationMutationGate { get; set; }
        public (int Status, string Body)? Session { get; set; }
        public (int Status, string Body)? Oidc { get; set; }
        public (int Status, string Body)? Identities { get; set; }
        public (int Status, string Body)? Bootstrap { get; set; }
        public (int Status, string Body)? Recovery { get; set; }
        public (int Status, string Body)? Accept { get; set; }
        public (int Status, string Body)? Trips { get; set; }
        public (int Status, string Body)? Templates { get; set; }
        public (int Status, string Body)? Template { get; set; }
        public (int Status, string Body)? TemplateMutation { get; set; }
        public (int Status, string Body)? Clone { get; set; }
        public (int Status, string Body)? Grant { get; set; }
        public (int Status, string Body)? Revoke { get; set; }
        public (int Status, string Body)? Readiness { get; set; }
        public (int Status, string Body)? Parent { get; set; }

        public Fixture()
        {
            Context.JSInterop.Mode = JSRuntimeMode.Loose;
            var client = new HttpClient(new Handler(Respond)) { BaseAddress = new Uri("https://travel.test/") };
            Context.Services.AddSingleton(client);
            Context.Services.AddSingleton(new TravelApi(client, new Runtime(this)));
        }

        private async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? (JsonElement?)null : JsonDocument.Parse(await request.Content.ReadAsStringAsync(token)).RootElement.Clone();
            var csrf = request.Headers.TryGetValues("X-Travel-CSRF", out var values) ? values.Single() : null;
            var bootstrap = request.Headers.TryGetValues("X-Travel-Bootstrap-Key", out var bootstrapValues) ? bootstrapValues.Single() : null;
            Requests.Add(new(path, request.Method, body, csrf, bootstrap));
            if (path == "/api/v1/auth/session") return Response(Session ?? (200, """{"userId":"synthetic","csrfToken":"synthetic-csrf","isOwner":true}"""));
            if (path.EndsWith("/reservation-editor"))
            {
                if (ReservationListGate is not null) return Response(await ReservationListGate());
                return Response(ReservationList ?? (200, JsonSerializer.Serialize(new ManualReservationList(Reservations, Conflicts), Json)));
            }
            if (path.Contains("/reservations"))
            {
                if (ReservationMutationGate is not null) return Response(await ReservationMutationGate());
                return Response(ReservationMutation ?? (200, JsonSerializer.Serialize(Reservation("saved"), Json)));
            }
            if (path == "/api/v1/auth/oidc") return Response(Oidc ?? (200, """{"enabled":false}"""));
            if (path == "/api/v1/auth/external-identities") return Response(Identities ?? (200, """{"identities":[]}"""));
            if (path == "/api/v1/auth/bootstrap") return Response(Bootstrap ?? (200, """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""));
            if (path == "/api/v1/auth/recovery") return Response(Recovery ?? (200, """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""));
            if (path == "/api/v1/auth/accept-invite") return Response(Accept ?? (200, """{"userId":"synthetic","tripId":"trip","csrfToken":"synthetic-csrf"}"""));
            if (path == "/api/v1/trips") return Response(Trips ?? (200, """{"trips":[{"id":"trip","title":"Synthetic trip","role":"owner"}]}"""));
            if (path == "/api/v1/templates" && request.Method == HttpMethod.Get) return Response(Templates ?? (200, """{"templates":[]}"""));
            if (path == "/api/v1/templates/template/trips") return Response(Clone ?? (200, """{"id":"trip","slug":"independent","title":"Synthetic independent","revision":1,"role":"owner","state":"unscheduled"}"""));
            if (path == "/api/v1/templates/template" && request.Method == HttpMethod.Get) return Response(Template ?? (200, """{"id":"template","name":"Synthetic template"}"""));
            if (path.StartsWith("/api/v1/templates")) return Response(TemplateMutation ?? (200, """{"id":"template","name":"Synthetic template"}"""));
            if (path == "/api/v1/mcp/authorizations") return Response(Grant ?? (200, """{"id":"grant","token":"synthetic-token"}"""));
            if (path.StartsWith("/api/v1/mcp/authorizations/")) return Response(Revoke ?? (200, """{"id":"grant","revoked":true}"""));
            if (path.EndsWith("/readiness")) return Response(Readiness ?? (200, JsonSerializer.Serialize(ComponentBaselineCoverageTests.Readiness("unverified", []), Json)));
            if (path == "/api/v1/trips/trip") return Response(Parent ?? (200, """{"id":"trip"}"""));
            return Response((200, "{}"));
        }

        public void Dispose() => Context.Dispose();
    }

    private sealed record Request(string Path, HttpMethod Method, JsonElement? Body, string? Csrf, string? BootstrapKey);
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
    private sealed class Runtime(Fixture fixture) : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "Travel.invitationToken") return ValueTask.FromResult((T)(object?)fixture.StoredInvitation!);
            if (identifier == "Travel.rememberInvitation") fixture.Remembered.Add((string)args![0]!);
            return ValueTask.FromResult(default(T)!);
        }
    }
    private static HttpResponseMessage Response((int Status, string Body) response) =>
        response.Status == 0 ? throw new HttpRequestException("Synthetic offline") :
        new HttpResponseMessage((HttpStatusCode)response.Status) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
}
