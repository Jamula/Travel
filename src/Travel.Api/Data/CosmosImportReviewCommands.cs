using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosImportReviewCommands
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[0])!;
        if (n == "import-draft")
        {
            var draft = await c.Read("import-draft", trip, S(a[1])!);
            return draft is null ? [] : [draft.Values];
        }
        if (n == "import-existing")
        {
            var existing = await c.Read("import", trip);
            return existing is null ? [] : [CosmosRow.Map(("id", existing.Text("id")))];
        }
        var records = await c.Read("import-records", trip);
        return records?.Values.GetValueOrDefault("records") is Dictionary<string, object?> values ?
            values.Select(pair => (object?)CosmosRow.Map(("record_key", pair.Key), ("draft_id", ((Dictionary<string, object?>)pair.Value!)["draft_id"]))).ToArray() : [];
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        if (n == "import-preview")
        {
            if (!await c.Owner(S(a[8]), S(a[9]))) return [];
            c.New("import-draft", [S(a[1])!, S(a[0])!], CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("actor_id", a[2]), ("fixture", a[3]), ("source", a[4]),
                ("created_at", a[5]), ("updated_at", a[6]), ("revision", 1), ("state", "draft"), ("payload", a[7]), ("selections", "[]"), ("import_id", null),
                ("created_import", 0)), S(a[1]));
            return [CosmosRow.Map(("id", a[0]))];
        }
        if (n == "import-confirm")
        {
            var draft = await c.Read("import-draft", S(a[3])!, S(a[4])!);
            if (draft is null || draft.Text("state") != "draft" || draft.Number("revision") != N(a[5]) || !await c.Owner(S(a[6]), S(a[7]))) return [];
            draft.Values["selections"] = a[0]; draft.Values["updated_at"] = a[1]; draft.Values["payload"] = a[2]; draft.Values["state"] = "confirmed"; draft.Values["revision"] = draft.Number("revision") + 1;
            c.Put(draft);
            return [CosmosRow.Map(("id", draft.Text("id")))];
        }
        var trip = S(a[1])!;
        var id = S(a[2])!;
        var actor = S(a[3])!;
        var current = await c.Read("import-draft", trip, id);
        if (current is null || current.Number("revision") != N(a[4]) || current.Text("state") != S(a[10]) || !await c.Owner(S(a[11]), S(a[12]))) return [];
        var kind = S(a[5]);
        var now = S(a[6])!;
        if (kind == "commit")
        {
            if (current.Text("source") == "synthetic")
            {
                var existing = await c.Read("import", trip);
                current.Values["import_id"] = existing?.Text("id") ?? a[0];
                current.Values["created_import"] = existing is null ? 1 : 0;
                if (existing is null)
                    await CosmosImportCommands.Write("import", [a[0], trip, current.Text("fixture"), actor, now, current.Text("payload")], c);
            }
            else
            {
                current.Values["import_id"] = a[0];
                using var data = JsonDocument.Parse(current.Text("payload")!);
                var fields = CosmosRow.ValuesOf(data.RootElement);
                var calendar = await c.Read("import-calendar", trip);
                if (calendar is null)
                    calendar = c.New("import-calendar", [trip], CosmosRow.Map(("sources", Array.Empty<object?>()), ("itinerary", Array.Empty<object?>())), trip);
                var records = await c.Read("import-records", trip);
                if (records is null) records = c.New("import-records", [trip], CosmosRow.Map(("records", new Dictionary<string, object?>())), trip);
                var known = (Dictionary<string, object?>)records.Values["records"]!;
                var added = false;
                foreach (var raw in (object?[])fields["itinerary"]!)
                {
                    var item = (Dictionary<string, object?>)raw!;
                    var key = (string)item["key"]!;
                    if (known.ContainsKey(key)) continue;
                    known[key] = CosmosRow.Map(("draft_id", id), ("import_id", a[0]));
                    var items = ((object?[])calendar.Values["itinerary"]!).ToList();
                    items.Add(Normalize(item)); calendar.Values["itinerary"] = items.ToArray(); added = true;
                }
                if (added)
                {
                    var sources = ((object?[])calendar.Values["sources"]!).ToList();
                    foreach (var raw in (object?[])fields["sources"]!)
                    {
                        var source = (Dictionary<string, object?>)raw!;
                        if (!sources.Cast<Dictionary<string, object?>>().Any(item => (string)item["key"]! == (string)source["key"]!))
                            sources.Add(Normalize(source));
                    }
                    calendar.Values["sources"] = sources.ToArray();
                }
                current.Values["created_import"] = added ? 1 : 0;
                c.Put(records); c.Put(calendar);
            }
            current.Values["state"] = "committed";
        }
        else
        {
            if (current.Number("created_import") != 1) return [];
            if (current.Text("source") == "synthetic")
            {
                var existing = await c.Read("import", trip);
                if (existing is not null && existing.Text("id") == current.Text("import_id"))
                {
                    foreach (var document in Items(existing, "documents"))
                    {
                        var key = (string)document["key"]!;
                        var doc = await c.Read("document", trip, key);
                        if (doc is not null) c.Delete(doc);
                    }
                    var identity = await c.Read("import-id", current.Text("import_id")!);
                    if (identity is not null) c.Delete(identity);
                    c.Delete(existing);
                }
            }
            else
            {
                var calendar = await c.Read("import-calendar", trip);
                var records = await c.Read("import-records", trip);
                if (calendar is not null && records?.Values.GetValueOrDefault("records") is Dictionary<string, object?> known)
                {
                    var keys = known.Where(pair => ((Dictionary<string, object?>)pair.Value!)["draft_id"] as string == id).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                    foreach (var key in keys) known.Remove(key);
                    calendar.Values["itinerary"] = Items(calendar, "itinerary").Where(item => !keys.Contains((string)item["key"]!)).Cast<object?>().ToArray();
                    if (Items(calendar, "itinerary").Length == 0) calendar.Values["sources"] = Array.Empty<object?>();
                    c.Put(calendar); c.Put(records);
                }
            }
            current.Values["state"] = "rolled_back";
        }
        current.Values["revision"] = current.Number("revision") + 1; current.Values["updated_at"] = now; c.Put(current);
        c.Audit(actor, trip, kind == "commit" ? "import.commit" : "import.rollback", now, current.Number("revision"));
        return [CosmosRow.Map(("id", a[0]))];
    }

    private static Dictionary<string, object?> Normalize(Dictionary<string, object?> input)
    {
        var row = new Dictionary<string, object?>();
        foreach (var pair in input)
        {
            var key = string.Concat(pair.Key.Select((character, index) => char.IsUpper(character) ? (index == 0 ? "" : "_") + char.ToLowerInvariant(character) : character.ToString()));
            row[key] = pair.Value is bool flag ? flag ? 1 : 0 : pair.Value;
        }
        return row;
    }
    private static Dictionary<string, object?>[] Items(CosmosRow row, string field) => row.Values.GetValueOrDefault(field) is object?[] items ?
        items.Cast<Dictionary<string, object?>>().ToArray() : [];
    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosRow.OptionalNumber(value) ?? 0;
}
