using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosTemplateItinerary
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[0])!;
        if (n == "template-start")
            return await c.Trip(trip) is { } current ? [CosmosRow.Map(("start_date", current.Text("start_date")))] : [];
        var state = await c.Read("template-itinerary", trip);
        if (n == "template-source")
            return state?.Values.GetValueOrDefault("source") is Dictionary<string, object?> source ? [CosmosRow.Map(("id", source.GetValueOrDefault("id")))] : [];
        var imported = await c.Read("import", trip);
        var manual = await c.Read("manual-itinerary", trip);
        return Items(imported, "itinerary").Concat(await CosmosCalendar.Entries(c, trip)).Concat(Items(state, "entries")).Concat(Items(manual, "entries"))
            .OrderBy(item => CosmosRow.OptionalNumber(item.GetValueOrDefault("position")) ?? 0)
            .ThenBy(item => item.GetValueOrDefault("id") as string, StringComparer.Ordinal)
            .Select(item => (object?)CosmosRow.Map(("title", item.GetValueOrDefault("title")), ("position", item.GetValueOrDefault("position")),
                ("local_date", item.GetValueOrDefault("local_date")), ("starts_at_utc", item.GetValueOrDefault("starts_at_utc")),
                ("time_zone", item.GetValueOrDefault("time_zone")))).ToArray();
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[n == "template-source-create" ? 1 : 0])!;
        if (await c.Trip(trip) is null) return [];
        var state = await c.Read("template-itinerary", trip);
        var source = state?.Values.GetValueOrDefault("source") as Dictionary<string, object?>;
        if (n == "template-source-create")
        {
            if (state is null) state = c.New("template-itinerary", [trip], CosmosRow.Map(("source", null), ("entries", Array.Empty<object?>())), trip);
            if (source is null)
            {
                state.Values["source"] = CosmosRow.Map(("id", a[0]), ("key", "template"), ("reference", "template"), ("type", "template"), ("status", "suggested"));
                c.Put(state);
            }
            return [];
        }
        if (state is null)
        {
            if (n == "template-copy") throw new DataUnavailableException();
            return [];
        }
        if (n == "template-copy")
        {
            if (source?.GetValueOrDefault("id") as string != S(a[1])) throw new DataUnavailableException();
            using var json = JsonDocument.Parse(S(a[2])!);
            var entries = Items(state, "entries").ToList();
            foreach (var item in json.RootElement.EnumerateArray())
            {
                var fields = CosmosRow.ValuesOf(item);
                var key = fields.GetValueOrDefault("key") as string;
                if (entries.Any(entry => entry.GetValueOrDefault("key") as string == key)) continue;
                entries.Add(CosmosRow.Map(("id", fields.GetValueOrDefault("id")), ("key", key), ("title", fields.GetValueOrDefault("title")),
                    ("kind", "activity"), ("status", "optional"), ("source_id", a[1]), ("source_reference", "template"),
                    ("local_date", fields.GetValueOrDefault("localDate")), ("date_only", 1), ("position", fields.GetValueOrDefault("position"))));
            }
            state.Values["entries"] = entries.Cast<object?>().ToArray(); c.Put(state);
            return [];
        }
        if (source?.GetValueOrDefault("id") as string != S(a[1])) return [];
        if (n == "template-cleanup-entries")
        {
            if (Items(state, "entries").Length == 0) return [];
            state.Values["entries"] = Array.Empty<object?>(); c.Put(state);
        }
        else
        {
            if (Items(state, "entries").Length > 0) throw new DataUnavailableException();
            state.Values["source"] = null;
            c.Delete(state);
        }
        return [];
    }

    internal static Dictionary<string, object?>[] Items(CosmosRow? row, string field) =>
        row?.Values.GetValueOrDefault(field) is object?[] items ? items.Cast<Dictionary<string, object?>>().ToArray() : [];

    internal static Dictionary<string, object?>[] Sources(CosmosRow? state) =>
        state?.Values.GetValueOrDefault("source") is Dictionary<string, object?> source ? [source] : [];

    private static string? S(object? value) => CosmosCommands.S(value);
}
