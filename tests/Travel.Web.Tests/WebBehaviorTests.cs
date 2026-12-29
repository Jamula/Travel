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
public sealed class WebBehaviorTests
{
    [TestMethod]
    public async Task Trip_itinerary_create_and_edit_send_only_changed_fields_and_reuse_retry_key()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        host.Set<Trip>("itineraryKind", "activity");
        host.Set<Trip>("itineraryLocalDate", "2027-04-02");
        host.Set<Trip>("itineraryZone", "Asia/Singapore");
        host.Set<Trip>("itineraryPosition", 2);
        host.MutationStatus = 503;
        await host.Invoke<Trip>("SaveItinerary");
        var first = host.Mutations.Single();
        Assert.AreEqual(HttpMethod.Post, first.Method);
        Assert.AreEqual("/api/v1/trips/trip/itinerary", first.Path);
        Assert.AreEqual("Synthetic itinerary", first.Body.GetProperty("title").GetString());
        Assert.AreEqual("2027-04-02", first.Body.GetProperty("localDate").GetString());
        Assert.AreEqual("Asia/Singapore", first.Body.GetProperty("timeZone").GetString());
        Assert.AreEqual(2, first.Body.GetProperty("position").GetInt32());
        Assert.IsTrue(first.Body.GetProperty("idempotencyKey").GetString() is { Length: 36 });
        Assert.AreEqual("synthetic-csrf", first.Csrf);
        Assert.Contains("may already have been saved", host.Field<Trip, string>("itineraryError"));
        host.MutationStatus = 200;
        await host.Invoke<Trip>("SaveItinerary");
        var retry = host.Mutations[1];
        Assert.AreEqual(first.Body.GetProperty("idempotencyKey").GetString(), retry.Body.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual("Itinerary entry added.", host.Field<Trip, string>("notice"));
        Assert.IsNull(host.Field<Trip, string>("itineraryTitle"));

        var entry = Entry() with { EndsAtUtc = "2027-04-02T10:30:00Z", TimeZone = "UTC" };
        host.Set<Trip>("selectedItinerary", entry);
        host.Set<Trip>("itineraryTitle", "Edited itinerary");
        host.Set<Trip>("itineraryKind", "activity");
        host.Set<Trip>("itineraryStatus", "unverified");
        host.Set<Trip>("itineraryDateOnly", false);
        host.Set<Trip>("itineraryStart", "2027-04-02T09:30:00+08:00");
        host.Set<Trip>("itineraryEnd", "  ");
        host.Set<Trip>("itineraryZone", "  ");
        host.Set<Trip>("itineraryPosition", 1);
        await host.Invoke<Trip>("SaveItinerary");
        var edit = host.Mutations[2];
        Assert.AreEqual(HttpMethod.Patch, edit.Method);
        Assert.AreEqual("/api/v1/trips/trip/itinerary/entry", edit.Path);
        Assert.AreEqual("Edited itinerary", edit.Body.GetProperty("title").GetString());
        Assert.AreEqual(4, edit.Body.GetProperty("revision").GetInt64());
        Assert.IsFalse(edit.Body.GetProperty("dateOnly").GetBoolean());
        Assert.AreEqual("2027-04-02T09:30:00+08:00", edit.Body.GetProperty("startsAtUtc").GetString());
        Assert.AreEqual(JsonValueKind.Null, edit.Body.GetProperty("endsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, edit.Body.GetProperty("timeZone").ValueKind);
        Assert.IsFalse(edit.Body.TryGetProperty("position", out _));
        Assert.IsFalse(edit.Body.TryGetProperty("status", out _));
        Assert.AreEqual("Itinerary entry saved.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_itinerary_denials_distinguish_missing_entry_from_trip_and_keep_retry_on_server_failure()
    {
        foreach (var (status, parent, expected) in new[] {
            (404, 200, "Synthetic mutation failure"), (404, 503, "Synthetic mutation failure"),
            (403, 200, (string?)null), (401, 200, (string?)null), (409, 200, "The itinerary revision changed. Refresh and explicitly retry with the current revision."),
            (0, 200, "Itinerary changes require a connection; nothing was queued. The change may already have been saved; retry to check without repeating it.") })
        {
            await using var host = new Host();
            await host.Render<Trip>(("Id", "trip"));
            host.Set<Trip>("selectedItinerary", Entry());
            host.Set<Trip>("itineraryTitle", "Synthetic edit");
            host.MutationStatus = status;
            host.ParentStatus = parent;
            await host.Invoke<Trip>("SaveItinerary");
            Assert.AreEqual(expected, host.Field<Trip, string>("itineraryError"));
            if (status is 401 or 403) Assert.AreEqual(status, host.Field<Trip, int>("status"));
            if (status == 404 && parent == 200)
            {
                Assert.IsNull(host.Field<Trip, string>("pendingItineraryKey"));
                Assert.IsNull(host.Field<Trip, string>("pendingItineraryFingerprint"));
            }
            if (status == 404 && parent == 503)
            {
                Assert.IsTrue(host.Field<Trip, string>("pendingItineraryKey") is { Length: 36 });
                Assert.IsTrue(host.Field<Trip, string>("pendingItineraryFingerprint") is { Length: > 0 });
            }
        }
    }

    [TestMethod]
    public async Task Trip_send_and_edit_preserve_revision_and_clear_only_the_successful_editor()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("body", "Synthetic shared message");
        await host.Invoke<Trip>("Send");
        Assert.AreEqual(HttpMethod.Post, host.Mutations[0].Method);
        Assert.AreEqual("message", host.Mutations[0].Body.GetProperty("kind").GetString());
        Assert.AreEqual("Synthetic shared message", host.Mutations[0].Body.GetProperty("body").GetString());
        Assert.IsTrue(host.Mutations[0].Body.GetProperty("idempotencyKey").GetString() is { Length: 36 });
        Assert.IsNull(host.Field<Trip, string>("body"));
        Assert.AreEqual("Shared change saved.", host.Field<Trip, string>("notice"));

        host.Set<Trip>("editing", "message");
        host.Set<Trip>("editingTrip", "trip");
        host.Set<Trip>("editRevision", 8L);
        host.Set<Trip>("body", "Synthetic edited message");
        host.MutationStatus = 409;
        await host.Invoke<Trip>("Send");
        Assert.AreEqual(HttpMethod.Patch, host.Mutations[1].Method);
        Assert.AreEqual(8, host.Mutations[1].Body.GetProperty("revision").GetInt64());
        Assert.AreEqual("message", host.Field<Trip, string>("editing"));
        Assert.AreEqual("Conflict: refresh to see the latest revision. No change was overwritten.", host.Field<Trip, string>("notice"));
        host.MutationStatus = 200;
        await host.Invoke<Trip>("Send");
        Assert.IsNull(host.Field<Trip, string>("editing"));
        Assert.IsNull(host.Field<Trip, string>("body"));
        Assert.AreEqual("Shared change saved.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_missing_message_edit_probes_parent_and_preserves_failed_drafts()
    {
        foreach (var (status, expected) in new[] { (200, "This message is no longer available. Refresh before editing."), (503, "Synthetic mutation failure"), (403, "Synthetic mutation failure") })
        {
            await using var host = new Host();
            await host.Render<Trip>(("Id", "trip"));
            host.Set<Trip>("editing", "missing");
            host.Set<Trip>("editingTrip", "trip");
            host.Set<Trip>("body", "Synthetic private draft");
            host.MutationStatus = 404;
            host.ParentStatus = status;
            await host.Invoke<Trip>("Send");
            Assert.AreEqual(expected, host.Field<Trip, string>("notice"));
            Assert.AreEqual(status == 200 ? null : "missing", host.Field<Trip, string>("editing"));
            Assert.IsTrue(host.Requests.Any(path => path == "/api/v1/trips/trip"));
        }
    }

    [TestMethod]
    public async Task Trip_edit_title_applies_displayed_revision_and_rejects_conflicts_without_replacing_title()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("title", "Synthetic title");
        host.Set<Trip>("titleRevision", 8L);
        host.MutationStatus = 409;
        await host.Invoke<Trip>("EditTrip");
        Assert.AreEqual(8, host.Mutations[0].Body.GetProperty("revision").GetInt64());
        Assert.AreEqual("Synthetic title", host.Mutations[0].Body.GetProperty("title").GetString());
        Assert.AreEqual("Conflict: refresh to see the latest revision. No change was overwritten.", host.Field<Trip, string>("notice"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        host.MutationStatus = 200;
        await host.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Synthetic title", host.Field<Trip, TripSummary>("trip").Title);
        Assert.AreEqual(9, host.Field<Trip, TripSummary>("trip").Revision);
        Assert.AreEqual("Trip title saved.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_reconnect_and_reservation_access_keep_private_state_bound_to_the_trip()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        await host.Invoke<Trip>("Disconnected");
        Assert.IsTrue(host.Field<Trip, bool>("readinessUnavailable"));
        await host.Invoke<Trip>("Reconnect");
        Assert.IsFalse(host.Field<Trip, bool>("readinessUnavailable"));
        await host.Invoke<Trip>("ReservationAccessDenied", "another-trip", 401);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        await host.Invoke<Trip>("ReservationAccessDenied", "trip", 404);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.AreEqual(404, host.Field<Trip, int>("status"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(404, true)]
    public async Task Trip_stale_404_rechecks_parent_before_forgetting_private_trip(int parent, bool forget)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ParentStatus = parent;
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, refresh, -1));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/trips/trip") >= 2);
        Assert.AreEqual(forget, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_old_navigation_denial_never_cleans_current_trip_or_session()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var refresh = host.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "old-trip", 401, -1, false, refresh, 0));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "old-trip", 404, -1, false, refresh, 0));
        Assert.AreEqual("old-trip", host.Runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(401, true)]
    public async Task Trip_disposed_page_revalidates_401_before_clearing_private_state(int session, bool clear)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.SessionStatus = session;
        host.Set<Trip>("disposed", true);
        var navigation = host.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, null, 0));
        Assert.AreEqual(clear, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_offline_message_and_title_queue_only_after_explicit_consent()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.MutationStatus = 0;
        host.Set<Trip>("body", "Synthetic queued message");
        host.Set<Trip>("title", "Synthetic queued title");
        host.Set<Trip>("offline", new OfflineState(true, 0, false));
        await host.Invoke<Trip>("Send");
        Assert.AreEqual("Offline data was removed; this change was not queued.", host.Field<Trip, string>("notice"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.enqueue"));
        host.Runtime.OfflineEnabled = true;
        host.Set<Trip>("offline", new OfflineState(true, 0, false));
        await host.Invoke<Trip>("Send");
        await host.Invoke<Trip>("EditTrip");
        var queued = host.Runtime.Calls.Where(call => call.Identifier == "Travel.enqueue").ToArray();
        Assert.AreEqual(2, queued.Length, $"title={host.Field<Trip, string>("title")}; trip={host.Field<Trip, TripSummary>("trip")?.Title}; notice={host.Field<Trip, string>("notice")}; calls={string.Join(",", host.Runtime.Calls.Select(call => call.Identifier))}; requests={string.Join(",", host.Requests)}");
        Assert.AreEqual("message", queued[0].Arguments[3]);
        Assert.AreEqual("Synthetic queued message", JsonSerializer.SerializeToElement(queued[0].Arguments[4]).GetProperty("body").GetString());
        Assert.AreEqual("trip.edit", queued[1].Arguments[3]);
        Assert.AreEqual("Synthetic queued title", JsonSerializer.SerializeToElement(queued[1].Arguments[4]).GetProperty("title").GetString());
        Assert.AreEqual("Queued while offline; it will replay when connected.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Feedback_open_close_and_send_validate_public_issue_url_and_trim_only_submitted_text()
    {
        await using var host = new Host();
        await host.Render<FeedbackLink>();
        host.Set<FeedbackLink>("title", "  Synthetic title  ");
        host.Set<FeedbackLink>("details", "  Synthetic feedback details  ");
        host.Set<FeedbackLink>("approved", true);
        host.Runtime.Feedback = new { enabled = true };
        await host.Invoke<FeedbackLink>("Open");
        Assert.IsTrue(host.Field<FeedbackLink, bool>("available"));
        Assert.IsFalse(host.Field<FeedbackLink, bool>("checking"));
        host.Runtime.FeedbackUrl = "https://github.com/Jamula/Travel/issues/123";
        await host.Invoke<FeedbackLink>("Send");
        var send = host.Runtime.Calls.Single(call => call.Identifier == "TravelFeedback.submit");
        Assert.AreEqual("https://travel.test/api/v1/feedback", send.Arguments[0]);
        Assert.AreEqual("Bug", send.Arguments[1]);
        Assert.AreEqual("Synthetic title", send.Arguments[2]);
        Assert.AreEqual("Synthetic feedback details", send.Arguments[3]);
        Assert.AreEqual("https://github.com/Jamula/Travel/issues/123", host.Field<FeedbackLink, string>("issueUrl"));
        Assert.Contains("View created GitHub issue", await host.Html<FeedbackLink>());
        await host.Invoke<FeedbackLink>("Close");
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "TravelFeedback.close"));
    }

    [TestMethod]
    [DataRow("https://evil.test/Jamula/Travel/issues/123")]
    [DataRow("http://github.com/Jamula/Travel/issues/123")]
    [DataRow("https://github.com/Jamula/Travel/issues/not-a-number")]
    [DataRow("https://github.com/Jamula/Travel/issues/123/other")]
    public async Task Feedback_rejects_untrusted_issue_urls_without_exposing_a_link(string url)
    {
        await using var host = new Host();
        await host.Render<FeedbackLink>();
        host.Set<FeedbackLink>("title", "Synthetic title");
        host.Set<FeedbackLink>("details", "Synthetic details");
        host.Set<FeedbackLink>("approved", true);
        host.Runtime.Feedback = new { enabled = true };
        await host.Invoke<FeedbackLink>("Open");
        host.Runtime.FeedbackUrl = url;
        await host.Invoke<FeedbackLink>("Send");
        Assert.IsTrue(host.Field<FeedbackLink, bool>("failed"));
        Assert.IsNull(host.Field<FeedbackLink, string>("issueUrl"));
        Assert.Contains("Use GitHub directly if submission keeps failing", await host.Html<FeedbackLink>());
        Assert.DoesNotContain("View created GitHub issue", await host.Html<FeedbackLink>());
    }

    [TestMethod]
    public async Task Feedback_unavailable_and_missing_consent_never_submit()
    {
        await using var host = new Host();
        await host.Render<FeedbackLink>();
        host.Runtime.Feedback = new { enabled = false };
        await host.Invoke<FeedbackLink>("Open");
        Assert.IsFalse(host.Field<FeedbackLink, bool>("available"));
        Assert.Contains("In-app feedback is unavailable", await host.Html<FeedbackLink>());
        host.Set<FeedbackLink>("title", "Synthetic title");
        host.Set<FeedbackLink>("details", "Synthetic details");
        await host.Invoke<FeedbackLink>("Send");
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "TravelFeedback.submit"));
        host.Runtime.Feedback = new { enabled = true };
        await host.Invoke<FeedbackLink>("Open");
        await host.Invoke<FeedbackLink>("Send");
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "TravelFeedback.submit"));
    }

    [TestMethod]
    public async Task Reservation_editor_selects_editable_metadata_and_preserves_retry_on_conflict()
    {
        await using var host = new Host();
        host.Reservation = Reservation() with { EditableStatus = true, StartsAtUtc = "2027-04-02T09:30:00Z", EndsAtUtc = "2027-04-02T10:30:00Z", TimeZone = "UTC" };
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"));
        var html = await host.Html<ReservationEditor>();
        Assert.Contains("Synthetic reservation", html);
        await host.Invoke<ReservationEditor>("Select", host.Reservation);
        Assert.AreEqual("Synthetic reservation", host.Field<ReservationEditor, string>("title"));
        Assert.AreEqual("2027-04-02T09:30:00Z", host.Field<ReservationEditor, string>("start"));
        host.Set<ReservationEditor>("title", "Edited reservation");
        host.MutationStatus = 409;
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(HttpMethod.Patch, host.Mutations[0].Method);
        Assert.AreEqual("/api/v1/trips/trip/reservations/reservation", host.Mutations[0].Path);
        Assert.IsFalse(host.Mutations[0].Body.TryGetProperty("key", out _));
        Assert.AreEqual(3, host.Mutations[0].Body.GetProperty("revision").GetInt64());
        Assert.Contains("refresh to see the latest revision", host.Field<ReservationEditor, string>("notice"));
        Assert.AreEqual("Edited reservation", host.Field<ReservationEditor, string>("title"));
        await host.Invoke<ReservationEditor>("Cancel");
        Assert.IsNull(host.Field<ReservationEditor, ManualReservation>("selected"));
        Assert.IsNull(host.Field<ReservationEditor, string>("title"));
    }

    [TestMethod]
    public async Task Reservation_editor_create_reuses_key_and_viewer_cannot_save()
    {
        await using var host = new Host();
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"));
        host.Set<ReservationEditor>("title", "Synthetic reservation");
        host.Set<ReservationEditor>("category", "hotel");
        host.Set<ReservationEditor>("start", "  ");
        host.Set<ReservationEditor>("end", "  ");
        host.MutationStatus = 503;
        await host.Invoke<ReservationEditor>("Save");
        var first = host.Mutations[0];
        Assert.AreEqual(HttpMethod.Post, first.Method);
        Assert.IsTrue(first.Body.GetProperty("idempotencyKey").GetString() is { Length: 36 });
        Assert.AreEqual(JsonValueKind.Null, first.Body.GetProperty("startsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, first.Body.GetProperty("endsAtUtc").ValueKind);
        host.MutationStatus = 200;
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(first.Body.GetProperty("idempotencyKey").GetString(), host.Mutations[1].Body.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual("Reservation metadata added; it is not a booking.", host.Field<ReservationEditor, string>("notice"));
        host.Set<ReservationEditor>("title", "Viewer must not write");
        host.Set<ReservationEditor>("category", "hotel");
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "viewer"));
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(2, host.Mutations.Count);
        Assert.DoesNotContain("Add a reservation", await host.Html<ReservationEditor>());
    }

    [TestMethod]
    public async Task Reservation_editor_denial_hides_data_and_reports_to_parent()
    {
        await using var host = new Host();
        var denied = new List<(string, int)>();
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"), ("AccessDenied", (Func<string, int, Task>)((trip, status) =>
        { denied.Add((trip, status)); return Task.CompletedTask; })));
        host.Set<ReservationEditor>("selected", Reservation());
        host.ReservationStatus = 403;
        await host.Invoke<ReservationEditor>("Refresh");
        CollectionAssert.AreEqual(new[] { ("trip", 403) }, denied);
        Assert.IsNull(host.Field<ReservationEditor, ManualReservationList>("data"));
        Assert.IsNull(host.Field<ReservationEditor, ManualReservation>("selected"));
        Assert.DoesNotContain("Synthetic reservation", await host.Html<ReservationEditor>());
    }

    [TestMethod]
    public async Task Login_owner_bootstrap_invitation_and_recovery_keep_secrets_out_of_navigation()
    {
        await using var host = new Host();
        host.SessionStatus = 401;
        await host.Render<Login>();
        host.Set<Login>("ownerName", "Synthetic owner");
        host.Set<Login>("bootstrapKey", "synthetic-key");
        await host.Invoke<Login>("BootstrapAsync");
        Assert.AreEqual("synthetic-key", host.BootstrapKey);
        Assert.AreEqual("", host.Field<Login, string>("bootstrapKey"));
        Assert.AreEqual("synthetic-recovery", host.Field<Login, string>("newRecoveryToken"));
        Assert.IsTrue(host.Field<Login, SessionInfo>("session").IsOwner);
        Assert.AreEqual("trip", host.Field<Login, string>("inviteTrip"));
        host.Set<Login>("inviteRole", "editor");
        await host.Invoke<Login>("InviteAsync");
        var invite = host.Mutations.Single(item => item.Path == "/api/v1/auth/invites");
        Assert.AreEqual("trip", invite.Body.GetProperty("tripId").GetString());
        Assert.AreEqual("editor", invite.Body.GetProperty("role").GetString());
        Assert.AreEqual("synthetic-invite", host.Field<Login, string>("inviteToken"));
        Assert.Contains("synthetic-invite", await host.Html<Login>());
        host.Set<Login>("recoveryToken", "synthetic-old-recovery");
        await host.Invoke<Login>("RecoverAsync");
        Assert.AreEqual("synthetic-old-recovery", host.Mutations.Single(item => item.Path == "/api/v1/auth/recovery").Body.GetProperty("token").GetString());
        Assert.AreEqual("", host.Field<Login, string>("recoveryToken"));
    }

    [TestMethod]
    public async Task Login_oidc_links_unlinks_and_handles_provider_fallback()
    {
        await using var host = new Host();
        host.ProviderList = null;
        await host.Render<Login>();
        Assert.AreEqual("external account", host.Property<Login, OidcProvider[]>("Providers").Single().Name);
        host.Set<Login>("token", "synthetic-invite");
        await host.Invoke<Login>("LinkOidcAsync", "google");
        Assert.AreEqual("https://external.test/link", host.Navigation.Last);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.rememberInvitation" && Equals(call.Arguments[0], "synthetic-invite")));
        await host.Invoke<Login>("UnlinkOidcAsync", "google");
        Assert.AreEqual(HttpMethod.Delete, host.Mutations.Single(item => item.Path == "/api/v1/auth/external-identities/google").Method);
        Assert.AreEqual(2, host.Requests.Count(path => path == "/api/v1/auth/external-identities"));
        host.SessionStatus = 401;
        await host.Invoke<Login>("LogoutAsync");
        Assert.AreEqual("/login?logout=true#token=synthetic-invite", host.Navigation.Last);
        Assert.IsNull(host.Field<Login, SessionInfo>("session"));
    }

    [TestMethod]
    public async Task Readiness_checklist_denial_discards_both_evidence_sets_and_notifies_once()
    {
        await using var host = new Host();
        var accesses = new List<int>();
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "editor");
        await host.Render<ReadinessChecklist>(("Trip", trip), ("AccessDenied", EventCallback.Factory.Create<int>(new object(), (Action<int>)accesses.Add)));
        Assert.IsTrue(host.Field<ReadinessChecklist, bool>("readinessLoading") == false);
        host.Reference<ReadinessChecklist>("reference");
        host.DocumentsStatus = 403;
        await host.Invoke<ReadinessChecklist>("Revalidate");
        CollectionAssert.AreEqual(new[] { 403 }, accesses);
        Assert.IsNull(host.Field<ReadinessChecklist, TripReadiness>("readiness"));
        Assert.IsNull(host.Field<ReadinessChecklist, TravelDocument[]>("documents"));
        Assert.DoesNotContain("Synthetic entry requirement", await host.Html<ReadinessChecklist>());
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.watchReadiness"));
    }

    [TestMethod]
    public async Task Dietary_transfer_renders_safe_evidence_warnings_and_expiry_without_claiming_booking()
    {
        await using var host = new Host();
        host.DietaryStatus = "suggested";
        host.Transfer = Transfer() with { BufferStatus = "insufficient", BufferMinutes = 20, RequiredBufferMinutes = 60, SourceUrl = "https://user:secret@evil.test/path" };
        await host.Render<DietaryTransferReadiness>(("TripId", "trip"));
        var html = await host.Html<DietaryTransferReadiness>();
        Assert.Contains("Suggested — unverified", WebUtility.HtmlDecode(html));
        Assert.Contains("Synthetic dietary option", html);
        Assert.Contains("buffer is below the stated requirement", html);
        Assert.Contains("40 minutes below the requirement", html);
        Assert.Contains("Booking: unverified", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("evil.test", html);
        host.Transfer = Transfer() with { ExpiresAt = "2000-01-01T00:00:00Z", VerificationStatus = "confirmed", BufferStatus = "sufficient", BookingConfirmed = true };
        await host.Render<DietaryTransferReadiness>(("TripId", "trip"), ("RefreshGeneration", 1));
        html = await host.Html<DietaryTransferReadiness>();
        Assert.Contains("Transfer source evidence is stale", html);
        Assert.Contains("buffer unverified", html);
        Assert.Contains("Booking: unverified", WebUtility.HtmlDecode(html));
    }

    private static ItineraryEntry Entry() => new("entry", "entry", "Synthetic entry", "activity", "unverified", null, null, null, null, true, "2027-04-02", "2027-04-02", null, null, null, 1, 4);
    private static ManualReservation Reservation() => new("reservation", "reservation", "Synthetic reservation", "hotel", "unverified", "source", "manual:reservation", "unverified", null, false, null, null, null, null, 3, false, false);
    private static TransferBuffer Transfer() => new("transfer", "transfer", "Synthetic transfer", "source", "source-reference", "https://example.test/transfer", null, "Origin", "Destination", null, null, "UTC", 20, 60, "insufficient", "unverified", "unverified", "unverified", false, null, false);

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private readonly Activator activator = new();
        private readonly Dictionary<Type, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent> roots = [];
        public Runtime Runtime { get; } = new();
        public Navigation Navigation { get; } = new();
        public List<string> Requests { get; } = [];
        public List<(string Path, HttpMethod Method, JsonElement Body, string? Csrf)> Mutations { get; } = [];
        public int MutationStatus { get; set; } = 200;
        public int ParentStatus { get; set; } = 200;
        public int SessionStatus { get; set; } = 200;
        public int ReservationStatus { get; set; } = 200;
        public int DocumentsStatus { get; set; } = 200;
        public string? BootstrapKey { get; private set; }
        public string? DietaryStatus { get; set; } = "unverified";
        public TransferBuffer? Transfer { get; set; }
        public ManualReservation Reservation { get; set; } = WebBehaviorTests.Reservation();
        public OidcProvider[]? ProviderList { get; set; } = [new("google", "Google")];

        public Host()
        {
            var client = new HttpClient(new Handler(Respond)) { BaseAddress = new Uri("https://travel.test/") };
            var api = new TravelApi(client, Runtime);
            services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(Runtime).AddSingleton(api)
                .AddSingleton<NavigationManager>(Navigation).AddSingleton<IComponentActivator>(activator).BuildServiceProvider();
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public async Task Render<T>(params (string Name, object? Value)[] parameters) where T : IComponent
        {
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var view = ParameterView.FromDictionary(parameters.ToDictionary(item => item.Name, item => item.Value));
                if (roots.ContainsKey(typeof(T)))
                {
                    var component = activator.Instances[typeof(T)];
                    foreach (var parameter in parameters)
                        typeof(T).GetProperty(parameter.Name)!.SetValue(component, parameter.Value);
                    var update = typeof(T).GetMethod("OnParametersSetAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (update is not null && update.Invoke(component, null) is Task task) await task;
                    typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(component, null);
                }
                else roots.Add(typeof(T), await renderer.RenderComponentAsync<T>(view));
            });
        }

        public Task<string> Html<T>() where T : IComponent => renderer.Dispatcher.InvokeAsync(() => roots[typeof(T)].ToHtmlString());

        public Task Invoke<T>(string name, params object?[] args) where T : IComponent => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = activator.Instances[typeof(T)];
            var method = typeof(T).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Single(item => item.Name == name && item.GetParameters().Length == args.Length);
            var result = method.Invoke(component, args);
            if (result is Task task) await task;
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(component, null);
        });

        public Task<TResult> Result<T, TResult>(string name, params object?[] args) where T : IComponent => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = activator.Instances[typeof(T)];
            var method = typeof(T).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Single(item => item.Name == name && item.GetParameters().Length == args.Length);
            return await (Task<TResult>)method.Invoke(component, args)!;
        });

        public void Set<T>(string name, object? value) => typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activator.Instances[typeof(T)], value);
        public TValue Field<T, TValue>(string name) => (TValue)typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public TValue Property<T, TValue>(string name) => (TValue)typeof(T).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public void Reference<T>(string name) where T : class, IComponent => Set<T>(name, DotNetObjectReference.Create((T)activator.Instances[typeof(T)]));

        private async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (request.Headers.TryGetValues("X-Travel-Bootstrap-Key", out var secret)) BootstrapKey = secret.Single();
            var method = request.Method;
            var isMutation = method != HttpMethod.Get && path != "/api/v1/auth/session";
            if (isMutation)
            {
                var content = request.Content is null ? JsonSerializer.SerializeToElement(new { }) : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
                Mutations.Add((path, method, content, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
            }
            int status = path == "/api/v1/auth/session" ? SessionStatus :
                path == "/api/v1/trips/trip" && isMutation == false && Requests.Count(item => item == path) > 1 ? ParentStatus :
                path.EndsWith("/reservation-editor") ? ReservationStatus :
                path.EndsWith("/documents") ? DocumentsStatus :
                isMutation ? MutationStatus : 200;
            if (status == 0) throw new HttpRequestException("Synthetic offline");
            if (status != 200) return Json(status, """{"error":{"code":"synthetic","message":"Synthetic mutation failure"}}""");
            object? value = path switch
            {
                "/api/v1/auth/session" => new { userId = "synthetic-user", csrfToken = "synthetic-csrf", isOwner = true },
                "/api/v1/trips" => new { trips = new[] { new { id = "trip", title = "Synthetic trip", role = "owner" } } },
                "/api/v1/trips/trip" => new { id = "trip", title = "Synthetic trip", role = "editor", revision = 1 },
                "/api/v1/trips/trip/collaboration" => new { id = "trip", title = "Synthetic title", role = "editor", revision = 9 },
                "/api/v1/trips/trip/itinerary" when method == HttpMethod.Get => new { itinerary = new[] { Entry() } },
                "/api/v1/trips/trip/itinerary" or "/api/v1/trips/trip/itinerary/entry" => Entry(),
                "/api/v1/trips/trip/messages" => new { messages = Array.Empty<object>(), suggestions = Array.Empty<object>() },
                "/api/v1/trips/trip/messages/message" or "/api/v1/trips/trip/messages/missing" => new { id = "message", tripId = "trip", authorId = "synthetic-user", kind = "message", body = "Synthetic message", revision = 8 },
                "/api/v1/trips/trip/history" => new { history = Array.Empty<object>() },
                "/api/v1/trips/trip/conflicts" => new { conflicts = Array.Empty<object>() },
                "/api/v1/trips/trip/memories" => new { memories = Array.Empty<object>() },
                "/api/v1/trips/trip/lessons" => new { lessons = Array.Empty<object>() },
                "/api/v1/trips/trip/reservation-editor" => new { reservations = new[] { Reservation }, conflicts = Array.Empty<object>() },
                "/api/v1/trips/trip/reservations" or "/api/v1/trips/trip/reservations/reservation" => Reservation,
                "/api/v1/trips/trip/readiness" => new { tripId = "trip", entryRequirement = "Synthetic entry requirement", entryStatus = "unverified", dietaryStatus = DietaryStatus, dietaryRequirement = "Synthetic dietary requirement", suitableOptions = new[] { "Synthetic dietary option" }, transferStatus = "unverified", transferBuffers = Transfer is null ? Array.Empty<TransferBuffer>() : new[] { Transfer } },
                "/api/v1/trips/trip/documents" => new { documents = new[] { new { id = "document", key = "document", title = "Synthetic document", status = "unverified" } } },
                "/api/v1/auth/bootstrap" or "/api/v1/auth/recovery" => new { userId = "synthetic-user", sessionId = "synthetic-session", csrfToken = "synthetic-csrf", recoveryToken = "synthetic-recovery" },
                "/api/v1/auth/invites" => new { token = "synthetic-invite", tripId = "trip", role = "editor" },
                "/api/v1/auth/logout" => new { },
                "/api/v1/auth/oidc" => new { enabled = true, provider = "google", providers = ProviderList },
                "/api/v1/auth/oidc/link/google" => new { url = "https://external.test/link" },
                "/api/v1/auth/external-identities" => new { identities = new[] { new { id = "identity", provider = "google", linkedAt = "2026-12-01" } } },
                "/api/v1/auth/external-identities/google" => new { id = "identity", userId = "synthetic-user", provider = "google", linked = false },
                _ => new { }
            };
            return Json(status, JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        private static HttpResponseMessage Json(int status, string content) => new((HttpStatusCode)status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        public async ValueTask DisposeAsync() { await renderer.DisposeAsync(); await services.DisposeAsync(); }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

    private sealed class Activator : IComponentActivator
    {
        public Dictionary<Type, IComponent> Instances { get; } = [];
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)System.Activator.CreateInstance(componentType)!;
            Instances[componentType] = component;
            return component;
        }
    }

    private sealed class Runtime : IJSRuntime
    {
        public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];
        public object Feedback { get; set; } = new { enabled = true };
        public string FeedbackUrl { get; set; } = "https://github.com/Jamula/Travel/issues/123";
        public bool OfflineEnabled { get; set; }
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier == "TravelFeedback.open") return ValueTask.FromResult(JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(Feedback), new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
            if (identifier == "TravelFeedback.submit") return ValueTask.FromResult((T)(object)FeedbackUrl);
            if (identifier == "Travel.offlineState" && typeof(T) == typeof(OfflineState)) return ValueTask.FromResult((T)(object)new OfflineState(OfflineEnabled, 0, false));
            return ValueTask.FromResult(default(T)!);
        }
    }

    private sealed class Navigation : NavigationManager
    {
        public string? Last { get; private set; }
        public Navigation() { Initialize("https://travel.test/", "https://travel.test/login"); }
        protected override void NavigateToCore(string uri, bool forceLoad) { Last = uri; if (ToAbsoluteUri(uri).Host == new Uri(BaseUri).Host) Uri = ToAbsoluteUri(uri).AbsoluteUri; }
        protected override void NavigateToCore(string uri, NavigationOptions options) => NavigateToCore(uri, options.ForceLoad);
    }
}
