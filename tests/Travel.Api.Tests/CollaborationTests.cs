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
public sealed class CollaborationTests
{
    [TestMethod]
    public async Task Shared_messages_and_suggestions_are_private_audited_and_role_checked()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var outsider = await host.User("Outsider", "viewer", owner, (await host.Create(owner)));
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", editor, new { body = "Museum\noptional", kind = "suggestion", idempotencyKey = "suggestion-1" });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode, await sent.Content.ReadAsStringAsync());
        var suggestion = await Host.Body(sent);
        var id = suggestion.GetProperty("id").GetString()!;
        Assert.AreEqual("suggestion", suggestion.GetProperty("kind").GetString());
        Assert.AreEqual(1L, suggestion.GetProperty("revision").GetInt64());
        Assert.AreEqual("Museum\noptional", suggestion.GetProperty("body").GetString());
        var list = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", viewer));
        Assert.AreEqual(id, list.GetProperty("messages")[0].GetProperty("id").GetString());
        var suggestions = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/suggestions", viewer));
        Assert.AreEqual(id, suggestions.GetProperty("suggestions")[0].GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", viewer, new { body = "no" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", editor, new { kind = "message", body = "wrong route" })).StatusCode);
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", viewer));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.create"));
        Assert.IsFalse(history.GetRawText().Contains("Museum", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Replays_are_atomic_scoped_and_conflicts_never_overwrite()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var another = await host.User("Another", "editor", owner, owner.Trip);
        var request = new { title = "New title", revision = 1, idempotencyKey = "trip-edit" };
        var first = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor, request);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var repeated = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor, request);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(2L, (await Host.Body(repeated)).GetProperty("revision").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor,
            new { title = "Different payload", revision = 1, idempotencyKey = "trip-edit" })).StatusCode);
        var conflict = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Stale", revision = 1, idempotencyKey = "stale" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode, await conflict.Content.ReadAsStringAsync());
        var conflictData = (await Host.Body(conflict)).GetProperty("conflict");
        Assert.AreEqual(1L, conflictData.GetProperty("expectedRevision").GetInt64());
        Assert.AreEqual(2L, conflictData.GetProperty("currentRevision").GetInt64());
        var retry = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Stale", revision = 1, idempotencyKey = "stale" });
        Assert.AreEqual(conflictData.GetProperty("id").GetString(), (await Host.Body(retry)).GetProperty("conflict").GetProperty("id").GetString());
        Assert.AreEqual("New title", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", viewer: owner))).GetProperty("title").GetString());
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/audit", owner));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "trip.edit"));
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Explicit retry", revision = 2, idempotencyKey = "fresh" })).StatusCode);
    }

    [TestMethod]
    public async Task Message_replay_and_edits_preserve_revision_and_removed_members_cannot_replay()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var key = "message-key";
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode, await sent.Content.ReadAsStringAsync());
        var id = (await Host.Body(sent)).GetProperty("id").GetString()!;
        var again = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Host.Body(again)).GetProperty("id").GetString());
        var changed = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor, new { body = "changed", revision = 1, idempotencyKey = "edit" });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        Assert.AreEqual(2L, (await Host.Body(changed)).GetProperty("revision").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", owner,
            new { body = "stale", revision = 1, idempotencyKey = "stale-edit" })).StatusCode);
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", owner));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.create"));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.edit"));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor, new { body = "changed", revision = 1, idempotencyKey = "edit" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor)).StatusCode);
        await host.Add(editor, owner, owner.Trip, "viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key })).StatusCode);
        var list = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", owner));
        Assert.AreEqual(1, list.GetProperty("messages").GetArrayLength());
        Assert.AreEqual("changed", list.GetProperty("messages")[0].GetProperty("body").GetString());
    }

    [TestMethod]
    public async Task Fake_external_identity_links_only_existing_accounts_and_never_grants_roles()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.User("Member", "viewer", owner, owner.Trip);
        var second = await host.User("Second", "editor", owner, (await host.Create(owner)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", "/api/v1/auth/external-identities/link", null, new { provider = "fake", proof = "known" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "invalid" })).StatusCode);
        var linked = await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "known" });
        Assert.AreEqual(HttpStatusCode.Created, linked.StatusCode, await linked.Content.ReadAsStringAsync());
        Assert.AreEqual(member.UserId, (await Host.Body(linked)).GetProperty("userId").GetString());
        var duplicate = await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "known" });
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", second, new { provider = "fake", proof = "known" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "different" })).StatusCode);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("fake", identities.GetProperty("identities")[0].GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains("known", StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", member, new { title = "no", revision = 1 })).StatusCode);
        var third = await host.User("Third", "viewer", owner, owner.Trip);
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", "/api/v1/auth/external-identities/link", third, new { provider = "fake", proof = "new" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second.Trip}", third)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/fake", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member)).StatusCode);
        var audit = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", owner));
        Assert.IsFalse(audit.GetRawText().Contains("known", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Idempotency_header_and_replayed_conflict_are_visible_without_duplicate_audit()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header" }, "header-key");
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode);
        var again = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header" }, "header-key");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var mismatch = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header", idempotencyKey = "other" }, "header-key");
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header", revision = 9, idempotencyKey = "conflict" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual(1L, (await Host.Body(conflict)).GetProperty("conflict").GetProperty("currentRevision").GetInt64());
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
    }

    [TestMethod]
    public async Task Concurrent_edit_attempts_produce_exactly_one_winner_and_one_visible_conflict()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var first = await host.User("First", "editor", owner, owner.Trip);
        var second = await host.User("Second", "editor", owner, owner.Trip);
        var requests = await Task.WhenAll(
            host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/revision", first, new { title = "First", revision = 1, idempotencyKey = "concurrent" }),
            host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/revision", second, new { title = "Second", revision = 1, idempotencyKey = "concurrent" }));
        Assert.AreEqual(1, requests.Count(item => item.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, requests.Count(item => item.StatusCode == HttpStatusCode.Conflict));
        var trip = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", owner));
        Assert.AreEqual(2L, trip.GetProperty("revision").GetInt64());
        var winner = requests.Single(item => item.IsSuccessStatusCode);
        Assert.AreEqual((await Host.Body(winner)).GetProperty("title").GetString(), trip.GetProperty("title").GetString());
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/collaboration/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Invitation_creation_is_not_consent_and_redemption_requires_explicit_action(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var invitation = await host.Invite(owner, owner.Trip, "editor");
        var token = invitation.GetProperty("token").GetString()!;
        var before = await host.Rows("users");
        Assert.AreEqual(1, before.Length);
        var malformed = await host.Redeem("bad-token", "Synthetic");
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.AreEqual("invalid_request", (await Host.Body(malformed)).GetProperty("error").GetProperty("code").GetString());
        var wrong = await host.Redeem(new string('A', 43), "Synthetic");
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.IsFalse((await wrong.Content.ReadAsStringAsync()).Contains(token, StringComparison.Ordinal));
        var denied = await host.Redeem(token, "Synthetic", false);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        var error = (await Host.Body(denied)).GetProperty("error");
        Assert.AreEqual("consent_required", error.GetProperty("code").GetString());
        Assert.AreEqual("Explicit consent is required to accept the invitation.", error.GetProperty("message").GetString());
        Assert.IsFalse((await denied.Content.ReadAsStringAsync()).Contains(token, StringComparison.Ordinal));
        Assert.AreEqual(1, (await host.Rows("users")).Length);
        var accepted = await host.Redeem(token, "Synthetic", true);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var editor = Host.SessionFrom(await Host.Body(accepted), accepted);
        Assert.AreEqual(owner.Trip, editor.Trip);
        Assert.AreEqual(2, (await host.Rows("users")).Length);
        var replay = await host.Redeem(token, "Synthetic", true);
        Assert.AreEqual(HttpStatusCode.Forbidden, replay.StatusCode);
        var omitted = await host.Invite(owner, owner.Trip, "viewer");
        var omittedToken = omitted.GetProperty("token").GetString()!;
        var oldClient = await host.Redeem(omittedToken, "Legacy");
        Assert.AreEqual(HttpStatusCode.OK, oldClient.StatusCode);
        var legacy = Host.SessionFrom(await Host.Body(oldClient), oldClient);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", legacy)).StatusCode);
        var audit = await host.Rows("audit_events", owner.Trip);
        Assert.AreEqual(2, audit.Count(row => row.Text("action") == "invite.create"));
        Assert.AreEqual(2, audit.Count(row => row.Text("action") == "invite.redeem"));
        Assert.IsFalse(string.Join("", audit.Select(row => row.GetRawText())).Contains(token, StringComparison.Ordinal));
        Assert.IsFalse(string.Join("", audit.Select(row => row.GetRawText())).Contains(omittedToken, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Targeted_invitation_reuses_account_and_grants_only_the_explicitly_accepted_trip(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var first = await host.Create(owner, "first-trip");
        var second = await host.Create(owner, "second-trip");
        var target = await host.User("Target", "viewer", owner, first);
        var wrong = await host.User("Wrong", "viewer", owner, first);
        var invitation = await host.Invite(owner, second, "editor", target.UserId);
        var token = invitation.GetProperty("token").GetString()!;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second}", target)).StatusCode);
        Assert.AreEqual(1, (await Host.Body(await host.Send("GET", "/api/v1/trips", target))).GetProperty("trips").GetArrayLength());
        var denied = await host.Redeem(token, null, false, target);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.AreEqual("consent_required", (await Host.Body(denied)).GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second}", target)).StatusCode);
        var anonymous = await host.Redeem(token, null, true);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.IsFalse(anonymous.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Redeem(token, null, false)).StatusCode);
        var inviter = await host.Redeem(token, null, true, owner);
        Assert.AreEqual(HttpStatusCode.Forbidden, inviter.StatusCode);
        Assert.IsFalse(inviter.Headers.Contains("Set-Cookie"));
        var unrelated = await host.Redeem(token, null, true, wrong);
        Assert.AreEqual(HttpStatusCode.Forbidden, unrelated.StatusCode);
        Assert.IsFalse(unrelated.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second}", wrong)).StatusCode);
        var accepted = await host.Redeem(token, null, true, target);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var newSession = Host.SessionFrom(await Host.Body(accepted), accepted);
        Assert.AreEqual(target.UserId, newSession.UserId);
        Assert.AreEqual(second, newSession.Trip);
        Assert.AreEqual(target.Token, newSession.Token);
        Assert.AreEqual(target.Csrf, newSession.Csrf);
        Assert.AreEqual(target.SessionId, newSession.SessionId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", "/api/v1/auth/session", target)).StatusCode);
        Assert.AreEqual(3, (await host.Rows("users")).Length);
        var trips = (await Host.Body(await host.Send("GET", "/api/v1/trips", newSession))).GetProperty("trips");
        Assert.AreEqual(2, trips.GetArrayLength());
        Assert.AreEqual("editor", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{second}", newSession))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", newSession)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(token, null, true, target)).StatusCode);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Targeted_invitation_reissues_the_validated_csrf_header_even_when_the_cookie_is_stale_or_absent(bool cosmos, bool staleCookie)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var trip = await host.Create(owner, "consent-csrf");
        var invitation = await host.Invite(owner, trip, "editor", target.UserId);
        var token = invitation.GetProperty("token").GetString()!;
        var response = await host.Send("POST", "/api/v1/auth/accept-invite", target, new { token, consent = true },
            csrfCookie: staleCookie ? TokenService.NewToken() : null, includeCsrfCookie: staleCookie);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await Host.Body(response);
        Assert.AreEqual(target.UserId, body.GetProperty("userId").GetString());
        Assert.AreEqual(target.SessionId, body.GetProperty("sessionId").GetString());
        Assert.AreEqual(target.Csrf, body.GetProperty("csrfToken").GetString());
        var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal));
        Assert.AreEqual(target.Csrf, cookie.Split(';')[0].Split('=', 2)[1]);
        var sessionCookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
        Assert.AreEqual(target.Token, sessionCookie.Split(';')[0].Split('=', 2)[1]);
        var write = await host.Send("POST", $"/api/v1/trips/{trip}/messages", target, new { body = "synthetic-after-consent", idempotencyKey = "after-consent" });
        Assert.AreEqual(HttpStatusCode.Created, write.StatusCode, await write.Content.ReadAsStringAsync());
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{Guid.NewGuid():D}", target)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Member_add_and_existing_account_role_updates_wait_for_target_acceptance(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "acceptance-trip");
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var wrong = await host.User("Wrong", "viewer", owner, owner.Trip);
        var pending = await host.Send("POST", $"/api/v1/trips/{trip}/members", owner, new { userId = target.UserId, role = "editor" });
        Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
        var invitation = await Host.Body(pending);
        var token = invitation.GetProperty("token").GetString()!;
        Assert.AreEqual(trip, invitation.GetProperty("tripId").GetString());
        Assert.AreEqual("editor", invitation.GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{trip}", target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(token, null, true, wrong)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(token, null, true, target)).StatusCode);
        var update = await host.Invite(owner, trip, "owner", target.UserId);
        var updateToken = update.GetProperty("token").GetString()!;
        Assert.AreEqual("editor", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(updateToken, null, true, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(updateToken, null, true, target)).StatusCode);
        Assert.AreEqual("owner", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/members", owner, new { userId = target.UserId, role = "viewer" })).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Removal_invalidates_all_outstanding_targeted_trip_invites_without_affecting_other_invites(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other-invites");
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var otherUser = await host.User("Other", "viewer", owner, owner.Trip);
        var beforeRemoval = await host.Invite(owner, owner.Trip, "editor", target.UserId);
        var duplicate = await host.Invite(owner, owner.Trip, "owner", target.UserId);
        var otherTrip = await host.Invite(owner, other, "owner", target.UserId);
        var otherTarget = await host.Invite(owner, owner.Trip, "owner", otherUser.UserId);
        var untargeted = await host.Invite(owner, owner.Trip, "viewer");
        var acceptedToken = beforeRemoval.GetProperty("token").GetString()!;
        var staleToken = duplicate.GetProperty("token").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(acceptedToken, null, true, target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        var stale = await host.Redeem(staleToken, null, true, target);
        Assert.AreEqual(HttpStatusCode.Forbidden, stale.StatusCode);
        Assert.IsFalse(stale.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(acceptedToken, null, true, target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(otherTrip.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        Assert.AreEqual("owner", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{other}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(otherTarget.GetProperty("token").GetString()!, null, true, otherUser)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(untargeted.GetProperty("token").GetString()!, "Fresh", true)).StatusCode);
        await host.Add(target, owner, owner.Trip, "viewer");
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(staleToken, null, true, target)).StatusCode);
        Assert.AreEqual("owner", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{other}", target))).GetProperty("role").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Pending_targeted_invites_are_bounded_per_trip_and_user_before_atomic_removal(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var otherUser = await host.User("Other", "viewer", owner, owner.Trip);
        var otherTrip = await host.Create(owner, "cap-other");
        string? first = null;
        for (var index = 0; index < 32; index++)
        {
            var invitation = await host.Invite(owner, owner.Trip, "viewer", target.UserId);
            first ??= invitation.GetProperty("token").GetString();
        }
        var extra = await host.Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer", targetUserId = target.UserId });
        Assert.AreEqual(HttpStatusCode.Conflict, extra.StatusCode);
        await host.Invite(owner, owner.Trip, "viewer", otherUser.UserId);
        await host.Invite(owner, otherTrip, "viewer", target.UserId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(first!, null, true, target)).StatusCode);
        await host.Invite(owner, owner.Trip, "viewer", target.UserId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        await host.Invite(owner, owner.Trip, "viewer", target.UserId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Role_changes_fence_old_invitations_but_same_role_and_other_scopes_do_not(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var other = await host.User("Other", "viewer", owner, owner.Trip);
        var second = await host.Create(owner, "role-fence-other");
        var stale = (await host.Invite(owner, owner.Trip, "owner", target.UserId)).GetProperty("token").GetString()!;
        var same = (await host.Invite(owner, owner.Trip, "editor", target.UserId)).GetProperty("token").GetString()!;
        var otherUser = (await host.Invite(owner, owner.Trip, "owner", other.UserId)).GetProperty("token").GetString()!;
        var otherTrip = (await host.Invite(owner, second, "owner", target.UserId)).GetProperty("token").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(same, null, true, target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner, new { role = "viewer" })).StatusCode);
        var unavailable = await host.Redeem(stale, null, true, target);
        Assert.AreEqual(HttpStatusCode.Forbidden, unavailable.StatusCode);
        Assert.AreEqual("invite_unavailable", (await Host.Body(unavailable)).GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(otherUser, null, true, other)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(otherTrip, null, true, target)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Redeeming_a_role_change_invalidates_other_invitations_and_cancellation_audits_once(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "editor", owner, owner.Trip);
        var stale = await host.Invite(owner, owner.Trip, "owner", target.UserId);
        var viewer = await host.Invite(owner, owner.Trip, "viewer", target.UserId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(viewer.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", target))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(stale.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        var cancel = await host.Invite(owner, owner.Trip, "editor", target.UserId);
        var cancelId = cancel.GetProperty("id").GetString()!;
        var path = $"/api/v1/trips/{owner.Trip}/invites/{cancelId}";
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(cancel.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        var audit = (await host.Rows("audit_events", owner.Trip)).Where(row => row.Text("action") == "invite.cancel").ToArray();
        Assert.AreEqual(1, audit.Length);
        Assert.AreEqual(owner.UserId, audit[0].Text("actor_id"));
        Assert.IsFalse(audit[0].GetRawText().Contains(cancelId, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Legacy_Cosmos_invitation_cancellation_finds_preupgrade_id_index()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var invite = await host.Invite(owner, owner.Trip, "editor", target.UserId);
        var id = invite.GetProperty("id").GetString()!;
        var index = host.Cosmos!.Snapshot().Single(item => item.Type == "invite-id" && item.Data.Text("id") == id);
        var legacy = index with { Data = JsonSerializer.SerializeToElement(new { id }) };
        Assert.IsTrue(await host.Cosmos.Commit([new(legacy)], default));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/invites/{id}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(invite.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        var authStale = (await host.Invite(owner, owner.Trip, "owner", target.UserId)).GetProperty("token").GetString()!;
        var now = Http.Stamp(DateTimeOffset.UtcNow);
        var command = await host.Query(Sql.ChangeMember, [TokenService.NewId(), owner.UserId, owner.Trip, target.UserId, "editor", now,
            owner.Trip, owner.UserId, owner.Trip, target.UserId, "editor", owner.Trip, target.UserId, owner.Trip]);
        Assert.AreEqual(1, command.Rows.Count);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(authStale, null, true, target)).StatusCode);
        var other = await host.User("Other", "viewer", owner, owner.Trip);
        var wrong = await host.Invite(owner, owner.Trip, "owner", target.UserId);
        var denied = await host.Redeem(wrong.GetProperty("token").GetString()!, null, true, other);
        Assert.AreEqual("invite_wrong_account", (await Host.Body(denied)).GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Owner_can_cancel_known_targeted_invitation_idempotently(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var wrong = await host.User("Wrong", "viewer", owner, owner.Trip);
        var invitation = await host.Invite(owner, owner.Trip, "owner", target.UserId);
        var path = $"/api/v1/trips/{owner.Trip}/invites/{invitation.GetProperty("id").GetString()}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path, wrong)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(invitation.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        var accepted = await host.Invite(owner, owner.Trip, "editor", target.UserId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Redeem(accepted.GetProperty("token").GetString()!, null, true, target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/invites/{accepted.GetProperty("id").GetString()}", owner)).StatusCode);
    }

    [TestMethod]
    public async Task Legacy_Cosmos_invites_over_batch_limit_are_fenced_without_scanning_retained_invites()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "viewer", owner, owner.Trip);
        var tokens = new List<string>();
        for (var index = 0; index < 120; index++)
        {
            var token = TokenService.NewToken();
            var hash = TokenService.Hash(token);
            var id = "invite-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hash))).ToLowerInvariant();
            var data = JsonSerializer.SerializeToElement(new { id = TokenService.NewId(), trip_id = owner.Trip, target_user_id = target.UserId,
                role = "owner", token_hash = hash, expires_at = "2099-01-01T00:00:00.0000000Z", consumed_at = (string?)null });
            Assert.IsTrue(await host.Cosmos!.Commit([new(new(id, "invite", owner.Trip, data))], default));
            tokens.Add(token);
        }
        var before = host.Cosmos!.ListReads.Count(item => item.Type == "invite");
        var removal = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, removal.StatusCode);
        Assert.AreEqual(before, host.Cosmos.ListReads.Count(item => item.Type == "invite"));
        Assert.IsTrue(host.Cosmos.BatchSizes.Last() < 10);
        foreach (var token in tokens)
            Assert.IsNull((await host.Query(Sql.InviteTarget, [TokenService.Hash(token), Http.Stamp(DateTimeOffset.UtcNow)])).First);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(tokens[0], null, true, target)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(tokens[^1], null, true, target)).StatusCode);
        await host.Add(target, owner, owner.Trip, "viewer");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Redeem(tokens[0], null, true, target)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Revocation_blocks_next_protected_request_but_member_removal_keeps_session_and_other_trips(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "private-other");
        var editor = await host.User("Revoked", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        await host.User("Outsider", "viewer", owner, other);
        await host.Add(editor, owner, other, "editor");
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "synthetic-shared", idempotencyKey = "revocation-key" });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode);
        var id = (await Host.Body(sent)).GetProperty("id").GetString()!;
        var replay = new { body = "synthetic-shared", idempotencyKey = "revocation-key" };
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, replay)).StatusCode);
        var deniedViewer = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", viewer, new { title = "not allowed", revision = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedViewer.StatusCode);
        var removal = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, removal.StatusCode);
        var session = await host.Send("GET", "/api/v1/auth/session", editor);
        Assert.AreEqual(HttpStatusCode.OK, session.StatusCode);
        Assert.AreEqual(editor.SessionId, (await Host.Body(session)).GetProperty("sessionId").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, replay)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor, new { title = "not allowed", revision = 1 })).StatusCode);
        var trips = (await Host.Body(await host.Send("GET", "/api/v1/trips", editor))).GetProperty("trips");
        Assert.AreEqual(1, trips.GetArrayLength());
        Assert.AreEqual(other, trips[0].GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{other}/history", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{other}/conflicts", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{other}/collaboration", editor, new { title = "other synthetic", revision = 1 })).StatusCode);
        var revocation = await host.Send("POST", $"/api/v1/trips/{other}/sessions/{editor.SessionId}/revoke", owner);
        Assert.AreEqual(HttpStatusCode.OK, revocation.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/auth/session", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"/api/v1/trips/{other}/history", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"/api/v1/trips/{other}/conflicts", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("PATCH", $"/api/v1/trips/{other}/collaboration", editor, new { title = "after revoke", revision = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/{id}", viewer)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Removed_and_unrelated_users_receive_sanitized_denials_without_modifying_derived_data(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var outsider = await host.User("Outsider", "viewer", owner, await host.Create(owner, "other-trip"));
        const string shared = "synthetic-shared-sentinel";
        const string derived = "synthetic-derived-sentinel";
        const string key = "synthetic-replay-sentinel";
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", editor, new { body = shared, idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode);
        var message = (await Host.Body(sent)).GetProperty("id").GetString()!;
        var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = derived, revision = 99, idempotencyKey = "derived" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner)).StatusCode);
        var audit = (await host.Rows("audit_events", owner.Trip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        var paths = new[] { "messages", "suggestions", "history", "conflicts", $"messages/{message}",
            "collaboration/messages", "collaboration/history", "collaboration/conflicts" };
        foreach (var caller in new Session?[] { editor, outsider, null })
        {
            var expected = caller is null ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound;
            foreach (var path in paths)
            {
                var denied = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/{path}", caller);
                Assert.AreEqual(expected, denied.StatusCode, path);
                var body = await denied.Content.ReadAsStringAsync();
                StringAssert.Contains(body, caller is null ? "unauthorized" : "not_found");
                foreach (var sentinel in new[] { shared, derived, key, message, editor.UserId, owner.Trip })
                    Assert.IsFalse(body.Contains(sentinel, StringComparison.Ordinal), path);
            }
            var purge = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{editor.UserId}", caller);
            Assert.AreEqual(expected, purge.StatusCode);
            Assert.IsFalse((await purge.Content.ReadAsStringAsync()).Contains(editor.UserId, StringComparison.Ordinal));
        }
        var currentOwner = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{owner.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.Conflict, currentOwner.StatusCode);
        Assert.AreEqual(2, (await host.Rows("collaboration_commands", owner.Trip, editor.UserId)).Length);
        Assert.AreEqual(1, (await host.Rows("collaboration_conflicts", owner.Trip, editor.UserId)).Length);
        CollectionAssert.AreEqual(audit, (await host.Rows("audit_events", owner.Trip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray());
        var visible = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/suggestions", viewer));
        Assert.AreEqual(shared, visible.GetProperty("suggestions")[0].GetProperty("body").GetString());
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner));
        Assert.AreEqual(editor.UserId, conflicts.GetProperty("conflicts")[0].GetProperty("actorId").GetString());
        Assert.IsFalse(conflicts.GetRawText().Contains(derived, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Purge_is_owner_only_and_rejects_current_members_but_allows_removed_and_empty_targets(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var other = await host.Create(owner, "other-trip");
        var outsider = await host.User("Outsider", "viewer", owner, other);
        string path(string user) => $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{user}";
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path(editor.UserId), viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", path(editor.UserId), editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", path(editor.UserId), outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/trips/{Guid.NewGuid():D}/collaboration/derived-data/{editor.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("DELETE", path(editor.UserId), owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", path(Guid.NewGuid().ToString("D")), owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", path("invalid"), owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner)).StatusCode);
        var empty = await host.Send("DELETE", path(editor.UserId), owner);
        Assert.AreEqual(HttpStatusCode.OK, empty.StatusCode);
        var emptyBody = await Host.Body(empty);
        Assert.AreEqual(editor.UserId, emptyBody.GetProperty("userId").GetString());
        Assert.AreEqual(0, emptyBody.GetProperty("purged").GetInt32());
        Assert.IsFalse(emptyBody.GetProperty("remaining").GetBoolean());
        var repeat = await Host.Body(await host.Send("DELETE", path(editor.UserId), owner));
        Assert.AreEqual(0, repeat.GetProperty("purged").GetInt32());
        Assert.IsFalse(repeat.GetProperty("remaining").GetBoolean());
        Assert.AreEqual(0, (await host.Rows("audit_events", owner.Trip)).Count(row => row.Text("action") == "collaboration.purge"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Removed_purged_rejoined_member_cannot_replay_old_key_but_can_submit_a_new_key(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var secondTrip = await host.Create(owner, "second-trip");
        var target = await host.User("Target", "editor", owner, owner.Trip);
        await host.Add(target, owner, secondTrip, "editor");
        var request = new { body = "synthetic-replay-sentinel", idempotencyKey = "old-key" };
        var original = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target, request);
        Assert.AreEqual(HttpStatusCode.Created, original.StatusCode);
        var originalId = (await Host.Body(original)).GetProperty("id").GetString();
        var before = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target, request);
        Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);
        Assert.AreEqual(originalId, (await Host.Body(before)).GetProperty("id").GetString());
        var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target,
            new { body = "synthetic-conflict-sentinel", revision = 99, idempotencyKey = "old-conflict" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        var purge = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{target.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, purge.StatusCode);
        Assert.AreEqual(2, (await Host.Body(purge)).GetProperty("purged").GetInt32());
        Assert.AreEqual(0, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        await host.Add(target, owner, owner.Trip, "editor");
        var stale = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target, request);
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.AreEqual("conflict", (await Host.Body(stale)).GetProperty("error").GetProperty("code").GetString());
        Assert.IsFalse((await stale.Content.ReadAsStringAsync()).Contains("synthetic-replay-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target,
            new { body = "synthetic-different", idempotencyKey = "old-key" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target,
            new { body = "synthetic-conflict-sentinel", revision = 99, idempotencyKey = "old-conflict" })).StatusCode);
        var scoped = await host.Send("POST", $"/api/v1/trips/{secondTrip}/messages", target, request);
        Assert.AreEqual(HttpStatusCode.Created, scoped.StatusCode);
        var fresh = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target, new { body = "synthetic-fresh", idempotencyKey = "fresh-key" });
        Assert.AreEqual(HttpStatusCode.Created, fresh.StatusCode);
        var messages = (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", owner))).GetProperty("messages");
        CollectionAssert.AreEquivalent(new[] { "synthetic-replay-sentinel", "synthetic-fresh" },
            messages.EnumerateArray().Select(row => row.GetProperty("body").GetString()).ToArray());
        var retained = await host.Rows("audit_events", owner.Trip);
        Assert.AreEqual(1, retained.Count(row => row.Text("action") == "collaboration.purge"));
        Assert.IsFalse(string.Join("", retained.Select(row => row.GetRawText())).Contains("old-key", StringComparison.Ordinal));
        var markers = await host.ReplayMarkers();
        var expected = new[] { TokenService.Hash(string.Join('\0', owner.Trip, target.UserId, "old-key")),
            TokenService.Hash(string.Join('\0', owner.Trip, target.UserId, "old-conflict")) };
        CollectionAssert.AreEquivalent(expected, markers);
        Assert.IsFalse(string.Join("", markers).Contains("old-key", StringComparison.Ordinal));
        if (cosmos) Assert.IsTrue(host.Cosmos!.Snapshot().Where(item => item.Type == "collaboration-marker")
            .All(item => item.TripId is null && item.Data.EnumerateObject().Count() == 1));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Purge_batches_commands_and_conflicts_without_touching_shared_content_audit_or_other_scopes(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var secondTrip = await host.Create(owner, "second-trip");
        var target = await host.User("Target", "editor", owner, owner.Trip);
        var other = await host.User("Other", "editor", owner, owner.Trip);
        await host.Add(target, owner, secondTrip, "editor");
        var shared = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target, new { body = "shared-target-sentinel", idempotencyKey = "shared" });
        Assert.AreEqual(HttpStatusCode.Created, shared.StatusCode);
        var sharedId = (await Host.Body(shared)).GetProperty("id").GetString()!;
        var secondShared = await host.Send("POST", $"/api/v1/trips/{secondTrip}/messages", target, new { body = "second-trip-sentinel", idempotencyKey = "shared" });
        Assert.AreEqual(HttpStatusCode.Created, secondShared.StatusCode);
        var secondId = (await Host.Body(secondShared)).GetProperty("id").GetString()!;
        var otherShared = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", other, new { body = "other-user-sentinel", idempotencyKey = "shared" });
        Assert.AreEqual(HttpStatusCode.Created, otherShared.StatusCode);
        var otherId = (await Host.Body(otherShared)).GetProperty("id").GetString()!;
        for (var index = 0; index < 41; index++)
        {
            var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target,
                new { body = "private-derived-sentinel", revision = 99, idempotencyKey = "derived-" + index });
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode, await conflict.Content.ReadAsStringAsync());
            Assert.AreEqual("conflict", (await Host.Body(conflict)).GetProperty("error").GetProperty("code").GetString());
        }
        var otherConflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", other, new { body = "private-other-sentinel", revision = 99, idempotencyKey = "other-conflict" });
        Assert.AreEqual(HttpStatusCode.Conflict, otherConflict.StatusCode);
        var secondConflict = await host.Send("POST", $"/api/v1/trips/{secondTrip}/messages", target, new { body = "private-second-sentinel", revision = 99, idempotencyKey = "second-conflict" });
        Assert.AreEqual(HttpStatusCode.Conflict, secondConflict.StatusCode);
        var beforeAudit = (await host.Rows("audit_events", owner.Trip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        var beforeSecondAudit = (await host.Rows("audit_events", secondTrip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        Assert.AreEqual(42, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(41, (await host.Rows("collaboration_conflicts", owner.Trip, target.UserId)).Length);
        Assert.IsTrue((await host.Rows("collaboration_commands", owner.Trip, target.UserId)).All(row => row.OptionalText("body") is null));
        Assert.IsFalse(string.Join("", beforeAudit).Contains("private-derived-sentinel", StringComparison.Ordinal));
        Assert.IsFalse(string.Join("", beforeAudit).Contains("shared-target-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        var afterRemoval = (await host.Rows("audit_events", owner.Trip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        var path = $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{target.UserId}";
        var first = await Host.Body(await host.Send("DELETE", path, owner));
        Assert.AreEqual(target.UserId, first.GetProperty("userId").GetString());
        Assert.AreEqual(40, first.GetProperty("purged").GetInt32());
        Assert.IsTrue(first.GetProperty("remaining").GetBoolean());
        var remainingCommands = await host.Rows("collaboration_commands", owner.Trip, target.UserId);
        Assert.AreEqual(2, remainingCommands.Length);
        var remainingConflicts = remainingCommands.Count(row => row.Text("status") == "conflicted");
        Assert.IsTrue(remainingConflicts is >= 1 and <= 2);
        Assert.AreEqual(remainingConflicts, (await host.Rows("collaboration_conflicts", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(2, (await host.Rows("collaboration_commands", owner.Trip, other.UserId)).Length);
        Assert.AreEqual(1, (await host.Rows("collaboration_conflicts", owner.Trip, other.UserId)).Length);
        var second = await Host.Body(await host.Send("DELETE", path, owner));
        Assert.AreEqual(2, second.GetProperty("purged").GetInt32());
        Assert.IsFalse(second.GetProperty("remaining").GetBoolean());
        Assert.AreEqual(0, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(0, (await host.Rows("collaboration_conflicts", owner.Trip, target.UserId)).Length);
        var empty = await Host.Body(await host.Send("DELETE", path, owner));
        Assert.AreEqual(0, empty.GetProperty("purged").GetInt32());
        Assert.IsFalse(empty.GetProperty("remaining").GetBoolean());
        var messages = (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", owner))).GetProperty("messages");
        Assert.AreEqual(2, messages.GetArrayLength());
        Assert.AreEqual("shared-target-sentinel", messages.EnumerateArray().Single(row => row.GetProperty("id").GetString() == sharedId).GetProperty("body").GetString());
        Assert.AreEqual("other-user-sentinel", messages.EnumerateArray().Single(row => row.GetProperty("id").GetString() == otherId).GetProperty("body").GetString());
        var secondMessages = (await Host.Body(await host.Send("GET", $"/api/v1/trips/{secondTrip}/messages", owner))).GetProperty("messages");
        Assert.AreEqual("second-trip-sentinel", secondMessages.EnumerateArray().Single(row => row.GetProperty("id").GetString() == secondId).GetProperty("body").GetString());
        Assert.AreEqual(2, (await host.Rows("collaboration_commands", secondTrip, target.UserId)).Length);
        Assert.AreEqual(1, (await host.Rows("collaboration_conflicts", secondTrip, target.UserId)).Length);
        var conflicts = (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner))).GetProperty("conflicts");
        Assert.AreEqual(1, conflicts.GetArrayLength());
        Assert.AreEqual(other.UserId, conflicts[0].GetProperty("actorId").GetString());
        var finalAudit = (await host.Rows("audit_events", owner.Trip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray();
        Assert.AreEqual(afterRemoval.Length + 2, finalAudit.Length);
        var auditEvents = (await host.Rows("audit_events", owner.Trip)).Where(row => row.Text("action") == "collaboration.purge").ToArray();
        Assert.AreEqual(2, auditEvents.Length);
        Assert.IsTrue(auditEvents.All(row => row.Text("actor_id") == owner.UserId && row.OptionalText("revision") is null &&
            !row.GetRawText().Contains(target.UserId, StringComparison.Ordinal) && !row.GetRawText().Contains("derived-", StringComparison.Ordinal)));
        Assert.IsTrue(beforeAudit.All(row => finalAudit.Contains(row, StringComparer.Ordinal)));
        Assert.IsTrue(afterRemoval.All(row => finalAudit.Contains(row, StringComparer.Ordinal)));
        CollectionAssert.AreEqual(beforeSecondAudit, (await host.Rows("audit_events", secondTrip)).Select(row => row.GetRawText()).Order(StringComparer.Ordinal).ToArray());
        Assert.IsFalse(string.Join("", finalAudit).Contains("private-derived-sentinel", StringComparison.Ordinal));
        if (cosmos) Assert.IsTrue(host.Cosmos!.BatchSizes.All(size => size <= 100));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Purge_exact_batch_is_empty_afterwards_and_data_guards_reject_current_members_and_nonowners(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var target = await host.User("Target", "editor", owner, owner.Trip);
        for (var index = 0; index < 40; index++)
        {
            var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", target,
                new { body = "boundary-derived-sentinel", revision = 99, idempotencyKey = "boundary-" + index });
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        }
        object?[] purge(string actor) => [TokenService.NewId(), owner.Trip, actor, target.UserId, "2026-12-21T00:00:00Z", "[]", "[]",
            owner.Trip, target.UserId, owner.Trip, actor, target.UserId, owner.Trip, target.UserId];
        object?[] remaining(string actor) => [owner.Trip, target.UserId, owner.Trip, actor, target.UserId, owner.Trip, target.UserId];
        var purgeSql = SqlText("Purge");
        var remainingSql = SqlText("PurgeRemaining");
        Assert.AreEqual(0, (await host.Query(purgeSql, purge(owner.UserId))).Rows.Count);
        Assert.AreEqual(0, (await host.Query(remainingSql, remaining(owner.UserId))).Rows.Count);
        Assert.AreEqual(40, (await host.Rows("collaboration_conflicts", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        Assert.AreEqual(0, (await host.Query(purgeSql, purge(target.UserId))).Rows.Count);
        Assert.AreEqual(0, (await host.Query(remainingSql, remaining(target.UserId))).Rows.Count);
        Assert.AreEqual(40, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        var commits = host.Cosmos?.BatchSizes.Count ?? 0;
        var response = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{target.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Host.Body(response);
        Assert.AreEqual(40, body.GetProperty("purged").GetInt32());
        Assert.IsFalse(body.GetProperty("remaining").GetBoolean());
        Assert.AreEqual(0, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(0, (await host.Rows("collaboration_conflicts", owner.Trip, target.UserId)).Length);
        var repeat = await Host.Body(await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{target.UserId}", owner));
        Assert.AreEqual(0, repeat.GetProperty("purged").GetInt32());
        Assert.IsFalse(repeat.GetProperty("remaining").GetBoolean());
        if (cosmos)
        {
            Assert.AreEqual(commits + 1, host.Cosmos!.BatchSizes.Count);
            Assert.AreEqual(82, host.Cosmos.BatchSizes[commits]);
            Assert.IsTrue(host.Cosmos.CollaborationReads.Any(read => read.Query == CosmosCollaborationQuery.Commands && read.Limit == 40 && read.Returned == 40));
            Assert.IsTrue(host.Cosmos.CollaborationReads.Any(read => read.Query == CosmosCollaborationQuery.Remaining && read.Limit == 1 && read.Returned == 0));
            Assert.IsTrue(host.Cosmos.CollaborationReads.Any(read => read.Query == CosmosCollaborationQuery.Conflicts && read.Limit == 40 && read.Returned == 40));
            Assert.IsFalse(host.Cosmos.ListReads.Any(read => read.Type is "collaboration" or "conflict"));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Purge_deletes_dependents_by_command_id_even_when_legacy_actor_or_trip_differs(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var secondTrip = await host.Create(owner, "second-trip");
        var target = await host.User("Target", "editor", owner, owner.Trip);
        var other = await host.User("Other", "editor", owner, owner.Trip);
        await host.Add(target, owner, secondTrip, "editor");
        await host.Add(other, owner, secondTrip, "editor");
        async Task<string> Conflict(Session actor, string trip, string key)
        {
            var response = await host.Send("POST", $"/api/v1/trips/{trip}/messages", actor,
                new { body = "synthetic-legacy-conflict", revision = 99, idempotencyKey = key });
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            return (await Host.Body(response)).GetProperty("conflict").GetProperty("commandId").GetString()!;
        }
        var actorMismatch = await Conflict(target, owner.Trip, "actor-mismatch");
        var tripMismatch = await Conflict(target, owner.Trip, "trip-mismatch");
        var ownTrip = await Conflict(other, owner.Trip, "unrelated-own-trip");
        var otherTrip = await Conflict(other, secondTrip, "unrelated-other-trip");
        var targetOtherTrip = await Conflict(target, secondTrip, "target-other-trip");
        await host.ReassignConflict(actorMismatch, other.UserId);
        await host.ReassignConflict(tripMismatch, other.UserId, secondTrip);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{target.UserId}", owner)).StatusCode);
        var purge = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/collaboration/derived-data/{target.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, purge.StatusCode, await purge.Content.ReadAsStringAsync());
        var body = await Host.Body(purge);
        Assert.AreEqual(2, body.GetProperty("purged").GetInt32());
        Assert.IsFalse(body.GetProperty("remaining").GetBoolean());
        var own = await host.Rows("collaboration_conflicts", owner.Trip);
        CollectionAssert.AreEqual(new[] { ownTrip }, own.Select(row => row.Text("command_id")).ToArray());
        var second = await host.Rows("collaboration_conflicts", secondTrip);
        CollectionAssert.AreEquivalent(new[] { otherTrip, targetOtherTrip }, second.Select(row => row.Text("command_id")).ToArray());
        Assert.AreEqual(0, (await host.Rows("collaboration_commands", owner.Trip, target.UserId)).Length);
        Assert.AreEqual(1, (await host.Rows("collaboration_commands", secondTrip, target.UserId)).Length);
    }

    private static string SqlText(string field) =>
        (string)typeof(Api).Assembly.GetType("Travel.Api.M04Sql")!.GetField(field,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    private sealed class FakeIdentity : IExternalIdentityProvider
    {
        public Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token) =>
            Task.FromResult(provider == "fake" && proof is "known" or "different" or "new" ? new ExternalIdentity(provider, "subject-" + proof) : null);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly TestGateway? sqlite;
        public CosmosGatewayTests.FakeCosmosStore? Cosmos { get; }
        private Host(WebApplication app, TestGateway? sqlite, CosmosGatewayTests.FakeCosmosStore? cosmos)
        { this.app = app; client = app.GetTestClient(); this.sqlite = sqlite; Cosmos = cosmos; }
        public static async Task<Host> Start(bool cosmos = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = "https://travel.test" });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddSingleton<IExternalIdentityProvider, FakeIdentity>();
            TestGateway? sqlite = cosmos ? null : new TestGateway();
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(sqlite is not null ? sqlite : new CosmosGateway(store!));
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, sqlite, store);
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Invite(owner, trip, role);
            var response = await Redeem(invite.GetProperty("token").GetString()!, name);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var session = SessionFrom(await Body(response), response);
            return session with { Trip = trip };
        }
        public async Task<JsonElement> Invite(Session owner, string trip, string role, string? target = null)
        {
            var response = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role, targetUserId = target });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }
        public Task<HttpResponseMessage> Redeem(string token, string? name = null, bool? consent = null, Session? viewer = null) =>
            Send("POST", "/api/v1/auth/accept-invite", viewer, consent is null ? new { token, displayName = name } : (object)new { token, displayName = name, consent });
        public async Task Add(Session target, Session owner, string trip, string role)
        {
            var pending = await Send("POST", $"/api/v1/trips/{trip}/members", owner, new { userId = target.UserId, role });
            Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
            var invitation = (await Body(pending)).GetProperty("token").GetString()!;
            Assert.AreEqual(HttpStatusCode.NotFound, (await Send("GET", $"/api/v1/trips/{trip}", target)).StatusCode);
            var accepted = await Redeem(invitation, null, true, target);
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
            Assert.AreEqual(target.UserId, (await Body(accepted)).GetProperty("userId").GetString());
        }
        public async Task<string> Create(Session owner, string slug = "other-trip")
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = slug, slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("id").GetString()!;
        }
        public async Task<JsonElement[]> Rows(string table, string? trip = null, string? user = null)
        {
            var (cosmosType, userField) = table switch
            {
                "collaboration_commands" => ("collaboration", "actor_id"),
                "collaboration_conflicts" => ("conflict", "actor_id"),
                "collaboration_messages" => ("message", "author_id"),
                "audit_events" => ("audit", "actor_id"),
                "users" => ("user", "id"),
                _ => throw new ArgumentException("Unexpected test table", nameof(table))
            };
            if (sqlite is not null)
            {
                var predicates = new List<string>(); var args = new List<object?>();
                if (trip is not null) { predicates.Add("trip_id=?"); args.Add(trip); }
                if (user is not null) { predicates.Add(userField + "=?"); args.Add(user); }
                var sql = "SELECT * FROM " + table + (predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", predicates));
                return (await sqlite.Query(sql, args.ToArray(), default)).Rows.ToArray();
            }
            return Cosmos!.Snapshot().Where(item => item.Type == cosmosType && (trip is null || item.TripId == trip) &&
                (user is null || item.Data.OptionalText(userField) == user)).Select(item => item.Data).ToArray();
        }
        public Task<QueryResult> Query(string sql, object?[] args) =>
            sqlite is not null ? sqlite.Query(sql, args, default) : new CosmosGateway(Cosmos!).Query(sql, args, default);
        public async Task<string[]> ReplayMarkers() => sqlite is not null ?
            (await sqlite.Query("SELECT id FROM collaboration_replay_markers", [], default)).Rows.Select(row => row.Text("id")).ToArray() :
            Cosmos!.Snapshot().Where(item => item.Type == "collaboration-marker").Select(item => item.Data.Text("marker")).ToArray();
        public async Task ReassignConflict(string command, string actor, string? trip = null)
        {
            if (sqlite is not null)
            {
                var changed = await sqlite.Query("UPDATE collaboration_conflicts SET actor_id=?,trip_id=COALESCE(?,trip_id) WHERE command_id=? RETURNING id",
                    [actor, trip, command], default);
                Assert.AreEqual(1, changed.Rows.Count);
                return;
            }
            var conflict = Cosmos!.Snapshot().Single(item => item.Type == "conflict" && item.Data.Text("command_id") == command);
            var fields = conflict.Data.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            fields["actor_id"] = JsonSerializer.SerializeToElement(actor);
            if (trip is not null) fields["trip_id"] = JsonSerializer.SerializeToElement(trip);
            var changedItem = conflict with { TripId = trip ?? conflict.TripId, Data = JsonSerializer.SerializeToElement(fields) };
            Assert.IsTrue(await Cosmos.Commit([new(changedItem)], default));
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? viewer = null, object? body = null, string? key = null, bool bootstrap = false,
            string? csrfCookie = null, bool includeCsrfCookie = true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (viewer is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={viewer.Token}" +
                    (includeCsrfCookie ? $"; {Http.CsrfCookie}={csrfCookie ?? viewer.Csrf}" : ""));
                request.Headers.Add(Http.CsrfHeader, viewer.Csrf);
            }
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }
        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        public static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!,
                cookie.Split(';')[0].Split('=', 2)[1], body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "",
                body.GetProperty("sessionId").GetString()!);
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); sqlite?.Dispose(); }
    }
    private sealed record Session(string UserId, string Csrf, string Token, string Trip, string SessionId);
}
