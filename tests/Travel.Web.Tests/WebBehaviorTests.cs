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
            (403, 200, (string?)null), (401, 200, "Synthetic mutation failure"), (409, 200, "The itinerary revision changed. Refresh and explicitly retry with the current revision."),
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
            if (status is 401 or 403) Assert.AreEqual(status == 401 ? 200 : status, host.Field<Trip, int>("status"));
            if (status == 401) Assert.AreEqual("Synthetic mutation failure", host.Field<Trip, string>("itineraryError"));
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
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/old-trip" ? 404 : null;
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
    public async Task Trip_inconclusive_reconnect_preflight_keeps_queued_readiness_gate()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        host.SessionStatus = 503;
        Assert.IsFalse(await host.Result<Trip, bool>("ReconnectWithSequence", 42L));
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        Assert.IsNotNull(host.Field<Trip, (string Trip, long Sequence)?>("pageReconnect"));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
        host.Api.EndReconnect("trip", 42);
    }

    [TestMethod]
    public async Task Trip_inconclusive_reconnect_offers_an_explicit_retry()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        host.SessionStatus = 503;
        await host.Invoke<Trip>("ReconnectWithSequence", 42L);
        Assert.Contains("Retry reconnect", await host.Html<Trip>());
        await host.Invoke<Trip>("RetryReconnect");
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.retryReconnect"));
        host.Api.EndReconnect("trip", 42);
    }

    [TestMethod]
    public async Task Trip_unavailable_offline_storage_keeps_reconnect_retry_gated()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.OfflineUnavailable = true;
        host.SessionStatus = 503;
        Assert.IsFalse(await host.Result<Trip, bool>("ReconnectWithSequence", 42L));
        Assert.IsTrue(host.Field<Trip, bool>("reconnectRetry"));
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        host.Api.EndReconnect("trip", 42);
    }

    [TestMethod]
    public async Task Trip_reconnect_retry_prompt_preserves_the_loading_and_trip_render_chain()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("reconnectRetry", true);
        await host.Rerender<Trip>();
        Assert.Contains("Retry reconnect", await host.Html<Trip>());
        Assert.Contains("Your trip role", await host.Html<Trip>());
        host.Set<Trip>("loading", true);
        await host.Rerender<Trip>();
        var html = await host.Html<Trip>();
        Assert.Contains("Loading trip", html);
        Assert.DoesNotContain("Your trip role", html);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_readiness_checklist_403_forwards_denial_with_or_without_reconnect(bool reconnecting)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ParentStatus = 403;
        var reconnect = reconnecting ? host.Api.BeginReconnect("trip") : 0;
        var pending = host.Invoke<Trip>("ReadinessChecklistDenied", "trip", 403);
        if (reconnecting) host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_stale_401_revalidates_the_current_same_user_after_navigation()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, -1, host.Api.AuthorizationGeneration));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_stale_independent_parent_401_revalidates_the_current_session()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.ParentStatus = 401;
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
    }

    [TestMethod]
    public async Task Trip_stale_title_404_forgets_only_the_captured_trip()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("title", "Synthetic title");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/collaboration") && method == HttpMethod.Patch && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.MutationStatus = 404;
        var edit = host.Invoke<Trip>("EditTrip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await edit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
    }

    [TestMethod]
    public async Task Trip_title_edit_handles_missing_offline_state_and_stale_401()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("offline", null);
        host.Set<Trip>("title", "Synthetic title");
        await host.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Trip title saved.", host.Field<Trip, string>("notice"));

        await using var stale = new Host();
        await stale.Render<Trip>(("Id", "trip"));
        stale.Set<Trip>("title", "Synthetic title");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stale.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/collaboration") && method == HttpMethod.Patch && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        stale.MutationStatus = 401;
        var edit = stale.Invoke<Trip>("EditTrip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stale.Set<Trip>("navigationVersion", stale.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await edit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(stale.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_confirmed_parent_404_hides_before_storage_cleanup_completes()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.ParentStatus = 404;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.forgetTrip" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Trip_reopened_same_trip_preserves_restored_parent_after_a_stale_404()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 1 ? 404 : 200 : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_manual_refresh_gets_distinct_version_while_reconnect_reload_is_loading()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Set<Trip>("loading", true);
        host.Set<Trip>("trip", null);
        host.Set<Trip>("latestManualRefresh", 1L);
        var version = host.Field<Trip, int>("refreshVersion");
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshAfterReconnectOwned", "trip", host.Field<Trip, int>("navigationVersion"), version, host.Api.AuthorizationGeneration, false, 1L);
        replay.SetResult();
        Assert.IsTrue((await refresh.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.IsTrue(host.Field<Trip, int>("refreshVersion") > version);
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_rejects_a_new_sequence_after_page_owner_is_cleared()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Set<Trip>("latestManualRefresh", 1L);
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshAfterReconnectOwned", "trip", host.Field<Trip, int>("navigationVersion"), host.Field<Trip, int>("refreshVersion"), host.Api.AuthorizationGeneration, false, 1L);
        await Task.Delay(10);
        host.Set<Trip>("pageReconnect", null);
        var newer = host.Api.BeginReconnect("trip");
        replay.SetResult();
        Assert.AreEqual("stale", (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Code);
        host.Api.EndReconnect("trip", newer);
    }

    [TestMethod]
    public async Task Trip_reconnect_releases_obsolete_navigation_and_signed_out_success_without_replay()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Result<Trip, bool>("ReconnectWithSequence", 42L);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        Assert.IsTrue(await reconnect.WaitAsync(TimeSpan.FromSeconds(5)));

        await using var signedOut = new Host();
        await signedOut.Render<Trip>(("Id", "trip"));
        signedOut.SessionUser = null;
        Assert.IsTrue(await signedOut.Result<Trip, bool>("ReconnectWithSequence", 43L));
        Assert.IsNull(signedOut.Field<Trip, string>("user"));
    }

    [TestMethod]
    public async Task Trip_reconnect_rejects_an_unowned_page_operation_after_session()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("pageReconnect", ("trip", 99L));
        Assert.IsTrue(await host.Result<Trip, bool>("ReconnectCore", "trip"));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Trip_reconnect_tolerates_an_empty_session_response()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.BodyOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/auth/session" ? "null" : null;
        Assert.IsTrue(await host.Result<Trip, bool>("ReconnectWithSequence", 42L));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_reconnect_does_not_reload_when_page_ownership_changes_during_replay_cleanup(bool clearOwner)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.dequeue" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Result<Trip, bool>("ReconnectWithSequence", 42L);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (clearOwner) host.Set<Trip>("pageReconnect", null);
        else host.Set<Trip>("pageReconnect", ("trip", 43L));
        var parents = host.Requests.Count(path => path == "/api/v1/trips/trip");
        release.SetResult();
        Assert.IsTrue(await reconnect.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(parents, host.Requests.Count(path => path == "/api/v1/trips/trip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_core_accepts_an_unowned_page_when_no_reconnect_is_active()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        Assert.IsTrue(await host.Result<Trip, bool>("ReconnectCore", "trip"));
        Assert.IsNull(host.Field<Trip, (string Trip, long Sequence)?>("pageReconnect"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_reconnect_stops_after_replay_when_navigation_or_authorization_changes(bool authorization)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.dequeue" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Result<Trip, bool>("ReconnectWithSequence", 42L);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (authorization)
        {
            var field = typeof(TravelApi).GetField("authorizationGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(host.Api, (int)field.GetValue(host.Api)! + 1);
        }
        else host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        Assert.IsTrue(await reconnect.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(503)]
    public async Task Trip_hidden_reconnect_denial_offers_retry_when_parent_is_unverified(int parent)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("hiddenDeniedTrip", "trip");
        host.Set<Trip>("trip", null);
        host.ParentStatus = parent;
        await host.Invoke<Trip>("CheckReconnectAccess");
        Assert.AreEqual(0, host.Field<Trip, int>("status"));
        Assert.Contains("Retry access check", await host.Html<Trip>());
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_import_parent_removal_keeps_observing_a_later_sibling_401()
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history") && method == HttpMethod.Get && !history.Task.IsCompleted)
            {
                history.TrySetResult();
                await release.Task;
            }
        };
        host.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.clearPrivate") cleaned.TrySetResult();
            return Task.CompletedTask;
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") ? 404 : path.EndsWith("/history") ? 401 : null;
        host.ParentStatus = 404;
        host.SessionStatus = 401;
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await history.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(release.Task.IsCompleted);
        release.SetResult();
        await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Trip_import_parent_removal_observes_a_later_sibling_404(int parent)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history") && method == HttpMethod.Get && !history.Task.IsCompleted)
            {
                history.TrySetResult();
                await release.Task;
            }
        };
        var parents = 0;
        host.StatusOverride = request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/trips/trip") return null;
            var count = ++parents;
            if (count >= 2) parentProbe.TrySetResult();
            return count == 1 ? 404 : parent;
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary") || path.EndsWith("/history") ? 404 : null;
        host.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && parents >= 1) parentProbe.TrySetResult();
            return Task.CompletedTask;
        };
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await history.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await parentProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(parents >= 2);
        if (parent is 403 or 404) Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_opt_out_reports_failed_storage_only_for_the_current_page(bool navigate)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.ForgetSucceeds = false;
        if (navigate) host.Set<Trip>("disposed", true);
        await host.Invoke<Trip>("OptOut");
        if (navigate) Assert.IsNull(host.Field<Trip, string>("notice"));
        else Assert.Contains("could not be removed", host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_opt_out_does_not_report_success_after_navigation_or_authorization_changes(bool authorization)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var optOut = host.Invoke<Trip>("OptOut");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (authorization) await host.Api.ClearPrivateAsync();
        else host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await optOut.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<Trip, string>("notice"));
    }

    [TestMethod]
    [DataRow("gate")]
    [DataRow("session")]
    [DataRow("unavailable")]
    [DataRow("title")]
    public async Task Trip_import_access_revalidation_fences_held_reconnect_and_preserves_failed_session(string change)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var page = host.Field<Trip, int>("pageGeneration");
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        if (change == "gate")
        {
            var reconnect = host.Api.BeginReconnect("trip");
            var pending = host.Invoke<Trip>("RevalidateImportAccess", "trip", generation, page);
            host.Set<Trip>("importGeneration", generation + 1);
            host.Api.EndReconnect("trip", reconnect);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (change == "session")
        {
            host.BeforeRespond = (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                    host.Set<Trip>("importGeneration", generation + 1);
                return Task.CompletedTask;
            };
            await host.Invoke<Trip>("RevalidateImportAccess", "trip", generation, page);
        }
        else
        {
            if (change == "unavailable") host.SessionStatus = 503;
            else host.BodyOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? """{"id":"trip","title":null,"role":"owner","revision":1}""" : null;
            await host.Invoke<Trip>("RevalidateImportAccess", "trip", generation, page);
            if (change == "unavailable") Assert.AreEqual(503, host.Field<Trip, int>("status"));
            else Assert.IsNull(host.Field<Trip, string>("title"));
        }
    }

    [TestMethod]
    public async Task Trip_import_revalidation_waits_for_a_replacement_reconnect_gate()
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var page = host.Field<Trip, int>("pageGeneration");
        var old = host.Api.BeginReconnect("trip");
        var pending = host.Invoke<Trip>("RevalidateImportAccess", "trip", generation, page);
        var sessions = host.Requests.Count(path => path == "/api/v1/auth/session");
        var newer = host.Api.BeginReconnect("trip");
        await Task.Delay(10);
        Assert.AreEqual(sessions, host.Requests.Count(path => path == "/api/v1/auth/session"));
        host.Api.EndReconnect("trip", newer);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") > sessions);
        host.Api.EndReconnect("trip", old);
    }

    [TestMethod]
    public async Task Trip_import_stale_401_does_not_clear_a_newer_same_user_session()
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var page = host.Field<Trip, int>("pageGeneration");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var requests = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/auth/session" ? ++requests == 1 ? 200 : 401 : null;
        var pending = host.Invoke<Trip>("RevalidateImportAccess", "trip", generation, page);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Api.SessionAsync(false);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    [DataRow("current")]
    [DataRow("navigate")]
    [DataRow("owner")]
    [DataRow("manual")]
    public async Task Trip_refresh_waits_for_replay_that_starts_during_queue_lookup(string change)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !queued.Task.IsCompleted)
            {
                queued.TrySetResult();
                await release.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        release.SetResult();
        await Task.Delay(10);
        Assert.IsFalse(refresh.IsCompleted);
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        if (change == "navigate") host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        if (change == "owner") host.Set<Trip>("pageReconnect", ("trip", reconnect + 1));
        if (change == "manual") host.Set<Trip>("latestManualRefresh", host.Field<Trip, long>("latestManualRefresh") + 1);
        replay.SetResult();
        var result = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "current") Assert.IsTrue(result.IsSuccess);
        else Assert.AreEqual("stale", result.Code);
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    [DataRow(403)]
    [DataRow(200)]
    public async Task Trip_reconnect_rechecks_captured_403_before_discarding_a_new_denial(int denied)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++calls == 1 ? 403 : calls == 2 ? 403 : denied : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var pending = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", navigation + 1);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        if (denied is 403 or 404) Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        else if (denied == 401) Assert.IsTrue(host.Requests.Count(path => path == "/api/v1/auth/session") >= 2);
        else Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
        Assert.IsNull(host.Field<Trip, string>("hiddenDeniedTrip"));
    }

    [TestMethod]
    [DataRow(403, false)]
    [DataRow(403, true)]
    [DataRow(401, false)]
    [DataRow(404, false)]
    [DataRow(200, false)]
    [DataRow(503, true)]
    public async Task Trip_stale_reconnect_403_rechecks_current_parent_after_a_page_generation_change(int fresh, bool navigate)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents <= 2 ? 403 : fresh : null;
        host.SessionStatus = fresh == 401 ? 401 : 200;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (navigate) host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        else host.Set<Trip>("pageVersion", host.Field<Trip, int>("pageVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(fresh is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual(fresh == 401, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403, false)]
    [DataRow(403, true)]
    [DataRow(401, false)]
    [DataRow(404, true)]
    public async Task Trip_reconnect_page_denial_rechecks_current_parent_before_captured_cleanup(int fresh, bool navigate)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 1 ? 404 : fresh : null;
        host.SessionStatus = fresh == 401 ? 401 : 200;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("pageVersion", host.Field<Trip, int>("pageVersion") + 1);
        if (navigate) host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(parents >= 2);
        Assert.AreEqual(fresh is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_restored_parent_waits_for_replay_and_fences_lost_hidden_state(bool clearHidden)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("hiddenDeniedTrip", "trip");
        var reconnect = host.Api.BeginReconnect("trip");
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await Task.Delay(10);
        Assert.IsFalse(check.IsCompleted);
        if (clearHidden) host.Set<Trip>("hiddenDeniedTrip", null);
        else host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        replay.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(clearHidden ? null : "trip", host.Field<Trip, string>("hiddenDeniedTrip"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow(401, 401)]
    [DataRow(401, 200)]
    [DataRow(403, 403)]
    [DataRow(403, 200)]
    [DataRow(404, 404)]
    [DataRow(404, 200)]
    public async Task Trip_refresh_rechecks_parent_when_manual_ownership_changes_during_404(int parent, int fresh)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.Set<Trip>("latestManualRefresh", 1L);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 1 ? parent : fresh : null;
        host.ItineraryStatus = 404;
        host.SessionStatus = fresh == 401 ? 401 : 200;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshCoreOwned", "trip", navigation, version, host.Api.AuthorizationGeneration, 1L);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("latestManualRefresh", 2L);
        release.SetResult();
        Assert.AreEqual("stale", (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Code);
        Assert.IsTrue(parents >= 2);
        Assert.AreEqual(fresh == 401, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(fresh is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_stops_when_manual_refresh_starts_during_itinerary_read()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary") && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshCore", "trip", navigation, version, host.Api.AuthorizationGeneration);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("latestManualRefresh", host.Field<Trip, long>("latestManualRefresh") + 1);
        release.SetResult();
        Assert.AreEqual("stale", (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Code);
    }

    [TestMethod]
    public async Task Trip_refresh_stops_when_cached_itinerary_read_loses_navigation()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.ItineraryStatus = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.itinerary" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshCore", "trip", navigation, version, host.Api.AuthorizationGeneration);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("navigationVersion", navigation + 1);
        release.SetResult();
        Assert.AreEqual(0, (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [TestMethod]
    [DataRow("trip", 401, "revoked", true)]
    [DataRow("other", 401, "revoked", false)]
    [DataRow("other", 403, "revoked", false)]
    public async Task Trip_readiness_revocation_code_only_clears_the_current_page(string id, int access, string code, bool cleared)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        await host.Invoke<Trip>("ReadinessAccessDenied", id, access, code);
        Assert.AreEqual(cleared, host.Field<Trip, TripSummary>("trip") is null);
        if (cleared)
        {
            Assert.AreEqual(401, host.Field<Trip, int>("status"));
            Assert.IsNull(host.Field<Trip, string>("user"));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_reload_stops_when_reconnect_ownership_changes_during_queue_lookup(bool replace)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !queued.Task.IsCompleted)
            {
                queued.TrySetResult();
                await release.Task;
            }
        };
        var reload = host.Invoke<Trip>("ReloadTrip");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (replace)
        {
            var newer = host.Api.BeginReconnect("trip");
            host.Set<Trip>("pageReconnect", ("trip", newer));
        }
        else host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_parent_403_hides_immediately_but_keeps_the_held_queue()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = 403;
        var pending = host.Invoke<Trip>("CheckReconnectAccess");
        await Task.Delay(100);
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.dequeue"));
        host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(503)]
    public async Task Trip_provisional_readiness_401_restores_authorized_data_or_exposes_retry(int session)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.SessionStatus = session;
        await host.Invoke<Trip>("ReadinessAccessDenied", "trip", 401);
        if (session == 200)
        {
            Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
            Assert.IsNotNull(host.Field<Trip, ItineraryEntry[]>("itineraryDetails"));
        }
        else
        {
            Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
            Assert.AreEqual(0, host.Field<Trip, int>("status"));
            Assert.Contains("try again", host.Field<Trip, string>("message"));
        }
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_reloads_after_initial_manual_refresh_without_releasing_replay()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("itineraryDetails", null);
        host.Set<Trip>("messages", null);
        host.Set<Trip>("history", null);
        host.Set<Trip>("conflicts", null);
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, release.Task);
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshAfterReconnect", "trip", host.Field<Trip, int>("navigationVersion"), host.Field<Trip, int>("refreshVersion"), host.Api.AuthorizationGeneration, true);
        await Task.Delay(100);
        release.SetResult();
        Assert.IsTrue((await refresh.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.IsNotNull(host.Field<Trip, ItineraryEntry[]>("itineraryDetails"));
        Assert.IsNotNull(host.Field<Trip, CollaborationMessages>("messages"));
        Assert.IsNotNull(host.Field<Trip, CollaborationHistory>("history"));
        Assert.IsNotNull(host.Field<Trip, CollaborationConflicts>("conflicts"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_stale_page_version_rechecks_404_before_purging_restored_trip()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 1 ? 404 : 200 : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("pageVersion", host.Field<Trip, int>("pageVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(parents >= 2);
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_manual_refresh_marks_navigation_and_reconnect_ownership_loss_stale()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var authorization = host.Api.AuthorizationGeneration;
        host.Set<Trip>("latestManualRefresh", 1L);
        host.Set<Trip>("navigationVersion", navigation + 1);
        var stale = await host.Result<Trip, ApiResult<ItineraryResult>>("RefreshAfterReconnectOwned", "trip", navigation, version, authorization, false, 1L).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("stale", stale.Code);
        host.Set<Trip>("navigationVersion", navigation);
        var newer = host.Api.BeginReconnect("trip");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", newer, release.Task);
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var obsolete = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshAfterReconnectOwned", "trip", navigation, version, authorization, false, 1L);
        await Task.Delay(10);
        host.Set<Trip>("pageReconnect", ("trip", newer));
        release.SetResult();
        Assert.AreEqual("stale", (await obsolete.WaitAsync(TimeSpan.FromSeconds(5))).Code);
        host.Api.EndReconnect("trip", newer);
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(401, false)]
    [DataRow(403, false)]
    [DataRow(404, false)]
    [DataRow(401, true)]
    [DataRow(403, true)]
    [DataRow(404, true)]
    public async Task Trip_disposed_reconnect_403_rechecks_captured_parent_before_cleanup(int fresh, bool authorizationChanged)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var parents = 0;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 1 ? 403 : fresh : null;
        host.SessionStatus = fresh == 401 ? 401 : 200;
        host.Set<Trip>("disposed", true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var pending = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (authorizationChanged) await host.Api.ClearPrivateAsync();
        var cleanup = host.Runtime.Calls.Count;
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(parents >= 2);
        Assert.AreEqual(fresh == 401, host.Runtime.Calls.Skip(cleanup).Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(fresh is 403 or 404 && !authorizationChanged, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_manual_refresh_rechecks_queue_and_replay_ownership_when_preflight_changes(bool replace)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !queued.Task.IsCompleted)
            {
                queued.TrySetResult();
                await queueRelease.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (replace)
        {
            var newer = host.Api.BeginReconnect("trip");
            host.Set<Trip>("pageReconnect", ("trip", newer));
        }
        else host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        queueRelease.SetResult();
        Assert.AreEqual("stale", (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Code);
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_reload_waits_for_remaining_replay_and_fences_lost_navigation(bool navigate)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState") queued.TrySetResult();
            return Task.CompletedTask;
        };
        var reload = host.Invoke<Trip>("ReloadTrip");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        typeof(TravelApi).GetMethod("ReleaseReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host.Api, ["trip"]);
        if (navigate) host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        replay.SetResult();
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        if (!navigate) Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow("navigate")]
    [DataRow("replace")]
    [DataRow("generation")]
    [DataRow("current")]
    public async Task Trip_parameter_reload_fences_preflight_queue_and_replay_ownership(string change)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !queued.Task.IsCompleted)
            {
                queued.TrySetResult();
                await queueRelease.Task;
            }
        };
        var reload = host.Invoke<Trip>("OnParametersSetAsync");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "navigate") host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        if (change == "replace")
        {
            var newer = host.Api.BeginReconnect("trip");
            host.Set<Trip>("pageReconnect", ("trip", newer));
        }
        if (change == "generation") host.Set<Trip>("pageGeneration", host.Field<Trip, int>("pageGeneration") + 1);
        queueRelease.SetResult();
        if (change == "generation") host.Api.EndReconnect("trip", reconnect);
        if (change == "current")
        {
            var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
            typeof(TravelApi).GetMethod("ReleaseReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host.Api, ["trip"]);
            replay.SetResult();
        }
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "current") Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        if (change == "navigate" || change == "generation") host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow("gate")]
    [DataRow("replay")]
    [DataRow("manual")]
    public async Task Trip_manual_refresh_fences_reconnect_changes_after_preflight_and_replay(string phase)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState") queued.TrySetResult();
            return Task.CompletedTask;
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (phase == "gate") host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        typeof(TravelApi).GetMethod("ReleaseReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host.Api, ["trip"]);
        if (phase == "replay")
        {
            await Task.Delay(10);
            host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        }
        if (phase == "manual")
        {
            await Task.Delay(10);
            host.Set<Trip>("latestManualRefresh", host.Field<Trip, long>("latestManualRefresh") + 1);
        }
        replay.SetResult();
        Assert.AreEqual("stale", (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Code);
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_reload_fences_reconnect_replacement_after_preflight_or_remaining_replay(bool afterReplay)
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState") queued.TrySetResult();
            return Task.CompletedTask;
        };
        var reload = host.Invoke<Trip>("ReloadTrip");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, replay.Task);
        typeof(TravelApi).GetMethod("ReleaseReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host.Api, ["trip"]);
        if (!afterReplay)
        {
            var newer = host.Api.BeginReconnect("trip");
            host.Set<Trip>("pageReconnect", ("trip", newer));
        }
        else
        {
            await Task.Delay(10);
            host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        }
        replay.SetResult();
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Trip_reconnect_access_checks_current_denials_and_hides_without_clearing_queue(int access)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        host.ParentStatus = access;
        host.SessionStatus = access == 401 ? 401 : 200;
        await host.Invoke<Trip>("CheckReconnectAccess");
        Assert.AreEqual(access, host.Field<Trip, int>("status"));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        if (access == 401) Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        if (access is 403 or 404) Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_access_checks_stale_and_disposed_parent_without_touching_the_current_page()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.ParentStatus = 404;
        var pending = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("disposed", true);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.IsNull(host.Field<Trip, string>("hiddenDeniedTrip"));

        await using var stale = new Host();
        await stale.Render<Trip>(("Id", "trip"));
        var staleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stale.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !staleStarted.Task.IsCompleted)
            {
                staleStarted.TrySetResult();
                await staleRelease.Task;
            }
        };
        stale.ParentStatus = 404;
        var stalePending = stale.Invoke<Trip>("CheckReconnectAccess");
        await staleStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stale.Parameter<Trip>("Id", "other");
        stale.Set<Trip>("navigationVersion", stale.Field<Trip, int>("navigationVersion") + 1);
        staleRelease.SetResult();
        await stalePending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(stale.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.IsNull(stale.Field<Trip, string>("hiddenDeniedTrip"));
    }

    [TestMethod]
    public async Task Trip_access_notification_hides_provisionally_and_restores_on_parent_success()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Invoke<Trip>("OnTripAccessDenied", "other", 404);
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        await host.Invoke<Trip>("OnTripAccessDenied", "trip", 404);
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.AreEqual("trip", host.Field<Trip, string>("hiddenDeniedTrip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.dequeue" or "Travel.clearPrivate"));
        host.ParentStatus = 200;
        await host.Invoke<Trip>("CheckReconnectAccess");
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsNull(host.Field<Trip, string>("hiddenDeniedTrip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.dequeue" or "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 503)]
    [DataRow(404, 200)]
    [DataRow(404, 503)]
    [DataRow(404, 401)]
    [DataRow(404, 403)]
    public async Task Trip_delayed_readiness_and_reservation_denials_recheck_parent_before_hiding(int initial, int restored)
    {
        foreach (var operation in new[] { "ReadinessAccessDenied", "ReservationAccessDenied" })
        {
            await using var host = new Host();
            await host.Render<Trip>(("Id", "trip"));
            var reconnect = host.Api.BeginReconnect("trip");
            host.ParentStatus = restored;
            var pending = host.Invoke<Trip>(operation, "trip", initial);
            await Task.Delay(100);
            Assert.IsFalse(pending.IsCompleted);
            host.Api.EndReconnect("trip", reconnect);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            if (restored == 200 || restored == 503)
            {
                Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
                Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
            }
            else if (restored == 401)
            {
                if (operation == "ReadinessAccessDenied") Assert.AreEqual(401, host.Field<Trip, int>("status"));
                else Assert.IsTrue(host.Requests.Any(path => path == "/api/v1/trips/trip"));
            }
            else
            {
                Assert.AreEqual(403, host.Field<Trip, int>("status"));
                Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
            }
        }
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_releases_obsolete_replay_but_retains_current_replay()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Api.TrackReconnectReplay("trip", reconnect, Task.CompletedTask);
        await host.Invoke<Trip>("Refresh").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        await host.Invoke<Trip>("RefreshAfterReconnect", "trip", host.Field<Trip, int>("navigationVersion"), host.Field<Trip, int>("refreshVersion") - 1, host.Api.AuthorizationGeneration, false).WaitAsync(TimeSpan.FromSeconds(5));
        host.Api.EndReconnect("trip", reconnect);
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        await host.Invoke<Trip>("Refresh").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_preserves_queued_replay_until_dispatch_and_fences_later_refresh()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, release.Task);
        var refresh = host.Invoke<Trip>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(refresh.IsCompleted);
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_older_manual_refresh_cannot_overwrite_a_newer_completed_read()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Api.TrackReconnectReplay("trip", reconnect, Task.CompletedTask);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        HttpRequestMessage? firstRequest = null;
        host.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/itinerary", StringComparison.Ordinal) && request.Method == HttpMethod.Get && Interlocked.Increment(ref reads) == 1)
                firstRequest = request;
            return Task.CompletedTask;
        };
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary", StringComparison.Ordinal) && method == HttpMethod.Get && reads == 1 && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.BodyOverride = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/itinerary", StringComparison.Ordinal)) return null;
            var title = ReferenceEquals(request, firstRequest) ? "Older" : "Newer";
            return JsonSerializer.Serialize(new { itinerary = new[] { Entry() with { Title = title } } }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        };
        var first = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        Assert.IsTrue((await second.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.AreEqual("Newer", host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Single().Title);
        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("Newer", host.Field<Trip, ItineraryEntry[]>("itineraryDetails").Single().Title);
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_refresh_waits_for_reconnect_queue_read_without_invalidating_replay()
    {
        await using var host = new Host();
        host.Runtime.OfflineEnabled = true;
        host.Runtime.Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var queueStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.queue" && !queueStarted.Task.IsCompleted)
            {
                queueStarted.TrySetResult();
                await queueRelease.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await queueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = host.Invoke<Trip>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(refresh.IsCompleted);
        queueRelease.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages")));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 401)]
    [DataRow(404, 200)]
    [DataRow(404, 401)]
    [DataRow(404, 403)]
    [DataRow(404, 503)]
    public async Task Trip_itinerary_delayed_denial_rechecks_access_and_keeps_write_errors(int initial, int parent)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("selectedItinerary", Entry());
        host.Set<Trip>("itineraryTitle", "Synthetic edit");
        host.MutationStatus = initial;
        host.ParentStatus = parent;
        host.SessionStatus = initial == 404 && parent == 401 ? 401 : 200;
        var reconnect = host.Api.BeginReconnect("trip");
        var pending = host.Invoke<Trip>("SaveItinerary");
        await Task.Delay(100);
        host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200 || parent == 503)
        {
            Assert.AreEqual("Synthetic mutation failure", host.Field<Trip, string>("itineraryError"));
            if (parent == 200) Assert.IsNotNull(host.Field<Trip, string>("pendingItineraryKey"));
            else Assert.IsNotNull(host.Field<Trip, string>("pendingItineraryKey"));
        }
        else if (parent == 401 && initial == 403)
        {
            Assert.AreEqual(200, host.Field<Trip, int>("status"));
            Assert.IsNotNull(host.Field<Trip, string>("pendingItineraryKey"));
        }
        else Assert.AreEqual(parent, host.Field<Trip, int>("status"));
    }

    [TestMethod]
    public async Task Trip_current_reconnect_denial_revalidates_same_trip_without_clearing_newer_authorization()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = 404;
        var pending = host.Invoke<Trip>("AccessDenied", "trip", 404, host.Field<Trip, int>("navigationVersion"), false, host.Field<Trip, int>("refreshVersion"), host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_access_denial_rechecks_same_route_and_disposed_session_generations()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.ParentStatus = 404;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version - 1, host.Api.AuthorizationGeneration));
        host.ParentStatus = 200;
        host.Set<Trip>("disposed", true);
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, null, null));
        host.Set<Trip>("disposed", false);
        host.SessionStatus = 401;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, version, host.Api.AuthorizationGeneration));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_reconnect_denial_when_page_is_not_current_does_not_restore_stale_state()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.SessionStatus = 401;
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        await host.Invoke<Trip>("ReadinessAccessDenied", "trip", 401);
        host.Api.EndReconnect("trip", reconnect);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Readiness_expiry_normalizes_loaded_component_without_reissuing_network_reads()
    {
        await using var host = new Host();
        var expiry = DateTimeOffset.UtcNow.AddSeconds(-2).ToString("O");
        host.Readiness = new("trip", "Synthetic entry", "confirmed", "confirmed", "source", null, null, "confirmed", null, SourceExpiresAt: expiry);
        host.Documents = [new("document", "document", "Synthetic document", null, "confirmed", "source", null, "confirmed", null, SourceExpiresAt: expiry)];
        await host.Render<ReadinessChecklist>(("Trip", new TripSummary("trip", null, "Synthetic", 1, "viewer")));
        host.Reference<ReadinessChecklist>("reference");
        var baseline = host.Requests.Count;
        await host.Invoke<ReadinessChecklist>("Expire");
        Assert.AreEqual(baseline, host.Requests.Count);
        Assert.AreEqual("stale", host.Field<ReadinessChecklist, TripReadiness>("readiness").SourceStatus);
        Assert.AreEqual("stale", host.Field<ReadinessChecklist, TravelDocument[]>("documents")[0].SourceStatus);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.watchReadiness"));
    }

    [TestMethod]
    public async Task Trip_reconnect_refresh_tracks_current_replay_and_releases_obsolete_operations()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, release.Task);
        var refresh = host.Invoke<Trip>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(refresh.IsCompleted);
        release.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsNotNull(host.Api.ReconnectOperationAsync("trip"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_refresh_does_not_adopt_a_replay_owned_by_another_page(bool anotherPage)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, release.Task);
        if (anotherPage) host.Set<Trip>("pageReconnect", ("other", reconnect));
        var refreshed = await host.Result<Trip, ApiResult<ItineraryResult>>("Refresh").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(refreshed.IsSuccess);
        Assert.IsFalse(release.Task.IsCompleted);
        Assert.IsNotNull(host.Api.ReconnectOperationAsync("trip"));
        release.SetResult();
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_navigation_releases_previous_reconnect_and_keeps_its_page_state_separate()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Set<Trip>("hiddenDeniedTrip", "trip");
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/other" ? 404 : null;
        host.Parameter<Trip>("Id", "other");
        await host.Invoke<Trip>("LoadParameters", false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Api.ReconnectOperationAsync("trip"));
        Assert.IsNull(host.Field<Trip, (string, long)?>("pageReconnect"));
        Assert.AreEqual("trip", host.Field<Trip, string>("hiddenDeniedTrip"));
        Assert.AreEqual("other", host.Field<Trip, string>("activeTrip"));
    }

    [TestMethod]
    public async Task Trip_access_notification_requires_visible_private_state_and_reconnect_requires_a_user()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("trip", null);
        host.Set<Trip>("itinerary", null);
        await host.Invoke<Trip>("OnTripAccessDenied", "trip", 404);
        Assert.IsNull(host.Field<Trip, string>("hiddenDeniedTrip"));
        host.Set<Trip>("itinerary", new OfflineItinerary("trip", []));
        await host.Invoke<Trip>("OnTripAccessDenied", "trip", 404);
        Assert.AreEqual("trip", host.Field<Trip, string>("hiddenDeniedTrip"));
        host.SessionUser = null;
        await host.Invoke<Trip>("Reconnect").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<Trip, string>("user"));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    [DataRow(403, true)]
    [DataRow(404, true)]
    [DataRow(404, false)]
    public async Task Trip_stale_404_purges_only_captured_trip_after_reconnect_recheck(int parent, bool navigate)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.ParentStatus = parent;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (navigate)
        {
            host.Parameter<Trip>("Id", "other");
            host.Set<Trip>("navigationVersion", navigation + 1);
        }
        host.Api.EndReconnect("trip", reconnect);
        release.SetResult();
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        if (navigate) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
        else Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    public async Task Trip_stale_404_rechecks_current_parent_after_authorization_changes(int parent)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var authorization = host.Api.AuthorizationGeneration;
        await host.Api.ClearPrivateAsync();
        host.ParentStatus = parent;
        host.SessionStatus = parent == 401 ? 200 : 503;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, authorization).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(host.Requests.Any(path => path == "/api/v1/trips/trip"));
        Assert.AreEqual(parent == 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        if (parent == 401) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(401)]
    public async Task Trip_current_401_revalidates_when_a_newer_refresh_starts_during_the_session_probe(int sessionStatus)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var authorization = host.Api.AuthorizationGeneration;
        var moved = false;
        host.SessionStatus = sessionStatus;
        host.BeforeRespond = (request, _) =>
        {
            if (!moved && request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
            {
                moved = true;
                host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
            }
            return Task.CompletedTask;
        };
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, version, authorization).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(sessionStatus == 401, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        if (sessionStatus == 200) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Trip_itinerary_missing_entry_rechecks_denied_parent_before_clearing(int parent)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("selectedItinerary", Entry());
        host.Set<Trip>("itineraryTitle", "Synthetic edit");
        host.MutationStatus = 404;
        host.ParentStatus = parent;
        host.SessionStatus = parent == 401 ? 401 : 200;
        await host.Invoke<Trip>("SaveItinerary").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Any(path => path == "/api/v1/trips/trip"));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == (parent == 401 ? "Travel.clearPrivate" : "Travel.forgetTrip")));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(403)]
    [DataRow(503)]
    public async Task Trip_obsolete_404_rechecks_reconnect_without_clearing_restored_access(int parent)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = parent;
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", navigation + 1);
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        Assert.IsFalse(pending.IsCompleted);
        host.Api.EndReconnect("trip", reconnect);
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(parent == 403, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    public async Task Trip_late_401_access_check_waits_for_reconnect_dispatch_before_revalidating_session()
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !parentStarted.Task.IsCompleted)
            {
                parentStarted.TrySetResult();
                await parentRelease.Task;
            }
        };
        host.ParentStatus = 401;
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await parentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        parentRelease.SetResult();
        await Task.Delay(100);
        Assert.IsFalse(check.IsCompleted);
        host.ParentStatus = 200;
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages", StringComparison.Ordinal)));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsFalse(host.Field<Trip, bool>("loading"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(401, true)]
    public async Task Trip_stale_import_401_revalidates_captured_session_without_touching_the_new_page(int session, bool cleaned)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) ? 401 : null;
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        host.SessionStatus = session;
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(cleaned, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        if (cleaned) Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        else Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    public async Task Trip_import_denial_is_handled_while_successful_sibling_is_still_held(int denied)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) ? denied : null;
        host.ParentStatus = 404;
        host.SessionStatus = denied == 401 ? 401 : 200;
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = identifier =>
        {
            if (identifier == (denied == 401 ? "Travel.clearPrivate" : "Travel.forgetTrip")) cleanup.TrySetResult();
            return Task.CompletedTask;
        };
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreSame(pending, await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.IsFalse(release.Task.IsCompleted);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == (denied == 401 ? "Travel.clearPrivate" : "Travel.forgetTrip")));
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Trip_import_sibling_401_is_handled_while_parent_404_lookup_is_held()
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var historyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history", StringComparison.Ordinal) && method == HttpMethod.Get && !historyStarted.Task.IsCompleted)
            {
                historyStarted.TrySetResult();
                await historyRelease.Task;
            }
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !parentStarted.Task.IsCompleted)
            {
                parentStarted.TrySetResult();
                await parentRelease.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) ? 404 : path.EndsWith("/history", StringComparison.Ordinal) ? 401 : null;
        host.SessionStatus = 401;
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await historyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await parentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        historyRelease.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(parentRelease.Task.IsCompleted);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        parentRelease.SetResult();
    }

    [TestMethod]
    public async Task Trip_document_restoration_event_reloads_a_provisionally_hidden_trip()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("hiddenDeniedTrip", "trip");
        host.Set<Trip>("trip", null);
        var parent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get) parent.TrySetResult();
            return Task.CompletedTask;
        };
        await host.Invoke<Trip>("OnTripAccessRestored", "trip");
        await parent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.Field<Trip, TripSummary>("trip") is null && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsNull(host.Field<Trip, string>("hiddenDeniedTrip"));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(403)]
    public async Task Trip_late_import_403_reprobes_same_route_after_a_newer_refresh(int current)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var parents = 1;
        host.StatusOverride = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/trips/trip") return ++parents == 1 ? 200 : parents == 2 ? 403 : current;
            return path.EndsWith("/itinerary", StringComparison.Ordinal) ? 404 : null;
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !parentStarted.Task.IsCompleted)
            {
                parentStarted.TrySetResult();
                await parentRelease.Task;
            }
        };
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await parentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        parentRelease.SetResult();
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(3, parents);
        Assert.AreEqual(current == 403, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        if (current == 200) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(200, 403)]
    [DataRow(403, 403)]
    [DataRow(404, 404)]
    [DataRow(401, 401)]
    public async Task Trip_stale_import_rechecks_held_reconnect_parent_before_cleanup(int parent, int session)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = parent;
        host.SessionStatus = session;
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) ? 404 : null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Parameter<Trip>("Id", "other");
        host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        release.SetResult();
        host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(parent == 401, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(parent is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
    }

    [TestMethod]
    public async Task Trip_stale_independent_403_hides_current_trip_without_releasing_new_reconnect()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !parentStarted.Task.IsCompleted)
            {
                parentStarted.TrySetResult();
                await parentRelease.Task;
            }
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !sessionStarted.Task.IsCompleted)
            {
                sessionStarted.TrySetResult();
                await sessionRelease.Task;
            }
        };
        host.ParentStatus = 403;
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await parentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = host.Invoke<Trip>("Reconnect");
        await sessionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        parentRelease.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
        Assert.AreEqual("trip", host.Field<Trip, string>("hiddenDeniedTrip"));
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        Assert.IsFalse(reconnect.IsCompleted);
        sessionRelease.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task Trip_disposed_delayed_401_revalidates_session_before_trip_cleanup()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("disposed", true);
        host.ParentStatus = 401;
        host.SessionStatus = 401;
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        host.Api.EndReconnect("trip", reconnect);
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_dietary_reload_waits_for_tracked_replay_without_superseding_reconnect()
    {
        await using var host = new Host();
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
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reload = host.Invoke<Trip>("ReloadTrip");
        await Task.Delay(100);
        Assert.IsFalse(reload.IsCompleted);
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages", StringComparison.Ordinal)));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Trip_dietary_reload_coordinates_nonempty_preflight_before_parent_reload(bool queued)
    {
        await using var host = new Host();
        if (queued) host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reload = host.Invoke<Trip>("ReloadTrip");
        if (queued)
        {
            await Task.Delay(100);
            Assert.IsFalse(reload.IsCompleted);
        }
        else await reload.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(queued, host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Trip_refresh_rechecks_reconnect_ownership_after_offline_queue_lookup()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var old = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", old));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.offlineState" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", newer));
        release.SetResult();
        Assert.AreEqual(0, (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        host.Api.EndReconnect("trip", newer);
    }

    [TestMethod]
    public async Task Trip_concurrent_manual_refreshes_get_distinct_versions_after_replay()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Api.TrackReconnectReplay("trip", reconnect, release.Task);
        var baseline = host.Field<Trip, long>("latestManualRefresh");
        var first = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        var second = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(first.IsCompleted);
        Assert.IsFalse(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Field<Trip, long>("latestManualRefresh") >= baseline + 2);
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_stale_delayed_403_rechecks_parent_after_a_manual_same_trip_refresh()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 1;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 2 ? 403 : 200 : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Invoke<Trip>("Refresh").WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_manual_refresh_keeps_nonempty_queue_while_reconnect_preflight_is_held()
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(refresh.IsCompleted);
        Assert.IsNotNull(host.Api.ReconnectWaitAsync("trip"));
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue((await refresh.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.IsTrue(host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Trip_same_trip_parameter_reload_keeps_nonempty_reconnect_preflight()
    {
        await using var host = new Host();
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reload = host.Invoke<Trip>("OnParametersSetAsync");
        await Task.Delay(100);
        Assert.IsFalse(reload.IsCompleted);
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        await reload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Mutations.Any(item => item.Method == HttpMethod.Post && item.Path.EndsWith("/messages", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Trip_current_404_delayed_401_revalidates_session_after_releasing_offline_gate()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = 401;
        host.SessionStatus = 401;
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        host.Api.EndReconnect("trip", reconnect);
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_obsolete_404_delayed_401_revalidates_after_releasing_the_captured_gate()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.ParentStatus = 401;
        host.SessionStatus = 401;
        var pending = host.Result<Trip, bool>("AccessDenied", "trip", 404, -1, false, null, host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        host.Api.EndReconnect("trip", reconnect);
        Assert.IsTrue(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_current_401_does_not_clear_when_navigation_changes_during_session_revalidation()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.SessionStatus = 401;
        host.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, version, host.Api.AuthorizationGeneration).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    public async Task Trip_stale_independent_403_routes_a_fresh_401_or_404_through_access_cleanup(int fresh)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 1;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 2 ? 403 : fresh : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.SessionStatus = fresh == 401 ? 401 : 200;
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == (fresh == 401 ? "Travel.clearPrivate" : "Travel.forgetTrip")));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(403, false)]
    [DataRow(503, false)]
    [DataRow(403, true)]
    public async Task Trip_stale_independent_403_rechecks_current_page_and_reconnect_ownership(int fresh, bool pageReload)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 1;
        host.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? ++parents == 2 ? 403 : fresh : null;
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var check = host.Invoke<Trip>("CheckReconnectAccess");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (pageReload) host.Set<Trip>("pageVersion", host.Field<Trip, int>("pageVersion") + 1);
        else host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(fresh == 403, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        if (fresh == 200 || fresh == 503) Assert.AreEqual("Synthetic trip", host.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    [DataRow("itinerary", 401, 200, 200)]
    [DataRow("itinerary", 401, 200, 401)]
    [DataRow("itinerary", 404, 200, 200)]
    [DataRow("itinerary", 404, 404, 200)]
    [DataRow("itinerary", 404, 403, 200)]
    [DataRow("messages", 401, 200, 200)]
    [DataRow("messages", 401, 200, 401)]
    [DataRow("messages", 404, 200, 200)]
    [DataRow("messages", 404, 404, 200)]
    [DataRow("messages", 404, 403, 200)]
    [DataRow("history", 401, 200, 200)]
    [DataRow("history", 401, 200, 401)]
    [DataRow("history", 404, 200, 200)]
    [DataRow("history", 404, 404, 200)]
    [DataRow("history", 404, 403, 200)]
    [DataRow("conflicts", 401, 200, 200)]
    [DataRow("conflicts", 401, 200, 401)]
    [DataRow("conflicts", 404, 200, 200)]
    [DataRow("conflicts", 404, 404, 200)]
    [DataRow("conflicts", 404, 403, 200)]
    public async Task Trip_obsolete_manual_child_denials_recheck_captured_access_before_discarding(string endpoint, int status, int parent, int session)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.Set<Trip>("latestManualRefresh", 1L);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/" + endpoint, StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/" + endpoint, StringComparison.Ordinal) ? status : null;
        host.ParentStatus = parent;
        host.SessionStatus = session;
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("RefreshCoreOwned", "trip", navigation, version, host.Api.AuthorizationGeneration, 1L);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("latestManualRefresh", 2L);
        var requests = host.Requests.Count;
        release.SetResult();
        var result = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("stale", result.Code);
        if (status == 401) Assert.IsTrue(host.Requests.Skip(requests).Any(path => path == "/api/v1/auth/session"));
        if (status == 404) Assert.IsTrue(host.Requests.Skip(requests).Any(path => path == "/api/v1/trips/trip"));
        Assert.AreEqual(session == 401, host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(parent is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_disposed_old_404_rechecks_reopened_trip_before_forgetting_private_cache()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.Set<Trip>("disposed", true);
        host.ParentStatus = 200;
        Assert.IsTrue(await host.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(200, true)]
    [DataRow(403, true)]
    [DataRow(404, false)]
    public async Task Trip_stale_itinerary_denial_releases_busy_only_for_the_current_page(int parent, bool navigate)
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("selectedItinerary", Entry());
        host.Set<Trip>("itineraryTitle", "Synthetic edit");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary/entry", StringComparison.Ordinal) && method == HttpMethod.Patch && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.MutationStatus = 404;
        host.ParentStatus = parent;
        var pending = host.Invoke<Trip>("SaveItinerary");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (navigate)
        {
            host.Parameter<Trip>("Id", "other");
            host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        }
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(navigate, host.Field<Trip, bool>("busy"));
        Assert.AreEqual(parent is 403 or 404, host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Trip_stale_itinerary_401_revalidates_session_after_a_newer_refresh()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("selectedItinerary", Entry());
        host.Set<Trip>("itineraryTitle", "Synthetic edit");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary/entry", StringComparison.Ordinal) && method == HttpMethod.Patch && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.MutationStatus = 401;
        host.SessionStatus = 401;
        var pending = host.Invoke<Trip>("SaveItinerary");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Set<Trip>("refreshVersion", host.Field<Trip, int>("refreshVersion") + 1);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_refresh_releases_held_session_preflight_with_an_empty_queue()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/auth/session" && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        var result = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(result.IsSuccess);
        Assert.IsNull(host.Api.ReconnectOperationAsync("trip"));
        Assert.IsFalse(reconnect.IsCompleted);
        release.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.Mutations.Any(item => item.Method == HttpMethod.Post));
    }

    [TestMethod]
    public async Task Trip_refresh_releases_completed_replay_before_reconnect_reload_finishes()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.Api.TrackReconnectReplay("trip", reconnect, Task.CompletedTask);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/itinerary", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var obsolete = host.Invoke<Trip>("Refresh");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        Assert.IsTrue((await current.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        release.SetResult();
        await obsolete.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Api.ReconnectOperationAsync("trip"));
        host.Api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_waiting_refresh_succeeds_while_reconnect_reloads_with_a_held_parent()
    {
        await using var host = new Host { TripRole = "owner" };
        host.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic replay" }), false)];
        await host.Render<Trip>(("Id", "trip"));
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.queue" && !queued.Task.IsCompleted)
            {
                queued.TrySetResult();
                await replay.Task;
            }
        };
        host.PauseRequest = async (path, method) =>
        {
            if (path == "/api/v1/trips/trip" && method == HttpMethod.Get && !parent.Task.IsCompleted)
            {
                parent.TrySetResult();
                await parentRelease.Task;
            }
        };
        var reconnect = host.Invoke<Trip>("Reconnect");
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = host.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        await Task.Delay(100);
        Assert.IsFalse(refresh.IsCompleted);
        replay.SetResult();
        await parent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue((await refresh.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.IsFalse(reconnect.IsCompleted);
        parentRelease.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host.Field<Trip, TripSummary>("trip"));
        Assert.IsFalse(host.Field<Trip, bool>("loading"));
    }

    [TestMethod]
    [DataRow(200, false, false)]
    [DataRow(403, false, false)]
    [DataRow(404, false, false)]
    [DataRow(403, true, false)]
    [DataRow(404, true, false)]
    [DataRow(200, false, true)]
    [DataRow(403, true, true)]
    [DataRow(404, true, true)]
    public async Task Trip_import_refresh_404_rechecks_captured_trip_even_after_navigation(int parent, bool navigate, bool historyDenied)
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("importDraft", new ImportDraft("draft", "trip", 1, "committed"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history", StringComparison.Ordinal) && method == HttpMethod.Get && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        host.StatusFor = (path, method) => path.EndsWith("/itinerary", StringComparison.Ordinal) ? historyDenied ? 200 : 404 : path.EndsWith("/history", StringComparison.Ordinal) ? historyDenied ? 404 : 200 : null;
        host.ParentStatus = parent;
        var requests = host.Requests.Count;
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", host.Field<Trip, int>("importGeneration"), false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (navigate)
        {
            host.Parameter<Trip>("Id", "other");
            host.Set<Trip>("navigationVersion", host.Field<Trip, int>("navigationVersion") + 1);
        }
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Skip(requests).Any(path => path == "/api/v1/trips/trip"));
        if (parent is 403 or 404)
        {
            Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
            if (!navigate) Assert.IsNull(host.Field<Trip, CollaborationHistory>("history"));
        }
        else
        {
            Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
            Assert.Contains("refresh failed", host.Field<Trip, string>("importError"));
        }
    }

    [TestMethod]
    public async Task Trip_access_denial_rechecks_older_authorization_and_preserves_restored_parent()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var navigation = host.Field<Trip, int>("navigationVersion");
        var version = host.Field<Trip, int>("refreshVersion");
        host.ParentStatus = 200;
        var reconnect = host.Api.BeginReconnect("trip");
        host.Set<Trip>("pageReconnect", ("trip", reconnect));
        host.ParentStatus = 404;
        var pending = host.Invoke<Trip>("AccessDenied", "trip", 404, navigation, false, version, host.Api.AuthorizationGeneration);
        await Task.Delay(100);
        host.ParentStatus = 200;
        var requests = host.Requests.Count;
        host.Api.EndReconnect("trip", reconnect);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Requests.Skip(requests).Any(path => path == "/api/v1/trips/trip"));
        Assert.IsFalse(host.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_import_sibling_404_reprobes_after_a_completed_parent_success()
    {
        await using var host = new Host { TripRole = "owner" };
        await host.Render<Trip>(("Id", "trip"));
        var generation = host.Field<Trip, int>("importGeneration");
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        host.StatusOverride = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/trips/trip")
            {
                var status = ++parents == 1 ? 200 : 404;
                parent.TrySetResult();
                return status;
            }
            return path.EndsWith("/itinerary") || path.EndsWith("/history") ? 404 : null;
        };
        host.PauseRequest = async (path, method) =>
        {
            if (path.EndsWith("/history") && method == HttpMethod.Get && !history.Task.IsCompleted)
            {
                history.TrySetResult();
                await historyRelease.Task;
            }
        };
        var pending = host.Invoke<Trip>("ApplyImport", new ApiResult<ImportDraft>(200, new ImportDraft("draft", "trip", 1, "committed"), null), "trip", "synthetic-user", generation, false);
        await history.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await parent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.Rerender<Trip>();
        await Task.Yield();
        historyRelease.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(parents >= 2);
        Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && Equals(call.Arguments[0], "trip")));
        Assert.IsNull(host.Field<Trip, TripSummary>("trip"));
    }

    [TestMethod]
    public async Task Trip_disposed_reconnect_parent_denials_route_through_session_and_trip_cleanup()
    {
        foreach (var status in new[] { 401, 404 })
        {
            await using var host = new Host();
            await host.Render<Trip>(("Id", "trip"));
            host.ParentStatus = status;
            host.SessionStatus = status == 401 ? 401 : 200;
            host.Set<Trip>("disposed", true);
            await host.Invoke<Trip>("CheckReconnectAccess");
            Assert.IsTrue(host.Runtime.Calls.Any(call => call.Identifier == (status == 401 ? "Travel.clearPrivate" : "Travel.forgetTrip")));
        }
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


    [TestMethod]
    public async Task Trip_access_denied_covers_mismatch_disposal_user_change_and_cleanup_failure()
    {
        await using var ignored = new Host();
        await ignored.Render<Trip>(("Id", "trip"));
        var navigation = ignored.Field<Trip, int>("navigationVersion");
        var refresh = ignored.Field<Trip, int>("refreshVersion");
        Assert.IsFalse(await ignored.Result<Trip, bool>("AccessDenied", "trip", 403, navigation, false, refresh, 0));
        Assert.IsFalse(await ignored.Result<Trip, bool>("AccessDenied", "trip", 409, navigation, false, refresh, 0));
        Assert.IsFalse(await ignored.Result<Trip, bool>("AccessDenied", "trip", 0, navigation, false, refresh, 0));
        Assert.AreEqual("Synthetic trip", ignored.Field<Trip, TripSummary>("trip").Title);

        await using var assigned = new Host();
        await assigned.Render<Trip>(("Id", "trip"));
        navigation = assigned.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await assigned.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, null, null));
        Assert.IsNull(assigned.Field<Trip, TripSummary>("trip"));
        Assert.IsTrue(assigned.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        await using var anonymous = new Host();
        await anonymous.Render<Trip>(("Id", "trip"));
        anonymous.Set<Trip>("user", null);
        navigation = anonymous.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await anonymous.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, null, null));
        Assert.AreEqual(404, anonymous.Field<Trip, int>("status"));

        await using var mismatch = new Host();
        await mismatch.Render<Trip>(("Id", "trip"));
        navigation = mismatch.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await mismatch.Api.ClearPrivateAsync());
        mismatch.ParentStatus = 200;
        Assert.IsTrue(await mismatch.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, null, 0));
        Assert.AreEqual("Synthetic trip", mismatch.Field<Trip, TripSummary>("trip").Title);
        mismatch.Runtime.Calls.Clear();
        Assert.IsTrue(await mismatch.Result<Trip, bool>("AccessDenied", "trip", 404, -1, false, null, 0));
        Assert.IsFalse(mismatch.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));

        await using var parentDenied = new Host();
        await parentDenied.Render<Trip>(("Id", "trip"));
        navigation = parentDenied.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await parentDenied.Api.ClearPrivateAsync());
        parentDenied.ParentStatus = 401;
        parentDenied.SessionStatus = 401;
        Assert.IsTrue(await parentDenied.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, null, 0));
        Assert.AreEqual(401, parentDenied.Field<Trip, int>("status"));
        Assert.IsNull(parentDenied.Field<Trip, string>("user"));

        await using var disposedForget = new Host();
        await disposedForget.Render<Trip>(("Id", "trip"));
        navigation = disposedForget.Field<Trip, int>("navigationVersion");
        disposedForget.Set<Trip>("disposed", true);
        disposedForget.ParentStatus = 404;
        Assert.IsTrue(await disposedForget.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, false, -1, 0));
        Assert.AreEqual("trip", disposedForget.Runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
        disposedForget.Runtime.Calls.Clear();
        Assert.IsTrue(await disposedForget.Result<Trip, bool>("AccessDenied", "trip", 404, navigation, true, -1, 0));
        Assert.IsFalse(disposedForget.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        await using var changed = new Host();
        await changed.Render<Trip>(("Id", "trip"));
        changed.Set<Trip>("user", "previous-user");
        changed.Set<Trip>("loading", true);
        navigation = changed.Field<Trip, int>("navigationVersion");
        refresh = changed.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await changed.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0));
        Assert.AreEqual("synthetic-user", changed.Field<Trip, string>("user"));

        await using var loading = new Host();
        await loading.Render<Trip>(("Id", "trip"));
        loading.Set<Trip>("loading", true);
        navigation = loading.Field<Trip, int>("navigationVersion");
        refresh = loading.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await loading.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, 0));
        Assert.IsFalse(loading.Field<Trip, bool>("loading"));
        Assert.AreEqual("Travel could not load this trip. Please try again.", loading.Field<Trip, string>("message"));

        await using var bumped = new Host();
        await bumped.Render<Trip>(("Id", "trip"));
        navigation = bumped.Field<Trip, int>("navigationVersion");
        refresh = bumped.Field<Trip, int>("refreshVersion");
        var once = false;
        bumped.BeforeRespond = (request, _) =>
        {
            if (!once && request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
            {
                once = true;
                return bumped.Api.ClearPrivateAsync();
            }
            return Task.CompletedTask;
        };
        bumped.SessionStatus = 401;
        Assert.IsTrue(await bumped.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, bumped.Api.AuthorizationGeneration));
        Assert.IsTrue(bumped.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));

        await using var staleLoop = new Host();
        await staleLoop.Render<Trip>(("Id", "trip"));
        staleLoop.Set<Trip>("user", "previous-user");
        Assert.IsTrue(await staleLoop.Result<Trip, bool>("AccessDenied", "old-trip", 401, -1, false, -1, 0));
        Assert.AreEqual("synthetic-user", staleLoop.Field<Trip, string>("user"));

        await using var revoked = new Host();
        await revoked.Render<Trip>(("Id", "trip"));
        revoked.Set<Trip>("disposed", true);
        await revoked.Invoke<Trip>("OnSessionRevoked");
        Assert.IsFalse(revoked.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        await using var notified = new Host();
        await notified.Render<Trip>(("Id", "trip"));
        var revokedSeen = false;
        notified.Api.SessionRevoked += () => revokedSeen = true;
        notified.Set<Trip>("disposed", true);
        notified.SessionStatus = 401;
        navigation = notified.Field<Trip, int>("navigationVersion");
        Assert.IsTrue(await notified.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, null, 0));
        Assert.IsTrue(revokedSeen);
    }

    [TestMethod]
    public async Task Trip_refresh_archive_and_parameter_reload_cover_status_and_stale_generation()
    {
        await using var skipped = new Host();
        await skipped.Render<Trip>(("Id", "trip"));
        skipped.Runtime.Pause = operation =>
        {
            if (operation == "Travel.offlineState") skipped.Set<Trip>("navigationVersion", skipped.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        var early = await skipped.Result<Trip, ApiResult<ItineraryResult>>("Refresh");
        Assert.AreEqual(0, early.Status);
        Assert.IsNull(early.Value);

        await using var cached = new Host { ItineraryStatus = 0 };
        cached.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        cached.Runtime.OfflineEnabled = true;
        await cached.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("Synthetic cached", cached.Field<Trip, OfflineItinerary>("itinerary").Entries[0].Title);

        await using var denied = new Host();
        await denied.Render<Trip>(("Id", "trip"));
        denied.ItineraryStatus = 401;
        denied.SessionStatus = 401;
        await denied.Invoke<Trip>("Refresh");
        Assert.AreEqual(401, denied.Field<Trip, int>("status"));
        Assert.IsNull(denied.Field<Trip, TripSummary>("trip"));

        await using var missing = new Host();
        await missing.Render<Trip>(("Id", "trip"));
        missing.ItineraryStatus = 404;
        missing.ParentStatus = 200;
        missing.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/itinerary"))
                missing.Set<Trip>("refreshVersion", missing.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await missing.Invoke<Trip>("Refresh");
        Assert.AreEqual("Synthetic trip", missing.Field<Trip, TripSummary>("trip").Title);
        Assert.IsFalse(missing.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        await using var messages = new Host();
        await messages.Render<Trip>(("Id", "trip"));
        messages.MessagesStatus = 401;
        messages.SessionStatus = 401;
        await messages.Invoke<Trip>("Refresh");
        Assert.AreEqual(401, messages.Field<Trip, int>("status"));

        await using var history = new Host();
        await history.Render<Trip>(("Id", "trip"));
        history.HistoryStatus = 404;
        history.ParentStatus = 404;
        await history.Invoke<Trip>("Refresh");
        Assert.IsTrue(history.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        await using var conflicts = new Host();
        await conflicts.Render<Trip>(("Id", "trip"));
        var bumped = false;
        conflicts.BeforeRespond = (request, _) =>
        {
            if (!bumped && request.RequestUri!.AbsolutePath.EndsWith("/conflicts"))
            {
                bumped = true;
                conflicts.Set<Trip>("refreshVersion", conflicts.Field<Trip, int>("refreshVersion") + 1);
            }
            return Task.CompletedTask;
        };
        var previousConflicts = conflicts.Field<Trip, CollaborationConflicts>("conflicts");
        await conflicts.Invoke<Trip>("Refresh");
        Assert.AreSame(previousConflicts, conflicts.Field<Trip, CollaborationConflicts>("conflicts"));

        await using var archive = new Host { TripArchived = true, MemoriesStatus = 409 };
        archive.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && archive.Requests.Count(path => path == "/api/v1/trips/trip") > 0)
                archive.TripArchived = false;
            return Task.CompletedTask;
        };
        await archive.Render<Trip>(("Id", "trip"));
        Assert.IsNull(archive.Field<Trip, TripSummary>("trip").ArchivedAt);
        Assert.IsTrue(archive.Requests.Count(path => path.EndsWith("/memories")) >= 2);
        archive.Set<Trip>("trip", archive.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        await archive.Rerender<Trip>();
        Assert.Contains("This trip is archived", await archive.Html<Trip>());

        await using var unavailable = new Host { LessonsStatus = 403 };
        await unavailable.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("Memories and lessons are unavailable for this trip.", unavailable.Field<Trip, string>("archiveError"));
        Assert.Contains("Memories and lessons are unavailable", await unavailable.Html<Trip>());

        await using var failedArchive = new Host { MemoriesStatus = 500 };
        await failedArchive.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("Memories and lessons could not be loaded. Please try again.", failedArchive.Field<Trip, string>("archiveError"));

        await using var disposed = new Host();
        await disposed.Render<Trip>(("Id", "trip"));
        disposed.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/itinerary")) disposed.Set<Trip>("disposed", true);
            return Task.CompletedTask;
        };
        var kept = disposed.Field<Trip, ArchiveEntry[]>("archiveMemories");
        await disposed.Invoke<Trip>("Refresh");
        Assert.AreSame(kept, disposed.Field<Trip, ArchiveEntry[]>("archiveMemories"));
        Assert.IsTrue(disposed.Field<Trip, bool>("disposed"));

        await using var reloaded = new Host();
        await reloaded.Render<Trip>(("Id", "trip"));
        reloaded.Set<Trip>("title", "Synthetic edited title");
        reloaded.Set<Trip>("titleBase", "Synthetic trip");
        reloaded.Set<Trip>("notice", "Synthetic notice");
        await reloaded.Invoke<Trip>("ReloadTrip");
        Assert.AreEqual("Synthetic edited title", reloaded.Field<Trip, string>("title"));
        Assert.AreEqual("Synthetic notice", reloaded.Field<Trip, string>("notice"));

        await using var offline = new Host { ItineraryStatus = 0 };
        offline.Runtime.OfflineEnabled = true;
        offline.Runtime.CachedItinerary = new("trip", [new("Synthetic offline entry", "activity", "unverified", "2027-04-02", 1)]);
        offline.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? 0 : null;
        await offline.Render<Trip>(("Id", "trip"));
        Assert.AreEqual(0, offline.Field<Trip, int>("status"));
        Assert.Contains("offline", await offline.Html<Trip>());

        await using var owner = new Host { TripRole = "owner" };
        await owner.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("owner", owner.Field<Trip, TripSummary>("trip").Role);
        owner.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/other-trip", StringComparison.Ordinal))
                request.RequestUri = new Uri(request.RequestUri.ToString().Replace("/other-trip", "/trip", StringComparison.Ordinal));
            return Task.CompletedTask;
        };
        owner.SetProperty<Trip>("Id", "other-trip");
        await owner.Invoke<Trip>("OnParametersSetAsync");
        Assert.AreEqual("other-trip", owner.Field<Trip, string>("activeTrip"));
    }

    [TestMethod]
    public async Task Trip_send_edit_replay_and_itinerary_cover_queue_denial_and_render_branches()
    {
        await using var blank = new Host();
        await blank.Render<Trip>(("Id", "trip"));
        blank.Set<Trip>("body", " ");
        await blank.Invoke<Trip>("Send");
        Assert.AreEqual(0, blank.Mutations.Count);
        blank.Set<Trip>("trip", null);
        blank.Set<Trip>("title", "Synthetic title");
        await blank.Invoke<Trip>("EditTrip");
        Assert.AreEqual(0, blank.Mutations.Count);
        blank.Set<Trip>("user", null);
        await blank.Invoke<Trip>("Replay");
        await blank.Invoke<Trip>("DiscardConflicts");
        Assert.AreEqual(0, blank.Mutations.Count);

        await using var queued = new Host();
        await queued.Render<Trip>(("Id", "trip"));
        queued.MutationStatus = 0;
        queued.Runtime.OfflineEnabled = true;
        queued.Runtime.EnqueueFails = true;
        queued.Set<Trip>("offline", new OfflineState(true, 0, false));
        queued.Set<Trip>("body", "Synthetic queued edit");
        queued.Set<Trip>("editing", "message");
        queued.Set<Trip>("editingTrip", "trip");
        await queued.Invoke<Trip>("Send");
        Assert.AreEqual("The change could not be queued.", queued.Field<Trip, string>("notice"));
        queued.Runtime.EnqueueFails = false;
        queued.Set<Trip>("title", "Synthetic queued title");
        await queued.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Queued while offline; it will replay when connected.", queued.Field<Trip, string>("notice"));

        await using var failed = new Host();
        await failed.Render<Trip>(("Id", "trip"));
        failed.MutationStatus = 400;
        failed.Set<Trip>("body", "Synthetic message");
        await failed.Invoke<Trip>("Send");
        Assert.AreEqual("Synthetic mutation failure", failed.Field<Trip, string>("notice"));
        failed.Set<Trip>("title", "Synthetic title");
        await failed.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Synthetic mutation failure", failed.Field<Trip, string>("notice"));

        await using var stale = new Host();
        await stale.Render<Trip>(("Id", "trip"));
        stale.BeforeRespond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post) stale.Set<Trip>("navigationVersion", stale.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        stale.Set<Trip>("body", "Synthetic message");
        await stale.Invoke<Trip>("Send");
        Assert.IsNull(stale.Field<Trip, string>("notice"));

        await using var replay = new Host();
        replay.Runtime.OfflineEnabled = true;
        replay.Runtime.Queue = [new("unknown", "other", JsonSerializer.SerializeToElement(new { body = "Synthetic" }), false)];
        await replay.Render<Trip>(("Id", "trip"));
        await replay.Invoke<Trip>("Replay");
        Assert.AreEqual("No changes were replayed; reconnect and try again.", replay.Field<Trip, string>("notice"));
        Assert.IsTrue(replay.Runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));

        await using var missingParent = new Host();
        missingParent.Runtime.OfflineEnabled = true;
        missingParent.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        missingParent.MutationStatus = 404;
        missingParent.ParentStatus = 403;
        await missingParent.Render<Trip>(("Id", "trip"));
        await missingParent.Invoke<Trip>("Replay");
        Assert.AreEqual("Access changed; queued changes were not replayed.", missingParent.Field<Trip, string>("notice"));

        await using var discarded = new Host();
        discarded.Runtime.OfflineEnabled = true;
        discarded.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        discarded.MutationStatus = 404;
        discarded.ParentStatus = 200;
        await discarded.Render<Trip>(("Id", "trip"));
        await discarded.Invoke<Trip>("Replay");
        Assert.AreEqual("A queued message edit is no longer available and was discarded.", discarded.Field<Trip, string>("notice"));

        await using var saved = new Host();
        await saved.Render<Trip>(("Id", "trip"));
        saved.Set<Trip>("busy", true);
        await saved.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(0, saved.Mutations.Count);
        saved.Set<Trip>("busy", false);
        saved.Set<Trip>("itineraryTitle", "Synthetic date");
        saved.Set<Trip>("itineraryDateOnly", true);
        saved.Set<Trip>("itineraryLocalDate", "2027-04-03");
        saved.Set<Trip>("itineraryZone", "Asia/Singapore");
        saved.Set<Trip>("itineraryPosition", 3);
        saved.MutationStatus = 400;
        await saved.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("Synthetic mutation failure", saved.Field<Trip, string>("itineraryError"));
        saved.MutationStatus = 401;
        saved.SessionStatus = 401;
        await saved.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(401, saved.Field<Trip, int>("status"));

        await using var rendered = new Host();
        await rendered.Render<Trip>(("Id", "trip"));
        rendered.Set<Trip>("itineraryDetails", Array.Empty<ItineraryEntry>());
        await rendered.Rerender<Trip>();
        Assert.Contains("No itinerary entries are available.", await rendered.Html<Trip>());
        var zoned = Entry() with { TimeZone = "UTC", SourceTimeZone = "Asia/Singapore", SourceStatus = "confirmed", Status = "confirmed" };
        rendered.Set<Trip>("itineraryDetails", new[] { zoned, Entry() with { TimeZone = "UTC", SourceTimeZone = "UTC" } });
        rendered.Set<Trip>("selectedItinerary", zoned);
        rendered.Set<Trip>("busy", true);
        await rendered.Rerender<Trip>();
        var html = await rendered.Html<Trip>();
        Assert.Contains("Source time zone: Asia/Singapore", html);
        Assert.Contains(">Confirmed<", html);
        rendered.Set<Trip>("itineraryDetails", null);
        rendered.Set<Trip>("itinerary", new OfflineItinerary("trip", []));
        await rendered.Rerender<Trip>();
        Assert.Contains("No itinerary entries are available.", await rendered.Html<Trip>());
        rendered.Set<Trip>("itinerary", new OfflineItinerary("trip", [new("Synthetic offline", "activity", "unverified", "2027-04-02", 1)]));
        await rendered.Rerender<Trip>();
        Assert.Contains("Synthetic offline", await rendered.Html<Trip>());

        rendered.Set<Trip>("selectedItinerary", null);
        rendered.Set<Trip>("busy", true);
        await rendered.Invoke<Trip>("SelectItinerary", Entry());
        Assert.IsNull(rendered.Field<Trip, ItineraryEntry>("selectedItinerary"));
        rendered.Set<Trip>("busy", false);
        await rendered.Invoke<Trip>("ApplyItinerary", null, null);
        Assert.HasCount(0, rendered.Field<Trip, ItineraryEntry[]>("itineraryDetails"));
        await rendered.Invoke<Trip>("ApplyItinerary", Entry(), null);
        Assert.AreEqual("entry", rendered.Field<Trip, ItineraryEntry[]>("itineraryDetails")[0].Id);
        await rendered.Invoke<Trip>("ApplyItinerary", Entry() with { Title = "Synthetic replacement" }, Entry());
        Assert.AreEqual("Synthetic replacement", rendered.Field<Trip, ItineraryEntry[]>("itineraryDetails")[0].Title);

        rendered.SetProperty<Trip>("itineraryDate", new DateOnly(2027, 4, 2));
        Assert.AreEqual("2027-04-02", rendered.Field<Trip, string>("itineraryLocalDate"));
        rendered.SetProperty<Trip>("itineraryDate", null);
        Assert.IsNull(rendered.Field<Trip, string>("itineraryLocalDate"));
    }

    [TestMethod]
    public async Task Trip_import_labels_and_render_cover_object_value_and_editor_branches()
    {
        Assert.AreEqual("Synthetic message", ObjectLabel("""{"message":"Synthetic message"}"""));
        Assert.AreEqual("Synthetic detail", ObjectLabel("""{"message":"","detail":"Synthetic detail"}"""));
        Assert.AreEqual("Synthetic description", ObjectLabel("""{"description":"Synthetic description"}"""));
        Assert.AreEqual("Synthetic title", ObjectLabel("""{"title":"Synthetic title"}"""));
        Assert.AreEqual("Synthetic name", ObjectLabel("""{"name":"Synthetic name"}"""));
        Assert.AreEqual("synthetic-ref", ObjectLabel("""{"reference":"synthetic-ref"}"""));
        Assert.AreEqual("synthetic-key", ObjectLabel("""{"key":"synthetic-key"}"""));
        Assert.AreEqual("duplicate-key", ObjectLabel("""{"duplicateKey":"duplicate-key"}"""));
        Assert.AreEqual("source-key", ObjectLabel("""{"sourceKey":"source-key"}"""));
        Assert.AreEqual("synthetic-id", ObjectLabel("""{"id":"synthetic-id"}"""));
        Assert.AreEqual("synthetic-code", ObjectLabel("""{"code":"synthetic-code"}"""));
        Assert.AreEqual("custom: Synthetic field", ObjectLabel("""{"custom":"Synthetic field"}"""));
        Assert.IsNull(ObjectLabel("{}"));
        Assert.AreEqual("Synthetic detail", ObjectLabel("""{"message":1,"detail":"Synthetic detail"}"""));

        Assert.AreEqual("fallback", ImportValue(null, "fallback"));
        Assert.AreEqual("fallback", ImportValue(Element("null"), "fallback"));
        Assert.AreEqual("Synthetic", ImportValue(Element("\"Synthetic\""), "fallback"));
        Assert.AreEqual("fallback", ImportValue(Element("\"\""), "fallback"));
        Assert.AreEqual("2", ImportValue(Element("2"), "fallback"));
        Assert.AreEqual("Yes", ImportValue(Element("true"), "fallback"));
        Assert.AreEqual("No", ImportValue(Element("false"), "fallback"));
        Assert.AreEqual("Synthetic, other", ImportValue(Element("""["Synthetic","",{"name":"other"}]"""), "fallback"));
        Assert.AreEqual("fallback", ImportValue(Element("[]"), "fallback"));
        Assert.AreEqual("Synthetic", ImportValue(Element("""{"name":"Synthetic"}"""), "fallback"));
        Assert.AreEqual("note: Synthetic note", ImportValue(Element("""{"note":"Synthetic note"}"""), "fallback"));

        var change = new ImportChange("reservation", "key", "Synthetic flight", "confirmed", "source", "synthetic-ref", "add")
        {
            DuplicateKeys = ["key"], Unknowns = Element("""["gate"]"""), LocalDate = "2027-04-02", StartsAtUtc = "2027-04-02T01:30:00Z",
            EndsAtUtc = "2027-04-02T02:30:00Z", TimeZone = "UTC", EndLocalDate = "2027-04-03", LocalStart = "09:30", LocalEnd = "10:30",
            EndTimeZone = "Asia/Singapore", AllDay = true, Floating = true, Cancelled = true, Recurrence = Element("""{"detail":"Synthetic recurrence"}"""),
            Proposed = Element("""{"localDate":"2027-04-04"}""")
        };
        Assert.AreEqual("Confirmed reservation", ChangeLabel(change));
        Assert.AreEqual("Reservation suggestion — not confirmed", ChangeLabel(change with { Status = null }));
        Assert.AreEqual("Reservation suggestion — not confirmed (optional)", ChangeLabel(change with { Status = "optional" }));
        Assert.AreEqual("activity · unverified — not a confirmed reservation", ChangeLabel(new ImportChange("activity", null, null, "unverified", null, null, null)));
        Assert.Contains("All day", ChangeTimes(change));
        Assert.AreEqual("", ChangeTimes(new ImportChange(null, null, null, null, null, null, null)));
        Assert.AreEqual("Synthetic candidate", CandidateLabel(new ImportCandidate("candidate", "Synthetic candidate")));
        Assert.AreEqual("candidate", CandidateLabel(new ImportCandidate("candidate")));

        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        var conflict = new ImportConflict("conflict", null, null, "source", "other", null)
        {
            Candidates = [new("only", "Synthetic candidate"), new("other", "Other candidate", CandidateId: "other")]
        };
        var draft = new ImportDraft("draft", "trip", 2, "confirmed", ImportId: "import", Imported: false, Duplicates: 2)
        {
            Sources = [new("source", null, null, null, null, " ", Element("null"), Element("[]"))],
            Changes = [change],
            Conflicts = [conflict],
            Counts = new(1, 1, 1, 0, 1, 2),
            DuplicateKeys = ["key"],
            Warnings = Element("""[{"message":"Synthetic warning"}]"""),
            Candidates = [change with { CandidateId = "candidate", Location = "Synthetic location", Description = "Synthetic description", Reference = "synthetic-uid", RecurrenceRule = "FREQ=DAILY", RecurrenceDates = ["2027-04-03"], ExcludedDates = ["2027-04-04"], ReviewOnly = true, ReviewReasons = ["synthetic-review"], UnknownValues = Element("""{"note":"Synthetic note"}""") }],
            CanCommit = false
        };
        host.Set<Trip>("trip", new TripSummary("trip", "synthetic-trip", "Synthetic trip", 1, "owner"));
        host.Set<Trip>("importCapability", true);
        host.Set<Trip>("importDraft", draft);
        host.Set<Trip>("importInputSource", "icalendar");
        host.Set<Trip>("importBusy", true);
        host.Set<Trip>("importErrorStatus", 404);
        await host.Rerender<Trip>();
        var html = await host.Html<Trip>();
        Assert.Contains("Synthetic warning", html);
        Assert.Contains("Start a new preview", html);
        Assert.Contains("Calendar content", html);
        Assert.Contains("Review only: synthetic-review", html);
        Assert.Contains("Import confirmed", html);
        Assert.Contains("review-only candidates", html);
        host.Set<Trip>("importDraft", draft with { State = "committed", Imported = false });
        await host.Rerender<Trip>();
        Assert.Contains("This import was already committed", await host.Html<Trip>());
        await host.Invoke<Trip>("ChooseConflict", "conflict", null);
        await host.Invoke<Trip>("ChooseCandidate", "conflict", "");
        Assert.AreEqual("", host.Field<Trip, Dictionary<string, string>>("importSelections").GetValueOrDefault("conflict", ""));
    }

    [TestMethod]
    public async Task Trips_select_and_mutations_cover_denial_stale_generation_and_empty_states()
    {
        await using var denied = new Host();
        denied.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? 404 : null;
        await denied.Render<Trips>();
        await denied.Invoke<Trips>("Select", "trip");
        Assert.AreEqual("This trip is unavailable or is no longer shared with you.", denied.Field<Trips, string>("message"));
        Assert.IsNull(denied.Field<Trips, ManagedTrip>("selected"));

        await using var unauthorized = new Host { TripRole = "owner" };
        unauthorized.StatusOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/members") ? 401 : null;
        await unauthorized.Render<Trips>();
        await unauthorized.Invoke<Trips>("Select", "trip");
        Assert.AreEqual(401, unauthorized.Field<Trips, int>("status"));
        Assert.IsNull(unauthorized.Field<Trips, DashboardResult>("dashboard"));

        await using var stale = new Host();
        await stale.Render<Trips>();
        await stale.Invoke<Trips>("Select", "trip");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stale.BeforeRespond = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/missing") { started.TrySetResult(); await release.Task; }
        };
        var pending = stale.Invoke<Trips>("Select", "missing");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stale.Set<Trips>("selectionVersion", stale.Field<Trips, long>("selectionVersion") + 1);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(stale.Field<Trips, ManagedTrip>("selected"));

        await using var mutations = new Host();
        await mutations.Render<Trips>();
        mutations.Set<Trips>("title", "Synthetic trip");
        mutations.Set<Trips>("slug", "synthetic-trip");
        mutations.Set<Trips>("start", new DateOnly(2027, 4, 2));
        mutations.Set<Trips>("end", new DateOnly(2027, 4, 5));
        mutations.MutationStatus = 503;
        await mutations.Invoke<Trips>("Create");
        Assert.AreEqual("Synthetic trip", mutations.Field<Trips, string>("title"));
        Assert.AreEqual("Synthetic mutation failure", mutations.Field<Trips, string>("message"));
        mutations.MutationStatus = 200;
        await mutations.Invoke<Trips>("Create");
        Assert.AreEqual("", mutations.Field<Trips, string>("title"));
        Assert.IsNull(mutations.Field<Trips, DateOnly?>("start"));

        await mutations.Invoke<Trips>("Select", "trip");
        mutations.Set<Trips>("preferences", """{"budget":1}""");
        await mutations.Invoke<Trips>("Save");
        Assert.Contains("string values", mutations.Field<Trips, string>("preferenceError"));
        mutations.Set<Trips>("preferences", "window, aisle");
        mutations.MutationStatus = 409;
        await mutations.Invoke<Trips>("Save");
        Assert.AreEqual("Synthetic mutation failure", mutations.Field<Trips, string>("message"));
        mutations.Set<Trips>("selected", null);
        await mutations.Invoke<Trips>("Save");
        await mutations.Invoke<Trips>("ToggleArchive");
        await mutations.Invoke<Trips>("Snapshot");
        await mutations.Invoke<Trips>("Add");
        await mutations.Invoke<Trips>("Change", new ManagedMember("33333333-3333-4333-8333-333333333333", "Synthetic traveler", "editor"), "viewer");
        await mutations.Invoke<Trips>("Remove", new ManagedMember("33333333-3333-4333-8333-333333333333", "Synthetic traveler", "editor"));
        Assert.AreEqual(0, mutations.Mutations.Count(item => item.Path.Contains("/members/")));

        await mutations.Invoke<Trips>("Select", "trip");
        mutations.Set<Trips>("templateName", " ");
        await mutations.Invoke<Trips>("Snapshot");
        mutations.Set<Trips>("templateName", "Synthetic template");
        mutations.MutationStatus = 404;
        mutations.ParentStatus = 200;
        await mutations.Invoke<Trips>("Snapshot");
        Assert.IsNull(mutations.Field<Trips, ManagedTrip>("selected"));
        await mutations.Invoke<Trips>("Select", "trip");
        mutations.MutationStatus = 409;
        await mutations.Invoke<Trips>("ToggleArchive");
        Assert.AreEqual("This trip changed. Review its current state before trying again.", mutations.Field<Trips, string>("message"));
        mutations.BodyOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? """{"id":"trip","slug":"synthetic-trip","title":"Synthetic trip","revision":2,"role":"owner","state":"archived","budget":10,"currency":"USD","timeZone":"UTC"}""" : null;
        await mutations.Invoke<Trips>("Select", "trip");
        Assert.AreEqual("archived", mutations.Field<Trips, ManagedTrip>("selected").State);
        await mutations.Invoke<Trips>("ToggleArchive");
        Assert.IsTrue(mutations.Mutations.Any(item => item.Path.EndsWith("/restore")));

        mutations.BodyOverride = null;
        mutations.TripRole = "owner";
        mutations.MutationStatus = 200;
        await mutations.Invoke<Trips>("Select", "trip");
        mutations.Set<Trips>("memberId", "33333333-3333-4333-8333-333333333333");
        mutations.Set<Trips>("memberRole", "editor");
        await mutations.Invoke<Trips>("Add");
        Assert.AreEqual("synthetic-invite", mutations.Field<Trips, string>("memberInvite"));
        Assert.Contains("Invitation link", await mutations.Html<Trips>());
        Assert.AreEqual("viewer", TripsRole("editor"));
        Assert.AreEqual("editor", TripsRole("viewer"));

        await using var signedOut = new Host { DashboardStatus = 401 };
        await signedOut.Render<Trips>();
        Assert.Contains("Sign in with an invitation", await signedOut.Html<Trips>());
        await using var empty = new Host { EmptyDashboard = true };
        await empty.Render<Trips>();
        Assert.Contains("No trips are shared with you yet.", await empty.Html<Trips>());
        Assert.Contains("No upcoming trips.", await empty.Html<Trips>());
        empty.DashboardStatus = 0;
        await empty.Invoke<Trips>("Load", true);
        Assert.Contains("Travel is unavailable", await empty.Html<Trips>());
    }

    [TestMethod]
    public async Task Login_acceptance_bootstrap_and_provider_render_cover_denial_and_success()
    {
        await using var signedIn = new Host();
        signedIn.ProviderList = [new("google", "Google"), new("other", "Other")];
        await signedIn.Render<Login>();
        var html = await signedIn.Html<Login>();
        Assert.Contains("Google is linked.", html);
        Assert.Contains("Link Other", html);
        Assert.Contains("Invite a traveler", html);
        signedIn.Set<Login>("token", "synthetic-invite");
        signedIn.MutationStatus = 400;
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.Contains("sign out and enter a display name", signedIn.Field<Login, string>("message"));
        signedIn.ErrorCode = "invite_wrong_account";
        signedIn.MutationStatus = 403;
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.Contains("another Travel account", signedIn.Field<Login, string>("message"));
        signedIn.ErrorCode = null;
        signedIn.MutationStatus = 403;
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.Contains("already accepted or revoked", signedIn.Field<Login, string>("message"));
        signedIn.MutationStatus = 401;
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.Contains("Sign in to the Travel account", signedIn.Field<Login, string>("message"));
        signedIn.MutationStatus = 200;
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.AreEqual("/trips/trip", signedIn.Navigation.Last);
        Assert.AreEqual("", signedIn.Field<Login, string>("token"));
        signedIn.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/accept-invite") ? """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""" : null;
        signedIn.Set<Login>("token", "synthetic-invite");
        await signedIn.Invoke<Login>("AcceptAsync");
        Assert.AreEqual("/trips", signedIn.Navigation.Last);
        signedIn.Set<Login>("token", "");
        await signedIn.Invoke<Login>("LogoutAsync");
        Assert.AreEqual("/login", signedIn.Navigation.Last);
        signedIn.TripsStatus = 503;
        await signedIn.Invoke<Login>("LoadTripsAsync");
        Assert.AreEqual("", signedIn.Field<Login, string>("inviteTrip"));
        signedIn.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/link/google") ? "{}" : null;
        var beforeLink = signedIn.Navigation.Last;
        await signedIn.Invoke<Login>("LinkOidcAsync", "google");
        Assert.AreEqual(beforeLink, signedIn.Navigation.Last);
        Assert.IsNull(signedIn.Field<Login, string>("message"));

        await using var signedOut = new Host { SessionStatus = 401 };
        signedOut.ProviderList = [new("google", "Google"), new("other", "Other")];
        await signedOut.Render<Login>();
        Assert.Contains("Sign in with Google", await signedOut.Html<Login>());
        Assert.Contains("Sign in with Other", await signedOut.Html<Login>());
        signedOut.Set<Login>("token", "synthetic-invite");
        signedOut.Set<Login>("name", " ");
        signedOut.MutationStatus = 400;
        await signedOut.Invoke<Login>("AcceptAsync");
        Assert.Contains("Enter a display name", signedOut.Field<Login, string>("message"));
        signedOut.Set<Login>("name", "Synthetic traveler");
        signedOut.MutationStatus = 200;
        await signedOut.Invoke<Login>("AcceptAsync");
        Assert.AreEqual("/trips/trip", signedOut.Navigation.Last);

        await using var failedSession = new Host { SessionStatus = 503 };
        await failedSession.Render<Login>();
        Assert.AreEqual("Synthetic mutation failure", failedSession.Field<Login, string>("message"));
        failedSession.SessionStatus = 401;
        failedSession.MutationStatus = 500;
        failedSession.Set<Login>("ownerName", "Synthetic owner");
        failedSession.Set<Login>("bootstrapKey", "synthetic-key");
        await failedSession.Invoke<Login>("BootstrapAsync");
        Assert.AreEqual("Synthetic mutation failure", failedSession.Field<Login, string>("message"));
        Assert.AreEqual("synthetic-key", failedSession.Field<Login, string>("bootstrapKey"));
        Assert.IsNull(failedSession.Property<Login, string>("InviteUrl"));
        failedSession.Set<Login>("inviteToken", "synthetic-invite");
        Assert.Contains("synthetic-invite", failedSession.Property<Login, string>("InviteUrl"));
    }

    [TestMethod]
    public async Task Reservation_editor_refresh_save_and_render_cover_conflict_and_stale_state()
    {
        await using var host = new Host();
        host.Reservation = Reservation() with
        {
            Confirmed = false, Status = "conflicted", StartsAtUtc = "2027-04-02T09:30:00Z", EndsAtUtc = null, TimeZone = "UTC",
            SourceUrl = "https://example.test/source", SourceCheckedAt = null, Original = new("Synthetic original", "hotel", "unverified", "2027-04-02T09:30:00Z", null, "UTC")
        };
        await host.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"));
        var html = await host.Html<ReservationEditor>();
        Assert.Contains("Conflicted", html);
        Assert.Contains("Open source", html);
        Assert.Contains("Synthetic original", html);
        host.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor")
            ? """{"reservations":[],"conflicts":[{"id":"conflict","targetType":"reservation","targetId":"reservation","sourceId":"source","otherSourceId":"other","detail":"Synthetic reservation conflict"}]}"""
            : null;
        await host.Invoke<ReservationEditor>("Refresh");
        Assert.Contains("No reservations are recorded.", await host.Html<ReservationEditor>());
        Assert.Contains("Synthetic reservation conflict", await host.Html<ReservationEditor>());

        host.Set<ReservationEditor>("busy", true);
        await host.Invoke<ReservationEditor>("Select", Reservation());
        Assert.IsNull(host.Field<ReservationEditor, ManualReservation>("selected"));
        host.Set<ReservationEditor>("busy", false);
        await host.Invoke<ReservationEditor>("Select", Reservation() with { EditableStatus = false, Status = "optional" });
        Assert.AreEqual("unverified", host.Field<ReservationEditor, string>("status"));
        host.Set<ReservationEditor>("title", " ");
        host.Set<ReservationEditor>("category", "hotel");
        var before = host.Mutations.Count;
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(before, host.Mutations.Count);

        host.Set<ReservationEditor>("selected", null);
        host.Set<ReservationEditor>("title", "Synthetic reservation");
        host.Set<ReservationEditor>("category", "hotel");
        host.MutationStatus = 409;
        await host.Invoke<ReservationEditor>("Save");
        Assert.Contains("no reservation was added", host.Field<ReservationEditor, string>("notice"));
        host.MutationStatus = 200;
        host.BodyOverride = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/reservations") ? "{}" : null;
        await host.Invoke<ReservationEditor>("Save");
        Assert.AreEqual("The service returned an unreadable response.", host.Field<ReservationEditor, string>("notice"));

        host.BodyOverride = null;
        host.BeforeRespond = (request, _) => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/reservations")
            ? host.Api.ClearPrivateAsync() : Task.CompletedTask;
        await host.Invoke<ReservationEditor>("Save");
        Assert.IsNull(host.Field<ReservationEditor, ManualReservationList>("data"));
        Assert.IsFalse(host.Field<ReservationEditor, bool>("busy"));

        await using var stale = new Host();
        await stale.Render<ReservationEditor>(("Trip", "trip"), ("Role", "owner"));
        stale.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor"))
                stale.Set<ReservationEditor>("stateGeneration", stale.Field<ReservationEditor, int>("stateGeneration") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await stale.Result<ReservationEditor, bool>("Refresh"));
        Assert.IsTrue(stale.Field<ReservationEditor, bool>("loading"));
        stale.ReservationStatus = 404;
        stale.BeforeRespond = null;
        stale.Set<ReservationEditor>("stateGeneration", stale.Field<ReservationEditor, int>("stateGeneration") - 1);
        await stale.Invoke<ReservationEditor>("Refresh");
        Assert.IsNull(stale.Field<ReservationEditor, ManualReservationList>("data"));
    }

    [TestMethod]
    public async Task Dietary_and_readiness_cover_access_expiry_labels_and_partial_failure()
    {
        await using var dietary = new Host();
        dietary.Readiness = new("trip", null, "optional", "unverified", null, null, null, null, null,
            DietaryRequirement: "Synthetic dietary requirement", DietaryStatus: "confirmed", SuitableOptions: ["Synthetic option"],
            DietaryEvidenceStatus: "conflicted", DietaryStale: true, TransferStatus: "stale",
            TransferBuffers: [Transfer() with { Origin = null, Destination = null, BufferStatus = "unknown", BufferMinutes = null, RequiredBufferMinutes = null, EvidenceStatus = "conflicted", VerificationStatus = "confirmed", ExpiresAt = null, SourceReference = null, CheckedAt = null, SourceUrl = "https://example.test/transfer", BookingConfirmed = true }]);
        await dietary.Render<DietaryTransferReadiness>(("TripId", "trip"));
        var html = await dietary.Html<DietaryTransferReadiness>();
        Assert.Contains("Confirmed evidence", html);
        Assert.Contains("Dietary sources conflict", html);
        Assert.Contains("Dietary source evidence is stale", html);
        Assert.Contains("Synthetic option", html);
        Assert.Contains("buffer unverified", html);
        Assert.Contains("Source: unavailable.", html);
        Assert.Contains("View source", html);

        dietary.ReadinessStatus = 401;
        await dietary.Render<DietaryTransferReadiness>(("TripId", "other"), ("RefreshGeneration", 1));
        Assert.Contains("unavailable for this session", await dietary.Html<DietaryTransferReadiness>());
        dietary.ReadinessStatus = 404;
        await dietary.Render<DietaryTransferReadiness>(("TripId", "trip"), ("RefreshGeneration", 2));
        Assert.Contains("Your trip access is unchanged", await dietary.Html<DietaryTransferReadiness>());
        dietary.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? 503 : null;
        await dietary.Render<DietaryTransferReadiness>(("TripId", "trip"), ("RefreshGeneration", 3));
        Assert.Contains("could not be verified", await dietary.Html<DietaryTransferReadiness>());
        dietary.StatusOverride = null;
        dietary.ReadinessStatus = 500;
        await dietary.Render<DietaryTransferReadiness>(("TripId", "trip"), ("RefreshGeneration", 4));
        Assert.Contains("could not be loaded", await dietary.Html<DietaryTransferReadiness>());
        dietary.Set<DietaryTransferReadiness>("retrying", true);
        var before = dietary.Requests.Count;
        await dietary.Invoke<DietaryTransferReadiness>("Retry");
        Assert.AreEqual(before, dietary.Requests.Count);
        dietary.Set<DietaryTransferReadiness>("readiness", null);
        await dietary.Invoke<DietaryTransferReadiness>("Schedule");
        Assert.IsNull(dietary.Field<DietaryTransferReadiness, CancellationTokenSource>("deadline"));
        dietary.ReadinessStatus = 200;
        dietary.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/readiness") ? "null" : null;
        await dietary.Invoke<DietaryTransferReadiness>("Load", false);
        Assert.AreEqual("The service returned an unreadable response.", dietary.Field<DietaryTransferReadiness, string>("error"));
        await dietary.Invoke<DietaryTransferReadiness>("Expire", TimeSpan.FromDays(2), new CancellationToken(true));

        await using var readiness = new Host();
        readiness.Readiness = new("trip", null, "optional", "confirmed", null, null, "http://insecure.test/entry", "suggested", null);
        readiness.Documents = [];
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "editor");
        await readiness.Render<ReadinessChecklist>(("Trip", trip));
        html = await readiness.Html<ReadinessChecklist>();
        Assert.Contains("No entry requirement has been recorded.", html);
        Assert.Contains("No source link has been recorded.", html);
        Assert.Contains("No travel document evidence has been recorded", html);
        readiness.ReadinessStatus = 200;
        readiness.DocumentsStatus = 500;
        readiness.Documents = [new("document", "document", "Synthetic document", null, "confirmed", null, null, "suggested", null)];
        await readiness.Invoke<ReadinessChecklist>("Revalidate");
        Assert.Contains("Synthetic mutation failure", await readiness.Html<ReadinessChecklist>());
        readiness.Set<ReadinessChecklist>("reference", null);
        readiness.Runtime.Calls.Clear();
        await readiness.Invoke<ReadinessChecklist>("Watch");
        Assert.IsFalse(readiness.Runtime.Calls.Any(call => call.Identifier == "Travel.watchReadiness"));
        readiness.Reference<ReadinessChecklist>("reference");
        readiness.Runtime.ThrowOn.Add("Travel.watchReadiness");
        await readiness.Invoke<ReadinessChecklist>("Watch");
        Assert.IsTrue(readiness.Runtime.Calls.Any(call => call.Identifier == "Travel.watchReadiness"));
        var accesses = new List<int>();
        await readiness.Render<ReadinessChecklist>(("Trip", trip), ("AccessDenied", EventCallback.Factory.Create<int>(new object(), (Action<int>)accesses.Add)));
        readiness.DocumentsStatus = 401;
        await readiness.Invoke<ReadinessChecklist>("Revalidate");
        Assert.AreEqual(401, accesses.Single());
        await readiness.Invoke<ReadinessChecklist>("DenyAccess", 403);
        Assert.HasCount(1, accesses);
        Assert.AreEqual("Sign in again to review readiness and protected documents.", ReadinessError(401, null));
        Assert.AreEqual("You do not have permission to review readiness and protected documents.", ReadinessError(403, null));
        Assert.AreEqual("Readiness and protected documents could not be loaded. Refresh to retry.", ReadinessError(200, null));
        Assert.AreEqual("Synthetic mutation failure", ReadinessError(503, "Synthetic mutation failure"));
    }

    [TestMethod]
    public async Task Reservation_save_covers_success_edit_denial_and_stale_trip()
    {
        await using var viewer = new Host();
        await viewer.Render<ReservationEditor>(("Trip", "trip"), ("Role", "viewer"));
        viewer.Set<ReservationEditor>("title", "Synthetic reservation");
        viewer.Set<ReservationEditor>("category", "hotel");
        var before = viewer.Mutations.Count;
        await viewer.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(before, viewer.Mutations.Count);

        await using var blank = new Host();
        await blank.Render<ReservationEditor>(("Trip", "trip"), ("Role", "owner"));
        blank.Set<ReservationEditor>("title", "Synthetic reservation");
        blank.Set<ReservationEditor>("category", " ");
        before = blank.Mutations.Count;
        await blank.Invoke<ReservationEditor>("Save");
        Assert.AreEqual(before, blank.Mutations.Count);

        await using var saved = new Host();
        await saved.Render<ReservationEditor>(("Trip", "trip"), ("Role", "owner"));
        saved.Set<ReservationEditor>("title", "Synthetic reservation");
        saved.Set<ReservationEditor>("category", "hotel");
        await saved.Invoke<ReservationEditor>("Save");
        Assert.Contains("Reservation metadata added", saved.Field<ReservationEditor, string>("notice"));

        saved.Set<ReservationEditor>("selected", Reservation() with { EditableStatus = false });
        saved.Set<ReservationEditor>("title", "Synthetic reservation");
        saved.Set<ReservationEditor>("category", "hotel");
        saved.Set<ReservationEditor>("status", "confirmed");
        await saved.Invoke<ReservationEditor>("Save");
        Assert.Contains("Reservation metadata saved", saved.Field<ReservationEditor, string>("notice"));
        Assert.IsTrue(!saved.Mutations[^1].Body.TryGetProperty("status", out var omitted) || omitted.ValueKind == JsonValueKind.Null);

        saved.Set<ReservationEditor>("selected", Reservation() with { EditableStatus = true });
        saved.Set<ReservationEditor>("title", "Synthetic reservation");
        saved.Set<ReservationEditor>("category", "hotel");
        saved.Set<ReservationEditor>("status", "confirmed");
        await saved.Invoke<ReservationEditor>("Save");
        Assert.AreEqual("confirmed", saved.Mutations[^1].Body.GetProperty("status").GetString());

        saved.MutationStatus = 500;
        saved.Set<ReservationEditor>("selected", null);
        saved.Set<ReservationEditor>("title", "Synthetic reservation");
        saved.Set<ReservationEditor>("category", "hotel");
        await saved.Invoke<ReservationEditor>("Save");
        Assert.Contains("Synthetic mutation failure", saved.Field<ReservationEditor, string>("notice"));

        await using var stale = new Host();
        await stale.Render<ReservationEditor>(("Trip", "trip"), ("Role", "editor"));
        stale.Set<ReservationEditor>("title", "Synthetic reservation");
        stale.Set<ReservationEditor>("category", "hotel");
        stale.BeforeRespond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post) stale.Parameter<ReservationEditor>("Trip", "other-trip");
            return Task.CompletedTask;
        };
        await stale.Invoke<ReservationEditor>("Save");
        Assert.IsTrue(stale.Field<ReservationEditor, bool>("busy"));
        Assert.IsNull(stale.Field<ReservationEditor, string?>("notice"));
    }

    [TestMethod]
    public async Task Readiness_loaders_cover_mismatch_denial_and_empty_success()
    {
        await using var host = new Host();
        var trip = new TripSummary("trip", "trip", "Synthetic trip", 1, "editor");
        await host.Render<ReadinessChecklist>(("Trip", trip));
        var generation = host.Field<ReadinessChecklist, int>("generation");
        var readiness = new TripReadiness("trip", null, "optional", "confirmed", null, null, null, "suggested", null);
        var document = new TravelDocument("document", "document", "Synthetic document", null, "confirmed", null, null, "suggested", null);

        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(200, readiness, null)), "other", generation);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(200, readiness, null)), "trip", generation + 1);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(200, readiness, null, AccessStatus: 403)), "trip", generation);
        Assert.IsTrue(host.Field<ReadinessChecklist, bool>("accessDenied"));
        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(401, null, "Synthetic denial")), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", true);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(500, null, "Synthetic failure")), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(200, null, null)), "trip", generation);
        Assert.IsNull(host.Field<ReadinessChecklist, TripReadiness>("readiness"));
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(403, null, "Synthetic denial")), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadReadiness", Task.FromResult(new ApiResult<TripReadiness>(200, readiness, null)), "trip", generation);
        Assert.IsNotNull(host.Field<ReadinessChecklist, TripReadiness>("readiness"));

        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(200, [document], null)), "other", generation);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(200, [document], null)), "trip", generation + 1);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(200, [document], null, AccessStatus: 404)), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(403, null, "Synthetic denial")), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", true);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(500, null, "Synthetic failure")), "trip", generation);
        host.Set<ReadinessChecklist>("accessDenied", false);
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(200, null, null)), "trip", generation);
        Assert.IsNull(host.Field<ReadinessChecklist, TravelDocument[]>("documents"));
        await host.Invoke<ReadinessChecklist>("LoadDocuments", Task.FromResult(new ApiResult<TravelDocument[]>(200, [document], null)), "trip", generation);
        Assert.IsNotNull(host.Field<ReadinessChecklist, TravelDocument[]>("documents"));
    }

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static string? ObjectLabel(string json) => (string?)typeof(Trip).GetMethod("ImportObjectLabel", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Element(json)]);
    private static string ImportValue(JsonElement? value, string fallback) => (string)typeof(Trip).GetMethod("ImportValue", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [value, fallback])!;
    private static string ChangeLabel(ImportChange change) => (string)typeof(Trip).GetMethod("ChangeLabel", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [change])!;
    private static string ChangeTimes(ImportChange change) => (string)typeof(Trip).GetMethod("ChangeTimes", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [change])!;
    private static string CandidateLabel(ImportCandidate candidate) => (string)typeof(Trip).GetMethod("CandidateLabel", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [candidate])!;
    private static string TripsRole(string role) => (string)typeof(Trips).GetMethod("NextRole", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [role])!;
    private static string ReadinessError(int status, string? error) => (string)typeof(ReadinessChecklist).GetMethod("ReadError", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [status, error])!;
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

    [TestMethod]
    public async Task Trip_access_denied_covers_stale_cleanup_disposed_probe_and_forget_skip()
    {
        static void BumpAuthorization(Host host)
        {
            var field = typeof(TravelApi).GetField("authorizationGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(host.Api, host.Api.AuthorizationGeneration + 1);
        }

        await using var cleaned = new Host();
        await cleaned.Render<Trip>(("Id", "trip"));
        var navigation = cleaned.Field<Trip, int>("navigationVersion");
        var refresh = cleaned.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await cleaned.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, cleaned.Api.AuthorizationGeneration));
        Assert.AreEqual(401, cleaned.Field<Trip, int>("status"));
        Assert.IsNull(cleaned.Field<Trip, string>("user"));

        await using var openCleanup = new Host();
        await openCleanup.Render<Trip>(("Id", "trip"));
        navigation = openCleanup.Field<Trip, int>("navigationVersion");
        refresh = openCleanup.Field<Trip, int>("refreshVersion");
        openCleanup.SessionStatus = 401;
        Assert.IsTrue(await openCleanup.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, null));
        Assert.IsNull(openCleanup.Field<Trip, TripSummary>("trip"));

        await using var doubled = new Host();
        await doubled.Render<Trip>(("Id", "trip"));
        navigation = doubled.Field<Trip, int>("navigationVersion");
        refresh = doubled.Field<Trip, int>("refreshVersion");
        doubled.SessionStatus = 401;
        var extra = false;
        doubled.Runtime.Pause = identifier =>
        {
            if (!extra && identifier == "Travel.clearPrivate") { extra = true; BumpAuthorization(doubled); }
            return Task.CompletedTask;
        };
        Assert.IsTrue(await doubled.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, doubled.Api.AuthorizationGeneration));
        Assert.IsNull(doubled.Field<Trip, TripSummary>("trip"));

        await using var mismatchedCleanup = new Host();
        await mismatchedCleanup.Render<Trip>(("Id", "trip"));
        navigation = mismatchedCleanup.Field<Trip, int>("navigationVersion");
        refresh = mismatchedCleanup.Field<Trip, int>("refreshVersion");
        mismatchedCleanup.SessionStatus = 401;
        extra = false;
        mismatchedCleanup.Runtime.Pause = identifier =>
        {
            if (!extra && identifier == "Travel.clearPrivate") { extra = true; BumpAuthorization(mismatchedCleanup); }
            return Task.CompletedTask;
        };
        Assert.IsTrue(await mismatchedCleanup.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, refresh, null));
        Assert.AreEqual(401, mismatchedCleanup.Field<Trip, int>("status"));

        await using var staleAuthorization = new Host();
        await staleAuthorization.Render<Trip>(("Id", "trip"));
        navigation = staleAuthorization.Field<Trip, int>("navigationVersion");
        refresh = staleAuthorization.Field<Trip, int>("refreshVersion");
        Assert.IsTrue(await staleAuthorization.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, staleAuthorization.Api.AuthorizationGeneration + 1));
        Assert.AreEqual("Synthetic trip", staleAuthorization.Field<Trip, TripSummary>("trip").Title);

        await using var refreshMoved = new Host();
        await refreshMoved.Render<Trip>(("Id", "trip"));
        navigation = refreshMoved.Field<Trip, int>("navigationVersion");
        refresh = refreshMoved.Field<Trip, int>("refreshVersion");
        refreshMoved.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                refreshMoved.Set<Trip>("refreshVersion", refreshMoved.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsTrue(await refreshMoved.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, refreshMoved.Api.AuthorizationGeneration + 1));
        Assert.AreEqual("Synthetic trip", refreshMoved.Field<Trip, TripSummary>("trip").Title);

        await using var generationMoved = new Host();
        await generationMoved.Render<Trip>(("Id", "trip"));
        navigation = generationMoved.Field<Trip, int>("navigationVersion");
        refresh = generationMoved.Field<Trip, int>("refreshVersion");
        var cleared = false;
        generationMoved.BeforeRespond = (request, _) =>
        {
            if (cleared || request.RequestUri!.AbsolutePath != "/api/v1/auth/session") return Task.CompletedTask;
            cleared = true;
            return generationMoved.Api.ClearPrivateAsync();
        };
        Assert.IsTrue(await generationMoved.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, generationMoved.Api.AuthorizationGeneration + 1));

        await using var revokedSession = new Host();
        await revokedSession.Render<Trip>(("Id", "trip"));
        navigation = revokedSession.Field<Trip, int>("navigationVersion");
        refresh = revokedSession.Field<Trip, int>("refreshVersion");
        revokedSession.SessionStatus = 401;
        Assert.IsTrue(await revokedSession.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, revokedSession.Api.AuthorizationGeneration + 1));
        Assert.IsNull(revokedSession.Field<Trip, TripSummary>("trip"));

        await using var movedDuringClear = new Host();
        await movedDuringClear.Render<Trip>(("Id", "trip"));
        navigation = movedDuringClear.Field<Trip, int>("navigationVersion");
        refresh = movedDuringClear.Field<Trip, int>("refreshVersion");
        movedDuringClear.SessionStatus = 401;
        movedDuringClear.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.clearPrivate")
                movedDuringClear.Set<Trip>("navigationVersion", movedDuringClear.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsTrue(await movedDuringClear.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, true, refresh, movedDuringClear.Api.AuthorizationGeneration + 1));
        Assert.AreEqual("Synthetic trip", movedDuringClear.Field<Trip, TripSummary>("trip").Title);

        await using var disposedProbe = new Host();
        await disposedProbe.Render<Trip>(("Id", "trip"));
        navigation = disposedProbe.Field<Trip, int>("navigationVersion");
        disposedProbe.Set<Trip>("disposed", true);
        var shifted = false;
        disposedProbe.SessionStatus = 401;
        disposedProbe.BeforeRespond = (request, _) =>
        {
            if (!shifted && request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
            {
                shifted = true;
                return disposedProbe.Api.ClearPrivateAsync();
            }
            return Task.CompletedTask;
        };
        Assert.IsTrue(await disposedProbe.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, null, null));

        await using var disposedClear = new Host();
        await disposedClear.Render<Trip>(("Id", "trip"));
        navigation = disposedClear.Field<Trip, int>("navigationVersion");
        disposedClear.Set<Trip>("disposed", true);
        disposedClear.SessionStatus = 401;
        Assert.IsTrue(await disposedClear.Result<Trip, bool>("AccessDenied", "trip", 401, navigation, false, null, null));
        Assert.IsTrue(disposedClear.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));

        await using var loopDisposed = new Host();
        await loopDisposed.Render<Trip>(("Id", "trip"));
        loopDisposed.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session") loopDisposed.Set<Trip>("disposed", true);
            return Task.CompletedTask;
        };
        Assert.IsTrue(await loopDisposed.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, null, null));

        await using var loopNavigation = new Host();
        await loopNavigation.Render<Trip>(("Id", "trip"));
        var navigated = false;
        loopNavigation.BeforeRespond = (request, _) =>
        {
            if (!navigated && request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
            {
                navigated = true;
                loopNavigation.Set<Trip>("navigationVersion", loopNavigation.Field<Trip, int>("navigationVersion") + 1);
            }
            return Task.CompletedTask;
        };
        Assert.IsTrue(await loopNavigation.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, null, null));
        Assert.AreEqual("Synthetic trip", loopNavigation.Field<Trip, TripSummary>("trip").Title);

        await using var changedUser = new Host();
        await changedUser.Render<Trip>(("Id", "trip"));
        changedUser.Set<Trip>("user", "previous-user");
        Assert.IsTrue(await changedUser.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, null, null));
        Assert.AreEqual("synthetic-user", changedUser.Field<Trip, string>("user"));

        await using var anonymousSession = new Host();
        await anonymousSession.Render<Trip>(("Id", "trip"));
        anonymousSession.SessionStatus = 500;
        Assert.IsTrue(await anonymousSession.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, null, null));
        Assert.AreEqual("Synthetic trip", anonymousSession.Field<Trip, TripSummary>("trip").Title);

        await using var clearFailed = new Host();
        await clearFailed.Render<Trip>(("Id", "trip"));
        clearFailed.SessionStatus = 401;
        var attempts = 0;
        clearFailed.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/auth/session") return Task.CompletedTask;
            attempts++;
            if (attempts == 1) return clearFailed.Api.ClearPrivateAsync();
            clearFailed.Set<Trip>("disposed", true);
            return Task.CompletedTask;
        };
        Assert.IsTrue(await clearFailed.Result<Trip, bool>("AccessDenied", "trip", 401, -1, false, null, null));

        await using var otherTrip = new Host();
        await otherTrip.Render<Trip>(("Id", "trip"));
        otherTrip.Runtime.Calls.Clear();
        Assert.IsTrue(await otherTrip.Result<Trip, bool>("AccessDenied", "other-trip", 404, -1, false, null, null));
        Assert.AreEqual("other-trip", otherTrip.Runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
        Assert.AreEqual("Synthetic trip", otherTrip.Field<Trip, TripSummary>("trip").Title);
    }

    [TestMethod]
    public async Task Trip_refresh_archive_covers_mismatch_restore_and_null_entries()
    {
        await using var mismatched = new Host();
        await mismatched.Render<Trip>(("Id", "trip"));
        var version = mismatched.Field<Trip, int>("refreshVersion");
        Assert.IsFalse(await mismatched.Result<Trip, bool>("RefreshArchiveEntries", "other-trip", version));
        Assert.IsFalse(await mismatched.Result<Trip, bool>("RefreshArchiveEntries", "trip", version + 3));
        mismatched.Set<Trip>("disposed", true);
        Assert.IsFalse(await mismatched.Result<Trip, bool>("RefreshArchiveEntries", "trip", version));

        await using var missingTrip = new Host();
        await missingTrip.Render<Trip>(("Id", "trip"));
        version = missingTrip.Field<Trip, int>("refreshVersion");
        missingTrip.Set<Trip>("trip", null);
        Assert.IsTrue(await missingTrip.Result<Trip, bool>("RefreshArchiveEntries", "trip", version));
        Assert.IsNotNull(missingTrip.Field<Trip, ArchiveEntry[]>("archiveMemories"));

        await using var deniedMemories = new Host { MemoriesStatus = 401 };
        await deniedMemories.Render<Trip>(("Id", "trip"));
        Assert.IsFalse(await deniedMemories.Result<Trip, bool>("RefreshArchiveEntries", "trip", deniedMemories.Field<Trip, int>("refreshVersion")));

        await using var staleMemories = new Host();
        await staleMemories.Render<Trip>(("Id", "trip"));
        staleMemories.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/memories"))
                staleMemories.Set<Trip>("refreshVersion", staleMemories.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleMemories.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleMemories.Field<Trip, int>("refreshVersion")));

        await using var deniedLessons = new Host { LessonsStatus = 401 };
        await deniedLessons.Render<Trip>(("Id", "trip"));
        Assert.IsFalse(await deniedLessons.Result<Trip, bool>("RefreshArchiveEntries", "trip", deniedLessons.Field<Trip, int>("refreshVersion")));

        await using var staleLessons = new Host();
        await staleLessons.Render<Trip>(("Id", "trip"));
        staleLessons.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/lessons"))
                staleLessons.Set<Trip>("refreshVersion", staleLessons.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleLessons.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleLessons.Field<Trip, int>("refreshVersion")));

        await using var deniedRestore = new Host();
        await deniedRestore.Render<Trip>(("Id", "trip"));
        deniedRestore.MemoriesStatus = 409;
        deniedRestore.ParentStatus = 401;
        deniedRestore.SessionStatus = 401;
        deniedRestore.Set<Trip>("trip", deniedRestore.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        Assert.IsFalse(await deniedRestore.Result<Trip, bool>("RefreshArchiveEntries", "trip", deniedRestore.Field<Trip, int>("refreshVersion")));
        Assert.IsNull(deniedRestore.Field<Trip, TripSummary>("trip"));

        await using var staleRestore = new Host { MemoriesStatus = 409 };
        await staleRestore.Render<Trip>(("Id", "trip"));
        staleRestore.Set<Trip>("trip", staleRestore.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        staleRestore.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip")
                staleRestore.Set<Trip>("refreshVersion", staleRestore.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleRestore.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleRestore.Field<Trip, int>("refreshVersion")));

        await using var restoredMemories = new Host { MemoriesStatus = 409 };
        await restoredMemories.Render<Trip>(("Id", "trip"));
        restoredMemories.Set<Trip>("trip", restoredMemories.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        var memoryReads = 0;
        restoredMemories.BeforeRespond = (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/memories")) return Task.CompletedTask;
            memoryReads++;
            if (memoryReads == 2) restoredMemories.MemoriesStatus = 401;
            return Task.CompletedTask;
        };
        Assert.IsFalse(await restoredMemories.Result<Trip, bool>("RefreshArchiveEntries", "trip", restoredMemories.Field<Trip, int>("refreshVersion")));
        Assert.IsTrue(memoryReads >= 2);

        await using var staleRestoredMemories = new Host { MemoriesStatus = 409 };
        await staleRestoredMemories.Render<Trip>(("Id", "trip"));
        staleRestoredMemories.Set<Trip>("trip", staleRestoredMemories.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        memoryReads = 0;
        staleRestoredMemories.BeforeRespond = (request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/memories")) return Task.CompletedTask;
            memoryReads++;
            if (memoryReads == 2) staleRestoredMemories.Set<Trip>("refreshVersion", staleRestoredMemories.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleRestoredMemories.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleRestoredMemories.Field<Trip, int>("refreshVersion")));

        await using var restoredLessons = new Host { MemoriesStatus = 409 };
        await restoredLessons.Render<Trip>(("Id", "trip"));
        restoredLessons.Set<Trip>("trip", restoredLessons.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        var lessonReads = 0;
        restoredLessons.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip") restoredLessons.MemoriesStatus = 200;
            if (!request.RequestUri.AbsolutePath.EndsWith("/lessons")) return Task.CompletedTask;
            lessonReads++;
            if (lessonReads == 2) restoredLessons.LessonsStatus = 401;
            return Task.CompletedTask;
        };
        Assert.IsFalse(await restoredLessons.Result<Trip, bool>("RefreshArchiveEntries", "trip", restoredLessons.Field<Trip, int>("refreshVersion")));
        Assert.IsTrue(lessonReads >= 2);

        await using var staleRestoredLessons = new Host { MemoriesStatus = 409 };
        await staleRestoredLessons.Render<Trip>(("Id", "trip"));
        staleRestoredLessons.Set<Trip>("trip", staleRestoredLessons.Field<Trip, TripSummary>("trip") with { ArchivedAt = "2027-04-02T00:00:00Z" });
        lessonReads = 0;
        staleRestoredLessons.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip") staleRestoredLessons.MemoriesStatus = 200;
            if (!request.RequestUri.AbsolutePath.EndsWith("/lessons")) return Task.CompletedTask;
            lessonReads++;
            if (lessonReads == 2) staleRestoredLessons.Set<Trip>("refreshVersion", staleRestoredLessons.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleRestoredLessons.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleRestoredLessons.Field<Trip, int>("refreshVersion")));

        await using var missingParent = new Host();
        await missingParent.Render<Trip>(("Id", "trip"));
        missingParent.MemoriesStatus = 404;
        missingParent.ParentStatus = 401;
        missingParent.SessionStatus = 401;
        Assert.IsFalse(await missingParent.Result<Trip, bool>("RefreshArchiveEntries", "trip", missingParent.Field<Trip, int>("refreshVersion")));

        await using var staleMissing = new Host { MemoriesStatus = 404 };
        await staleMissing.Render<Trip>(("Id", "trip"));
        staleMissing.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip")
                staleMissing.Set<Trip>("refreshVersion", staleMissing.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        Assert.IsFalse(await staleMissing.Result<Trip, bool>("RefreshArchiveEntries", "trip", staleMissing.Field<Trip, int>("refreshVersion")));

        await using var nullEntries = new Host();
        await nullEntries.Render<Trip>(("Id", "trip"));
        nullEntries.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/memories") ? """{"memories":null}"""
            : request.RequestUri.AbsolutePath.EndsWith("/lessons") ? """{"lessons":[{"id":"lesson","kind":"lesson","title":"Synthetic lesson","body":"Synthetic body"}]}""" : null;
        Assert.IsTrue(await nullEntries.Result<Trip, bool>("RefreshArchiveEntries", "trip", nullEntries.Field<Trip, int>("refreshVersion")));
        Assert.AreEqual("Memories and lessons could not be loaded. Please try again.", nullEntries.Field<Trip, string>("archiveError"));

        await using var nullLessons = new Host();
        await nullLessons.Render<Trip>(("Id", "trip"));
        nullLessons.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/memories")
            ? """{"memories":[{"id":"memory","kind":"memory","title":"Synthetic memory","body":"Synthetic body"}]}"""
            : request.RequestUri.AbsolutePath.EndsWith("/lessons") ? """{"lessons":null}""" : null;
        Assert.IsTrue(await nullLessons.Result<Trip, bool>("RefreshArchiveEntries", "trip", nullLessons.Field<Trip, int>("refreshVersion")));
        Assert.AreEqual("Memories and lessons could not be loaded. Please try again.", nullLessons.Field<Trip, string>("archiveError"));

        await using var cached = new Host { ItineraryStatus = 0 };
        await cached.Render<Trip>(("Id", "trip"));
        cached.Set<Trip>("itineraryDetails", Array.Empty<ItineraryEntry>());
        cached.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        var kept = cached.Field<Trip, ItineraryEntry[]>("itineraryDetails");
        await cached.Invoke<Trip>("Refresh");
        Assert.AreSame(kept, cached.Field<Trip, ItineraryEntry[]>("itineraryDetails"));

        await using var uncached = new Host { ItineraryStatus = 0 };
        await uncached.Render<Trip>(("Id", "trip"));
        uncached.Set<Trip>("itineraryDetails", null);
        await uncached.Invoke<Trip>("Refresh");
        Assert.IsNull(uncached.Field<Trip, OfflineItinerary>("itinerary"));

        await using var archiveStopped = new Host();
        await archiveStopped.Render<Trip>(("Id", "trip"));
        archiveStopped.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/memories"))
                archiveStopped.Set<Trip>("refreshVersion", archiveStopped.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        var previousMessages = archiveStopped.Field<Trip, CollaborationMessages>("messages");
        await archiveStopped.Invoke<Trip>("Refresh");
        Assert.AreSame(previousMessages, archiveStopped.Field<Trip, CollaborationMessages>("messages"));

        await using var staleMessages = new Host();
        await staleMessages.Render<Trip>(("Id", "trip"));
        staleMessages.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/messages"))
                staleMessages.Set<Trip>("refreshVersion", staleMessages.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        previousMessages = staleMessages.Field<Trip, CollaborationMessages>("messages");
        await staleMessages.Invoke<Trip>("Refresh");
        Assert.AreSame(previousMessages, staleMessages.Field<Trip, CollaborationMessages>("messages"));

        await using var staleHistory = new Host();
        await staleHistory.Render<Trip>(("Id", "trip"));
        staleHistory.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/history"))
                staleHistory.Set<Trip>("refreshVersion", staleHistory.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        var previousHistory = staleHistory.Field<Trip, CollaborationHistory>("history");
        await staleHistory.Invoke<Trip>("Refresh");
        Assert.AreSame(previousHistory, staleHistory.Field<Trip, CollaborationHistory>("history"));

        await using var deniedConflicts = new Host();
        await deniedConflicts.Render<Trip>(("Id", "trip"));
        deniedConflicts.ConflictsStatus = 401;
        deniedConflicts.SessionStatus = 401;
        await deniedConflicts.Invoke<Trip>("Refresh");
        Assert.AreEqual(401, deniedConflicts.Field<Trip, int>("status"));
    }

    [TestMethod]
    public async Task Trip_parameter_reload_covers_generation_owner_and_offline_cache()
    {
        await using var unavailable = new Host { SessionStatus = 500 };
        await unavailable.Render<Trip>(("Id", "trip"));
        await unavailable.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsNull(unavailable.Field<Trip, string>("user"));

        await using var navigated = new Host();
        await navigated.Render<Trip>(("Id", "trip"));
        navigated.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                navigated.Set<Trip>("navigationVersion", navigated.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await navigated.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsTrue(navigated.Field<Trip, bool>("loading"));

        await using var replaced = new Host();
        await replaced.Render<Trip>(("Id", "trip"));
        replaced.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip") replaced.SetProperty<Trip>("Id", "other-trip");
            return Task.CompletedTask;
        };
        await replaced.Invoke<Trip>("OnParametersSetAsync");
        Assert.AreEqual("other-trip", typeof(Trip).GetProperty("Id")!.GetValue(TripPage(replaced)));
        Assert.IsTrue(replaced.Field<Trip, bool>("loading"));

        await using var generation = new Host();
        await generation.Render<Trip>(("Id", "trip"));
        generation.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip")
                generation.Set<Trip>("pageGeneration", generation.Field<Trip, int>("pageGeneration") + 1);
            return Task.CompletedTask;
        };
        await generation.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsTrue(generation.Field<Trip, bool>("loading"));

        await using var version = new Host();
        await version.Render<Trip>(("Id", "trip"));
        version.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip")
                version.Set<Trip>("refreshVersion", version.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await version.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsTrue(version.Field<Trip, bool>("loading"));

        await using var untitled = new Host();
        await untitled.Render<Trip>(("Id", "trip"));
        untitled.Set<Trip>("title", "Synthetic edited title");
        untitled.Set<Trip>("titleBase", "Synthetic base");
        untitled.Set<Trip>("titleTrip", "trip");
        untitled.Set<Trip>("titleRevision", null);
        await untitled.Invoke<Trip>("OnParametersSetAsync");
        Assert.AreEqual(1, untitled.Field<Trip, long?>("titleRevision"));
        Assert.AreEqual("Synthetic edited title", untitled.Field<Trip, string>("title"));

        await using var titled = new Host();
        await titled.Render<Trip>(("Id", "trip"));
        titled.Set<Trip>("title", "Synthetic edited title");
        titled.Set<Trip>("titleBase", "Synthetic base");
        titled.Set<Trip>("titleTrip", "trip");
        titled.Set<Trip>("titleRevision", 4L);
        await titled.Invoke<Trip>("OnParametersSetAsync");
        Assert.AreEqual(4, titled.Field<Trip, long?>("titleRevision"));

        await using var missing = new Host { ParentStatus = 500 };
        await missing.Render<Trip>(("Id", "trip"));
        await missing.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsNull(missing.Field<Trip, TripSummary>("trip"));
        Assert.AreEqual(500, missing.Field<Trip, int>("status"));

        await using var cachedDenied = new Host();
        cachedDenied.Runtime.OfflineEnabled = true;
        cachedDenied.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? 0 : null;
        cachedDenied.ItineraryStatus = 401;
        await cachedDenied.Render<Trip>(("Id", "trip"));
        Assert.AreEqual("Travel could not load this trip. Please try again.", cachedDenied.Field<Trip, string>("message"));
        Assert.IsFalse(cachedDenied.Field<Trip, bool>("loading"));

        await using var cachedStale = new Host();
        cachedStale.Runtime.OfflineEnabled = true;
        cachedStale.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" ? 0 : null;
        cachedStale.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/itinerary"))
                cachedStale.Set<Trip>("refreshVersion", cachedStale.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await cachedStale.Render<Trip>(("Id", "trip"));
        Assert.AreEqual(0, cachedStale.Field<Trip, int>("status"));
        Assert.IsTrue(cachedStale.Field<Trip, bool>("loading"));

        await using var ownerDenied = new Host { TripRole = "owner" };
        await ownerDenied.Render<Trip>(("Id", "trip"));
        ownerDenied.Set<Trip>("importUserId", ownerDenied.Field<Trip, string>("user"));
        ownerDenied.Set<Trip>("importErrorStatus", 401);
        ownerDenied.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/conflicts"))
                ownerDenied.Set<Trip>("pageGeneration", ownerDenied.Field<Trip, int>("pageGeneration") + 1);
            return Task.CompletedTask;
        };
        var before = ownerDenied.Requests.Count;
        await ownerDenied.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsFalse(ownerDenied.Requests.Skip(before).Any(path => path.Contains("/imports/capability", StringComparison.Ordinal)));
        Assert.IsTrue(ownerDenied.Field<Trip, bool>("loading"));

        await using var ownerForbidden = new Host { TripRole = "owner" };
        await ownerForbidden.Render<Trip>(("Id", "trip"));
        ownerForbidden.Set<Trip>("importUserId", ownerForbidden.Field<Trip, string>("user"));
        ownerForbidden.Set<Trip>("importErrorStatus", 403);
        ownerForbidden.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/conflicts")) ownerForbidden.SetProperty<Trip>("Id", "other-trip");
            return Task.CompletedTask;
        };
        before = ownerForbidden.Requests.Count;
        await ownerForbidden.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsFalse(ownerForbidden.Requests.Skip(before).Any(path => path.Contains("/imports/capability", StringComparison.Ordinal)));

        await using var ownerNavigated = new Host { TripRole = "owner" };
        await ownerNavigated.Render<Trip>(("Id", "trip"));
        ownerNavigated.Set<Trip>("importUserId", ownerNavigated.Field<Trip, string>("user"));
        ownerNavigated.Set<Trip>("importErrorStatus", 0);
        ownerNavigated.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/conflicts"))
                ownerNavigated.Set<Trip>("navigationVersion", ownerNavigated.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await ownerNavigated.Invoke<Trip>("OnParametersSetAsync");
        Assert.IsTrue(ownerNavigated.Field<Trip, bool>("loading"));
    }

    [TestMethod]
    public async Task Trip_send_edit_replay_opt_in_and_import_cover_stale_results()
    {
        await using var blankOffline = new Host();
        await blankOffline.Render<Trip>(("Id", "trip"));
        blankOffline.Set<Trip>("offline", null);
        blankOffline.Set<Trip>("body", "Synthetic message");
        await blankOffline.Invoke<Trip>("Send");
        Assert.AreEqual("Shared change saved.", blankOffline.Field<Trip, string>("notice"));
        blankOffline.Set<Trip>("title", "Synthetic title");
        await blankOffline.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Trip title saved.", blankOffline.Field<Trip, string>("notice"));

        await using var missingEdit = new Host { MutationStatus = 404, ParentStatus = 401 };
        await missingEdit.Render<Trip>(("Id", "trip"));
        missingEdit.SessionStatus = 401;
        missingEdit.Set<Trip>("body", "Synthetic message");
        missingEdit.Set<Trip>("editing", "message");
        missingEdit.Set<Trip>("editingTrip", "trip");
        missingEdit.Set<Trip>("editRevision", 1);
        await missingEdit.Invoke<Trip>("Send");
        Assert.AreEqual(401, missingEdit.Field<Trip, int>("status"));

        await using var staleEdit = new Host { MutationStatus = 404 };
        await staleEdit.Render<Trip>(("Id", "trip"));
        staleEdit.Set<Trip>("body", "Synthetic message");
        staleEdit.Set<Trip>("editing", "message");
        staleEdit.Set<Trip>("editingTrip", "trip");
        staleEdit.Set<Trip>("editRevision", 1);
        staleEdit.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip")
                staleEdit.Set<Trip>("navigationVersion", staleEdit.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleEdit.Invoke<Trip>("Send");
        Assert.IsNull(staleEdit.Field<Trip, string>("notice"));
        Assert.IsTrue(staleEdit.Field<Trip, bool>("busy"));

        await using var staleAfterParent = new Host { MutationStatus = 404 };
        await staleAfterParent.Render<Trip>(("Id", "trip"));
        staleAfterParent.Set<Trip>("body", "Synthetic message");
        staleAfterParent.Set<Trip>("editing", "message");
        staleAfterParent.Set<Trip>("editingTrip", "trip");
        staleAfterParent.Set<Trip>("editRevision", 1);
        staleAfterParent.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                staleAfterParent.Set<Trip>("navigationVersion", staleAfterParent.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleAfterParent.Invoke<Trip>("Send");
        Assert.AreEqual("This message is no longer available. Refresh before editing.", staleAfterParent.Field<Trip, string>("notice"));
        Assert.IsTrue(staleAfterParent.Field<Trip, bool>("busy"));

        await using var deniedSend = new Host { MutationStatus = 401 };
        await deniedSend.Render<Trip>(("Id", "trip"));
        deniedSend.SessionStatus = 401;
        deniedSend.Set<Trip>("body", "Synthetic message");
        deniedSend.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                deniedSend.Set<Trip>("navigationVersion", deniedSend.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await deniedSend.Invoke<Trip>("Send");
        Assert.IsTrue(deniedSend.Field<Trip, bool>("busy"));

        await using var staleQueue = new Host { MutationStatus = 0 };
        staleQueue.Runtime.OfflineEnabled = true;
        await staleQueue.Render<Trip>(("Id", "trip"));
        staleQueue.Set<Trip>("offline", new OfflineState(true, 0, false));
        staleQueue.Set<Trip>("body", "Synthetic queued message");
        staleQueue.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.enqueue")
                staleQueue.Set<Trip>("navigationVersion", staleQueue.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleQueue.Invoke<Trip>("Send");
        Assert.IsNull(staleQueue.Field<Trip, string>("notice"));

        await using var staleSaved = new Host();
        await staleSaved.Render<Trip>(("Id", "trip"));
        staleSaved.Set<Trip>("body", "Synthetic message");
        staleSaved.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                staleSaved.Set<Trip>("navigationVersion", staleSaved.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleSaved.Invoke<Trip>("Send");
        Assert.AreEqual("Shared change saved.", staleSaved.Field<Trip, string>("notice"));
        Assert.IsTrue(staleSaved.Field<Trip, bool>("busy"));

        await using var deniedTitle = new Host { MutationStatus = 401 };
        await deniedTitle.Render<Trip>(("Id", "trip"));
        deniedTitle.SessionStatus = 401;
        deniedTitle.Set<Trip>("title", "Synthetic title");
        deniedTitle.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                deniedTitle.Set<Trip>("navigationVersion", deniedTitle.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await deniedTitle.Invoke<Trip>("EditTrip");
        Assert.IsTrue(deniedTitle.Field<Trip, bool>("busy"));

        await using var removedConsent = new Host { MutationStatus = 0 };
        removedConsent.Runtime.OfflineEnabled = true;
        await removedConsent.Render<Trip>(("Id", "trip"));
        removedConsent.Set<Trip>("offline", new OfflineState(true, 0, false));
        removedConsent.Set<Trip>("title", "Synthetic queued title");
        removedConsent.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState") removedConsent.Runtime.OfflineEnabled = false;
            if (identifier == "Travel.enqueue")
                removedConsent.Set<Trip>("navigationVersion", removedConsent.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await removedConsent.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Offline data was removed; this change was not queued.", removedConsent.Field<Trip, string>("notice"));

        await using var failedQueue = new Host { MutationStatus = 0 };
        failedQueue.Runtime.OfflineEnabled = true;
        failedQueue.Runtime.EnqueueFails = true;
        await failedQueue.Render<Trip>(("Id", "trip"));
        failedQueue.Set<Trip>("offline", new OfflineState(true, 0, false));
        failedQueue.Set<Trip>("title", "Synthetic queued title");
        failedQueue.Set<Trip>("titleRevision", null);
        failedQueue.Set<Trip>("trip", failedQueue.Field<Trip, TripSummary>("trip") with { Revision = null });
        await failedQueue.Invoke<Trip>("EditTrip");
        Assert.AreEqual("The change could not be queued.", failedQueue.Field<Trip, string>("notice"));

        await using var staleTitle = new Host();
        await staleTitle.Render<Trip>(("Id", "trip"));
        staleTitle.Set<Trip>("title", "Synthetic title");
        staleTitle.BeforeRespond = (request, _) =>
        {
            if (request.Method == HttpMethod.Patch)
                staleTitle.Set<Trip>("navigationVersion", staleTitle.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleTitle.Invoke<Trip>("EditTrip");
        Assert.IsNull(staleTitle.Field<Trip, string>("notice"));

        await using var nullTitle = new Host();
        await nullTitle.Render<Trip>(("Id", "trip"));
        nullTitle.Set<Trip>("title", "Synthetic title");
        nullTitle.BodyOverride = request => request.Method == HttpMethod.Patch ? """{"id":"trip","role":"editor"}""" : null;
        await nullTitle.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Synthetic trip", nullTitle.Field<Trip, TripSummary>("trip").Title);
        Assert.AreEqual("Trip title saved.", nullTitle.Field<Trip, string>("notice"));

        await using var emptyTitle = new Host();
        await emptyTitle.Render<Trip>(("Id", "trip"));
        emptyTitle.Set<Trip>("title", "Synthetic title");
        emptyTitle.BodyOverride = request => request.Method == HttpMethod.Patch ? "null" : null;
        await emptyTitle.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Trip title saved.", emptyTitle.Field<Trip, string>("notice"));

        await using var staleTitleState = new Host();
        await staleTitleState.Render<Trip>(("Id", "trip"));
        staleTitleState.Set<Trip>("title", "Synthetic title");
        staleTitleState.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                staleTitleState.Set<Trip>("navigationVersion", staleTitleState.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await staleTitleState.Invoke<Trip>("EditTrip");
        Assert.AreEqual("Trip title saved.", staleTitleState.Field<Trip, string>("notice"));
        Assert.IsTrue(staleTitleState.Field<Trip, bool>("busy"));

        await using var replayDenied = new Host { MutationStatus = 404, ParentStatus = 404 };
        replayDenied.Runtime.OfflineEnabled = true;
        replayDenied.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        replayDenied.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && replayDenied.Requests.Count(path => path == "/api/v1/trips/trip") >= 3 ? 401 : null;
        await replayDenied.Render<Trip>(("Id", "trip"));
        replayDenied.SessionStatus = 401;
        await replayDenied.Invoke<Trip>("Replay");
        Assert.AreEqual(401, replayDenied.Field<Trip, int>("status"));

        await using var replayStale = new Host { MutationStatus = 404, ParentStatus = 404 };
        replayStale.Runtime.OfflineEnabled = true;
        replayStale.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        replayStale.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && replayStale.Requests.Count(path => path == "/api/v1/trips/trip") >= 3 ? 200 : null;
        replayStale.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && replayStale.Requests.Count(path => path == "/api/v1/trips/trip") >= 2)
                replayStale.Set<Trip>("refreshVersion", replayStale.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await replayStale.Render<Trip>(("Id", "trip"));
        await replayStale.Invoke<Trip>("Replay");
        Assert.IsNull(replayStale.Field<Trip, string>("notice"));

        await using var replayParent = new Host { MutationStatus = 404, ParentStatus = 404 };
        replayParent.Runtime.OfflineEnabled = true;
        replayParent.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        replayParent.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && replayParent.Requests.Count(path => path == "/api/v1/trips/trip") >= 3 ? 200 : null;
        await replayParent.Render<Trip>(("Id", "trip"));
        await replayParent.Invoke<Trip>("Replay");
        Assert.AreEqual("A queued message edit is no longer available. Refresh before retrying.", replayParent.Field<Trip, string>("notice"));

        await using var replayUnavailable = new Host { MutationStatus = 404, ParentStatus = 404 };
        replayUnavailable.Runtime.OfflineEnabled = true;
        replayUnavailable.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        replayUnavailable.StatusOverride = request => request.RequestUri!.AbsolutePath == "/api/v1/trips/trip" && replayUnavailable.Requests.Count(path => path == "/api/v1/trips/trip") >= 3 ? 500 : null;
        await replayUnavailable.Render<Trip>(("Id", "trip"));
        await replayUnavailable.Invoke<Trip>("Replay");
        Assert.AreEqual("No changes were replayed; reconnect and try again.", replayUnavailable.Field<Trip, string>("notice"));

        await using var replayMoved = new Host { MutationStatus = 404, ParentStatus = 403 };
        replayMoved.Runtime.OfflineEnabled = true;
        replayMoved.Runtime.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)];
        replayMoved.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                replayMoved.Set<Trip>("refreshVersion", replayMoved.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await replayMoved.Render<Trip>(("Id", "trip"));
        await replayMoved.Invoke<Trip>("Replay");
        Assert.AreEqual("Access changed; queued changes were not replayed.", replayMoved.Field<Trip, string>("notice"));

        await using var replayUnauthorized = new Host { MutationStatus = 401 };
        replayUnauthorized.Runtime.OfflineEnabled = true;
        replayUnauthorized.Runtime.Queue = [new("message", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic message" }), false)];
        replayUnauthorized.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                replayUnauthorized.Set<Trip>("navigationVersion", replayUnauthorized.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await replayUnauthorized.Render<Trip>(("Id", "trip"));
        replayUnauthorized.SessionStatus = 401;
        replayUnauthorized.Set<Trip>("busy", true);
        await replayUnauthorized.Invoke<Trip>("Replay");
        Assert.IsTrue(replayUnauthorized.Field<Trip, bool>("busy"));

        await using var replayCurrent = new Host();
        replayCurrent.Runtime.OfflineEnabled = true;
        replayCurrent.Runtime.Queue = [new("message", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic message" }), false)];
        replayCurrent.BeforeRespond = (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
                replayCurrent.Set<Trip>("navigationVersion", replayCurrent.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await replayCurrent.Render<Trip>(("Id", "trip"));
        await replayCurrent.Invoke<Trip>("Replay");
        Assert.IsNull(replayCurrent.Field<Trip, string>("notice"));

        await using var replayOffline = new Host();
        replayOffline.Runtime.OfflineEnabled = true;
        replayOffline.Runtime.Queue = [new("message", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic message" }), false)];
        replayOffline.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.offlineState")
                replayOffline.Set<Trip>("navigationVersion", replayOffline.Field<Trip, int>("navigationVersion") + 1);
            return Task.CompletedTask;
        };
        await replayOffline.Render<Trip>(("Id", "trip"));
        await replayOffline.Invoke<Trip>("Replay");
        Assert.AreEqual("Queued changes replayed.", replayOffline.Field<Trip, string>("notice"));

        await using var anonymousOptIn = new Host();
        await anonymousOptIn.Render<Trip>(("Id", "trip"));
        anonymousOptIn.Set<Trip>("user", null);
        await anonymousOptIn.Invoke<Trip>("OptIn");
        Assert.AreEqual("Offline storage is unavailable or the itinerary could not be loaded.", anonymousOptIn.Field<Trip, string>("notice"));
        Assert.IsFalse(anonymousOptIn.Field<Trip, bool>("busy"));

        await using var optedIn = new Host();
        optedIn.Runtime.OfflineEnabled = true;
        optedIn.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        await optedIn.Render<Trip>(("Id", "trip"));
        await optedIn.Invoke<Trip>("OptIn");
        Assert.AreEqual("Itinerary saved for offline use.", optedIn.Field<Trip, string>("notice"));
        Assert.IsTrue(optedIn.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));

        await using var staleOptIn = new Host();
        staleOptIn.Runtime.OfflineEnabled = true;
        staleOptIn.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        staleOptIn.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.saveItinerary")
                staleOptIn.Set<Trip>("refreshVersion", staleOptIn.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await staleOptIn.Render<Trip>(("Id", "trip"));
        await staleOptIn.Invoke<Trip>("OptIn");
        Assert.IsNull(staleOptIn.Field<Trip, string>("notice"));

        await using var deniedOptIn = new Host();
        deniedOptIn.Runtime.OfflineEnabled = true;
        deniedOptIn.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        deniedOptIn.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.saveItinerary") deniedOptIn.ItineraryStatus = 401;
            return Task.CompletedTask;
        };
        await deniedOptIn.Render<Trip>(("Id", "trip"));
        deniedOptIn.SessionStatus = 401;
        await deniedOptIn.Invoke<Trip>("OptIn");
        Assert.AreEqual(401, deniedOptIn.Field<Trip, int>("status"));

        await using var staleItinerary = new Host();
        staleItinerary.Runtime.OfflineEnabled = true;
        staleItinerary.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        var itineraryReads = 0;
        staleItinerary.BeforeRespond = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/itinerary") && request.Method == HttpMethod.Get && ++itineraryReads == 2)
                staleItinerary.Set<Trip>("refreshVersion", staleItinerary.Field<Trip, int>("refreshVersion") + 1);
            return Task.CompletedTask;
        };
        await staleItinerary.Render<Trip>(("Id", "trip"));
        await staleItinerary.Invoke<Trip>("OptIn");
        Assert.IsNull(staleItinerary.Field<Trip, string>("notice"));
        Assert.IsTrue(staleItinerary.Field<Trip, bool>("busy"));

        await using var failedItinerary = new Host();
        failedItinerary.Runtime.OfflineEnabled = true;
        failedItinerary.Runtime.CachedItinerary = new("trip", [new("Synthetic cached", "activity", "unverified", "2027-04-02", 1)]);
        failedItinerary.Runtime.Pause = identifier =>
        {
            if (identifier == "Travel.saveItinerary") failedItinerary.ItineraryStatus = 500;
            return Task.CompletedTask;
        };
        await failedItinerary.Render<Trip>(("Id", "trip"));
        await failedItinerary.Invoke<Trip>("OptIn");
        Assert.AreEqual("Offline storage is unavailable or the itinerary could not be loaded.", failedItinerary.Field<Trip, string>("notice"));

        await using var viewer = new Host();
        await viewer.Render<Trip>(("Id", "trip"));
        viewer.Set<Trip>("trip", viewer.Field<Trip, TripSummary>("trip") with { Role = "viewer" });
        viewer.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        await viewer.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual(0, viewer.Mutations.Count);

        await using var timed = new Host { MutationStatus = 400 };
        await timed.Render<Trip>(("Id", "trip"));
        timed.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        timed.Set<Trip>("itineraryDateOnly", false);
        timed.Set<Trip>("itineraryEnd", " ");
        timed.Set<Trip>("selectedItinerary", Entry());
        await timed.Invoke<Trip>("SaveItinerary");
        timed.Set<Trip>("itineraryEnd", "2027-04-02T03:00:00Z");
        await timed.Invoke<Trip>("SaveItinerary");
        Assert.IsTrue(timed.Mutations.Count >= 2);

        await using var savedOffline = new Host();
        savedOffline.Runtime.OfflineEnabled = true;
        await savedOffline.Render<Trip>(("Id", "trip"));
        savedOffline.Set<Trip>("offline", new OfflineState(true, 0, false));
        savedOffline.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        await savedOffline.Invoke<Trip>("SaveItinerary");
        Assert.IsTrue(savedOffline.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));

        await using var savedAnonymous = new Host();
        savedAnonymous.Runtime.OfflineEnabled = true;
        await savedAnonymous.Render<Trip>(("Id", "trip"));
        savedAnonymous.Set<Trip>("offline", new OfflineState(true, 0, false));
        savedAnonymous.Set<Trip>("user", null);
        savedAnonymous.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        savedAnonymous.Runtime.Calls.Clear();
        await savedAnonymous.Invoke<Trip>("SaveItinerary");
        Assert.IsFalse(savedAnonymous.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));

        await using var savedWithoutOffline = new Host();
        await savedWithoutOffline.Render<Trip>(("Id", "trip"));
        savedWithoutOffline.Set<Trip>("offline", null);
        savedWithoutOffline.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        savedWithoutOffline.Runtime.Calls.Clear();
        await savedWithoutOffline.Invoke<Trip>("SaveItinerary");
        Assert.IsFalse(savedWithoutOffline.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
        Assert.AreEqual("Itinerary entry added.", savedWithoutOffline.Field<Trip, string>("notice"));

        await using var refreshFailed = new Host();
        await refreshFailed.Render<Trip>(("Id", "trip"));
        refreshFailed.Set<Trip>("itineraryTitle", "Synthetic itinerary");
        refreshFailed.ItineraryStatus = 500;
        await refreshFailed.Invoke<Trip>("SaveItinerary");
        Assert.AreEqual("Itinerary change saved, but the itinerary could not be refreshed. Try again.", refreshFailed.Field<Trip, string>("itineraryError"));

        await using var busyImport = new Host { TripRole = "owner" };
        await busyImport.Render<Trip>(("Id", "trip"));
        busyImport.Set<Trip>("importCapabilityBusy", true);
        var before = busyImport.Requests.Count;
        await busyImport.Invoke<Trip>("CheckImportCapability", "trip", busyImport.Field<Trip, string>("user"), busyImport.Field<Trip, int>("importGeneration"));
        Assert.AreEqual(before, busyImport.Requests.Count);

        await using var deniedImport = new Host { TripRole = "owner" };
        deniedImport.StatusOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/imports/capability") ? 401 : null;
        await deniedImport.Render<Trip>(("Id", "trip"));
        await deniedImport.Invoke<Trip>("CheckImportCapability", "trip", deniedImport.Field<Trip, string>("user"), deniedImport.Field<Trip, int>("importGeneration"));
        Assert.AreEqual(401, deniedImport.Field<Trip, int>("importErrorStatus"));

        await using var forbiddenImport = new Host { TripRole = "owner" };
        forbiddenImport.StatusOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/imports/capability") ? 403 : null;
        await forbiddenImport.Render<Trip>(("Id", "trip"));
        await forbiddenImport.Invoke<Trip>("CheckImportCapability", "trip", forbiddenImport.Field<Trip, string>("user"), forbiddenImport.Field<Trip, int>("importGeneration"));
        Assert.AreEqual(403, forbiddenImport.Field<Trip, int>("importErrorStatus"));

        await using var failedImport = new Host { TripRole = "owner" };
        failedImport.StatusOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/imports/capability") ? 500 : null;
        await failedImport.Render<Trip>(("Id", "trip"));
        await failedImport.Invoke<Trip>("CheckImportCapability", "trip", failedImport.Field<Trip, string>("user"), failedImport.Field<Trip, int>("importGeneration"));
        Assert.AreEqual("Synthetic mutation failure", failedImport.Field<Trip, string>("importCapabilityError"));

        await using var emptyImport = new Host { TripRole = "owner" };
        emptyImport.BodyOverride = request => request.RequestUri!.AbsolutePath.EndsWith("/imports/capability") ? "null" : null;
        await emptyImport.Render<Trip>(("Id", "trip"));
        emptyImport.Set<Trip>("importCapability", null);
        emptyImport.Set<Trip>("importCapabilityError", null);
        await emptyImport.Invoke<Trip>("CheckImportCapability", "trip", emptyImport.Field<Trip, string>("user"), emptyImport.Field<Trip, int>("importGeneration"));
        Assert.AreEqual("Import availability could not be checked. Please try again.", emptyImport.Field<Trip, string>("importCapabilityError"));
    }

    [TestMethod]
    public async Task Trip_render_covers_import_lists_collaboration_rows_and_change_handlers()
    {
        await using var host = new Host();
        await host.Render<Trip>(("Id", "trip"));
        host.Set<Trip>("trip", new TripSummary("trip", "synthetic-trip", "Synthetic trip", 1, "owner"));
        host.Set<Trip>("importCapability", null);
        host.Set<Trip>("importCapabilityError", null);
        host.Set<Trip>("importCapabilityBusy", true);
        host.Set<Trip>("importErrorStatus", 0);
        await host.Rerender<Trip>();
        Assert.Contains("Checking import availability", await host.Html<Trip>());
        host.Set<Trip>("importCapabilityBusy", false);
        host.Set<Trip>("importDraft", new ImportDraft("draft", "trip", 1, "draft")
        {
            Sources = [],
            Changes = [new(null, null, null, null, null, null, null), new("activity", "synthetic-key", null, null, null, null, null)],
            CanCommit = false
        });
        await host.Rerender<Trip>();
        var html = await host.Html<Trip>();
        Assert.Contains("No import sources were returned.", html);
        Assert.Contains("<strong>Change</strong>", html);
        Assert.Contains("synthetic-key", html);
        host.Set<Trip>("importDraft", new ImportDraft("draft", "trip", 1, "draft")
        {
            Sources = [new("source", null, null, null, null, null, null, null)],
            Changes = [],
            CanCommit = false
        });
        await host.Rerender<Trip>();
        html = await host.Html<Trip>();
        Assert.Contains("source", html);
        Assert.Contains("No changes were proposed.", html);

        var conflict = new ImportConflict("conflict", "reservation", "target", null, null, "Synthetic conflict")
        {
            Candidates = [new("candidate-a", "Synthetic candidate"), new("candidate-b", "Other candidate", CandidateId: "candidate-b")]
        };
        host.Set<Trip>("importDraft", new ImportDraft("draft", "trip", 1, "draft")
        {
            Conflicts = [conflict],
            CanCommit = true
        });
        await host.Rerender<Trip>();
        var page = TripPage(host);
        InvokeGeneratedHandler(page, "b__15", null);
        InvokeGeneratedHandler(page, "b__15", "accept-import");
        InvokeGeneratedHandler(page, "b__16", null);
        InvokeGeneratedHandler(page, "b__16", "candidate-b");
        Assert.AreEqual("accept-import", host.Field<Trip, Dictionary<string, string>>("importSelections").GetValueOrDefault("conflict"));
        Assert.AreEqual("candidate-b", host.Field<Trip, Dictionary<string, string>>("importCandidates").GetValueOrDefault("conflict"));

        host.Set<Trip>("messages", new CollaborationMessages([
            new("message", "trip", "synthetic-user", "message", "Synthetic message", 3, "2027-04-02T00:00:00Z", "2027-04-02T00:00:00Z")
        ], []));
        host.Set<Trip>("history", new CollaborationHistory([
            new("history", "synthetic-user", "edit", 3, "2027-04-02T00:00:00Z"),
            new("history-2", null, "view", null, "2027-04-02T00:00:00Z")
        ]));
        host.Set<Trip>("conflicts", new CollaborationConflicts([
            new("conflict", "message", "edit", 1, 2, "2027-04-02T00:00:00Z")
        ]));
        await host.Rerender<Trip>();
        html = await host.Html<Trip>();
        Assert.Contains("Edit</button>", html);
        Assert.Contains("(revision 3)", html);
        Assert.Contains("Conflict: edit, expected 1, current 2", html);
        host.Set<Trip>("trip", host.Field<Trip, TripSummary>("trip") with { Role = "editor" });
        await host.Rerender<Trip>();
        Assert.Contains("Edit</button>", await host.Html<Trip>());
        host.Set<Trip>("trip", host.Field<Trip, TripSummary>("trip") with { Role = "viewer" });
        await host.Rerender<Trip>();
        Assert.DoesNotContain("Edit</button>", await host.Html<Trip>());
        Assert.Contains("Synthetic message", await host.Html<Trip>());
    }

    private static Trip TripPage(Host host)
    {
        var activator = typeof(Host).GetField("activator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
        var instances = (Dictionary<Type, IComponent>)activator.GetType().GetProperty("Instances")!.GetValue(activator)!;
        return (Trip)instances[typeof(Trip)];
    }

    private static void InvokeGeneratedHandler(Trip page, string method, object? value)
    {
        var display = typeof(Trip).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .First(item => item.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Any(candidate => candidate.Name.EndsWith(method, StringComparison.Ordinal)));
        var instance = System.Activator.CreateInstance(display, true)!;
        foreach (var field in display.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.FieldType == typeof(Trip)) field.SetValue(instance, page);
            else if (field.FieldType == typeof(ImportConflict)) field.SetValue(instance, new ImportConflict("conflict", "reservation", "target", null, null, null)
            {
                Candidates = [new("candidate-b", "Other candidate", CandidateId: "candidate-b")]
            });
        }
        var handler = display.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name.EndsWith(method, StringComparison.Ordinal) && candidate.GetParameters().Length == 1);
        handler.Invoke(instance, [new ChangeEventArgs { Value = value }]);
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
        public string? SessionUser { get; set; } = "synthetic-user";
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
        public Func<HttpRequestMessage, CancellationToken, Task>? BeforeRespond { get; set; }
        public Func<HttpRequestMessage, int?>? StatusOverride { get; set; }
        public Func<HttpRequestMessage, string?>? BodyOverride { get; set; }
        public int MessagesStatus { get; set; } = 200;
        public int HistoryStatus { get; set; } = 200;
        public int ConflictsStatus { get; set; } = 200;
        public int MemoriesStatus { get; set; } = 200;
        public int LessonsStatus { get; set; } = 200;
        public int DashboardStatus { get; set; } = 200;
        public int MembersStatus { get; set; } = 200;
        public int TripsStatus { get; set; } = 200;
        public bool TripArchived { get; set; }
        public bool EmptyDashboard { get; set; }
        public string TripRole { get; set; } = "editor";
        public string? ErrorCode { get; set; }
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
        public void SetProperty<T>(string name, object? value) => typeof(T).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(activator.Instances[typeof(T)], value);
        public TValue Field<T, TValue>(string name) => (TValue)typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public TValue Property<T, TValue>(string name) => (TValue)typeof(T).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instances[typeof(T)])!;
        public void Reference<T>(string name) where T : class, IComponent => Set<T>(name, DotNetObjectReference.Create((T)activator.Instances[typeof(T)]));

        private async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (BeforeRespond is not null) await BeforeRespond(request, cancellationToken);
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
            int status = StatusOverride?.Invoke(request) ?? StatusFor?.Invoke(path, method) ?? (path == "/api/v1/auth/session" ? SessionStatus :
                path == "/api/v1/trips/trip" && isMutation == false && Requests.Count(item => item == path) > 1 ? ParentStatus :
                path.EndsWith("/reservation-editor") ? ReservationStatus :
                path.EndsWith("/documents") ? DocumentsStatus :
                path.EndsWith("/itinerary") && method == HttpMethod.Get ? NextItineraryStatus() :
                path.EndsWith("/readiness") ? ReadinessStatus :
                path.EndsWith("/memories") ? MemoriesStatus :
                path.EndsWith("/lessons") ? LessonsStatus :
                path.EndsWith("/messages") && method == HttpMethod.Get ? MessagesStatus :
                path.EndsWith("/history") ? HistoryStatus :
                path.EndsWith("/conflicts") ? ConflictsStatus :
                path == "/api/v1/trips/dashboard" ? DashboardStatus :
                path == "/api/v1/trips" && method == HttpMethod.Get ? TripsStatus :
                path.EndsWith("/members") && method == HttpMethod.Get ? MembersStatus :
                path.Contains("/oidc/complete/") ? OidcCompletionStatus :
                isMutation ? MutationStatus : 200);
            if (status == 0) throw new HttpRequestException("Synthetic offline");
            if (status == 204) return Json(status, "");
            var customBody = BodyOverride?.Invoke(request);
            if (customBody is not null) return Json(status, customBody);
            if (UnreadableReadiness && path.EndsWith("/readiness", StringComparison.Ordinal))
                return Json(200, "null");
            if (status != 200) return Json(status, ErrorCode is null
                ? """{"error":{"code":"synthetic","message":"Synthetic mutation failure"}}"""
                : "{\"error\":{\"code\":\"" + ErrorCode + "\",\"message\":\"Synthetic mutation failure\"}}");
            object? value = path switch
            {
                "/api/v1/auth/session" => new { userId = SessionUser, csrfToken = "synthetic-csrf", isOwner = true },
                "/api/v1/trips/dashboard" => EmptyDashboard
                    ? new DashboardResult([], [], [], [], [], [])
                    : new DashboardResult([Managed()], [], [], [], [Managed()], []),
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
                "/api/v1/trips/trip" => TripArchived
                    ? new { id = "trip", slug = "synthetic-trip", title = "Synthetic trip", role = TripRole, revision = 1, state = "archived", archivedAt = "2027-04-02T00:00:00Z" }
                    : new { id = "trip", slug = "synthetic-trip", title = "Synthetic trip", role = TripRole, revision = 1, state = "active" },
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
                "/api/v1/auth/accept-invite" => new { userId = "synthetic-user", tripId = "trip", csrfToken = "synthetic-csrf" },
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
        public bool OfflineUnavailable { get; set; }
        public OfflineItinerary? CachedItinerary { get; set; }
        public bool ThrowOpen { get; set; }
        public bool ThrowClose { get; set; }
        public string? SubmitError { get; set; }
        public bool EnqueueFails { get; set; }
        public bool ForgetSucceeds { get; set; } = true;
        public HashSet<string> ThrowOn { get; } = new(StringComparer.Ordinal);
        public Func<string, Task>? Pause { get; set; }
        public QueuedMutation[] Queue { get; set; } = [];
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (Pause is not null) await Pause(identifier);
            if (ThrowOn.Contains(identifier)) throw new JSException("Synthetic script failure");
            if (identifier == "Travel.forgetTrip" && typeof(T) == typeof(bool)) return (T)(object)ForgetSucceeds;
            if (identifier == "Travel.enqueue" && EnqueueFails && typeof(T) == typeof(bool)) return (T)(object)true;
            if (identifier == "TravelFeedback.open" && ThrowOpen) throw new JSException("Synthetic open failure");
            if (identifier == "TravelFeedback.close" && ThrowClose) throw new JSException("Synthetic close failure");
            if (identifier == "TravelFeedback.submit" && SubmitError is not null) throw new JSException(SubmitError);
            if (identifier == "TravelFeedback.open") return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(Feedback), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            if (identifier == "TravelFeedback.submit") return (T)(object)FeedbackUrl;
            if (identifier == "Travel.queue" && typeof(T) == typeof(QueuedMutation[])) return (T)(object)Queue;
            if (identifier == "Travel.offlineState" && OfflineUnavailable) return default!;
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
