using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosCollaborationCommands
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "messages" or "message":
                var messages = await c.List("message", S(a[0]));
                return messages.Where(row => n == "message" ? row.Text("id") == S(a[1]) : a[1] is null || row.Text("kind") == S(a[1]))
                    .OrderBy(row => row.Text("created_at"), StringComparer.Ordinal).ThenBy(row => row.Text("id"), StringComparer.Ordinal).Cast<object?>().ToArray();
            case "m04-trip":
                var trip = await c.Trip(S(a[0]));
                return trip is null ? [] : [CosmosFeatureCommands.Project(trip, "title", "revision", "archived_at")];
            case "collaboration-command":
                var command = await c.Read("collaboration", S(a[0])!, S(a[1])!, S(a[2])!);
                return command is null ? [] : command.Type == "collaboration-marker" ? [CosmosRow.Map(("marker", a[3]))] : [command];
            case "conflicts":
                return (await c.List("conflict", S(a[0]))).OrderBy(row => row.Text("created_at"), StringComparer.Ordinal)
                    .ThenBy(row => row.Text("id"), StringComparer.Ordinal).Cast<object?>().ToArray();
            case "conflict":
                var conflict = (await c.Collaboration(CosmosCollaborationQuery.Conflicts, null, null, [S(a[0])!], 1)).FirstOrDefault();
                return conflict is null ? [] : [conflict];
            case "history":
                return (await c.List("audit", S(a[0]))).OrderBy(row => row.Text("created_at"), StringComparer.Ordinal)
                    .ThenBy(row => row.Text("id"), StringComparer.Ordinal).Select(row => (object?)CosmosFeatureCommands.Project(row, "id", "actor_id", "action", "revision", "created_at")).ToArray();
            case "purge-target":
                return [CosmosRow.Map(("exists_user", await c.User(S(a[0])) is not null), ("member", await c.Member(S(a[1]), S(a[2])) is not null))];
            case "purge-candidates":
                return (await c.Collaboration(CosmosCollaborationQuery.Commands, S(a[0]), S(a[1]), null, 40))
                    .Select(row => (object?)CosmosFeatureCommands.Project(row, "id", "key")).ToArray();
            case "purge-remaining":
                if (!await c.Owner(S(a[2]), S(a[3])) || await c.User(S(a[4])) is null || await c.Member(S(a[5]), S(a[6])) is not null) return [];
                return [CosmosRow.Map(("remaining", (await c.Collaboration(CosmosCollaborationQuery.Remaining, S(a[0]), S(a[1]), null, 1)).Count > 0))];
            case "identities":
                return (await c.List("identity")).Where(row => row.Text("user_id") == S(a[0])).OrderBy(row => row.Text("provider"), StringComparer.Ordinal)
                    .Select(row => (object?)CosmosFeatureCommands.Project(row, "id", "provider", "linked_at")).ToArray();
            case "identity":
                var identity = (await c.List("identity")).Where(row => row.Text("provider") == S(a[0]) && row.Text("subject_hash") == S(a[1]) ||
                    row.Text("user_id") == S(a[2]) && row.Text("provider") == S(a[3])).ToArray();
                return identity.OrderBy(row => row.Text("provider") == S(a[0]) && row.Text("subject_hash") == S(a[1]) ? 0 : 1)
                    .ThenBy(row => row.Text("id"), StringComparer.Ordinal).Cast<object?>().ToArray();
            case "mcp-authenticate":
                if (S(a[0]) is not { } hash) return [];
                var tokenIndex = await c.Read("grant-token", hash);
                var grant = tokenIndex is null
                    ? await LegacyTokenGrant(c, hash)
                    : tokenIndex.Text("grant_id") is { } grantId ? await c.Read("grant", grantId) : null;
                if (grant is null || grant.Text("token_hash") != hash || grant.Text("revoked_at") is not null ||
                    !CosmosCommands.Active(grant.Text("expires_at"), S(a[1])) ||
                    await c.Session(grant.Text("session_id")) is not { } session || session.Text("user_id") != grant.Text("actor_id") ||
                    session.Text("revoked_at") is not null || !CosmosCommands.Active(session.Text("expires_at"), S(a[2])) ||
                    await c.User(grant.Text("actor_id")) is not { } user) return [];
                return [CosmosRow.Map(("actor_id", grant.Text("actor_id")), ("trip_id", grant.Text("trip_id")), ("scope", grant.Text("scope")),
                    ("session_id", session.Text("id")), ("csrf_hash", session.Text("csrf_hash")), ("is_owner", user.Number("is_owner")))];
            case "mcp-external-authenticate":
                var bound = await SubjectGrant(c, S(a[0]), S(a[1]), S(a[2]), S(a[3]), null, true);
                if (bound is null || await c.Session(bound.Text("session_id")) is not { } externalSession ||
                    await c.User(bound.Text("actor_id")) is not { } externalUser) return [];
                return [CosmosRow.Map(("actor_id", bound.Text("actor_id")), ("trip_id", bound.Text("trip_id")), ("scope", bound.Text("scope")),
                    ("session_id", externalSession.Text("id")), ("csrf_hash", externalSession.Text("csrf_hash")), ("is_owner", externalUser.Number("is_owner")))];
            case "mcp-bound-grant":
                var owned = await SubjectGrant(c, S(a[0]), S(a[1]), S(a[3]), S(a[4]), S(a[2]), false);
                if (owned is null) return [];
                return [CosmosRow.Map(("id", owned.Text("id")))];
            case "mcp-find":
                var mcp = await c.Read("mcp", S(a[0])!, S(a[1])!, S(a[2])!);
                return mcp is null ? [] : [CosmosFeatureCommands.Project(mcp, "id", "tool", "fingerprint", "result")];
            default: throw new DataUnavailableException();
        }
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "identity-signin":
                var linked = (await c.List("identity")).FirstOrDefault(row => row.Text("provider") == S(a[5]) && row.Text("subject_hash") == S(a[6]));
                if (linked is null || await c.User(linked.Text("user_id")) is null || await c.Session(S(a[7])) is not null ||
                    await c.SessionHash(S(a[8])!)) return [];
                c.New("session", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("user_id", linked.Text("user_id")), ("token_hash", a[1]),
                    ("csrf_hash", a[2]), ("expires_at", a[3]), ("created_at", a[4]), ("revoked_at", null), ("revoked_by", null)));
                return [CosmosRow.Map(("id", a[0]), ("user_id", linked.Text("user_id")))];
            case "identity-link":
                if (await c.User(S(a[1])) is null || (await c.List("identity")).Any(row => row.Text("provider") == S(a[2]) && row.Text("subject_hash") == S(a[3]) ||
                    row.Text("user_id") == S(a[1]) && row.Text("provider") == S(a[2])) || await c.Read("identity", S(a[0])!) is not null) return [];
                c.New("identity", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("user_id", a[1]), ("provider", a[2]), ("subject_hash", a[3]), ("linked_at", a[4])));
                c.Audit(S(a[1])!, null, "identity.link", S(a[4])!);
                return [CosmosRow.Map(("id", a[0]))];
            case "identity-unlink":
                var identity = (await c.List("identity")).FirstOrDefault(row => row.Text("user_id") == S(a[1]) && row.Text("provider") == S(a[2]));
                var generation = await c.Read("oidc-generation", S(a[1])!, S(a[2])!);
                if (identity is null && !await c.HasActiveContinuation(S(a[1])!, S(a[2])!, generation?.Text("generation") ?? "initial", S(a[3])!)) return [];
                if (generation?.Text("generation") == S(a[0])) return [CosmosRow.Map(("linked", identity is null ? 0 : 1))];
                if (generation is null) c.New("oidc-generation", [S(a[1])!, S(a[2])!], CosmosRow.Map(("user_id", a[1]), ("provider", a[2]), ("generation", a[0]), ("updated_at", a[3])));
                else { generation.Values["generation"] = a[0]; generation.Values["updated_at"] = a[3]; c.Put(generation); }
                if (identity is not null)
                {
                    c.Delete(identity);
                    c.Audit(S(a[1])!, null, "identity.unlink", S(a[3])!);
                }
                return [CosmosRow.Map(("linked", identity is null ? 0 : 1))];
            case "identity-continuation-create":
                var continuationSession = await c.Session(S(a[8]));
                if (continuationSession is null || continuationSession.Text("user_id") != S(a[9]) || continuationSession.Text("revoked_at") is not null ||
                    !CosmosCommands.Active(continuationSession.Text("expires_at"), S(a[10])) || await c.Read("oidc-continuation", S(a[0])!) is not null) return [];
                foreach (var expired in await c.ExpiredContinuations(S(a[1])!, S(a[2])!, S(a[5])!, 98))
                    c.Delete(expired);
                var currentGeneration = await c.Read("oidc-generation", S(a[6])!, S(a[7])!);
                c.New("oidc-continuation", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("user_id", a[1]), ("provider", a[2]), ("session_id", a[3]),
                    ("subject_hash", null), ("link_id", null), ("expires_at", a[4]), ("created_at", a[5]), ("consumed_at", null), ("result", null),
                    ("generation", currentGeneration?.Text("generation") ?? "initial")));
                return [CosmosRow.Map(("id", a[0]))];
            case "identity-continuation-bind":
                var continuationBinding = await c.Read("oidc-continuation", S(a[3])!);
                var bindingGeneration = await c.Read("oidc-generation", S(a[8])!, S(a[9])!);
                if (continuationBinding is null || continuationBinding.Text("user_id") != S(a[4]) || continuationBinding.Text("provider") != S(a[5]) || continuationBinding.Text("session_id") != S(a[6]) ||
                    continuationBinding.Text("subject_hash") is not null || continuationBinding.Text("consumed_at") is not null || !CosmosCommands.Active(continuationBinding.Text("expires_at"), S(a[7])) ||
                    continuationBinding.Text("generation") != (bindingGeneration?.Text("generation") ?? "initial")) return [];
                continuationBinding.Values["subject_hash"] = a[0]; continuationBinding.Values["link_id"] = a[1]; continuationBinding.Values["expires_at"] = a[2]; c.Put(continuationBinding);
                return [CosmosRow.Map(("id", a[3]))];
            case "identity-continuation-complete":
                var continuation = await c.Read("oidc-continuation", S(a[8])!);
                var completingSession = await c.Session(S(a[14]));
                var completionGeneration = await c.Read("oidc-generation", S(a[17])!, S(a[18])!);
                if (continuation is null || continuation.Text("user_id") != S(a[9]) || continuation.Text("provider") != S(a[10]) ||
                    continuation.Text("session_id") != S(a[11]) || continuation.Text("subject_hash") != S(a[12]) ||
                    !CosmosCommands.Active(continuation.Text("expires_at"), S(a[13])) || continuation.Text("consumed_at") is not null ||
                    completingSession is null || completingSession.Text("user_id") != S(a[15]) || completingSession.Text("revoked_at") is not null ||
                    !CosmosCommands.Active(completingSession.Text("expires_at"), S(a[16])) ||
                    continuation.Text("generation") != (completionGeneration?.Text("generation") ?? "initial")) return [];
                var identities = await c.List("identity");
                var ownIdentity = identities.FirstOrDefault(row => row.Text("provider") == S(a[10]) && row.Text("subject_hash") == S(a[12]) && row.Text("user_id") == S(a[9]));
                var conflict = identities.Any(row => row.Text("provider") == S(a[10]) && row.Text("subject_hash") == S(a[12]) ||
                    row.Text("user_id") == S(a[9]) && row.Text("provider") == S(a[10]));
                var outcome = ownIdentity is null && conflict ? "conflict" : "linked";
                continuation.Values["consumed_at"] = a[0]; continuation.Values["result"] = outcome; c.Put(continuation);
                if (outcome == "linked" && ownIdentity is null)
                {
                    c.New("identity", [continuation.Text("link_id")!], CosmosRow.Map(("id", continuation.Text("link_id")), ("user_id", a[9]),
                        ("provider", a[10]), ("subject_hash", a[12]), ("linked_at", a[0])));
                    c.Audit(S(a[9])!, null, "identity.link", S(a[0])!);
                }
                return [CosmosRow.Map(("id", a[8]), ("result", outcome))];
            case "message-create" or "message-edit" or "m04-edit":
                return await Collaboration(n, a, c);
            case "purge":
            {
                if (!await c.Owner(S(a[9]), S(a[10])) || await c.User(S(a[11])) is null || await c.Member(S(a[12]), S(a[13])) is not null) return [];
                using var selections = JsonDocument.Parse(S(a[5])!);
                var candidates = selections.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!,
                    row => (Key: row.GetProperty("key").GetString()!, Hash: row.GetProperty("hash").GetString()!), StringComparer.Ordinal);
                if (candidates.Count > 40) throw new DataUnavailableException();
                var commands = new List<CosmosRow>();
                foreach (var selection in candidates)
                {
                    var command = await c.Read("collaboration", S(a[1])!, S(a[3])!, selection.Value.Key);
                    if (command?.Type == "collaboration" && command.Text("id") == selection.Key &&
                        selection.Value.Hash == CollaborationService.ReplayHash(S(a[1])!, S(a[3])!, selection.Value.Key))
                        commands.Add(command);
                }
                if (commands.Count == 0) return [CosmosRow.Map(("purged", 0))];
                var commandIds = commands.Where(row => row.Text("status") == "conflicted").Select(row => row.Text("id")!).ToArray();
                var dependents = commandIds.Length == 0 ? [] : await c.Collaboration(CosmosCollaborationQuery.Conflicts, S(a[1]), null, commandIds, 40);
                foreach (var dependent in dependents) c.Delete(dependent);
                foreach (var derived in commands) c.Tombstone(derived, candidates[derived.Text("id")!].Hash);
                c.Audit(S(a[2])!, S(a[1]), "collaboration.purge", S(a[4])!);
                return [CosmosRow.Map(("purged", commands.Count))];
            }
            case "grant" or "grant-bound":
                var session = await c.Session(S(a[3]));
                if (session is null || session.Text("user_id") != S(a[1]) || session.Text("revoked_at") is not null || !CosmosCommands.Active(session.Text("expires_at"), S(a[12])) ||
                    await c.Member(S(a[2]), S(a[1])) is null || S(a[4]) is not { } tokenHash ||
                    await c.Read("grant-token", tokenHash) is not null ||
                    (await c.List("grant")).Any(row => row.Text("token_hash") == tokenHash)) return [];
                var expiry = Compare(S(a[7]), session.Text("expires_at")) < 0 ? S(a[7]) : session.Text("expires_at");
                if (n == "grant-bound")
                {
                    if (await SubjectConflict(c, S(a[15]), S(a[16]), S(a[17]), S(a[18]), null)) return [];
                }
                c.New("grant", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("actor_id", a[1]), ("trip_id", a[2]), ("session_id", a[3]),
                    ("token_hash", a[4]), ("scope", a[5]), ("created_at", a[6]), ("expires_at", expiry), ("revoked_at", null),
                    ("external_issuer", n == "grant-bound" ? a[13] : null), ("external_subject_hash", n == "grant-bound" ? a[14] : null),
                    ("external_bound_at", n == "grant-bound" ? a[6] : null)), S(a[2]));
                c.New("grant-token", [tokenHash], CosmosRow.Map(("grant_id", a[0]), ("trip_id", a[2])), S(a[2]));
                if (n == "grant-bound") await SetSubject(c, S(a[13]), S(a[14]), S(a[0]));
                return [CosmosRow.Map(("id", a[0]), ("expires_at", expiry))];
            case "mcp-revoke":
                var revoke = await c.Read("grant", S(a[1])!);
                if (revoke is null || revoke.Text("actor_id") != S(a[2]) || revoke.Text("revoked_at") is not null) return [];
                await ClearSubject(c, revoke);
                revoke.Values["revoked_at"] = a[0];
                revoke.Values["external_issuer"] = null; revoke.Values["external_subject_hash"] = null; revoke.Values["external_bound_at"] = null; c.Put(revoke);
                if (revoke.Text("token_hash") is { } revokeHash && await c.Read("grant-token", revokeHash) is { } revokeIndex &&
                    revokeIndex.Text("grant_id") == revoke.Text("id")) c.Delete(revokeIndex);
                return [CosmosRow.Map(("id", a[1]))];
            case "mcp-bind" or "mcp-unbind":
                var binding = await c.Read("grant", S(n == "mcp-bind" ? a[3] : a[0])!);
                var bindingActor = S(n == "mcp-bind" ? a[4] : a[1]);
                var bindingSession = S(n == "mcp-bind" ? a[5] : a[2]);
                var bindingNow = S(n == "mcp-bind" ? a[6] : a[3]);
                if (binding is null || binding.Text("actor_id") != bindingActor || binding.Text("session_id") != bindingSession ||
                    binding.Text("revoked_at") is not null || !CosmosCommands.Active(binding.Text("expires_at"), bindingNow) ||
                    await c.Session(bindingSession) is not { } liveSession || liveSession.Text("user_id") != bindingActor ||
                    liveSession.Text("revoked_at") is not null || !CosmosCommands.Active(liveSession.Text("expires_at"), bindingNow) ||
                    n == "mcp-bind" && await c.Member(binding.Text("trip_id"), bindingActor) is null) return [];
                if (n == "mcp-bind")
                {
                    if (await SubjectConflict(c, S(a[8]), S(a[9]), S(a[10]), S(a[11]), binding.Text("id"))) return [];
                    if (binding.Text("external_issuer") != S(a[0]) || binding.Text("external_subject_hash") != S(a[1]))
                        await ClearSubject(c, binding);
                    await SetSubject(c, S(a[0]), S(a[1]), binding.Text("id"));
                    binding.Values["external_issuer"] = a[0]; binding.Values["external_subject_hash"] = a[1]; binding.Values["external_bound_at"] = a[2];
                }
                else
                {
                    await ClearSubject(c, binding);
                    binding.Values["external_issuer"] = null; binding.Values["external_subject_hash"] = null; binding.Values["external_bound_at"] = null;
                }
                c.Put(binding);
                return [CosmosRow.Map(("id", binding.Text("id")))];
            case "mcp-command":
                return await Mcp(a, c);
            default: throw new DataUnavailableException();
        }
    }

    private static bool SubjectMatches(CosmosRow row, string? issuer, string? subject) =>
        issuer is not null && subject is not null && row.Text("external_issuer") == issuer && row.Text("external_subject_hash") == subject;

    private static async Task<CosmosRow?> LegacyTokenGrant(CosmosContext c, string hash)
    {
        var candidate = (await c.List("grant")).FirstOrDefault(row => row.Text("token_hash") == hash);
        return candidate?.Text("id") is { } id ? await c.Fresh("grant", id) : null;
    }

    private static async Task<CosmosRow?> SubjectGrant(CosmosContext c, string? issuer, string? subject, string? grantNow, string? sessionNow,
        string? actor, bool membership)
    {
        if (issuer is null || subject is null) return null;
        var index = await c.Read("grant-subject", issuer, subject);
        if (index is not null)
        {
            var id = index.Text("grant_id");
            var grant = id is null ? null : await c.Read("grant", id);
            return grant is not null && await LiveSubject(c, grant, issuer, subject, grantNow, sessionNow, actor, membership) ? grant : null;
        }
        foreach (var candidate in await c.SubjectGrants())
        {
            if (!SubjectMatches(candidate, issuer, subject) || candidate.Text("id") is not { } id) continue;
            var grant = await c.Fresh("grant", id);
            if (grant is not null && await LiveSubject(c, grant, issuer, subject, grantNow, sessionNow, actor, membership)) return grant;
        }
        return null;
    }

    private static async Task<bool> LiveSubject(CosmosContext c, CosmosRow grant, string? issuer, string? subject, string? grantNow, string? sessionNow,
        string? actor = null, bool membership = false)
    {
        if (!SubjectMatches(grant, issuer, subject) || actor is not null && grant.Text("actor_id") != actor ||
            grant.Text("revoked_at") is not null || !CosmosCommands.Active(grant.Text("expires_at"), grantNow) ||
            await c.Session(grant.Text("session_id")) is not { } session || session.Text("user_id") != grant.Text("actor_id") ||
            session.Text("revoked_at") is not null || !CosmosCommands.Active(session.Text("expires_at"), sessionNow)) return false;
        return !membership || await c.Member(grant.Text("trip_id"), grant.Text("actor_id")) is not null;
    }

    private static async Task<bool> SubjectConflict(CosmosContext c, string? issuer, string? subject, string? grantNow, string? sessionNow, string? target)
    {
        if (issuer is null || subject is null) return true;
        var index = await c.Read("grant-subject", issuer, subject);
        if (index is not null)
        {
            if (index.Text("grant_id") is not { } id) return false;
            var old = await c.Fresh("grant", id);
            if (old is null || !SubjectMatches(old, issuer, subject)) return false;
            if (old.Text("id") == target) return false;
            if (await LiveSubject(c, old, issuer, subject, grantNow, sessionNow)) return true;
            ClearGrantSubject(c, old);
            return false;
        }
        foreach (var candidate in await c.SubjectGrants())
        {
            if (!SubjectMatches(candidate, issuer, subject) || candidate.Text("id") is not { } id || id == target) continue;
            var old = await c.Fresh("grant", id);
            if (old is null || !SubjectMatches(old, issuer, subject)) continue;
            if (await LiveSubject(c, old, issuer, subject, grantNow, sessionNow)) return true;
            ClearGrantSubject(c, old);
        }
        return false;
    }

    private static void ClearGrantSubject(CosmosContext c, CosmosRow grant)
    {
        grant.Values["external_issuer"] = null; grant.Values["external_subject_hash"] = null; grant.Values["external_bound_at"] = null;
        c.Put(grant);
    }

    private static async Task SetSubject(CosmosContext c, string? issuer, string? subject, string? grant)
    {
        if (issuer is null || subject is null) return;
        var index = await c.Read("grant-subject", issuer, subject);
        if (index is null) c.New("grant-subject", [issuer, subject], CosmosRow.Map(("grant_id", grant)));
        else if (index.Text("grant_id") != grant) { index.Values["grant_id"] = grant; c.Put(index); }
    }

    private static async Task ClearSubject(CosmosContext c, CosmosRow grant)
    {
        var issuer = grant.Text("external_issuer"); var subject = grant.Text("external_subject_hash");
        if (issuer is null || subject is null) return;
        var index = await c.Read("grant-subject", issuer, subject);
        // Keep a tombstone so a stale legacy grant list cannot resurrect an explicitly removed binding.
        if (index is null || index.Text("grant_id") == grant.Text("id")) await SetSubject(c, issuer, subject, null);
    }

    private static async Task<IReadOnlyList<object?>> Collaboration(string n, object?[] a, CosmosContext c)
    {
        var tripId = S(a[1])!;
        var actor = S(a[2])!;
        var resource = S(a[6])!;
        var trip = await c.Trip(tripId);
        var message = n == "message-edit" ? await c.Read("message", tripId, resource) : null;
        if (trip is null || !await c.Editor(tripId, actor) || n == "message-edit" && message is null ||
            await c.Read("collaboration", tripId, actor, S(a[4])!) is not null) return [];
        var revision = n == "message-edit" ? message!.Number("revision") : trip.Number("revision");
        var status = (n == "message-create" ? a[7] is null || revision == N(a[7]) : revision == N(a[7])) ? "applied" : "conflicted";
        var command = c.New("collaboration", [tripId, actor, S(a[4])!], CosmosRow.Map(("id", a[0]), ("trip_id", tripId), ("actor_id", actor),
            ("operation", a[3]), ("key", a[4]), ("fingerprint", a[5]), ("resource_id", resource), ("revision", a[7]), ("status", status),
            ("created_at", a[8]), ("message_kind", a[9]), ("body", null)), tripId);
        if (status == "conflicted")
        {
            var id = Guid.NewGuid().ToString("D");
            c.New("conflict", [id], CosmosRow.Map(("id", id), ("trip_id", tripId), ("actor_id", actor), ("command_id", a[0]),
                ("resource_id", resource), ("operation", a[3]), ("expected_revision", a[7]), ("current_revision", revision), ("created_at", a[8])), tripId);
        }
        else if (n == "message-create")
        {
            c.New("message", [tripId, resource], CosmosRow.Map(("id", resource), ("trip_id", tripId), ("author_id", actor), ("kind", a[9]), ("body", a[10]),
                ("revision", 1), ("created_at", a[8]), ("updated_at", a[8])), tripId);
            c.Audit(actor, tripId, "collaboration.message.create", S(a[8])!, trip.Number("revision"));
        }
        else if (n == "message-edit")
        {
            message!.Values["body"] = a[10]; message.Values["revision"] = revision + 1; message.Values["updated_at"] = a[8]; c.Put(message);
            c.Audit(actor, tripId, "collaboration.message.edit", S(a[8])!, trip.Number("revision"));
        }
        else if (trip.Text("title") != S(a[10]))
        {
            trip.Values["title"] = a[10]; trip.Values["revision"] = revision + 1; trip.Values["updated_at"] = a[8]; trip.Values["updated_by"] = actor; c.Put(trip);
            c.Audit(actor, tripId, "trip.edit", S(a[8])!, revision + 1);
        }
        return [command];
    }

    private static async Task<IReadOnlyList<object?>> Mcp(object?[] a, CosmosContext c)
    {
        var id = S(a[0])!; var actor = S(a[1])!; var trip = S(a[2])!; var tool = S(a[3])!; var key = S(a[4])!;
        if (await c.Read("mcp", actor, trip, key) is not null || !await c.Editor(trip, actor)) return [];
        var tripRow = await c.Trip(trip);
        if (tripRow is null) return [];
        var approval = await c.Read("approval", S(a[6]) ?? "");
        var decision = S(a[13]);
        if (tool == "travel.update_trip" && tripRow.Number("revision") != N(a[10])) return [];
        if (tool == "travel.external_action" && (approval is null || approval.Text("actor_id") != actor || approval.Text("trip_id") != trip ||
            approval.Text("action") != S(a[7]) || approval.Text("target") != S(a[8]) || approval.Text("consumed_at") is not null ||
            approval.Text("rejected_at") is not null || !CosmosCommands.Active(approval.Text("expires_at"), S(a[11])))) return [];
        var result = new Dictionary<string, object?>();
        if (tool == "travel.approve_action")
        {
            if (decision == "approve")
            {
                if (approval is not null) return [];
                c.New("approval", [S(a[6])!], CosmosRow.Map(("id", a[6]), ("actor_id", actor), ("trip_id", trip), ("action", a[7]), ("target", a[8]),
                    ("created_at", a[11]), ("expires_at", a[12]), ("consumed_at", null), ("rejected_at", null)), trip);
                result = CosmosRow.Map(("approvalId", a[6]), ("tripId", trip), ("action", a[7]), ("target", a[8]), ("decision", "approved"), ("expiresAt", a[12]));
            }
            else
            {
                foreach (var row in await c.List("approval", trip))
                    if (row.Text("actor_id") == actor && row.Text("action") == S(a[7]) && row.Text("target") == S(a[8]) &&
                        row.Text("consumed_at") is null && row.Text("rejected_at") is null && (a[6] is null || row.Text("id") == S(a[6])))
                    { row.Values["rejected_at"] = a[11]; c.Put(row); }
                c.New("approval", [id], CosmosRow.Map(("id", id), ("actor_id", actor), ("trip_id", trip), ("action", a[7]), ("target", a[8]),
                    ("created_at", a[11]), ("expires_at", a[12]), ("consumed_at", null), ("rejected_at", a[11])), trip);
                result = CosmosRow.Map(("approvalId", id), ("tripId", trip), ("action", a[7]), ("target", a[8]), ("decision", "rejected"), ("expiresAt", a[12]));
            }
        }
        else if (tool == "travel.update_trip")
        {
            var changed = tripRow.Text("title") != S(a[9]);
            tripRow.Values["title"] = a[9]; tripRow.Values["revision"] = tripRow.Number("revision") + 1; tripRow.Values["updated_at"] = a[11]; tripRow.Values["updated_by"] = actor; c.Put(tripRow);
            result = CosmosRow.Map(("tripId", trip), ("title", a[9]), ("revision", tripRow.Number("revision")));
            if (changed) c.Audit(actor, trip, "trip.edit", S(a[11])!, tripRow.Number("revision"));
        }
        else if (tool == "travel.external_action")
        {
            approval!.Values["consumed_at"] = a[11]; approval.Values["command_id"] = id; c.Put(approval);
            c.New("effect", [id], CosmosRow.Map(("command_id", id), ("trip_id", trip), ("action", a[7]), ("target", a[8]), ("created_at", a[11])), trip);
            c.Audit(actor, trip, "mcp.external_action", S(a[11])!, tripRow.Number("revision"));
            result = CosmosRow.Map(("tripId", trip), ("action", a[7]), ("target", a[8]), ("effectId", id), ("simulated", true));
        }
        else return [];
        c.New("mcp", [actor, trip, key], CosmosRow.Map(("id", id), ("tool", tool), ("fingerprint", a[5]), ("result", JsonSerializer.Serialize(result))), trip);
        return [CosmosRow.Map(("id", id))];
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
    private static int Compare(string? left, string? right) => CosmosFeatureCommands.Compare(left, right);
}
