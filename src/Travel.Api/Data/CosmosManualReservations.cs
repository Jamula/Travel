using System.Globalization;
using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosManualReservations
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[0])!;
        if (n == "manual-reservation-create-command")
        {
            var prior = await c.Read("manual-reservation-create", trip, S(a[1])!, S(a[2])!);
            return prior is null ? [] : [CosmosRow.Map(("id", prior.Text("id")), ("fingerprint", prior.Text("fingerprint")), ("result", prior.Text("result")))];
        }
        var key = n == "manual-reservation" ? S(a[1]) : null;
        var imported = await CosmosImportCommands.Read("reservations", [trip], c);
        var sources = (await CosmosImportCommands.Read("sources", [trip], c)).Cast<Dictionary<string, object?>>().ToArray();
        var manual = await c.List("manual-reservation", trip);
        var merged = imported.Cast<Dictionary<string, object?>>().Select(row =>
        {
            var values = new Dictionary<string, object?>(row);
            values["revision"] = 1L;
            return values;
        }).ToDictionary(row => S(row.GetValueOrDefault("key"))!, StringComparer.Ordinal);
        foreach (var row in manual)
        {
            var values = new Dictionary<string, object?>(row.Values);
            var manualKey = row.Text("key")!;
            if (merged.TryGetValue(manualKey, out var importedRow))
            {
                foreach (var field in new[] { "title", "category", "status", "starts_at_utc", "ends_at_utc", "time_zone" })
                    importedRow["original_" + field] = importedRow.GetValueOrDefault(field);
                foreach (var field in new[] { "title", "category", "status", "starts_at_utc", "ends_at_utc", "time_zone", "revision" })
                    importedRow[field] = values.GetValueOrDefault(field);
            }
            else merged[manualKey] = values;
        }
        foreach (var row in merged.Values)
        {
            var source = sources.FirstOrDefault(item => S(item.GetValueOrDefault("id")) == S(row.GetValueOrDefault("source_id")));
            if (source is null) continue;
            row["source_key"] = source.GetValueOrDefault("key");
            row["source_status"] = source.GetValueOrDefault("status");
            row["source_checked_at"] = source.GetValueOrDefault("checked_at");
            row["source_stale"] = source.GetValueOrDefault("freshness_stale");
            row["source_max_age_seconds"] = source.GetValueOrDefault("freshness_max_age_seconds");
            row["source_url"] = ManualReservations.SafeSourceUrl(S(source.GetValueOrDefault("url")));
        }
        return merged.Values.Where(row => key is null || S(row.GetValueOrDefault("key")) == key)
            .OrderBy(row => S(row.GetValueOrDefault("key")), StringComparer.Ordinal).Cast<object?>().ToArray();
    }

    internal static async Task<IReadOnlyList<object?>> Archive(string trip, CosmosContext c)
    {
        var names = new[] { "id", "key", "title", "category", "status", "source_reference", "starts_at_utc", "ends_at_utc", "time_zone" };
        var rows = await Read("manual-reservations", [trip], c);
        return rows.Cast<Dictionary<string, object?>>().Select(row => (object?)names.ToDictionary(name => name, name => row.GetValueOrDefault(name))).ToArray();
    }

    internal static async Task<IReadOnlyList<object?>> Create(object?[] a, CosmosContext c)
    {
        var trip = S(a[1])!; var actor = S(a[2])!; var token = S(a[3])!; var key = S(a[10])!;
        if (S(a[7]) != trip || S(a[8]) != actor || S(a[9]) != trip || S(a[11]) != trip || S(a[12]) != actor || S(a[13]) != token ||
            !await c.Editor(trip, actor) || await c.Read("manual-reservation-create", trip, actor, token) is not null) return [];
        using var payload = JsonDocument.Parse(S(a[5])!);
        var result = CosmosRow.ValuesOf(payload.RootElement);
        if (S(result.GetValueOrDefault("key")) != key) return [];
        var id = result.GetValueOrDefault("id");
        var command = await Write([a[0], "create", trip, actor, id, key, result.GetValueOrDefault("title"), result.GetValueOrDefault("category"),
            result.GetValueOrDefault("status"), result.GetValueOrDefault("startsAtUtc"), result.GetValueOrDefault("endsAtUtc"),
            result.GetValueOrDefault("timeZone"), result.GetValueOrDefault("sourceId"), 0, a[6], trip, actor, "create", trip, key, "create", trip, key, 0], c);
        if (command.Count == 0) return [];
        c.New("manual-reservation-create", [trip, actor, token], CosmosRow.Map(("id", a[0]), ("fingerprint", a[4]), ("result", a[5])), trip);
        return command;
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
            S(a[8]) != S(current!.GetValueOrDefault("status")) &&
            (S(current!.GetValueOrDefault("status")) != "confirmed" || S(a[8]) != "unverified")) return [];
        var manual = (await c.List("manual-reservation", trip)).FirstOrDefault(row => row.Text("key") == key);
        if (manual is null)
        {
            var values = CosmosRow.Map(("id", a[4]), ("key", key), ("trip_id", trip), ("status", "unverified"),
                ("source_id", ManualReservations.SourceId(trip)), ("source_reference", ManualReservations.SourceReference),
                ("source_key", ManualReservations.SourceKey), ("source_status", "unverified"), ("source_checked_at", null),
                ("source_url", null), ("source_stale", null), ("source_max_age_seconds", null));
            manual = c.New("manual-reservation", [trip, key], values, trip);
        }
        if (kind == "create" && await c.Read("manual-reservation-source", trip) is null)
            c.New("manual-reservation-source", [trip], CosmosRow.Map(("id", ManualReservations.SourceId(trip)), ("key", ManualReservations.SourceKey),
                ("reference", ManualReservations.SourceReference), ("type", "manual"), ("status", "unverified"), ("checked_at", null), ("url", null)), trip);
        if (current is not null)
        {
            foreach (var field in new[] { "status", "source_id", "source_reference", "source_key", "source_status", "source_checked_at", "source_url", "source_stale", "source_max_age_seconds" })
                manual.Values[field] = current.GetValueOrDefault(field);
        }
        foreach (var field in new[] { "title", "category", "status", "starts_at_utc", "ends_at_utc", "time_zone" })
        {
            var index = field switch { "title" => 6, "category" => 7, "status" => 8, "starts_at_utc" => 9, "ends_at_utc" => 10, _ => 11 };
            if (field != "status" || a[index] is not null) manual.Values[field] = a[index];
        }
        if (kind == "edit" && S(current?.GetValueOrDefault("status")) == "confirmed") manual.Values["status"] = "unverified";
        manual.Values["revision"] = revision + 1;
        c.Put(manual);
        if (kind == "edit")
            c.New("manual-reservation-history", [trip, key, (revision + 1).ToString(CultureInfo.InvariantCulture)],
                CosmosRow.Map(("trip_id", trip), ("reservation_id", a[4]), ("revision", revision + 1), ("actor_id", actor),
                    ("title", a[6]), ("category", a[7]), ("status", manual.Values["status"]), ("starts_at_utc", a[9]),
                    ("ends_at_utc", a[10]), ("time_zone", a[11]), ("created_at", a[14])), trip);
        c.Audit(actor, trip, kind == "create" ? "reservation.create" : "reservation.edit", S(a[14])!, revision + 1);
        return [CosmosRow.Map(("id", a[0]))];
    }

    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
