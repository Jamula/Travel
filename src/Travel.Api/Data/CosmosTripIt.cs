namespace Travel.Api.Data;

internal static class CosmosTripIt
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        if (n == "tripit-state")
        {
            var row = await c.Read("tripit-state", S(a[0])!);
            if (row is not null) return [CosmosFeatureCommands.Project(row, "trip_id", "owner_id", "kind", "token", "secret", "expires_at", "generation", "binding", "session_id")];
            var callback = await c.Read("tripit-callback", S(a[0])!);
            return callback is null ? [] : [CosmosFeatureCommands.Project(callback, "trip_id", "owner_id", "kind", "generation", "credential_id")];
        }
        if (n == "tripit-generation") return [CosmosRow.Map(("generation", await Generation(c, S(a[0])!, S(a[1])!)))];
        if (n == "tripit-session-active")
        {
            var session = await c.Session(S(a[0]));
            return session is not null && session.Text("user_id") == S(a[1]) && session.Text("revoked_at") is null &&
                CosmosCommands.Active(session.Text("expires_at"), S(a[2])) ? [CosmosRow.Map(("id", a[0]))] : [];
        }
        if (n == "tripit-cleanup-pending")
            return (await c.List("tripit-cleanup")).Select(row => (object?)CosmosFeatureCommands.Project(row, "trip_id", "owner_id", "generation")).ToArray();
        if (n is "tripit-revocations-pending" or "tripit-owner-revocations-pending")
        {
            var rows = (await c.List("tripit-revocation")).Where(row => n == "tripit-owner-revocations-pending" ? S(a[0]) == "*" || row.Text("credential_id") == S(a[0]) :
                row.Number("deferred") == 0 || row.Text("retry_at") is not { } retry || !DateTimeOffset.TryParse(retry, out var due) || due <= DateTimeOffset.UtcNow)
                .OrderBy(row => n == "tripit-revocations-pending" ? row.Number("attempts") : 0)
                .ThenBy(row => n == "tripit-revocations-pending" ? row.Text("retry_at") ?? row.Text("created_at") : row.Text("created_at"), StringComparer.Ordinal)
                .ThenBy(row => row.Text("id"), StringComparer.Ordinal);
            return (n == "tripit-revocations-pending" || S(a[0]) == "*" ? rows.Take(25) : rows)
                .Select(row => (object?)CosmosFeatureCommands.Project(row, "id", "credential_id", "token", "secret", "attempts", "retry_at")).ToArray();
        }
        var draft = await c.Read("tripit-draft", S(a[0])!, S(a[1])!, S(a[2])!);
        return draft is null ? [] : [CosmosFeatureCommands.Project(draft, "payload", "generation")];
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        if (n is "tripit-delete-owner-state" or "tripit-delete-owner-drafts")
        {
            var rows = await c.TripItOlder(n == "tripit-delete-owner-state" ? "tripit-state" : "tripit-draft", S(a[0])!, S(a[1])!, N(a[2]), 25);
            foreach (var row in rows) c.Delete(row);
            return rows.Select(row => (object?)CosmosRow.Map(("id", row.Text("id")))).ToArray();
        }
        if (n == "tripit-cleanup-owner")
        {
            var marker = await c.Read("tripit-cleanup", S(a[0])!, S(a[1])!);
            if (marker is null || marker.Number("generation") != N(a[2])) return [];
            var states = await c.TripItOlder("tripit-state", S(a[0])!, S(a[1])!, N(a[2]), 25);
            var drafts = await c.TripItOlder("tripit-draft", S(a[0])!, S(a[1])!, N(a[2]), 25);
            foreach (var row in states.Concat(drafts)) c.Delete(row);
            if (states.Count == 0 && drafts.Count == 0) c.Delete(marker);
            return states.Concat(drafts).Select(row => (object?)CosmosRow.Map(("id", row.Text("id")))).ToArray();
        }
        if (n == "tripit-complete")
        {
            var request = await c.Read("tripit-state", S(a[0])!);
            if (request?.Text("kind") != "request" || request.Text("trip_id") != S(a[2]) || request.Text("owner_id") != S(a[3]) ||
                request.Number("generation") != N(a[4]) || await Generation(c, S(a[2])!, S(a[3])!) != N(a[4]) ||
                !CosmosCommands.Active(request.Text("expires_at"), S(a[8])) || !await c.Owner(S(a[2]), S(a[3])) ||
                await c.Session(request.Text("session_id")) is not { } session || session.Text("user_id") != S(a[3]) ||
                session.Text("revoked_at") is not null || !CosmosCommands.Active(session.Text("expires_at"), S(a[8])) ||
                await c.Read("tripit-revocation", S(a[9])!) is not null) return [];
            c.Delete(request);
            var access = await c.Read("tripit-state", S(a[1])!);
            if (access?.Text("kind") == "access" && access.Text("trip_id") == S(a[2]) && access.Text("owner_id") == S(a[3]) &&
                (access.Text("token") != S(a[5]) || access.Text("secret") != S(a[6])) &&
                access.Text("token") is { } credential && access.Text("secret") is { } secret)
                await QueueCredential(c, S(a[1])!, credential, secret, S(a[8])!, access.Text("credential_id"));
            if (access is null) access = c.New("tripit-state", [S(a[1])!], CosmosRow.Map(("id", a[1])), S(a[2]));
            access.Values["trip_id"] = a[2]; access.Values["owner_id"] = a[3]; access.Values["kind"] = "access";
            access.Values["token"] = a[5]; access.Values["secret"] = a[6]; access.Values["expires_at"] = a[7];
            access.Values["created_at"] = a[8]; access.Values["generation"] = a[4]; access.Values["binding"] = null; access.Values["session_id"] = null;
            access.Values["credential_id"] = a[9]; c.Put(access);
            c.New("tripit-callback", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("trip_id", a[2]), ("owner_id", a[3]), ("kind", "callback"),
                ("generation", a[4]), ("credential_id", a[9])), S(a[2]));
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-revoke")
        {
            if (!await c.Owner(S(a[2]), S(a[3]))) return [];
            var revision = await Bump(c, S(a[2])!, S(a[3])!);
            var access = await c.Read("tripit-state", S(a[1])!);
            if (access?.Text("kind") != "access" || access.Text("trip_id") != S(a[2]) || access.Text("owner_id") != S(a[3])) access = null;
            var revocationId = access?.Text("credential_id") ?? (access?.Text("token") is { } oldToken && access.Text("secret") is { } oldSecret
                ? TripItSql.CredentialId(oldToken, oldSecret) : S(a[0]) + ":" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (access is not null)
            {
                if (access.Text("token") is { } credential && access.Text("secret") is { } secret)
                    QueueRevocation(c, revocationId, S(a[1])!, credential, secret, S(a[4])!);
                c.Delete(access);
            }
            var requests = (await c.TripItOlder("tripit-state", S(a[2])!, S(a[3])!, revision, 25))
                .Where(row => row.Text("kind") == "request").ToArray();
            var drafts = await c.TripItOlder("tripit-draft", S(a[2])!, S(a[3])!, revision, 25);
            foreach (var row in requests.Concat(drafts)) c.Delete(row);
            await MarkCleanup(c, S(a[2])!, S(a[3])!, revision);
            return [CosmosRow.Map(("id", a[0]), ("token", access?.Text("token")), ("secret", access?.Text("secret")),
                ("generation", revision), ("revocation_id", revocationId))];
        }
        if (n == "tripit-save-revocation")
        {
            var existing = await c.Read("tripit-revocation", S(a[0])!);
            if (S(a[4]) is "retry" or "defer")
            {
                if (existing is null) return [];
                var attempts = existing.Number("attempts");
                if (S(a[4]) == "retry") existing.Values["attempts"] = attempts + 1;
                else existing.Values["deferred"] = 1;
                existing.Values["retry_at"] = Http.Stamp(DateTimeOffset.UtcNow.AddSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(attempts, 5)))));
                c.Put(existing);
                return [CosmosRow.Map(("id", a[0]))];
            }
            if (existing is not null) return [];
            QueueRevocation(c, S(a[0])!, S(a[1])!, S(a[2])!, S(a[3])!, S(a[4])!);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-finish-revocation")
        {
            var row = await c.Read("tripit-revocation", S(a[0])!);
            if (row is null) return [];
            c.Delete(row);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-delete-requests")
        {
            var rows = (await c.List("tripit-state", S(a[0]))).Where(row => row.Text("owner_id") == S(a[1]) &&
                row.Text("kind") == "request" && (row.Number("generation") < N(a[2]) || CosmosFeatureCommands.Compare(row.Text("expires_at"), S(a[3])) <= 0))
                .OrderBy(row => row.Key, StringComparer.Ordinal).Take(25).ToArray();
            foreach (var row in rows) c.Delete(row);
            return rows.Select(row => (object?)CosmosRow.Map(("id", row.Text("id")))).ToArray();
        }
        if (n == "tripit-delete-state")
        {
            var row = await c.Read("tripit-state", S(a[0])!);
            if (row is null) return [];
            c.Delete(row);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-save-state")
        {
            if (!await c.Owner(S(a[1]), S(a[2])) || await Generation(c, S(a[1])!, S(a[2])!) != N(a[8])) return [];
            var row = await c.Read("tripit-state", S(a[0])!);
            if (row is null) row = c.New("tripit-state", [S(a[0])!], CosmosRow.Map(("id", a[0])), S(a[1]));
            row.Values["trip_id"] = a[1]; row.Values["owner_id"] = a[2]; row.Values["kind"] = a[3];
            row.Values["token"] = a[4]; row.Values["secret"] = a[5]; row.Values["expires_at"] = a[6]; row.Values["created_at"] = a[7];
            row.Values["generation"] = a[8]; row.Values["binding"] = a[9]; row.Values["session_id"] = a[10];
            c.Put(row);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-delete-draft")
        {
            if (!await c.Owner(S(a[0]), S(a[1])) || await Generation(c, S(a[0])!, S(a[1])!) != N(a[3])) return [];
            var existing = await c.Read("tripit-draft", S(a[0])!, S(a[1])!, S(a[2])!);
            if (existing is null || existing.Number("generation") != N(a[3])) return [];
            c.Delete(existing);
            return [CosmosRow.Map(("id", existing.Text("id")))];
        }
        if (!await c.Owner(S(a[1]), S(a[2])) || await Generation(c, S(a[1])!, S(a[2])!) != N(a[7])) return [];
        var savedAccess = await c.Read("tripit-state", S(a[13])!);
        if (savedAccess?.Text("kind") != "access" || savedAccess.Text("token") != S(a[14])) return [];
        var draft = await c.Read("tripit-draft", S(a[1])!, S(a[2])!, S(a[3])!);
        if (draft is null) draft = c.New("tripit-draft", [S(a[1])!, S(a[2])!, S(a[3])!],
            CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("owner_id", a[2]), ("provider_trip_id", a[3]), ("created_at", a[5])), S(a[1]));
        draft.Values["payload"] = a[4]; draft.Values["updated_at"] = a[6]; draft.Values["generation"] = a[7]; c.Put(draft);
        return [CosmosRow.Map(("id", a[0]))];
    }

    internal static async Task<long> Generation(CosmosContext c, string trip, string user) =>
        (await c.Read("tripit-generation", trip, user))?.Number("generation") ?? 0;

    internal static async Task<long> Bump(CosmosContext c, string trip, string user)
    {
        var row = await c.Read("tripit-generation", trip, user);
        if (row is null) row = c.New("tripit-generation", [trip, user], CosmosRow.Map(("trip_id", trip), ("owner_id", user), ("generation", 0)), trip);
        var generation = row.Number("generation") + 1;
        row.Values["generation"] = generation; c.Put(row);
        return generation;
    }

    internal static async Task LoseOwnership(CosmosContext c, string trip, string user)
    {
        var generation = await Bump(c, trip, user);
        var access = await c.Read("tripit-state", TokenService.Hash("tripit:access:" + trip + "\0" + user));
        if (access?.Text("kind") == "access" && access.Text("owner_id") == user)
        {
            if (access.Text("token") is { } credential && access.Text("secret") is { } secret)
                await QueueCredential(c, access.Text("id")!, credential, secret, Http.Stamp(DateTimeOffset.UtcNow), access.Text("credential_id"));
            c.Delete(access);
        }
        var states = await c.TripItOlder("tripit-state", trip, user, generation, 75);
        var drafts = await c.TripItOlder("tripit-draft", trip, user, generation, 75);
        foreach (var row in states.Concat(drafts).Take(75)) c.Delete(row);
        await MarkCleanup(c, trip, user, generation);
    }

    private static async Task MarkCleanup(CosmosContext c, string trip, string user, long generation)
    {
        var marker = await c.Read("tripit-cleanup", trip, user);
        if (marker is null) marker = c.New("tripit-cleanup", [trip, user], CosmosRow.Map(("trip_id", trip), ("owner_id", user)), trip);
        marker.Values["generation"] = generation; c.Put(marker);
    }

    private static void QueueRevocation(CosmosContext c, string id, string credentialId, string token, string secret, string created) =>
        c.New("tripit-revocation", [id], CosmosRow.Map(("id", id), ("credential_id", credentialId), ("token", token), ("secret", secret),
            ("created_at", created), ("attempts", 0), ("retry_at", null), ("deferred", 0)));

    private static async Task QueueCredential(CosmosContext c, string credentialId, string token, string secret, string created, string? fingerprint = null)
    {
        var id = fingerprint ?? TripItSql.CredentialId(token, secret);
        if (await c.Read("tripit-revocation", id) is null) QueueRevocation(c, id, credentialId, token, secret, created);
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
