namespace Travel.Api.Data;

internal static class CosmosTripIt
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        if (n == "tripit-state")
        {
            var row = await c.Read("tripit-state", S(a[0])!);
            return row is null ? [] : [CosmosFeatureCommands.Project(row, "trip_id", "owner_id", "kind", "token", "secret", "expires_at")];
        }
        var draft = await c.Read("tripit-draft", S(a[0])!, S(a[1])!, S(a[2])!);
        return draft is null ? [] : [CosmosFeatureCommands.Project(draft, "payload")];
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        if (n == "tripit-delete-requests")
        {
            var rows = (await c.List("tripit-state", S(a[0]))).Where(row => row.Text("owner_id") == S(a[1]) &&
                row.Text("kind") == "request" && (N(a[2]) == 1 || CosmosFeatureCommands.Compare(row.Text("expires_at"), S(a[3])) <= 0)).ToArray();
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
            var row = await c.Read("tripit-state", S(a[0])!);
            if (row is null) row = c.New("tripit-state", [S(a[0])!], CosmosRow.Map(("id", a[0])), S(a[1]));
            row.Values["trip_id"] = a[1]; row.Values["owner_id"] = a[2]; row.Values["kind"] = a[3];
            row.Values["token"] = a[4]; row.Values["secret"] = a[5]; row.Values["expires_at"] = a[6]; row.Values["created_at"] = a[7];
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
        var draft = await c.Read("tripit-draft", S(a[1])!, S(a[2])!, S(a[3])!);
        if (draft is null) draft = c.New("tripit-draft", [S(a[1])!, S(a[2])!, S(a[3])!],
            CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("owner_id", a[2]), ("provider_trip_id", a[3]), ("created_at", a[5])), S(a[1]));
        draft.Values["payload"] = a[4]; draft.Values["updated_at"] = a[6]; c.Put(draft);
        return [CosmosRow.Map(("id", a[0]))];
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
