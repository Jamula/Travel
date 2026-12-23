namespace Travel.Api.Data;

internal static class CosmosManualReservations
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[0])!;
        var key = n == "manual-reservation" ? S(a[1]) : null;
        var imported = await CosmosImportCommands.Read("reservations", [trip], c);
        var sources = (await CosmosImportCommands.Read("sources", [trip], c)).Cast<Dictionary<string, object?>>().ToArray();
        var manual = await c.List("manual-reservation", trip);
        var merged = imported.Cast<Dictionary<string, object?>>().Select(row =>
        {
            var values = new Dictionary<string, object?>(row);
            var source = sources.FirstOrDefault(item => S(item.GetValueOrDefault("id")) == S(values.GetValueOrDefault("source_id")));
            values["source_key"] = source?.GetValueOrDefault("key");
            values["source_url"] = source?.GetValueOrDefault("url");
            values["revision"] = 1L;
            return values;
        }).ToDictionary(row => S(row.GetValueOrDefault("key"))!, StringComparer.Ordinal);
        foreach (var row in manual)
        {
            var values = new Dictionary<string, object?>(row.Values);
            var manualKey = row.Text("key")!;
            if (merged.TryGetValue(manualKey, out var importedRow))
            {
                foreach (var field in new[] { "title", "category", "status", "starts_at_utc", "ends_at_utc", "time_zone", "revision" })
                    importedRow[field] = values.GetValueOrDefault(field);
            }
            else merged[manualKey] = values;
        }
        return merged.Values.Where(row => key is null || S(row.GetValueOrDefault("key")) == key)
            .OrderBy(row => S(row.GetValueOrDefault("key")), StringComparer.Ordinal).Cast<object?>().ToArray();
    }

    internal static async Task<IReadOnlyList<object?>> Write(object?[] a, CosmosContext c)
    {
        var kind = S(a[1])!;
        var trip = S(a[2])!;
        var actor = S(a[3])!;
        var key = S(a[5])!;
        if (!await c.Editor(trip, actor) || S(a[15]) != trip || S(a[16]) != actor || S(a[17]) != kind || S(a[20]) != kind ||
            S(a[18]) != trip || S(a[19]) != key || S(a[21]) != trip || S(a[22]) != key || N(a[13]) != N(a[23]) ||
            S(a[8]) is not (null or "optional" or "unverified")) return [];
        var current = (await Read("manual-reservation", [trip, key], c)).Cast<Dictionary<string, object?>>().FirstOrDefault();
        if (kind == "create" && current is not null || kind == "edit" && current is null) return [];
        var revision = current is null ? 0 : CosmosRow.OptionalNumber(current.GetValueOrDefault("revision")) ?? 1;
        if (revision != N(a[13])) return [];
        if (kind == "edit" && a[8] is not null && S(current!.GetValueOrDefault("source_key")) != ManualReservations.SourceKey &&
            S(a[8]) != S(current!.GetValueOrDefault("status"))) return [];
        var manual = (await c.List("manual-reservation", trip)).FirstOrDefault(row => row.Text("key") == key);
        if (manual is null)
        {
            var values = CosmosRow.Map(("id", a[4]), ("key", key), ("trip_id", trip), ("reference", ""), ("status", "unverified"),
                ("source_id", ManualReservations.SourceId(trip)), ("source_reference", ManualReservations.SourceReference),
                ("source_key", ManualReservations.SourceKey), ("source_status", "unverified"), ("source_checked_at", null),
                ("source_url", null), ("source_stale", null), ("source_max_age_seconds", null));
            manual = c.New("manual-reservation", [trip, key], values, trip);
        }
        if (current is not null)
        {
            foreach (var field in new[] { "reference", "status", "source_id", "source_reference", "source_key", "source_status", "source_checked_at", "source_url", "source_stale", "source_max_age_seconds" })
                manual.Values[field] = current.GetValueOrDefault(field);
        }
        foreach (var field in new[] { "title", "category", "status", "starts_at_utc", "ends_at_utc", "time_zone" })
        {
            var index = field switch { "title" => 6, "category" => 7, "status" => 8, "starts_at_utc" => 9, "ends_at_utc" => 10, _ => 11 };
            if (field != "status" || a[index] is not null) manual.Values[field] = a[index];
        }
        manual.Values["revision"] = revision + 1;
        c.Put(manual);
        c.Audit(actor, trip, kind == "create" ? "reservation.create" : "reservation.edit", S(a[14])!, revision + 1);
        return [CosmosRow.Map(("id", a[0]))];
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
