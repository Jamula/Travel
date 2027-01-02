namespace Travel.Api.Data;

internal sealed record CosmosCommand(string Name, bool Read, int Count);

internal static class CosmosCommands
{
    private static readonly (string Sql, CosmosCommand Command)[] Commands =
    [
        (Sql.Health, new("health", true, 0)), (Sql.Session, new("session", true, 2)),
        (Sql.SessionMember, new("session-member", true, 5)),
        (Sql.PdfLogoutSession, new("pdf-logout-session", true, 2)),
        (Sql.Bootstrap, new("bootstrap", false, 14)), (Sql.Invite, new("invite", false, 21)),
        (Sql.InviteNonmember, new("invite-nonmember", false, 23)),
        (Sql.InviteTarget, new("invite-target", true, 2)), (Sql.CancelInvite, new("cancel-invite", false, 8)), (Sql.Redeem, new("redeem", false, 11)),
        (Sql.Redeem, new("redeem", false, 10)), (Sql.RedeemTargeted, new("redeem-targeted", false, 8)),
        (Sql.Recovery, new("recovery", false, 10)), (Sql.RotateRecovery, new("rotate", false, 6)),
        (Sql.RevokeSession, new("revoke-session", false, 4)), (Sql.RevokeMemberSession, new("revoke-member-session", false, 6)),
        (Sql.Trips, new("trips", true, 1)), (Sql.Trip, new("trip", true, 2)), (Sql.Member, new("member", true, 2)),
        (Sql.PdfMember, new("pdf-member", true, 2)),
        (Sql.Memberships, new("memberships", true, 1)),
        (Sql.EditTrip, new("edit-trip", false, 7)), (Sql.Members, new("members", true, 1)),
        (Sql.ChangeMember, new("change-member", false, 14)), (Sql.RemoveMember, new("remove-member", false, 12)),
        (Sql.Document, new("document", true, 2)), (Sql.SaveDocument, new("save-document", false, 5)),
        (M03Sql.Trips, new("m03-trips", true, 1)), (M03Sql.Trip, new("m03-trip", true, 2)),
        (M03Sql.TripCreate, new("m03-create", false, 9)), (M03Sql.Settings, new("m03-settings", false, 13)),
        (M03Sql.Lifecycle, new("m03-lifecycle", false, 14)), (M03Sql.Member, new("m03-member", false, 21)),
        (M03Sql.Templates, new("templates", true, 1)), (M03Sql.Template, new("template", true, 2)),
        (M03Sql.TemplateEntries, new("template-entries", true, 1)), (M03Sql.TemplateCreate, new("template-create", false, 6)),
        (M03Sql.TemplateUpdate, new("template-update", false, 8)), (M03Sql.TemplateDelete, new("template-delete", false, 6)),
        (M03Sql.Clone, new("clone", false, 12)), (M03Sql.ClonedEntries, new("cloned-entries", true, 1)),
        (M03Sql.RollbackClone, new("rollback-clone", false, 2)),
        (TemplateItinerarySql.Read, new("template-itinerary", true, 1)), (TemplateItinerarySql.Start, new("template-start", true, 1)),
        (TemplateItinerarySql.SourceCreate, new("template-source-create", false, 2)), (TemplateItinerarySql.Source, new("template-source", true, 1)),
        (TemplateItinerarySql.Copy, new("template-copy", false, 3)), (TemplateItinerarySql.CleanupEntries, new("template-cleanup-entries", false, 2)),
        (TemplateItinerarySql.CleanupSource, new("template-cleanup-source", false, 2)),
        (ImportSql.Import, new("import", false, 6)), (ImportSql.Itinerary, new("itinerary", true, 1)),
        (ImportSql.ItineraryEntry, new("itinerary-entry", true, 4)), (ImportSql.ItineraryCommand, new("itinerary-command", true, 3)),
        (ImportSql.ItineraryCreate, new("itinerary-create", false, 20)), (ImportSql.ItineraryEdit, new("itinerary-edit", false, 18)),
        (ImportSql.Reservations, new("reservations", true, 1)), (ImportSql.Sources, new("sources", true, 1)),
        (ImportSql.Source, new("source", true, 2)), (ImportSql.UpdateSource, new("update-source", false, 6)),
        (ImportSql.Documents, new("import-documents", true, 1)), (ImportSql.Document, new("import-document", true, 2)),
        (ImportSql.Conflicts, new("import-conflicts", true, 1)), (ImportSql.Transportation, new("transportation", true, 1)),
        (ImportSql.Readiness, new("readiness", true, 1)),
        (ImportSql.Draft, new("import-draft", true, 2)), (ImportSql.Preview, new("import-preview", false, 10)),
        (ImportSql.Existing, new("import-existing", true, 1)), (ImportSql.Known, new("import-known", true, 1)),
        (ImportSql.Confirm, new("import-confirm", false, 8)), (ImportSql.Command, new("import-command", false, 21)),
        (ManualReservationSql.List, new("manual-reservations", true, 1)), (ManualReservationSql.Read, new("manual-reservation", true, 2)),
        (ManualReservationSql.Command, new("manual-reservation-command", false, 24)),
        (ManualReservationSql.CreateCommand, new("manual-reservation-create-command", true, 3)),
        (ManualReservationSql.Create, new("manual-reservation-create", false, 14)),
        (M04Sql.Messages, new("messages", true, 3)), (M04Sql.Message, new("message", true, 2)),
        (M04Sql.Trip, new("m04-trip", true, 1)), (M04Sql.Command, new("collaboration-command", true, 4)),
        (M04Sql.Conflicts, new("conflicts", true, 1)), (M04Sql.Conflict, new("conflict", true, 1)),
        (M04Sql.History, new("history", true, 1)), (M04Sql.Identities, new("identities", true, 1)),
        (M04Sql.PurgeTarget, new("purge-target", true, 3)), (M04Sql.PurgeCandidates, new("purge-candidates", true, 2)),
        (M04Sql.Purge, new("purge", false, 14)),
        (M04Sql.PurgeRemaining, new("purge-remaining", true, 7)),
        (M04Sql.Identity, new("identity", true, 4)), (M04Sql.IdentityLink, new("identity-link", false, 9)),
        (M04Sql.IdentitySignIn, new("identity-signin", false, 9)),
        (M04Sql.IdentityUnlink, new("identity-unlink", false, 4)), (M04Sql.ContinuationCreate, new("identity-continuation-create", false, 11)),
        (M04Sql.ContinuationBind, new("identity-continuation-bind", false, 10)), (M04Sql.ContinuationComplete, new("identity-continuation-complete", false, 19)),
        (M04Sql.Create, new("message-create", false, 17)),
        (M04Sql.EditMessage, new("message-edit", false, 19)), (M04Sql.EditTrip, new("m04-edit", false, 16)),
        (McpSql.Grant, new("grant", false, 13)), (McpSql.GrantBound, new("grant-bound", false, 19)),
        (McpSql.BoundGrant, new("mcp-bound-grant", true, 5)), (McpSql.Revoke, new("mcp-revoke", false, 3)),
        (McpSql.Authenticate, new("mcp-authenticate", true, 3)), (McpSql.Find, new("mcp-find", true, 3)),
        (McpSql.Bind, new("mcp-bind", false, 12)), (McpSql.Unbind, new("mcp-unbind", false, 5)),
        (McpSql.ExternalAuthenticate, new("mcp-external-authenticate", true, 4)),
        (McpSql.Command, new("mcp-command", false, 27)), (McpSql.Suggestions, new("suggestions", true, 3)),
        (McpSql.SuggestionPage, new("suggestions", true, 5)),
        (McpSql.SuggestionsSnapshot, new("suggestions-snapshot", true, 3)),
        (McpSql.SuggestionVersion, new("suggestion-version", true, 1)),
        (IntegrationSql.Trip, new("integration-trip", true, 1)), (IntegrationSql.Revoked, new("integration-revoked", true, 3)),
        (IntegrationSql.Revoke, new("integration-revoke", false, 5)), (IntegrationSql.Event, new("integration-event", false, 10)),
        (IntegrationSql.State, new("integration-state", true, 4)), (IntegrationSql.Fallback, new("integration-fallback", false, 6)),
        (IntegrationSql.ReadFallback, new("integration-read-fallback", true, 3)),
        (M07Sql.Access, new("m07-access", true, 2)), (M07Sql.Trip, new("m07-trip", true, 2)),
        (M07Sql.Reminder, new("reminder", true, 2)), (M07Sql.ReminderByKey, new("reminder-key", true, 2)),
        (M07Sql.Reminders, new("reminders", true, 1)), (M07Sql.Schedule, new("schedule", false, 13)),
        (M07Sql.ScheduleWithSource, new("schedule-source", false, 14)),
        (M07Sql.ReminderSource, new("reminder-source", true, 2)),
        (M07Sql.ReminderSources, new("reminder-sources", true, 2)),
        (M07Sql.Retry, new("retry", false, 10)), (M07Sql.Due, new("due", true, 4)),
        (M07Sql.ClaimDue, new("claim", false, 6)), (M07Sql.Finish, new("finish", false, 6)),
        (M07Sql.Interrupted, new("interrupted", false, 4)), (M07Sql.Sources, new("freshness-sources", true, 1)),
        (M07Sql.Source, new("freshness-source", true, 2)), (M07Sql.Freshness, new("freshness", false, 8)),
        (M07Sql.Entries, new("entries", true, 3)), (M07Sql.Entry, new("entry", true, 2)),
        (M07Sql.AddEntry, new("add-entry", false, 9)), (M07Sql.Itinerary, new("archive-itinerary", true, 1)),
        (M07Sql.Reservations, new("archive-reservations", true, 1)),
        (TripItSql.State, new("tripit-state", true, 1)), (TripItSql.Generation, new("tripit-generation", true, 2)),
        (TripItSql.SessionActive, new("tripit-session-active", true, 3)),
        (TripItSql.SaveState, new("tripit-save-state", false, 16)), (TripItSql.Complete, new("tripit-complete", false, 24)),
        (TripItSql.Revoke, new("tripit-revoke", false, 7)),
        (TripItSql.PendingRevocations, new("tripit-revocations-pending", true, 0)),
        (TripItSql.PendingOwnerRevocations, new("tripit-owner-revocations-pending", true, 1)),
        (TripItSql.SaveRevocation, new("tripit-save-revocation", false, 5)), (TripItSql.FinishRevocation, new("tripit-finish-revocation", false, 1)),
        (TripItSql.DeleteState, new("tripit-delete-state", false, 1)), (TripItSql.DeleteRequests, new("tripit-delete-requests", false, 4)),
        (TripItSql.DeleteOwnerState, new("tripit-delete-owner-state", false, 3)), (TripItSql.DeleteOwnerDrafts, new("tripit-delete-owner-drafts", false, 3)),
        (TripItSql.PendingCleanup, new("tripit-cleanup-pending", true, 0)), (TripItSql.CleanupOwner, new("tripit-cleanup-owner", false, 3)),
        (TripItSql.Draft, new("tripit-draft", true, 3)),
        (TripItSql.SaveDraft, new("tripit-save-draft", false, 13)), (TripItSql.DeleteDraft, new("tripit-delete-draft", false, 9))
    ];

    public static bool IsSupported(string sql) => Commands.Any(command => command.Sql == sql);
    public static bool IsSupported(string sql, int parameterCount) => Commands.Any(command => command.Sql == sql && command.Command.Count == parameterCount);

    internal static bool TryResolve(string sql, object?[] args, out CosmosCommand command)
    {
        foreach (var candidate in Commands)
            if (candidate.Sql == sql && candidate.Command.Count == args.Length)
            {
                command = candidate.Command;
                return true;
            }
        command = new("", false, 0);
        return false;
    }

    internal static async Task<IReadOnlyList<object?>> Read(CosmosCommand command, object?[] a, CosmosContext c)
    {
        var m01 = await ReadM01(command.Name, a, c);
        if (m01 is not null) return m01;
        return await CosmosFeatureCommands.Read(command.Name, a, c);
    }

    internal static async Task<IReadOnlyList<object?>> Write(CosmosCommand command, object?[] a, CosmosContext c)
    {
        var m01 = await WriteM01(command.Name, a, c);
        if (m01 is not null) return m01;
        return await CosmosFeatureCommands.Write(command.Name, a, c);
    }

    private static async Task<IReadOnlyList<object?>?> ReadM01(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "session":
                var sessions = await c.List("session");
                var session = sessions.FirstOrDefault(row => row.Text("token_hash") == S(a[0]) && row.Text("revoked_at") is null && Active(row.Text("expires_at"), S(a[1])));
                return session is null ? [] : (await c.User(session.Text("user_id"))) is { } user ?
                    [CosmosRow.Map(("id", session.Text("id")), ("user_id", session.Text("user_id")), ("csrf_hash", session.Text("csrf_hash")),
                        ("expires_at", session.Text("expires_at")), ("is_owner", user.Number("is_owner")))] : [];
            case "pdf-logout-session":
                var logoutSession = await c.Session(S(a[0]));
                return logoutSession is null || logoutSession.Text("user_id") != S(a[1]) ? [] :
                    [CosmosRow.Map(("revoked_at", logoutSession.Text("revoked_at")))];
            case "session-member":
                if (string.IsNullOrEmpty(S(a[2])) || string.IsNullOrEmpty(S(a[3])) || string.IsNullOrEmpty(S(a[4]))) return [];
                var memberSession = await ActiveMemberSession(c, a);
                if (memberSession is null) return [];
                var memberRole = await c.FreshMember(S(a[3]), memberSession.Text("user_id"));
                if (memberRole is null) return [];
                var confirmedSession = await ActiveMemberSession(c, a);
                if (confirmedSession is null || confirmedSession.Key != memberSession.Key || confirmedSession.ETag != memberSession.ETag ||
                    confirmedSession.Text("user_id") != memberSession.Text("user_id")) return [];
                var confirmedRole = await c.FreshMember(S(a[3]), confirmedSession.Text("user_id"));
                if (confirmedRole is null || confirmedRole.Text("role") != memberRole.Text("role") || confirmedRole.ETag != memberRole.ETag) return [];
                return [CosmosRow.Map(("role", confirmedRole.Text("role")))];
            case "invite-target":
                var invite = await c.Invite(S(a[0]));
                return invite is not null && invite.Text("consumed_at") is null && Active(invite.Text("expires_at"), S(a[1])) &&
                    await CosmosInvitations.Current(c, invite) ?
                    [CosmosRow.Map(("target_user_id", invite.Text("target_user_id")), ("trip_id", invite.Text("trip_id")), ("role", invite.Text("role")))] : [];
            case "trips" or "m03-trips":
                var trips = new List<object?>();
                foreach (var member in await c.List("member"))
                    if (member.Text("user_id") == S(a[0]) && await c.Trip(member.Text("trip_id")) is { } trip)
                        trips.Add(Trip(trip, member, n == "m03-trips"));
                return trips.OrderBy(row => n == "m03-trips" && Field(row, "archived_at") is not null ? 1 : 0)
                    .ThenBy(row => n == "m03-trips" ? Field(row, "start_date") ?? "9999-12-31" : Field(row, "slug"), StringComparer.Ordinal)
                    .ThenBy(row => Field(row, "slug"), StringComparer.Ordinal).ToArray();
            case "memberships":
                return (await c.Memberships(S(a[0])!))
                    .OrderBy(member => member.Text("trip_id"), StringComparer.Ordinal)
                    .Select(member => (object?)CosmosRow.Map(("id", member.Text("trip_id")), ("role", member.Text("role")))).ToArray();
            case "trip" or "m03-trip":
                var membership = await c.Member(S(a[1]), S(a[0]));
                return membership is not null && await c.Trip(S(a[1])) is { } current ? [Trip(current, membership, n == "m03-trip")] : [];
            case "member":
                var ordinaryMember = await c.Member(S(a[0]), S(a[1]));
                return ordinaryMember is null ? [] : [CosmosRow.Map(("role", ordinaryMember.Text("role")))];
            case "pdf-member":
                var strongRole = await c.FreshMember(S(a[0]), S(a[1]));
                return strongRole is null ? [] : [CosmosRow.Map(("role", strongRole.Text("role")))];
            case "m07-access":
                var role = await c.Member(S(a[0]), S(a[1]));
                return role is null ? [] : [CosmosRow.Map(("role", role.Text("role")))];
            case "members":
                var members = new List<object?>();
                foreach (var item in await c.List("member", S(a[0])))
                    if (await c.User(item.Text("user_id")) is { } memberUser)
                        members.Add(CosmosRow.Map(("user_id", item.Text("user_id")), ("display_name", memberUser.Text("display_name")), ("role", item.Text("role"))));
                return members.OrderBy(row => Field(row, "user_id"), StringComparer.Ordinal).ToArray();
            case "document":
                var document = await c.Read("document", S(a[0])!, S(a[1])!);
                return document is null ? [] : [CosmosRow.Map(("object_key", document.Text("object_key")))];
            default: return null;
        }
    }

    private static async Task<IReadOnlyList<object?>?> WriteM01(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "bootstrap":
                if ((await c.List("user")).Any(user => user.Flag("is_owner")) || await c.Slug(S(a[11])!) || await c.SessionHash(S(a[4])!) ||
                    await c.Recovery(S(a[12])) is not null || await c.Session(S(a[5])) is not null || !await c.Command(S(a[0])!)) return [];
                c.New("user", [S(a[1])!], CosmosRow.Map(("id", a[1]), ("display_name", a[7]), ("is_owner", 1), ("created_at", a[13])));
                c.New("trip", [S(a[2])!], CosmosRow.Map(("id", a[2]), ("slug", a[11]), ("title", a[10]), ("revision", 1),
                    ("created_at", a[13]), ("updated_at", a[13]), ("updated_by", null)), S(a[2]));
                c.Reserve(S(a[11])!, S(a[2])!);
                c.New("member", [S(a[2])!, S(a[1])!], CosmosRow.Map(("trip_id", a[2]), ("user_id", a[1]), ("role", "owner"), ("created_at", a[13])), S(a[2]));
                Session(c, S(a[5])!, S(a[1])!, S(a[4])!, S(a[6])!, S(a[9])!, S(a[13])!);
                Recovery(c, S(a[12])!, S(a[1])!, S(a[8])!, S(a[13])!);
                c.Audit(S(a[1])!, S(a[2]), "owner.bootstrap", S(a[13])!);
                return [CosmosRow.Map(("id", a[0]), ("user_id", a[1]), ("trip_id", a[2]), ("session_id", a[5]))];
            case "invite" or "invite-nonmember":
                var fence = a[3] is null ? null : await CosmosInvitations.Fence(c, S(a[1])!, S(a[3])!);
                var pending = CosmosInvitations.Pending(fence, S(a[20]));
                if (!await c.Owner(S(a[8]), S(a[9])) || a[3] is not null && await c.User(S(a[3])) is null ||
                    n == "invite-nonmember" && await c.Member(S(a[21]), S(a[22])) is not null ||
                    a[3] is not null && S(a[13]) != "owner" && (await c.Member(S(a[14]), S(a[15])))?.Text("role") == "owner" && await c.Owners(S(a[16])!) == 1 ||
                    a[3] is not null && pending.Count >= 32 ||
                    await c.Invite(S(a[5])) is not null || await c.Read("invite-id", S(a[0])!) is not null) return [];
                if (a[3] is not null)
                {
                    pending[S(a[5])!] = S(a[6])!;
                    CosmosInvitations.Save(c, fence, S(a[1])!, S(a[3])!, CosmosInvitations.Generation(fence), pending);
                }
                c.New("invite", [S(a[5])!], CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("created_by", a[2]), ("target_user_id", a[3]),
                    ("role", a[4]), ("token_hash", a[5]), ("expires_at", a[6]), ("created_at", a[7]), ("consumed_at", null), ("consumed_by", null),
                    ("generation", a[3] is null ? null : CosmosInvitations.Generation(fence))), S(a[1]));
                c.New("invite-id", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("token_hash", a[5])));
                c.Audit(S(a[2])!, S(a[1]), "invite.create", S(a[7])!);
                return [CosmosRow.Map(("id", a[0]))];
            case "cancel-invite":
                var index = await c.Read("invite-id", S(a[0])!);
                var cancellation = index?.Text("token_hash") is { } hash ? await c.Invite(hash) : null;
                if (cancellation is null) cancellation = await c.LegacyInvite(S(a[1])!, S(a[0])!);
                if (cancellation is null || cancellation.Text("trip_id") != S(a[1]) || !await c.Owner(S(a[6]), S(a[7]))) return [];
                if (cancellation.Text("consumed_at") is not null) return [CosmosRow.Map(("id", a[0]))];
                if (index is not null && index.Text("token_hash") is null && cancellation.Text("token_hash") is { } tokenHash)
                { index.Values["token_hash"] = tokenHash; c.Put(index); }
                else if (index is null && cancellation.Text("token_hash") is { } legacyHash)
                    c.New("invite-id", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("token_hash", legacyHash)));
                cancellation.Values["consumed_at"] = a[3]; cancellation.Values["cancelled_by"] = a[2]; c.Put(cancellation);
                if (cancellation.Text("target_user_id") is { } recipient)
                    await CosmosInvitations.Release(c, S(a[1])!, recipient, cancellation.Text("token_hash")!, S(a[3]));
                c.Audit(S(a[2])!, S(a[1]), "invite.cancel", S(a[3])!);
                return [CosmosRow.Map(("id", a[0]))];
            case "redeem-targeted":
                var existingHash = S(a[3]);
                var existingNow = S(a[2]);
                var existingSession = await c.Session(S(a[1]));
                var existingInvite = await c.Invite(existingHash);
                if (existingInvite is null || existingInvite.Text("target_user_id") is not { } existingTarget ||
                    existingTarget != S(a[5]) || existingSession is null || existingSession.Text("user_id") != existingTarget ||
                    existingSession.Text("revoked_at") is not null || !Active(existingSession.Text("expires_at"), S(a[7])) ||
                    existingInvite.Text("consumed_at") is not null || !Active(existingInvite.Text("expires_at"), existingNow) ||
                    !await CosmosInvitations.Current(c, existingInvite) || !await c.Command(S(a[0])!)) return [];
                var existingMember = await c.Member(existingInvite.Text("trip_id"), existingTarget);
                if (existingInvite.Text("role") != "owner" && existingMember?.Text("role") == "owner" &&
                    await c.Owners(existingInvite.Text("trip_id")!) == 1) return [];
                await CosmosInvitations.Release(c, existingInvite.Text("trip_id")!, existingTarget, existingHash!, existingNow);
                existingInvite.Values["consumed_at"] = existingNow; existingInvite.Values["consumed_by"] = existingTarget; c.Put(existingInvite);
                if (existingMember?.Text("role") == "owner" && existingInvite.Text("role") != "owner")
                    await CosmosTripIt.LoseOwnership(c, existingInvite.Text("trip_id")!, existingTarget);
                if (existingMember is not null)
                {
                    if (existingMember.Text("role") != existingInvite.Text("role"))
                        await CosmosInvitations.Invalidate(c, existingInvite.Text("trip_id")!, existingTarget, S(a[0])!);
                    existingMember.Values["role"] = existingInvite.Text("role"); c.Put(existingMember);
                }
                else c.New("member", [existingInvite.Text("trip_id")!, existingTarget], CosmosRow.Map(("trip_id", existingInvite.Text("trip_id")),
                    ("user_id", existingTarget), ("role", existingInvite.Text("role")), ("created_at", existingNow)), existingInvite.Text("trip_id"));
                c.Audit(existingTarget, existingInvite.Text("trip_id"), "invite.redeem", existingNow!);
                return [CosmosRow.Map(("id", a[0]), ("user_id", existingTarget), ("trip_id", existingInvite.Text("trip_id")),
                    ("session_id", existingSession.Text("id")), ("expires_at", existingSession.Text("expires_at")))];
            case "redeem":
                var inviteHash = S(a[8]);
                var redeemNow = S(a[9]);
                var redeemPrincipal = a.Length > 10 ? S(a[10]) : null;
                var redeem = await c.Invite(inviteHash);
                if (redeem is null || redeem.Text("consumed_at") is not null || !Active(redeem.Text("expires_at"), redeemNow) ||
                    !await CosmosInvitations.Current(c, redeem) ||
                    redeem.Text("target_user_id") is { } principal && principal != redeemPrincipal ||
                    redeem.Text("target_user_id") is { } target && redeem.Text("role") != "owner" &&
                    (await c.Member(redeem.Text("trip_id"), target))?.Text("role") == "owner" && await c.Owners(redeem.Text("trip_id")!) == 1 ||
                    !await c.Command(S(a[0])!) || await c.Session(S(a[3])) is not null || await c.SessionHash(S(a[2])!)) return [];
                var userId = redeem.Text("target_user_id") ?? S(a[1])!;
                if (redeem.Text("target_user_id") is { } invited)
                    await CosmosInvitations.Release(c, redeem.Text("trip_id")!, invited, inviteHash!, S(a[6]));
                if (redeem.Text("target_user_id") is null)
                    c.New("user", [userId], CosmosRow.Map(("id", userId), ("display_name", a[5]), ("is_owner", 0), ("created_at", a[6])));
                redeem.Values["consumed_at"] = a[6]; redeem.Values["consumed_by"] = userId; c.Put(redeem);
                var oldMember = await c.Member(redeem.Text("trip_id"), userId);
                if (oldMember?.Text("role") == "owner" && redeem.Text("role") != "owner")
                    await CosmosTripIt.LoseOwnership(c, redeem.Text("trip_id")!, userId);
                if (oldMember is not null)
                {
                    if (oldMember.Text("role") != redeem.Text("role") && redeem.Text("target_user_id") is not null)
                        await CosmosInvitations.Invalidate(c, redeem.Text("trip_id")!, userId, S(a[0])!);
                    oldMember.Values["role"] = redeem.Text("role"); c.Put(oldMember);
                }
                else c.New("member", [redeem.Text("trip_id")!, userId], CosmosRow.Map(("trip_id", redeem.Text("trip_id")),
                    ("user_id", userId), ("role", redeem.Text("role")), ("created_at", a[6])), redeem.Text("trip_id"));
                Session(c, S(a[3])!, userId, S(a[2])!, S(a[4])!, S(a[7])!, S(a[6])!);
                c.Audit(userId, redeem.Text("trip_id"), "invite.redeem", S(a[6])!);
                return [CosmosRow.Map(("id", a[0]), ("user_id", userId), ("trip_id", redeem.Text("trip_id")), ("session_id", a[3]))];
            case "recovery":
                var recovery = await c.Recovery(S(a[8]));
                if (recovery is null || recovery.Text("used_at") is not null || !Active(recovery.Text("expires_at"), S(a[9])) ||
                    await c.User(recovery.Text("user_id")) is not { } owner || !owner.Flag("is_owner") || await c.SessionHash(S(a[1])!) ||
                    await c.Session(S(a[2])) is not null || await c.Recovery(S(a[4])) is not null || !await c.Command(S(a[0])!)) return [];
                recovery.Values["used_at"] = a[5]; c.Put(recovery);
                foreach (var current in await c.List("session"))
                    if (current.Text("user_id") == owner.Text("id") && current.Text("revoked_at") is null)
                    {
                        current.Values["revoked_at"] = a[5]; current.Values["revoked_by"] = owner.Text("id"); c.Put(current);
                        c.Audit(owner.Text("id")!, null, "session.revoke", S(a[5])!);
                    }
                Recovery(c, S(a[4])!, owner.Text("id")!, S(a[7])!, S(a[5])!);
                Session(c, S(a[2])!, owner.Text("id")!, S(a[1])!, S(a[3])!, S(a[6])!, S(a[5])!);
                c.Audit(owner.Text("id")!, null, "owner.recovery", S(a[5])!);
                return [CosmosRow.Map(("id", a[0]), ("user_id", owner.Text("id")), ("session_id", a[2]))];
            case "rotate":
                if (await c.User(S(a[1])) is not { } rotateOwner || !rotateOwner.Flag("is_owner") || await c.User(S(a[5])) is null ||
                    await c.Recovery(S(a[2])) is not null || !await c.Command(S(a[0])!)) return [];
                foreach (var token in await c.List("recovery"))
                    if (token.Text("user_id") == S(a[1]) && token.Text("used_at") is null) { token.Values["used_at"] = a[3]; c.Put(token); }
                Recovery(c, S(a[2])!, S(a[1])!, S(a[4])!, S(a[3])!);
                c.Audit(S(a[1])!, null, "owner.recovery.rotate", S(a[3])!);
                return [CosmosRow.Map(("id", a[0]), ("user_id", a[1]))];
            case "revoke-session" or "revoke-member-session":
                var toRevoke = await c.Session(S(a[2]));
                if (toRevoke is null || toRevoke.Text("revoked_at") is not null ||
                    n == "revoke-session" && toRevoke.Text("user_id") != S(a[3]) ||
                    n == "revoke-member-session" && (!await c.Owner(S(a[3]), S(a[4])) || await c.Member(S(a[5]), toRevoke.Text("user_id")) is null)) return [];
                toRevoke.Values["revoked_at"] = a[0]; toRevoke.Values["revoked_by"] = a[1]; c.Put(toRevoke);
                c.Audit(S(a[1])!, null, "session.revoke", S(a[0])!);
                return [CosmosRow.Map(("id", a[2]))];
            case "edit-trip":
                var edit = await c.Trip(S(a[3]));
                if (edit is null || edit.Number("revision") != N(a[4]) || !await c.Editor(S(a[5]), S(a[6]))) return [];
                if (edit.Text("title") != S(a[0])) c.Audit(S(a[2])!, S(a[3]), "trip.edit", S(a[1])!, edit.Number("revision") + 1);
                edit.Values["title"] = a[0]; edit.Values["revision"] = edit.Number("revision") + 1; edit.Values["updated_at"] = a[1]; edit.Values["updated_by"] = a[2]; c.Put(edit);
                return [CosmosRow.Map(("id", edit.Text("id")), ("slug", edit.Text("slug")), ("title", edit.Text("title")), ("revision", edit.Number("revision")),
                    ("archived_at", edit.Text("archived_at")))];
            case "change-member" or "remove-member":
                var targetMember = await c.Member(S(a[2]), S(a[3]));
                var oldRole = targetMember?.Text("role");
                if (!await c.Owner(S(n == "change-member" ? a[6] : a[5]), S(n == "change-member" ? a[7] : a[6])) || targetMember is null ||
                    await c.Member(S(n == "change-member" ? a[8] : a[7]), S(n == "change-member" ? a[9] : a[8])) is null ||
                    n == "change-member" && S(a[10]) != "owner" && targetMember.Text("role") == "owner" && await c.Owners(S(a[13])!) <= 1 ||
                    n == "remove-member" && targetMember.Text("role") == "owner" && await c.Owners(S(a[11])!) <= 1 ||
                    !await c.Command(S(a[0])!)) return [];
                if (targetMember.Text("role") == "owner" && (n == "remove-member" || S(a[4]) != "owner"))
                    await CosmosTripIt.LoseOwnership(c, S(a[2])!, S(a[3])!);
                if (n == "change-member")
                {
                    if (targetMember.Text("role") != S(a[4]))
                        await CosmosInvitations.Invalidate(c, S(a[2])!, S(a[3])!, S(a[0])!);
                    targetMember.Values["role"] = a[4]; c.Put(targetMember);
                }
                else { await CosmosInvitations.Invalidate(c, S(a[2])!, S(a[3])!, S(a[0])!); c.Delete(targetMember); }
                c.Audit(S(a[1])!, S(a[2]), n == "change-member" ? "member.role" : "member.remove", S(a[n == "change-member" ? 5 : 4])!);
                return [n == "change-member" ? CosmosRow.Map(("user_id", a[3]), ("role", a[4]), ("old_role", oldRole)) : CosmosRow.Map(("user_id", a[3]))];
            case "save-document":
                var doc = await c.Read("document", S(a[0])!, S(a[1])!);
                if ((await c.List("document")).Any(row => row.Text("object_key") == S(a[2]) &&
                    (row.Text("trip_id") != S(a[0]) || row.Text("key") != S(a[1])))) return [];
                if (doc is null) doc = c.New("document", [S(a[0])!, S(a[1])!], CosmosRow.Map(("trip_id", a[0]), ("key", a[1]), ("object_key", a[2]), ("revision", 0)), S(a[0]));
                doc.Values["revision"] = doc.Number("revision") + 1;
                doc.Values["created_by"] = a[3]; doc.Values["created_at"] = a[4]; c.Put(doc);
                c.Audit(S(a[3])!, S(a[0]), "document.write", S(a[4])!);
                return [CosmosRow.Map(("key", a[1]))];
            default: return null;
        }

    }

    private static void Session(CosmosContext c, string id, string user, string hash, string csrf, string expiry, string now) =>
        c.New("session", [id], CosmosRow.Map(("id", id), ("user_id", user), ("token_hash", hash), ("csrf_hash", csrf), ("expires_at", expiry),
            ("created_at", now), ("revoked_at", null), ("revoked_by", null)));
    private static void Recovery(CosmosContext c, string hash, string user, string expiry, string now) =>
        c.New("recovery", [hash], CosmosRow.Map(("token_hash", hash), ("user_id", user), ("expires_at", expiry), ("created_at", now), ("used_at", null)));

    private static async Task<CosmosRow?> ActiveMemberSession(CosmosContext c, object?[] a)
    {
        var row = await c.FreshSession(S(a[4]));
        return row is not null && row.Text("id") == S(a[4]) && row.Text("token_hash") == S(a[0]) && row.Text("revoked_at") is null &&
            Active(row.Text("expires_at"), S(a[1])) && row.Text("user_id") == S(a[2]) ? row : null;
    }

    internal static string? S(object? value) => value as string;
    internal static long N(object? value) => CosmosRow.OptionalNumber(value) ?? 0;
    internal static bool Active(string? expires, string? now) => expires is not null && now is not null && string.CompareOrdinal(expires, now) > 0;
    internal static string? Field(object? row, string key) => row is Dictionary<string, object?> fields ? fields.GetValueOrDefault(key) as string : null;
    internal static Dictionary<string, object?> Trip(CosmosRow trip, CosmosRow member, bool extended)
    {
        var result = CosmosRow.Map(("id", trip.Text("id")), ("slug", trip.Text("slug")), ("title", trip.Text("title")),
            ("revision", trip.Number("revision")), ("role", member.Text("role")), ("archived_at", trip.Text("archived_at")));
        if (extended)
            foreach (var key in new[] { "start_date", "end_date", "budget", "currency", "time_zone", "preferences" })
                result[key] = trip.Values.GetValueOrDefault(key);
        return result;
    }
}

internal static class CosmosInvitations
{
    private const string Initial = "initial";
    internal static Task<CosmosRow?> Fence(CosmosContext c, string trip, string user) => c.Read("invite-fence", trip, user);
    internal static string Generation(CosmosRow? fence) => fence?.Text("generation") ?? Initial;
    internal static Dictionary<string, string> Pending(CosmosRow? fence, string? now)
    {
        var pending = fence?.Values.GetValueOrDefault("pending");
        var values = pending is Dictionary<string, object?> rows ? rows.Where(pair => pair.Value is string)
            .ToDictionary(pair => pair.Key, pair => (string)pair.Value!, StringComparer.Ordinal) :
            pending is Dictionary<string, string> strings ? strings : [];
        return values.Where(pair => now is not null && string.CompareOrdinal(pair.Value, now) > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }
    internal static void Save(CosmosContext c, CosmosRow? fence, string trip, string user, string generation, Dictionary<string, string> pending)
    {
        var values = CosmosRow.Map(("trip_id", trip), ("target_user_id", user), ("generation", generation), ("pending", pending));
        if (fence is null) c.New("invite-fence", [trip, user], values, trip);
        else { fence.Values["generation"] = generation; fence.Values["pending"] = pending; c.Put(fence); }
    }
    internal static async Task<bool> Current(CosmosContext c, CosmosRow invite)
    {
        if (invite.Text("target_user_id") is not { } target) return true;
        var fence = await Fence(c, invite.Text("trip_id")!, target);
        return (invite.Text("generation") ?? Initial) == Generation(fence);
    }
    internal static async Task Invalidate(CosmosContext c, string trip, string user, string command)
    {
        var fence = await Fence(c, trip, user);
        Save(c, fence, trip, user, command, []);
    }
    internal static async Task Release(CosmosContext c, string trip, string user, string hash, string? now)
    {
        var fence = await Fence(c, trip, user);
        if (fence is null) return;
        var pending = Pending(fence, now);
        if (pending.Remove(hash)) Save(c, fence, trip, user, Generation(fence), pending);
    }
}
