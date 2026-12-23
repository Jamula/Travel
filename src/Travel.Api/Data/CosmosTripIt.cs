namespace Travel.Api.Data;

internal static class CosmosTripIt
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        if (n == "tripit-state")
        {
            var row = await c.Read("tripit-state", S(a[0])!);
            return row is null ? [] : [CosmosFeatureCommands.Project(row, "trip_id", "owner_id", "kind", "token", "secret", "expires_at", "generation", "binding")];
        }
        if (n == "tripit-generation") return [CosmosRow.Map(("generation", await Generation(c, S(a[0])!, S(a[1])!)))];
        var draft = await c.Read("tripit-draft", S(a[0])!, S(a[1])!, S(a[2])!);
        return draft is null ? [] : [CosmosFeatureCommands.Project(draft, "payload", "generation")];
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        if (n is "tripit-delete-owner-state" or "tripit-delete-owner-drafts")
        {
            var rows = (await c.List(n == "tripit-delete-owner-state" ? "tripit-state" : "tripit-draft", S(a[0])))
                .Where(row => row.Text("owner_id") == S(a[1])).OrderBy(row => row.Key, StringComparer.Ordinal).Take(25).ToArray();
            foreach (var row in rows) c.Delete(row);
            return rows.Select(row => (object?)CosmosRow.Map(("id", row.Text("id")))).ToArray();
        }
        if (n == "tripit-complete")
        {
            var request = await c.Read("tripit-state", S(a[0])!);
            if (request?.Text("kind") != "request" || request.Text("trip_id") != S(a[2]) || request.Text("owner_id") != S(a[3]) ||
                request.Number("generation") != N(a[4]) || await Generation(c, S(a[2])!, S(a[3])!) != N(a[4]) ||
                !CosmosCommands.Active(request.Text("expires_at"), S(a[8])) || !await c.Owner(S(a[2]), S(a[3]))) return [];
            c.Delete(request);
            var access = await c.Read("tripit-state", S(a[1])!);
            if (access is null) access = c.New("tripit-state", [S(a[1])!], CosmosRow.Map(("id", a[1])), S(a[2]));
            access.Values["trip_id"] = a[2]; access.Values["owner_id"] = a[3]; access.Values["kind"] = "access";
            access.Values["token"] = a[5]; access.Values["secret"] = a[6]; access.Values["expires_at"] = a[7];
            access.Values["created_at"] = a[8]; access.Values["generation"] = a[4]; access.Values["binding"] = null; c.Put(access);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-revoke")
        {
            if (!await c.Owner(S(a[2]), S(a[3]))) return [];
            var revision = await Bump(c, S(a[2])!, S(a[3])!);
            var access = await c.Read("tripit-state", S(a[1])!);
            if (access is not null) c.Delete(access);
            return [CosmosRow.Map(("generation", revision))];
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
            row.Values["generation"] = a[8]; row.Values["binding"] = a[9];
            c.Put(row);
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "tripit-delete-draft")
        {
            var existing = await c.Read("tripit-draft", S(a[0])!, S(a[1])!, S(a[2])!);
            if (existing is null) return [];
            c.Delete(existing);
            return [CosmosRow.Map(("id", existing.Text("id")))];
        }
        if (!await c.Owner(S(a[1]), S(a[2])) || await Generation(c, S(a[1])!, S(a[2])!) != N(a[7])) return [];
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
        await Bump(c, trip, user);
        var states = (await c.List("tripit-state", trip)).Where(row => row.Text("owner_id") == user).ToArray();
        var drafts = (await c.List("tripit-draft", trip)).Where(row => row.Text("owner_id") == user).ToArray();
        var access = states.FirstOrDefault(row => row.Text("kind") == "access");
        if (access is not null) c.Delete(access);
        foreach (var row in states.Where(row => row != access).Concat(drafts).OrderBy(row => row.Key, StringComparer.Ordinal).Take(75)) c.Delete(row);
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
