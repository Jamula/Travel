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
    public async Task Trip_offline_itinerary_fallback_404_rechecks_parent_before_clearing()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.FirstItineraryStatus = 0;
        host.ItineraryStatus = 404;
        host.ParentStatus = 200;
        await host.Invoke<Trip>("Refresh");
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(200, 200, false)]
    [DataRow(404, 404, true)]
    [DataRow(403, 403, true)]
    public async Task Trip_refresh_itinerary_404_clears_only_when_parent_access_is_denied(int parent, int expectedStatus, bool clear)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ItineraryStatus = 404;
        host.ParentStatus = parent;
        await host.Invoke<Trip>("Refresh");
        Assert.AreEqual(clear, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.AreEqual(expectedStatus, host.Field<Trip, int>("status"));
        if (!clear) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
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
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "viewer"));
        host.Set<ReservationEditor>("title", "Viewer must not write");
        host.Set<ReservationEditor>("category", "hotel");
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(2, host.Mutations.Count);
        Assert.DoesNotContain("Add a reservation", await host.Html<ReservationEditor>());
    }

    [TestMethod]
    public async Task Trip_keeps_loaded_title_when_only_the_reservation_endpoint_is_missing()
    {
        await using var host = new Host();
        host.ReservationStatus = 404;
        await host.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        Assert.AreEqual(200, host.Field<Trip, int>("status"));
        Assert.Contains("Synthetic trip", await host.Html<Trip>());
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Reservation_endpoint_404_preserves_parent_until_trip_access_is_denied()
    {
        await using var host = new Host();
        var denied = new List<(string, int)>();
        host.ReservationStatus = 404;
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"), ("AccessDenied", (Func<string, int, Task>)((trip, status) =>
        { denied.Add((trip, status)); return Task.CompletedTask; })));
        await host.Invoke<ReservationEditor>("Refresh");
        Assert.IsEmpty(denied);
        Assert.Contains("Synthetic mutation failure", await host.Html<ReservationEditor>());
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
        host.ParentStatus = 404;
        await host.Invoke<ReservationEditor>("Refresh");
        CollectionAssert.AreEqual(new[] { ("trip", 404) }, denied);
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

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(503, false)]
    [DataRow(401, true)]
    public async Task Trip_access_revalidation_401_cleans_only_a_confirmed_revocation(int session, bool clear)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.SessionStatus = session;
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0));
        Assert.AreEqual(clear, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(clear ? null : "Synthetic trip", host.Field<Trip, TripSummary>("trip")?.Title);
        if (clear) Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(503, false)]
    [DataRow(404, true)]
    public async Task Trip_stale_404_refresh_probes_parent_without_clearing_on_unavailable(int parent, bool forget)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ParentStatus = parent;
        var navigation = host.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, -1, 0));
        Assert.AreEqual(forget, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(2, host.Requests.Count(path => path == "/api/v1/trips/trip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_clears_confirmed_revocation_without_another_probe()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.SessionStatus = 401;
        await host.Invoke<Trip>("Reconnect");
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_keeps_the_user_when_session_preflight_is_unavailable()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("user", "synthetic-user");
        host.SessionStatus = 503;
        await host.Invoke<Trip>("Reconnect");
        Assert.AreEqual("synthetic-user", host.Field<Trip, string>("user"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_stale_reconnect_401_revalidates_the_current_session_without_clearing()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var denyHeld = false;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
                denyHeld = true;
            }
        };
        host.StatusFor = (path, method) =>
        {
            if (path != "/api/v1/auth/session" || !denyHeld) return null;
            denyHeld = false;
            return 401;
        };
        var older = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        release.SetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        Assert.AreEqual("synthetic-user", host.Field<Trip, string>("user"));
    }

    [TestMethod]
    public async Task Trip_superseded_reconnect_401_revalidates_without_clearing_a_confirmed_session()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var denyHeld = false;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
                denyHeld = true;
            }
        };
        host.StatusFor = (path, method) =>
        {
            if (path != "/api/v1/auth/session" || !denyHeld) return null;
            denyHeld = false;
            return 401;
        };
        var older = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, (await host.Api.SessionAsync(false)).Status);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        release.SetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(200, host.Field<Trip, int>("status"));
        Assert.AreEqual("synthetic-user", host.Field<Trip, string>("user"));
    }

    [TestMethod]
    public async Task Trip_reconnect_does_not_replay_after_a_newer_refresh()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.queue" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var older = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        var mutations = host.Mutations.Count;
        release.SetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(mutations, host.Mutations.Count);
        Assert.AreNotEqual("Queued changes replayed.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_stale_offline_itinerary_fallback_401_revalidates_without_clearing()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary", StringComparison.Ordinal) && method == HttpMethod.Get && ++reads == 2)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) && method == HttpMethod.Get ? reads == 1 ? 0 : 401 : null;
        var refresh = host.Invoke<Trip>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    public async Task Trip_reconnect_reloads_after_a_successful_replay()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic replay" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var messagesBefore = host.Requests.Count(path => path.EndsWith("/messages", StringComparison.Ordinal));
        await host.Invoke<Trip>("Reconnect");
        Assert.AreEqual("Queued changes replayed.", host.Field<Trip, string>("notice"));
        Assert.AreEqual("Synthetic replay", host.Mutations.Single(item => item.Method == HttpMethod.Post).Body.GetProperty("body").GetString());
        Assert.IsTrue(host.Requests.Count(path => path.EndsWith("/messages", StringComparison.Ordinal)) > messagesBefore);
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    public async Task Trip_obsolete_replay_401_revalidates_before_returning()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic replay" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var current = true;
        host.PauseRequest = (path, method) =>
        {
            if (method == HttpMethod.Post) current = false;
            return Task.CompletedTask;
        };
        host.MutationStatus = 401;
        host.SessionStatus = 401;
        await host.Invoke<Trip>("ReplayQueued", (Func<bool>)(() => current));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_stale_parent_403_rechecks_current_access_before_forgetting()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && ++parents == 1)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.ItineraryStatus = 404;
        host.ParentStatus = 403;
        var refresh = host.Invoke<Trip>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(403, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
    }

    [TestMethod]
    public async Task Trip_access_denial_retries_a_superseded_session_before_clearing()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var denyHeld = false;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
                denyHeld = true;
            }
        };
        host.StatusFor = (path, method) =>
        {
            if (path != "/api/v1/auth/session" || !denyHeld) return null;
            denyHeld = false;
            return 401;
        };
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        var denied = host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, (await host.Api.SessionAsync(false)).Status);
        release.SetResult();
        Assert.IsTrue(await denied.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    public async Task Trip_reservation_401_revalidates_before_clearing_private_state()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        await host.Invoke<Trip>("ReservationAccessDenied", "trip", 401);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        host.SessionStatus = 401;
        await host.Invoke<Trip>("ReservationAccessDenied", "trip", 401);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
    }

    [TestMethod]
    public async Task Reservation_stale_parent_401_revalidates_the_current_session()
    {
        await using var host = new Host();
        var denied = new List<int>();
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"), ("AccessDenied", (Func<string, int, Task>)((trip, status) =>
        { denied.Add(status); return Task.CompletedTask; })));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.ReservationStatus = 404;
        host.StatusFor = (path, method) => path == "/api/v1/trips/trip" && method == HttpMethod.Get ? 401 : null;
        var refresh = host.Invoke<ReservationEditor>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<ReservationEditor>("refreshGeneration", host.Field<ReservationEditor, int>("refreshGeneration") + 1);
        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(new[] { 401 }, denied);
    }

    [TestMethod]
    public async Task Trip_older_reconnect_does_not_restore_user_after_a_newer_reconnect()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && ++sessions == 1)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var older = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.SessionStatus = 401;
        await host.Invoke<Trip>("Reconnect");
        var queueBeforeRelease = host.Runtime.Calls.Count(call => call.Identifier == "Travel.queue");
        host.SessionStatus = 200;
        release.SetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.AreEqual(queueBeforeRelease, host.Runtime.Calls.Count(call => call.Identifier == "Travel.queue"));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_reconnect_replays_conflicts_without_mutation_and_keeps_the_notice_after_reload()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("conflict", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), true)];
        await host.Render<Trip>(("Id", "trip"));
        await host.Invoke<Trip>("Reconnect");
        Assert.AreEqual("A queued change conflicts; refresh and discard it before retrying.", host.Field<Trip, string>("notice"));
        Assert.IsFalse(host.Field<Trip, bool>("readinessUnavailable"));
        Assert.AreEqual(0, host.Mutations.Count);
        Assert.AreEqual(3, host.Requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(1, host.Runtime.Calls.Count(call => call.Identifier == "Travel.queue"));
    }

    [TestMethod]
    public async Task Trip_replay_and_discard_remove_only_conflicting_queued_changes()
    {
        await using var host = new Host();
        host.Runtime.Queue = [
            new("conflict", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Conflicting" }), true),
            new("valid", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic valid" }), false)];
        host.Runtime.OfflineEnabled = true;
        await host.Render<Trip>(("Id", "trip"));
        await host.Invoke<Trip>("DiscardConflicts");
        var discarded = host.Runtime.Calls.Single(call => call.Identifier == "Travel.dequeue");
        Assert.AreEqual("conflict", discarded.Arguments[2]);
        CollectionAssert.AreEqual(new[] { "valid" }, host.Runtime.Queue.Select(item => item.Key).ToArray());
        await host.Invoke<Trip>("Replay");
        Assert.AreEqual("Synthetic valid", host.Mutations.Single().Body.GetProperty("body").GetString());
        Assert.AreEqual("valid", host.Mutations.Single().Body.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual(0, host.Runtime.Queue.Length);
        Assert.AreEqual("Queued changes replayed.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_itinerary_refresh_failure_keeps_selection_and_success_resets_editor()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var entry = Entry() with { DateOnly = false, StartsAtUtc = "2027-04-02T09:30:00Z", TimeZone = "UTC" };
        await host.Invoke<Trip>("SelectItinerary", entry);
        Assert.AreEqual("Synthetic entry", host.Field<Trip, string>("itineraryTitle"));
        Assert.AreEqual("UTC", host.Field<Trip, string>("itineraryZone"));
        Assert.AreEqual(4, host.Field<Trip, ItineraryEntry>("selectedItinerary").Revision);
        await host.Invoke<Trip>("SetItineraryTiming", new ChangeEventArgs { Value = "date" });
        Assert.IsTrue(host.Field<Trip, bool>("itineraryDateOnly"));
        host.Set<Trip>("busy", true);
        await host.Invoke<Trip>("SetItineraryTiming", new ChangeEventArgs { Value = "timed" });
        await host.Invoke<Trip>("CancelItinerary");
        Assert.IsTrue(host.Field<Trip, bool>("itineraryDateOnly"));
        Assert.AreSame(entry, host.Field<Trip, ItineraryEntry>("selectedItinerary"));
        host.Set<Trip>("busy", false);
        host.ItineraryStatus = 503;
        await host.Invoke<Trip>("RefreshItinerary");
        Assert.AreEqual("Itinerary could not be refreshed. Your draft was kept; reconnect and try again.", host.Field<Trip, string>("itineraryError"));
        Assert.AreSame(entry, host.Field<Trip, ItineraryEntry>("selectedItinerary"));
        host.ItineraryStatus = 200;
        await host.Invoke<Trip>("RefreshItinerary");
        Assert.IsNull(host.Field<Trip, ItineraryEntry>("selectedItinerary"));
        Assert.IsNull(host.Field<Trip, string>("itineraryTitle"));
        Assert.AreEqual("Itinerary refreshed. Select an entry to edit its latest revision.", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    public async Task Trip_itinerary_viewer_and_blank_title_never_mutate()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer"));
        host.Set<Trip>("itineraryTitle", "Synthetic draft");
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(0, host.Mutations.Count);
        host.Set<Trip>("trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "editor"));
        host.Set<Trip>("itineraryTitle", " ");
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(0, host.Mutations.Count);
    }

    [TestMethod]
    [DataRow("linked", "External sign-in linked. Your trip access is unchanged.")]
    [DataRow("signed-in", "External sign-in completed.")]
    [DataRow("unlinked", "This external account is not linked to Travel. Use your invitation or sign in to link it.")]
    [DataRow("conflict", "This external account is already linked to another Travel account, or this provider is already linked to a different external account.")]
    [DataRow("unknown", "External sign-in could not be completed. Try again or use your invitation.")]
    public async Task Login_oidc_outcomes_render_safe_guidance_and_preserve_invitation_fragment(string outcome, string expected)
    {
        await using var host = new Host();
        host.Navigation.Go("https://travel.test/login?oidc=" + outcome + "#other=discard&token=synthetic+invite");
        await host.Render<Login>();
        Assert.AreEqual(expected, host.Field<Login, string>("message"));
        Assert.AreEqual("synthetic invite", host.Field<Login, string>("token"));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.rememberInvitation" && Equals(call.Arguments[0], "synthetic invite")));
        Assert.Contains(expected, WebUtility.HtmlDecode(await host.Html<Login>()));
    }

    [TestMethod]
    [DataRow("linked", 200, "/login?oidc=linked")]
    [DataRow("conflict", 409, "/login?oidc=conflict")]
    [DataRow("failed", 503, "/login?oidc=failed")]
    public async Task Login_oidc_continuation_routes_completion_outcome_without_echoing_flow(string outcome, int status, string expected)
    {
        await using var host = new Host();
        host.OidcOutcome = outcome;
        host.OidcCompletionStatus = status;
        host.Navigation.Go("https://travel.test/login?oidc=continue&provider=google&flow=synthetic%20flow");
        await host.Render<Login>();
        Assert.AreEqual(expected, host.Navigation.Last);
        var request = host.Mutations.Single(item => item.Path.EndsWith("/complete/google"));
        Assert.AreEqual("synthetic flow", Uri.UnescapeDataString(host.RequestQueries.Single(query => query.Contains("flow=")).Split("flow=")[1].Replace("+", " ")));
        Assert.IsNull(host.Field<Login, string>("message"));
    }

    [TestMethod]
    public async Task Login_missing_oidc_flow_fails_without_sending_and_external_signin_remembers_invitation()
    {
        await using var host = new Host();
        host.Navigation.Go("https://travel.test/login?oidc=continue&provider=google");
        await host.Render<Login>();
        Assert.AreEqual("/login?oidc=failed", host.Navigation.Last);
        Assert.IsFalse(host.Mutations.Any(item => item.Path.Contains("/complete/")));
        host.Set<Login>("token", "synthetic-invite");
        await host.Invoke<Login>("ExternalSignInAsync", "google");
        Assert.AreEqual("https://travel.test/api/v1/auth/oidc/signin/google", host.Navigation.Last);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.rememberInvitation" && Equals(call.Arguments[0], "synthetic-invite")));
    }

    [TestMethod]
    [DataRow(403, "Bootstrap was denied. Check the administrator-provided key and use the approved site address. If an owner is already configured, use recovery or an invitation.")]
    [DataRow(409, "An owner is already configured. Use Recover owner access with the saved recovery token, or ask the owner for an invitation.")]
    public async Task Login_bootstrap_denial_never_replaces_session_or_echoes_key_in_error(int status, string expected)
    {
        await using var host = new Host();
        host.SessionStatus = 401;
        await host.Render<Login>();
        host.Set<Login>("bootstrapKey", "synthetic-key");
        host.MutationStatus = status;
        await host.Invoke<Login>("BootstrapAsync");
        Assert.IsNull(host.Field<Login, SessionInfo>("session"));
        Assert.AreEqual("synthetic-key", host.Field<Login, string>("bootstrapKey"));
        Assert.AreEqual(expected, host.Field<Login, string>("message"));
        Assert.DoesNotContain("synthetic-key", host.Field<Login, string>("message"));
        Assert.IsNull(host.Navigation.Last);
    }

    [TestMethod]
    [DataRow("RecoverAsync")]
    [DataRow("InviteAsync")]
    [DataRow("LinkOidcAsync")]
    [DataRow("UnlinkOidcAsync")]
    [DataRow("LogoutAsync")]
    public async Task Login_failed_identity_mutations_preserve_session_and_show_safe_error(string operation)
    {
        await using var host = new Host();
        await host.Render<Login>();
        host.Set<Login>("recoveryToken", "synthetic-recovery");
        host.MutationStatus = 503;
        if (operation is "LinkOidcAsync" or "UnlinkOidcAsync") await host.Invoke<Login>(operation, "google");
        else await host.Invoke<Login>(operation);
        Assert.AreEqual("Synthetic mutation failure", host.Field<Login, string>("message"));
        Assert.AreEqual("synthetic-user", host.Field<Login, SessionInfo>("session").UserId);
        if (operation == "RecoverAsync") Assert.AreEqual("", host.Field<Login, string>("recoveryToken"));
        Assert.DoesNotContain("synthetic-recovery", await host.Html<Login>());
    }

    [TestMethod]
    public async Task Feedback_stale_open_and_closed_submit_discard_late_results()
    {
        await using var host = new Host();
        await host.Render<FeedbackLink>();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async operation =>
        {
            if (operation == "TravelFeedback.open") { started.TrySetResult(); await opening.Task; }
        };
        var pending = host.Invoke<FeedbackLink>("Open");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<FeedbackLink>("Close");
        opening.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.Field<FeedbackLink, bool>("available"));
        Assert.IsFalse(host.Field<FeedbackLink, bool>("checking"));
        host.Runtime.Pause = null;
        host.Set<FeedbackLink>("title", "Synthetic title");
        host.Set<FeedbackLink>("details", "Synthetic details");
        host.Set<FeedbackLink>("approved", true);
        await host.Invoke<FeedbackLink>("Open");
        var submitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async operation =>
        {
            if (operation == "TravelFeedback.submit") { started.TrySetResult(); await submitting.Task; }
        };
        pending = host.Invoke<FeedbackLink>("Send");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<FeedbackLink>("Close");
        submitting.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<FeedbackLink, string>("issueUrl"));
        Assert.IsFalse(host.Field<FeedbackLink, bool>("failed"));
    }

    [TestMethod]
    public async Task Feedback_js_failures_keep_fallback_and_report_safe_submission_error()
    {
        await using var host = new Host();
        await host.Render<FeedbackLink>();
        host.Runtime.ThrowOpen = true;
        await host.Invoke<FeedbackLink>("Open");
        Assert.IsFalse(host.Field<FeedbackLink, bool>("available"));
        Assert.Contains("In-app feedback is unavailable", await host.Html<FeedbackLink>());
        host.Runtime.ThrowOpen = false;
        host.Runtime.ThrowClose = true;
        await host.Invoke<FeedbackLink>("Close");
        await host.Invoke<FeedbackLink>("Open");
        host.Set<FeedbackLink>("title", "Synthetic title");
        host.Set<FeedbackLink>("details", "Synthetic details");
        host.Set<FeedbackLink>("approved", true);
        host.Runtime.SubmitError = "Synthetic feedback failure";
        await host.Invoke<FeedbackLink>("Send");
        Assert.AreEqual("Synthetic feedback failure", host.Field<FeedbackLink, string>("status"));
        Assert.IsTrue(host.Field<FeedbackLink, bool>("failed"));
        Assert.Contains("Use GitHub directly if submission keeps failing", await host.Html<FeedbackLink>());
    }

    [TestMethod]
    public async Task Readiness_checklist_renders_protected_document_links_and_watches_earliest_expiry()
    {
        await using var host = new Host();
        var expiry = DateTimeOffset.UtcNow.AddSeconds(20).ToString("O");
        host.Readiness = new("trip", "Synthetic entry requirement", "optional", "unverified", "source", "entry-reference", "https://example.test/entry", "suggested", null,
            SourceExpiresAt: expiry, OfficialLink: new("https://example.test/entry", "unverified", false, "official-domain"));
        host.Documents = [
            new("public", "protected", "Synthetic protected document", "application/pdf", "confirmed", "source", "document-reference", "confirmed", "https://example.test/document", SourceExpiresAt: expiry, ContentAvailable: true, OfficialLink: new("https://example.test/document", "unverified", false, "official-domain")),
            new("metadata", "metadata", "Synthetic metadata", null, "optional", null, null, null, null, ContentAvailable: false)];
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "editor");
        await host.Render<ReadinessChecklist>(("Trip", trip));
        host.Reference<ReadinessChecklist>("reference");
        await host.Invoke<ReadinessChecklist>("Revalidate");
        var html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Official entry guidance", html);
        Assert.Contains("Official document source", html);
        Assert.Contains("/api/v1/trips/trip/documents/protected", html);
        Assert.DoesNotContain("/api/v1/trips/trip/documents/metadata", html);
        Assert.Contains("Document content is unavailable; only metadata is recorded.", html);
        var watch = host.Runtime.Calls.Last(call => call.Identifier == "Travel.watchReadiness");
        var delay = (double)watch.Arguments[1]!;
        Assert.IsTrue(delay > 0 && delay <= 20_000);
    }

    [TestMethod]
    [DataRow(503)]
    [DataRow(404)]
    public async Task Readiness_checklist_read_failure_keeps_available_document_metadata(int status)
    {
        await using var host = new Host();
        host.ReadinessStatus = status;
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "editor");
        await host.Render<ReadinessChecklist>(("Trip", trip));
        var html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Synthetic document", html);
        Assert.Contains(status == 503 ? "Synthetic mutation failure" : "Readiness and protected documents are unavailable. Retry to check again.", html);
        Assert.DoesNotContain("Readiness and protected documents are unavailable for this trip.", html);
        Assert.Contains("Retry travel readiness", html);
        Assert.DoesNotContain("Synthetic entry requirement", html);
        if (status == 404)
        {
            host.ReadinessStatus = 200;
            await host.Invoke<ReadinessChecklist>("RetryReadiness");
            html = await host.Html<ReadinessChecklist>();
            Assert.Contains("Synthetic entry requirement", html);
            Assert.DoesNotContain("Retry travel readiness", html);
        }
    }

    [TestMethod]
    public async Task Document_retry_reloads_documents_without_repeating_a_denied_or_loading_retry()
    {
        await using var host = new Host();
        host.DocumentsStatus = 503;
        host.ReadinessStatus = 404;
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer");
        await host.Render<ReadinessChecklist>(("Trip", trip));
        var html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Synthetic mutation failure", html);
        Assert.Contains("Readiness and protected documents are unavailable. Retry to check again.", html);
        var documentRequests = host.Requests.Count(path => path.EndsWith("/documents", StringComparison.Ordinal));
        host.Set<ReadinessChecklist>("documentsLoading", true);
        await host.Invoke<ReadinessChecklist>("RetryDocuments");
        host.Set<ReadinessChecklist>("documentsLoading", false);
        host.Set<ReadinessChecklist>("accessDenied", true);
        await host.Invoke<ReadinessChecklist>("RetryDocuments");
        host.Set<ReadinessChecklist>("accessDenied", false);
        Assert.AreEqual(documentRequests, host.Requests.Count(path => path.EndsWith("/documents", StringComparison.Ordinal)));
        host.DocumentsStatus = 200;
        await host.Invoke<ReadinessChecklist>("RetryDocuments");
        html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Synthetic document", html);
        Assert.DoesNotContain("Retry travel documents", html);
        Assert.IsGreaterThan(documentRequests, host.Requests.Count(path => path.EndsWith("/documents", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Readiness_retry_ignores_a_loading_or_denied_checklist()
    {
        await using var host = new Host();
        host.ReadinessStatus = 503;
        await host.Render<ReadinessChecklist>(("Trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer")));
        var readinessRequests = host.Requests.Count(path => path.EndsWith("/readiness", StringComparison.Ordinal));
        host.Set<ReadinessChecklist>("readinessLoading", true);
        await host.Invoke<ReadinessChecklist>("RetryReadiness");
        host.Set<ReadinessChecklist>("readinessLoading", false);
        host.Set<ReadinessChecklist>("accessDenied", true);
        await host.Invoke<ReadinessChecklist>("RetryReadiness");
        Assert.AreEqual(readinessRequests, host.Requests.Count(path => path.EndsWith("/readiness", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Unreadable_readiness_success_offers_retry_without_confirming_entry()
    {
        await using var host = new Host();
        host.UnreadableReadiness = true;
        await host.Render<ReadinessChecklist>(("Trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer")));
        var html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Readiness and protected documents could not be loaded. Refresh to retry.", html);
        Assert.Contains("Retry travel readiness", html);
        Assert.DoesNotContain("Confirmed", html);
    }

    [TestMethod]
    public async Task Readiness_revalidation_waits_for_the_current_refresh()
    {
        await using var host = new Host();
        await host.Render<ReadinessChecklist>(("Trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer")));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        host.Set<ReadinessChecklist>("refreshTrip", "trip");
        host.Set<ReadinessChecklist>("refreshTask", pending);
        await host.Invoke<ReadinessChecklist>("Refresh", false);
        host.Set<ReadinessChecklist>("refreshTask", pending);
        Assert.AreSame(pending, await host.Begin<ReadinessChecklist>("Refresh", true));
    }

    [TestMethod]
    public async Task Repeated_readiness_denial_does_not_notify_the_parent_again()
    {
        await using var host = new Host();
        host.ReadinessStatus = 401;
        var denied = new List<int>();
        await host.Render<ReadinessChecklist>(("Trip", new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer")),
            ("AccessDenied", EventCallback.Factory.Create<int>(host, status => { denied.Add(status); return Task.CompletedTask; })));
        await host.Invoke<ReadinessChecklist>("DenyAccess", 403);
        CollectionAssert.AreEqual(new[] { 401 }, denied);
    }

    [TestMethod]
    public async Task Documents_endpoint_404_keeps_readiness_and_does_not_deny_trip_access()
    {
        await using var host = new Host();
        host.DocumentsStatus = 404;
        host.Readiness = new("trip", "Synthetic entry requirement", "unverified", "unverified", null, null, null, "unverified", null);
        var denied = 0;
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "viewer");
        await host.Render<ReadinessChecklist>(("Trip", trip), ("AccessDenied", EventCallback.Factory.Create<int>(host, status => { denied = status; return Task.CompletedTask; })));
        var html = await host.Html<ReadinessChecklist>();
        Assert.Contains("Synthetic entry requirement", html);
        Assert.Contains("Readiness and protected documents are unavailable. Retry to check again.", html);
        Assert.Contains("Retry travel documents", html);
        Assert.DoesNotContain("Readiness and protected documents are unavailable for this trip.", html);
        Assert.AreEqual(0, denied);
    }

    [TestMethod]
    public async Task Dietary_transfer_expiry_reloads_only_if_current_and_unavailable_retry_delegates()
    {
        await using var host = new Host();
        var retries = 0;
        await host.Render<DietaryTransferReadiness>(("TripId", "trip"), ("RetryTrip", (Func<Task>)(() => { retries++; return Task.CompletedTask; })));
        var initial = host.Requests.Count(path => path.EndsWith("/readiness"));
        await host.Invoke<DietaryTransferReadiness>("Expire", TimeSpan.Zero, new CancellationToken(true));
        Assert.AreEqual(initial, host.Requests.Count(path => path.EndsWith("/readiness")));
        await host.Invoke<DietaryTransferReadiness>("Expire", TimeSpan.Zero, CancellationToken.None);
        Assert.AreEqual(initial + 1, host.Requests.Count(path => path.EndsWith("/readiness")));
        await host.Render<DietaryTransferReadiness>(("TripId", "trip"), ("Unavailable", true), ("RetryTrip", (Func<Task>)(() => { retries++; return Task.CompletedTask; })));
        await host.Invoke<DietaryTransferReadiness>("Retry");
        Assert.AreEqual(1, retries);
        Assert.Contains("Dietary and transfer options are unavailable offline", await host.Html<DietaryTransferReadiness>());
    }

    [TestMethod]
    public async Task Trips_create_save_and_archive_keep_revisions_and_reselect_the_displayed_trip()
    {
        await using var host = new Host();
        await host.Render<Trips>();
        Assert.Contains("No upcoming trips.", await host.Html<Trips>());
        host.Set<Trips>("title", "Synthetic new trip");
        host.Set<Trips>("slug", "new-trip");
        host.Set<Trips>("start", new DateOnly(2027, 4, 2));
        host.Set<Trips>("end", new DateOnly(2027, 4, 5));
        await host.Invoke<Trips>("Create");
        var create = host.Mutations.Single(item => item.Path == "/api/v1/trips");
        Assert.AreEqual(HttpMethod.Post, create.Method);
        Assert.AreEqual("Synthetic new trip", create.Body.GetProperty("title").GetString());
        Assert.AreEqual("2027-04-02", create.Body.GetProperty("startDate").GetString());
        Assert.AreEqual("2027-04-05", create.Body.GetProperty("endDate").GetString());
        Assert.AreEqual("synthetic-csrf", create.Csrf);
        Assert.AreEqual("", host.Field<Trips, string>("title"));
        Assert.AreEqual("", host.Field<Trips, string>("slug"));
        Assert.IsNull(host.Field<Trips, DateOnly?>("start"));

        await host.Invoke<Trips>("Select", "trip");
        Assert.AreEqual("Synthetic trip", host.Field<Trips, string>("editTitle"));
        Assert.AreEqual("Synthetic member", host.Field<Trips, ManagedMember[]>("members").Single().DisplayName);
        host.Set<Trips>("editTitle", "Synthetic settings");
        host.Set<Trips>("budget", 12.50m);
        host.Set<Trips>("currency", " ");
        host.Set<Trips>("zone", " ");
        host.Set<Trips>("preferences", "Synthetic preference");
        await host.Invoke<Trips>("Save");
        var save = host.Mutations.Single(item => item.Path.EndsWith("/settings"));
        Assert.AreEqual(HttpMethod.Patch, save.Method);
        Assert.AreEqual("Synthetic settings", save.Body.GetProperty("title").GetString());
        Assert.AreEqual(8, save.Body.GetProperty("revision").GetInt64());
        Assert.AreEqual(12.50m, save.Body.GetProperty("budget").GetDecimal());
        Assert.AreEqual(JsonValueKind.Null, save.Body.GetProperty("currency").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, save.Body.GetProperty("timeZone").ValueKind);
        Assert.AreEqual("Synthetic preference", save.Body.GetProperty("preferences")[0].GetString());
        host.Set<Trips>("preferences", "{invalid");
        await host.Invoke<Trips>("Save");
        Assert.AreEqual(1, host.Mutations.Count(item => item.Path.EndsWith("/settings")));
        Assert.IsNotNull(host.Field<Trips, string>("preferenceError"));

        await host.Invoke<Trips>("ToggleArchive");
        var archive = host.Mutations.Single(item => item.Path.EndsWith("/archive"));
        Assert.AreEqual(8, archive.Body.GetProperty("revision").GetInt64());
        host.ManagedTrip = Managed() with { State = "archived", ArchivedAt = "2027-04-05", Revision = 9 };
        await host.Invoke<Trips>("Select", "trip");
        await host.Invoke<Trips>("ToggleArchive");
        Assert.AreEqual(9, host.Mutations.Single(item => item.Path.EndsWith("/restore")).Body.GetProperty("revision").GetInt64());
        host.StatusFor = (path, method) => path.EndsWith("/restore") ? 409 : null;
        await host.Invoke<Trips>("ToggleArchive");
        Assert.AreEqual("This trip changed. Review its current state before trying again.", host.Field<Trips, string>("message"));
        Assert.IsFalse(host.Field<Trips, bool>("busy"));
    }

    [TestMethod]
    public async Task Trips_member_mutations_preserve_invitation_on_reload_and_refresh_members_after_role_changes()
    {
        await using var host = new Host();
        await host.Render<Trips>();
        await host.Invoke<Trips>("Add");
        await host.Invoke<Trips>("Change", Member(), "editor");
        await host.Invoke<Trips>("Remove", Member());
        Assert.AreEqual(0, host.Mutations.Count);
        await host.Invoke<Trips>("Select", "trip");
        host.Set<Trips>("memberId", "synthetic-new");
        host.Set<Trips>("memberRole", "editor");
        await host.Invoke<Trips>("Add");
        var add = host.Mutations.Single(item => item.Path.EndsWith("/members"));
        Assert.AreEqual("synthetic-new", add.Body.GetProperty("userId").GetString());
        Assert.AreEqual("editor", add.Body.GetProperty("role").GetString());
        Assert.AreEqual("synthetic-invite", host.Field<Trips, string>("memberInvite"));
        Assert.AreEqual("", host.Field<Trips, string>("memberId"));
        Assert.Contains("Invitation link", await host.Html<Trips>());
        await host.Invoke<Trips>("Change", Member(), "editor");
        var change = host.Mutations.Single(item => item.Method == HttpMethod.Put);
        Assert.AreEqual("/api/v1/trips/trip/members/member", change.Path);
        Assert.AreEqual("editor", change.Body.GetProperty("role").GetString());
        await host.Invoke<Trips>("Remove", Member());
        var remove = host.Mutations.Single(item => item.Method == HttpMethod.Delete);
        Assert.AreEqual("/api/v1/trips/trip/members/member", remove.Path);
        Assert.IsTrue(host.Requests.Count(path => path.EndsWith("/members")) >= 4);
        host.Set<Trips>("memberId", " ");
        await host.Invoke<Trips>("Add");
        Assert.AreEqual(1, host.Mutations.Count(item => item.Path.EndsWith("/members")));
    }

    [TestMethod]
    public async Task Trips_denied_mutations_clear_selected_data_only_for_current_trip()
    {
        foreach (var operation in new[] { "Save", "ToggleArchive", "Snapshot", "Add", "Change", "Remove" })
        {
            await using var host = new Host();
            await host.Render<Trips>();
            await host.Invoke<Trips>("Select", "trip");
            host.Set<Trips>("templateName", "Synthetic template");
            host.Set<Trips>("memberId", "synthetic-new");
            host.StatusFor = (path, method) => method != HttpMethod.Get && path != "/api/v1/auth/session" ? 401 : null;
            switch (operation)
            {
                case "Change": await host.Invoke<Trips>(operation, Member(), "editor"); break;
                case "Remove": await host.Invoke<Trips>(operation, Member()); break;
                default: await host.Invoke<Trips>(operation); break;
            }
            Assert.AreEqual(401, host.Field<Trips, int>("status"), operation);
            Assert.IsNull(host.Field<Trips, ManagedTrip>("selected"), operation);
            Assert.IsNull(host.Field<Trips, ManagedMember[]>("members"), operation);
            Assert.IsNull(host.Field<Trips, DashboardResult>("dashboard"), operation);
            Assert.IsFalse(host.Field<Trips, bool>("busy"), operation);
        }
    }

    [TestMethod]
    public async Task Trips_stale_selection_and_dashboard_never_replace_a_newer_selection()
    {
        await using var host = new Host();
        await host.Render<Trips>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/old" && method == HttpMethod.Get) { started.TrySetResult(); await release.Task; }
        };
        var old = host.Invoke<Trips>("Select", "old");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<Trips>("Select", "trip");
        release.SetResult();
        await old.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("trip", host.Field<Trips, ManagedTrip>("selected").Id);
        Assert.AreEqual("Synthetic member", host.Field<Trips, ManagedMember[]>("members").Single().DisplayName);

        host.StatusFor = (path, method) => path == "/api/v1/trips/missing" ? 404 : null;
        await host.Invoke<Trips>("Select", "missing");
        Assert.IsNull(host.Field<Trips, ManagedTrip>("selected"));
        Assert.AreEqual("This trip is unavailable or is no longer shared with you.", host.Field<Trips, string>("message"));
        Assert.IsNotNull(host.Field<Trips, DashboardResult>("dashboard"));
        host.StatusFor = (path, method) => path == "/api/v1/trips/missing" ? 503 : null;
        await host.Invoke<Trips>("Select", "missing");
        Assert.AreEqual("Synthetic mutation failure", host.Field<Trips, string>("message"));
    }

    [TestMethod]
    public async Task Trips_snapshot_rejects_blank_and_preserves_failed_name()
    {
        await using var host = new Host();
        await host.Render<Trips>();
        await host.Invoke<Trips>("Snapshot");
        await host.Invoke<Trips>("ToggleArchive");
        await host.Invoke<Trips>("Save");
        Assert.AreEqual(0, host.Mutations.Count);
        await host.Invoke<Trips>("Select", "trip");
        host.Set<Trips>("templateName", " ");
        await host.Invoke<Trips>("Snapshot");
        Assert.AreEqual(0, host.Mutations.Count);
        host.Set<Trips>("templateName", "Synthetic snapshot");
        host.StatusFor = (path, method) => path.EndsWith("/template") ? 503 : null;
        await host.Invoke<Trips>("Snapshot");
        Assert.AreEqual("Synthetic snapshot", host.Field<Trips, string>("templateName"));
        Assert.AreEqual("Synthetic mutation failure", host.Field<Trips, string>("message"));
        host.StatusFor = null;
        await host.Invoke<Trips>("Snapshot");
        var snapshot = host.Mutations.Last();
        Assert.AreEqual("/api/v1/trips/trip/template", snapshot.Path);
        Assert.AreEqual("Synthetic snapshot", snapshot.Body.GetProperty("name").GetString());
        Assert.AreEqual("", host.Field<Trips, string>("templateName"));
        Assert.AreEqual("Template saved.", host.Field<Trips, string>("message"));
    }

    [TestMethod]
    [DataRow("Save")]
    [DataRow("ToggleArchive")]
    [DataRow("Snapshot")]
    [DataRow("Add")]
    [DataRow("Change")]
    [DataRow("Remove")]
    public async Task Trips_pending_mutations_ignore_late_results_after_selection_changes(string operation)
    {
        await using var host = new Host();
        await host.Render<Trips>();
        await host.Invoke<Trips>("Select", "trip");
        host.Set<Trips>("templateName", "Synthetic snapshot");
        host.Set<Trips>("memberId", "synthetic-new");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (method != HttpMethod.Get && path != "/api/v1/auth/session") { started.TrySetResult(); await release.Task; }
        };
        var pending = operation switch
        {
            "Change" => host.Invoke<Trips>(operation, Member(), "editor"),
            "Remove" => host.Invoke<Trips>(operation, Member()),
            _ => host.Invoke<Trips>(operation)
        };
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<Trips>("Select", "old");
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("old", host.Field<Trips, ManagedTrip>("selected").Id, operation);
        Assert.IsNull(host.Field<Trips, string>("memberInvite"), operation);
        Assert.IsNull(host.Field<Trips, ManagedMember[]>("members"), operation);
        Assert.IsFalse(host.Field<Trips, bool>("busy"), operation);
    }

    [TestMethod]
    public async Task Trips_stale_dashboard_and_unavailable_generation_do_not_replace_current_selection()
    {
        await using var host = new Host();
        await host.Render<Trips>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/dashboard") { started.TrySetResult(); await release.Task; }
        };
        host.StatusFor = (path, method) => path == "/api/v1/trips/dashboard" ? 503 : null;
        var pending = host.Invoke<Trips>("Load", false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<Trips>("Select", "old");
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("old", host.Field<Trips, ManagedTrip>("selected").Id);
        Assert.AreEqual(200, host.Field<Trips, int>("status"));
        Assert.IsNotNull(host.Field<Trips, DashboardResult>("dashboard"));
        Assert.IsTrue(await host.Result<Trips, bool>("ClearUnavailable", 401, -1L));
        Assert.AreEqual("old", host.Field<Trips, ManagedTrip>("selected").Id);
        Assert.IsFalse(host.Field<Trips, bool>("loading"));
    }

    [TestMethod]
    public async Task Templates_page_loads_and_manages_only_private_reusable_entries()
    {
        await using var host = new Host();
        await host.Render<Templates>();
        Assert.Contains("Synthetic template", await host.Html<Templates>());
        await host.Invoke<Templates>("Select", "template");
        Assert.AreEqual("Synthetic template", host.Field<Templates, string>("rename"));
        Assert.Contains("Day 2: Synthetic itinerary", await host.Html<Templates>());
        host.Set<Templates>("rename", " ");
        await host.Invoke<Templates>("Rename");
        Assert.AreEqual(0, host.Mutations.Count);
        host.Set<Templates>("rename", "Synthetic renamed");
        await host.Invoke<Templates>("Rename");
        var rename = host.Mutations.Single(item => item.Method == HttpMethod.Patch);
        Assert.AreEqual("/api/v1/templates/template", rename.Path);
        Assert.AreEqual("Synthetic renamed", rename.Body.GetProperty("name").GetString());
        host.Set<Templates>("name", "Synthetic empty");
        host.Set<Templates>("entry", " ");
        await host.Invoke<Templates>("Create");
        var empty = host.Mutations.Single(item => item.Path == "/api/v1/templates");
        Assert.AreEqual(0, empty.Body.GetProperty("entries").GetArrayLength());
        host.Set<Templates>("name", "Synthetic new");
        host.Set<Templates>("entry", "Synthetic entry");
        host.Set<Templates>("day", 3);
        await host.Invoke<Templates>("Create");
        var create = host.Mutations.Last(item => item.Path == "/api/v1/templates");
        var entry = create.Body.GetProperty("entries")[0];
        Assert.AreEqual("Synthetic entry", entry.GetProperty("title").GetString());
        Assert.AreEqual(3, entry.GetProperty("dayOffset").GetInt32());
        Assert.AreEqual(0, entry.GetProperty("sortOrder").GetInt32());
        host.Set<Templates>("title", "Synthetic independent");
        host.Set<Templates>("slug", "independent");
        host.Set<Templates>("start", new DateOnly(2027, 4, 2));
        host.Set<Templates>("end", new DateOnly(2027, 4, 5));
        await host.Invoke<Templates>("Clone");
        var clone = host.Mutations.Single(item => item.Path.EndsWith("/trips"));
        Assert.AreEqual("independent", clone.Body.GetProperty("slug").GetString());
        Assert.AreEqual("2027-04-02", clone.Body.GetProperty("startDate").GetString());
        Assert.AreEqual("Independent trip created.", host.Field<Templates, string>("message"));
        await host.Invoke<Templates>("Delete", "template");
        Assert.AreEqual(HttpMethod.Delete, host.Mutations.Last().Method);
        Assert.IsNull(host.Field<Templates, TemplateDetail>("selected"));
    }

    [TestMethod]
    public async Task Template_api_preserves_failed_session_and_safe_error_payloads()
    {
        foreach (var (status, error) in new[] { (401, "session denied"), (403, "session denied"), (503, "session denied") })
        {
            await using var host = new Host();
            host.SessionStatus = status;
            var api = new TemplateApi(new HttpClient(new Handler((_, _) => Task.FromResult(Host.Json(status, """{"error":{"message":"session denied"}}"""))))
            { BaseAddress = new Uri("https://travel.test/") });
            var result = await api.CreateTemplateAsync(new { name = "Synthetic" });
            Assert.AreEqual(status, result.Status);
            Assert.AreEqual(error, result.Error);
            Assert.IsNull(result.Value);
        }
        foreach (var (body, error) in new[] { ("""{"message":"top level"}""", "top level"), ("""{"error":{"message":"nested"}}""", "nested"), ("not JSON", "The request could not be completed.") })
        {
            var api = new TemplateApi(new HttpClient(new Handler((_, _) => Task.FromResult(Host.Json(400, body)))) { BaseAddress = new Uri("https://travel.test/") });
            var result = await api.TemplatesAsync();
            Assert.AreEqual(400, result.Status);
            Assert.AreEqual(error, result.Error);
        }
        var broken = new TemplateApi(new HttpClient(new Handler((_, _) => throw new HttpRequestException("Synthetic unavailable"))) { BaseAddress = new Uri("https://travel.test/") });
        var unavailable = await broken.TemplatesAsync();
        Assert.AreEqual(0, unavailable.Status);
        Assert.AreEqual("Travel is unavailable. Please try again.", unavailable.Error);
        var malformed = new TemplateApi(new HttpClient(new Handler((_, _) => Task.FromResult(Host.Json(200, "{")))) { BaseAddress = new Uri("https://travel.test/") });
        Assert.AreEqual(0, (await malformed.TemplatesAsync()).Status);
    }

    [TestMethod]
    public async Task Trip_itinerary_applies_new_entries_and_preserves_them_when_refresh_is_unavailable()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("itineraryDetails", null);
        host.Set<Trip>("itineraryTitle", "Synthetic new entry");
        host.ItineraryMutation = Entry() with { Id = "new", Title = "Synthetic new entry" };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") && method == HttpMethod.Get ? 503 : null;
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("new", host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Single().Id);
        Assert.AreEqual("Itinerary change saved, but the itinerary could not be refreshed. Try again.", host.Field<Trip, string>("itineraryError"));
        Assert.AreEqual("Itinerary entry added.", host.Field<Trip, string>("notice"));
        host.Set<Trip>("selectedItinerary", Entry() with { Id = "new" });
        host.Set<Trip>("itineraryTitle", "Synthetic edited entry");
        host.ItineraryMutation = Entry() with { Id = "new", Title = "Synthetic edited entry" };
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("Synthetic edited entry", host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Single().Title);
        host.Set<Trip>("selectedItinerary", Entry() with { Id = "not-displayed" });
        host.Set<Trip>("itineraryTitle", "Synthetic invisible edit");
        host.ItineraryMutation = Entry() with { Id = "different" };
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("new", host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Single().Id);
    }

    [TestMethod]
    public async Task Trip_itinerary_empty_success_does_not_invent_a_saved_entry_and_reports_failed_refresh()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("itineraryTitle", "Synthetic empty response");
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") && method == HttpMethod.Post ? 204 :
            path.EndsWith("/itinerary") && method == HttpMethod.Get ? 503 : null;
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(0, host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Length);
        Assert.AreEqual("Itinerary entry added.", host.Field<Trip, string>("notice"));
        Assert.AreEqual("Itinerary change saved, but the itinerary could not be refreshed. Try again.", host.Field<Trip, string>("itineraryError"));
        host.Set<Trip>("itineraryTitle", "Synthetic invalid");
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") && method == HttpMethod.Post ? 400 : null;
        await host.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("Synthetic mutation failure", host.Field<Trip, string>("itineraryError"));
        Assert.IsNull(host.Field<Trip, string>("pendingItineraryKey"));
        Assert.IsNull(host.Field<Trip, string>("pendingItineraryFingerprint"));
    }

    [TestMethod]
    public async Task Trip_refresh_retains_cached_itinerary_when_details_are_offline_and_keeps_collaboration_available()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.CachedItinerary = new("trip", [new("Synthetic cached entry", "activity", "unverified", "2027-04-02", 1)]);
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("itineraryDetails", null);
        host.ItineraryStatus = 0;
        var result = await host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        Assert.AreEqual(0, result.Status);
        Assert.AreEqual("Synthetic cached entry", host.Field<Trip, OfflineItinerary>("itinerary").Entries.Single().Title);
        Assert.IsNotNull(host.Field<Trip, CollaborationMessages>("messages"));
        Assert.IsNotNull(host.Field<Trip, CollaborationHistory>("history"));
        Assert.IsNotNull(host.Field<Trip, CollaborationConflicts>("conflicts"));
        host.StatusFor = (path, method) => path.EndsWith("/memories") ? 403 : path.EndsWith("/lessons") ? 503 : null;
        await host.Invoke<Trip>("Refresh");
        Assert.AreEqual("Memories and lessons are unavailable for this trip.", host.Field<Trip, string>("archiveError"));
        host.StatusFor = (path, method) => path.EndsWith("/memories") ? 503 : null;
        await host.Invoke<Trip>("Refresh");
        Assert.AreEqual("Memories and lessons could not be loaded. Please try again.", host.Field<Trip, string>("archiveError"));
    }

    [TestMethod]
    public async Task Trip_access_revalidates_stale_authorization_and_preserves_current_trip_on_retryable_parent()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        host.ParentStatus = 503;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, refresh, -1));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        host.ParentStatus = 404;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, refresh, -1));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.AreEqual(404, host.Field<Trip, int>("status"));
    }

    [TestMethod]
    public async Task Trip_access_revalidates_current_401_and_cleaned_denial_never_clears_again()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        host.Set<Trip>("loading", true);
        host.SessionStatus = 200;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Travel could not load this trip. Please try again.", host.Field<Trip, string>("message"));
        Assert.IsFalse(host.Field<Trip, bool>("loading"));
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, 0));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, string>("user"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_disposed_reconnect_and_empty_id_do_not_replay_or_reload()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("disposed", true);
        host.SessionStatus = 503;
        await host.Invoke<Trip>("OnSessionRevoked");
        await host.Invoke<Trip>("OnSessionUserChanged", "renewed");
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        host.Set<Trip>("disposed", false);
        host.Parameter<Trip>("Id", "");
        var requests = host.Requests.Count(path => path is "/api/v1/auth/session" or "/api/v1/trips/trip");
        await host.Invoke<Trip>("Reconnect");
        Assert.AreEqual(requests, host.Requests.Count(path => path is "/api/v1/auth/session" or "/api/v1/trips/trip"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(401, true)]
    public async Task Trip_access_revalidates_when_refresh_changes_during_the_session_probe(int session, bool revoked)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var refresh = host.Field<Trip, int>("refreshVersion");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = true;
        host.PauseRequest = async (path, method) =>
        {
            if (hold && path == "/api/v1/auth/session") { hold = false; started.TrySetResult(); await release.Task; }
        };
        host.SessionStatus = session;
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", refresh + 1);
        release.SetResult();
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(revoked, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(revoked ? 401 : 200, host.Field<Trip, int>("status"));
        Assert.AreEqual(revoked ? null : "Synthetic trip", host.Field<Trip, TripSummary>("trip")?.Title);
    }

    [TestMethod]
    public async Task Trip_access_revalidates_stale_denial_against_current_trip_and_renewed_account()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("user", null);
        host.SessionUser = "renewed";
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "old", 401, -1, false, null, null));
        Assert.AreEqual("renewed", host.Field<Trip, string>("user"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        host.SessionStatus = 401;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "old", 401, -1, false, null, null));
        Assert.AreEqual(401, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.AreEqual(1, host.Runtime.Calls.Count(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_refresh_rejects_stale_itinerary_without_replacing_the_current_page()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary") && method == HttpMethod.Get) { started.TrySetResult(); await release.Task; }
        };
        var pending = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Parameter<Trip>("Id", "other");
        release.SetResult();
        Assert.AreEqual(200, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(host.Requests.Any(path => path.EndsWith("/messages") && host.Requests.Count(item => item == path) > 1));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(401, 200, false)]
    [DataRow(404, 200, false)]
    [DataRow(404, 404, true)]
    public async Task Trip_refresh_revalidates_denied_cached_fallback_without_repeating_a_confirmed_session(int denied, int parent, bool forget)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ParentStatus = parent;
        var itinerary = 0;
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") && method == HttpMethod.Get ? ++itinerary == 1 ? 0 : denied : null;
        var result = await host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        Assert.AreEqual(denied, result.Status);
        Assert.AreEqual(2, itinerary);
        Assert.AreEqual(forget, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual(forget ? 404 : 200, host.Field<Trip, int>("status"));
        Assert.AreEqual(forget ? null : "Synthetic trip", host.Field<Trip, TripSummary>("trip")?.Title);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_base_renders_access_states_offline_itinerary_and_empty_data_without_private_details()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.CachedItinerary = new("trip", [new("Synthetic offline", null, "unverified", null, 1)]);
        host.StatusFor = (path, method) => path == "/api/v1/trips/trip" ? 0 : path.EndsWith("/itinerary") ? 0 : null;
        await host.Render<Trip>(("Id", "trip"));
        var html = await host.Html<Trip>();
        Assert.Contains("Only your opted-in itinerary is shown", html);
        Assert.Contains("Synthetic offline", html);
        Assert.DoesNotContain("Synthetic entry", html);
        host.StatusFor = (path, method) => path == "/api/v1/trips/trip" ? 403 : null;
        await host.Invoke<Trip>("ReloadTrip");
        Assert.Contains("You do not have permission to view this trip.", await host.Html<Trip>());
        host.StatusFor = null;
        await host.Invoke<Trip>("ReloadTrip");
        host.Set<Trip>("itineraryDetails", Array.Empty<ItineraryEntry>());
        host.Set<Trip>("history", new CollaborationHistory([]));
        host.Set<Trip>("conflicts", new CollaborationConflicts([]));
        host.Set<Trip>("messages", new CollaborationMessages([], []));
        await host.Invoke<Trip>("CancelEdit");
        Assert.Contains("No itinerary entries are available.", await host.Html<Trip>());
        Assert.Contains("No shared messages yet.", await host.Html<Trip>());
    }

    private static ManagedTrip Managed() => new("trip", "trip", "Synthetic trip", 8, "owner", null, null, null, "active", null, null, null, null);
    private static ManagedMember Member() => new("member", "Synthetic member", "viewer");
    private static ItineraryEntry Entry() => new("entry", "entry", "Synthetic entry", "activity", "unverified", null, null, null, null, true, "2027-04-02", "2027-04-02", null, null, null, 1, 4);
    private static ManualReservation Reservation() => new("reservation", "reservation", "Synthetic reservation", "hotel", "unverified", "source", "manual:reservation", "unverified", null, false, null, null, null, null, 3, false, false);
    private static TransferBuffer Transfer() => new("transfer", "transfer", "Synthetic transfer", "source", "source-reference", "https://example.test/transfer", null, "Origin", "Destination", null, null, "UTC", 20, 60, "insufficient", "unverified", "unverified", "unverified", false, null, false);

    [TestMethod]
    public async Task Pages_render_signed_in_empty_and_failure_states()
    {
        await using var host = new Host();
        await host.Render<Help>();
        Assert.Contains("Create MCP token", await host.Html<Help>());
        await host.Invoke<Help>("Grant");
        Assert.Contains("synthetic-mcp-token", await host.Html<Help>());
        await host.Invoke<Help>("Revoke");
        Assert.Contains("MCP token revoked.", await host.Html<Help>());

        await using var signedOut = new Host { SessionStatus = 401 };
        await signedOut.Render<Help>();
        Assert.Contains("Sign in with an invitation", await signedOut.Html<Help>());

        await host.Render<Templates>();
        Assert.Contains("Synthetic template", await host.Html<Templates>());
        host.Set<Templates>("name", "Synthetic template");
        host.Set<Templates>("entry", "Synthetic day");
        await host.Invoke<Templates>("Create");
        host.Set<Templates>("selected", new TemplateDetail("template", "Synthetic template", null, null, [new("entry", "Synthetic day", 1, 0)]));
        host.Set<Templates>("title", "Synthetic trip");
        host.Set<Templates>("slug", "synthetic-trip");
        host.Set<Templates>("rename", "Renamed template");
        await host.Invoke<Templates>("Select", "template");
        await host.Invoke<Templates>("Rename");
        await host.Invoke<Templates>("Clone");
        await host.Invoke<Templates>("Delete", "template");
        Assert.IsNotNull(await host.Html<Templates>());

        await host.Render<Trips>();
        Assert.Contains("Synthetic trip", await host.Html<Trips>());
        await host.Invoke<Trips>("Select", "trip");
        host.Set<Trips>("title", "Synthetic trip");
        host.Set<Trips>("slug", "synthetic-trip");
        await host.Invoke<Trips>("Create");
        host.Set<Trips>("templateName", "Synthetic template");
        await host.Invoke<Trips>("Snapshot");
        host.Set<Trips>("memberId", "33333333-3333-4333-8333-333333333333");
        await host.Invoke<Trips>("Add");
        var member = new ManagedMember("33333333-3333-4333-8333-333333333333", "Synthetic traveler", "viewer");
        await host.Invoke<Trips>("Change", member, "editor");
        await host.Invoke<Trips>("Remove", member);
        await host.Invoke<Trips>("ToggleArchive");
        Assert.IsNotNull(await host.Html<Trips>());
    }

    [TestMethod]
    public async Task Trip_renders_import_review_and_access_states()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("status", 401);
        host.Set<Trip>("loading", false);
        await host.Rerender<Trip>();
        Assert.Contains("sign in", await host.Html<Trip>());
        host.Set<Trip>("status", 404);
        await host.Rerender<Trip>();
        Assert.Contains("unavailable", await host.Html<Trip>());
        host.Set<Trip>("status", 403);
        await host.Rerender<Trip>();
        Assert.Contains("permission", await host.Html<Trip>());
        host.Set<Trip>("status", 0);
        host.Set<Trip>("offline", new OfflineState(true, 1, false));
        await host.Rerender<Trip>();
        Assert.Contains("offline", await host.Html<Trip>());
        host.Set<Trip>("offline", null);
        host.Set<Trip>("message", "Synthetic trip message");
        await host.Rerender<Trip>();
        Assert.Contains("Synthetic trip message", await host.Html<Trip>());

        var conflict = new ImportConflict("conflict", "reservation", "target", "source", "other", "Synthetic conflict")
        {
            Candidates = [new("candidate-a", "Synthetic candidate"), new("candidate-b", "Other candidate", CandidateId: "candidate-b")]
        };
        var draft = new ImportDraft("draft", "trip", 2, "draft", Duplicates: 1)
        {
            Sources = [new("source", "key", "synthetic-ref", "calendar", "suggested", "2027-04-02T00:00:00Z", JsonSerializer.SerializeToElement("high"), JsonSerializer.SerializeToElement(new[] { "gate" }))],
            Changes = [new("flight", "key", "Synthetic flight", "suggested", "source", "synthetic-ref", "add") { DuplicateKeys = ["key"], Unknowns = JsonSerializer.SerializeToElement(new[] { "gate" }), LocalDate = "2027-04-02" }],
            Conflicts = [conflict],
            Counts = new(1, 1, 1, 0, 1, 1),
            DuplicateKeys = ["key"],
            Warnings = JsonSerializer.SerializeToElement(new[] { "synthetic-warning" }),
            Candidates = [new("candidate", "calendar", "Synthetic flight", "suggested", "source", "synthetic-ref", "add") { CandidateId = "candidate", Location = null }]
        };
        host.Set<Trip>("status", 200);
        host.Set<Trip>("message", null);
        host.Set<Trip>("trip", new TripSummary("trip", "synthetic-trip", "Synthetic trip", 1, "owner"));
        host.Set<Trip>("importCapability", true);
        host.Set<Trip>("importDraft", draft);
        host.Set<Trip>("importCalendar", "Synthetic calendar");
        host.Set<Trip>("importSource", "TripIt calendar");
        host.Set<Trip>("importError", "Synthetic import error");
        host.Set<Trip>("importNotice", "Synthetic import notice");
        host.Set<Trip>("importInputSource", "icalendar");
        await host.Rerender<Trip>();
        var html = await host.Html<Trip>();
        Assert.Contains("Import trip data", html);
        Assert.Contains("Synthetic conflict", html);
        await host.Invoke<Trip>("ChooseConflict", "conflict", "accept-import");
        await host.Invoke<Trip>("ChooseCandidate", "conflict", "candidate-b");
        await host.Invoke<Trip>("ChooseConflict", "conflict", "keep-existing");
        await host.Invoke<Trip>("ChooseConflict", "conflict", "skip");
        Assert.Contains("Import trip data", await host.Html<Trip>());
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private readonly Activator activator = new();
        private readonly Dictionary<Type, Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent> roots = [];
        public Runtime Runtime { get; } = new();
        public Navigation Navigation { get; } = new();
        public List<string> Requests { get; } = [];
        public List<string> RequestQueries { get; } = [];
        public List<(string Path, HttpMethod Method, JsonElement Body, string? Csrf)> Mutations { get; } = [];
        public int MutationStatus { get; set; } = 200;
        public int ParentStatus { get; set; } = 200;
        public int SessionStatus { get; set; } = 200;
        public int ReservationStatus { get; set; } = 200;
        public int DocumentsStatus { get; set; } = 200;
        public int ItineraryStatus { get; set; } = 200;
        public int? FirstItineraryStatus { get; set; }
        private int itineraryReads;
        public int ReadinessStatus { get; set; } = 200;
        public bool UnreadableReadiness { get; set; }
        public int OidcCompletionStatus { get; set; } = 200;
        public string OidcOutcome { get; set; } = "linked";
        public string SessionUser { get; set; } = "synthetic-user";
        public string? BootstrapKey { get; private set; }
        public string? DietaryStatus { get; set; } = "unverified";
        public ManagedTrip ManagedTrip { get; set; } = Managed();
        public bool ManagedSelection { get; private set; }
        public ItineraryEntry? ItineraryMutation { get; set; } = Entry();
        public TripReadiness? Readiness { get; set; }
        public TravelDocument[]? Documents { get; set; }
        public TransferBuffer? Transfer { get; set; }
        public ManualReservation Reservation { get; set; } = WebBehaviorTests.Reservation();
        public OidcProvider[]? ProviderList { get; set; } = [new("google", "Google")];
        public Func<string, HttpMethod, int?>? StatusFor { get; set; }
        public Func<string, HttpMethod, Task>? PauseRequest { get; set; }
        public TravelApi Api => services.GetRequiredService<TravelApi>();

        public Host()
        {
            var client = new HttpClient(new Handler(Respond)) { BaseAddress = new Uri("https://travel.test/") };
            var api = new TravelApi(client, Runtime);
            services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(Runtime).AddSingleton(api)
                .AddSingleton(client).AddSingleton<NavigationManager>(Navigation).AddSingleton<IComponentActivator>(activator).BuildServiceProvider();
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public async Task Render<T>(params (string Name, object? Value)[] parameters) where T : IComponent
        {
            if (typeof(T) == typeof(Trips)) ManagedSelection = true;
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

        public Task<Task> Begin<T>(string name, params object?[] args) where T : IComponent => renderer.Dispatcher.InvokeAsync<Task>(() =>
        {
            var component = activator.Instances[typeof(T)];
            var method = typeof(T).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Single(item => item.Name == name && item.GetParameters().Length == args.Length);
            return (Task)method.Invoke(component, args)!;
        });

        public Task Rerender<T>() where T : IComponent => renderer.Dispatcher.InvokeAsync(() =>
        {
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instances[typeof(T)], null);
        });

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
        public void Parameter<T>(string name, object? value) => typeof(T).GetProperty(name)!.SetValue(activator.Instances[typeof(T)], value);
        public TValue Field<T, TValue>(string name) => (TValue)typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public TValue Property<T, TValue>(string name) => (TValue)typeof(T).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public void Reference<T>(string name) where T : class, IComponent => Set<T>(name, DotNetObjectReference.Create((T)activator.Instances[typeof(T)]));

        private async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            RequestQueries.Add(request.RequestUri.Query);
            if (request.Headers.TryGetValues("X-Travel-Bootstrap-Key", out var secret)) BootstrapKey = secret.Single();
            var method = request.Method;
            var isMutation = method != HttpMethod.Get && path != "/api/v1/auth/session";
            if (isMutation)
            {
                var content = request.Content is null ? JsonSerializer.SerializeToElement(new { }) : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
                Mutations.Add((path, method, content, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
            }
            if (PauseRequest is not null) await PauseRequest(path, method);
            int status = StatusFor?.Invoke(path, method) ?? (path == "/api/v1/auth/session" ? SessionStatus :
                path == "/api/v1/trips/trip" && isMutation == false && Requests.Count(item => item == path) > 1 ? ParentStatus :
                path.EndsWith("/reservation-editor") ? ReservationStatus :
                path.EndsWith("/documents") ? DocumentsStatus :
                path.EndsWith("/itinerary") && method == HttpMethod.Get ? NextItineraryStatus() :
                path.EndsWith("/readiness") ? ReadinessStatus :
                path.Contains("/oidc/complete/") ? OidcCompletionStatus :
                isMutation ? MutationStatus : 200);
            if (status == 0) throw new HttpRequestException("Synthetic offline");
            if (status == 204) return Json(status, "");
            if (UnreadableReadiness && path.EndsWith("/readiness", StringComparison.Ordinal))
                return Json(200, "null");
            if (status != 200) return Json(status, """{"error":{"code":"synthetic","message":"Synthetic mutation failure"}}""");
            object? value = path switch
            {
                "/api/v1/auth/session" => new { userId = SessionUser, csrfToken = "synthetic-csrf", isOwner = true },
                "/api/v1/trips/dashboard" => new DashboardResult([Managed()], [], [], [], [Managed()], []),
                "/api/v1/trips/trip/members" when method == HttpMethod.Get => new MembersResult([Member()]),
                "/api/v1/trips/trip/members" => new { token = "synthetic-invite" },
                "/api/v1/trips/trip/members/member" => new { },
                "/api/v1/trips/trip/settings" or "/api/v1/trips/trip/archive" or "/api/v1/trips/trip/restore" => ManagedTrip,
                "/api/v1/trips/trip/template" => new TemplateDetail("template", "Synthetic template", null, null, null),
                "/api/v1/templates" when method == HttpMethod.Get => new TemplatesResult([new("template", "Synthetic template", null, null, null)]),
                "/api/v1/templates/template" when method == HttpMethod.Get => new TemplateDetail("template", "Synthetic template", null, null, [new("entry", "Synthetic itinerary", 2, 0)]),
                "/api/v1/templates/template" or "/api/v1/templates" => new TemplateDetail("template", "Synthetic template", null, null, null),
                "/api/v1/templates/template/trips" => ManagedTrip,
                "/api/v1/trips" when method != HttpMethod.Get => ManagedTrip,
                "/api/v1/trips" => new { trips = new[] { new { id = "trip", title = "Synthetic trip", role = "owner" } } },
                "/api/v1/trips/old" => Managed() with { Id = "old", Role = "viewer" },
                "/api/v1/mcp/authorizations" or "/api/v1/mcp/authorizations/grant" => new { id = "grant", token = "synthetic-mcp-token", tripId = "trip", scope = "read", expiresAt = "2027-04-02T00:00:00Z", revoked = true },
                "/api/v1/trips/trip" when method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && ManagedSelection => ManagedTrip,
                "/api/v1/trips/trip" => new { id = "trip", slug = "synthetic-trip", title = "Synthetic trip", role = "editor", revision = 1, state = "active" },
                "/api/v1/trips/trip/collaboration" => new { id = "trip", title = "Synthetic title", role = "editor", revision = 9 },
                "/api/v1/trips/trip/itinerary" when method == HttpMethod.Get => new { itinerary = new[] { Entry() } },
                "/api/v1/trips/trip/itinerary" or "/api/v1/trips/trip/itinerary/entry" or "/api/v1/trips/trip/itinerary/new" or "/api/v1/trips/trip/itinerary/not-displayed" => ItineraryMutation,
                "/api/v1/trips/trip/messages" => new { messages = Array.Empty<object>(), suggestions = Array.Empty<object>() },
                "/api/v1/trips/trip/messages/message" or "/api/v1/trips/trip/messages/missing" => new { id = "message", tripId = "trip", authorId = "synthetic-user", kind = "message", body = "Synthetic message", revision = 8 },
                "/api/v1/trips/trip/history" => new { history = Array.Empty<object>() },
                "/api/v1/trips/trip/conflicts" => new { conflicts = Array.Empty<object>() },
                "/api/v1/trips/trip/memories" => new { memories = Array.Empty<object>() },
                "/api/v1/trips/trip/lessons" => new { lessons = Array.Empty<object>() },
                "/api/v1/trips/trip/reservation-editor" => new { reservations = new[] { Reservation }, conflicts = Array.Empty<object>() },
                "/api/v1/trips/trip/reservations" or "/api/v1/trips/trip/reservations/reservation" => Reservation,
                "/api/v1/trips/trip/readiness" => (object?)Readiness ?? new { tripId = "trip", entryRequirement = "Synthetic entry requirement", entryStatus = "unverified", dietaryStatus = DietaryStatus, dietaryRequirement = "Synthetic dietary requirement", suitableOptions = new[] { "Synthetic dietary option" }, transferStatus = "unverified", transferBuffers = Transfer is null ? Array.Empty<TransferBuffer>() : new[] { Transfer } },
                "/api/v1/trips/trip/documents" => new { documents = Documents ?? [new("document", "document", "Synthetic document", null, "unverified", null, null, null, null)] },
                "/api/v1/auth/bootstrap" or "/api/v1/auth/recovery" => new { userId = "synthetic-user", sessionId = "synthetic-session", csrfToken = "synthetic-csrf", recoveryToken = "synthetic-recovery" },
                "/api/v1/auth/invites" => new { token = "synthetic-invite", tripId = "trip", role = "editor" },
                "/api/v1/auth/logout" => new { },
                "/api/v1/auth/oidc" => new { enabled = true, provider = "google", providers = ProviderList },
                "/api/v1/auth/oidc/link/google" => new { url = "https://external.test/link" },
                "/api/v1/auth/oidc/complete/google" => new { outcome = OidcOutcome },
                "/api/v1/auth/external-identities" => new { identities = new[] { new { id = "identity", provider = "google", linkedAt = "2026-12-01" } } },
                "/api/v1/auth/external-identities/google" => new { id = "identity", userId = "synthetic-user", provider = "google", linked = false },
                _ => new { }
            };
            return Json(status, JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        private int NextItineraryStatus()
        {
            var status = FirstItineraryStatus is int first && itineraryReads == 0 ? first : ItineraryStatus;
            itineraryReads++;
            return status;
        }
        public static HttpResponseMessage Json(int status, string content) => new((HttpStatusCode)status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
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
        public OfflineItinerary? CachedItinerary { get; set; }
        public bool ThrowOpen { get; set; }
        public bool ThrowClose { get; set; }
        public string? SubmitError { get; set; }
        public Func<string, Task>? Pause { get; set; }
        public QueuedMutation[] Queue { get; set; } = [];
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (Pause is not null) await Pause(identifier);
            if (identifier == "TravelFeedback.open" && ThrowOpen) throw new JSException("Synthetic open failure");
            if (identifier == "TravelFeedback.close" && ThrowClose) throw new JSException("Synthetic close failure");
            if (identifier == "TravelFeedback.submit" && SubmitError is not null) throw new JSException(SubmitError);
            if (identifier == "TravelFeedback.open") return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(Feedback), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            if (identifier == "TravelFeedback.submit") return (T)(object)FeedbackUrl;
            if (identifier == "Travel.queue" && typeof(T) == typeof(QueuedMutation[])) return (T)(object)Queue;
            if (identifier == "Travel.itinerary" && typeof(T) == typeof(OfflineItinerary)) return (T)(object)CachedItinerary!;
            if (identifier == "Travel.dequeue") Queue = Queue.Where(item => item.Key != (string)args![2]!).ToArray();
            if (identifier == "Travel.offlineState" && typeof(T) == typeof(OfflineState)) return (T)(object)new OfflineState(OfflineEnabled, Queue.Length, Queue.Any(item => item.Conflict));
            return default(T)!;
        }
    }

    private sealed class Navigation : NavigationManager
    {
        public string? Last { get; private set; }
        public Navigation() { Initialize("https://travel.test/", "https://travel.test/login"); }
        public void Go(string uri) => Uri = uri;
        protected override void NavigateToCore(string uri, bool forceLoad) { Last = uri; if (ToAbsoluteUri(uri).Host == new Uri(BaseUri).Host) Uri = ToAbsoluteUri(uri).AbsoluteUri; }
        protected override void NavigateToCore(string uri, NavigationOptions options) => NavigateToCore(uri, options.ForceLoad);
    }
}
