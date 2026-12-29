using System.Security.Cryptography;
using System.Text;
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
        return (await CosmosCalendar.Records(c, trip)).Select(pair => (object?)CosmosRow.Map(("record_key", pair.Key), ("draft_id", pair.Value.Text("draft_id")))).ToArray();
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
            if (draft.Text("source") == "icalendar")
            {
                using var data = JsonDocument.Parse(S(a[2])!);
                var fields = CosmosRow.ValuesOf(data.RootElement);
                var items = fields.GetValueOrDefault("itinerary") is object?[] proposed ? proposed.Cast<Dictionary<string, object?>>().ToArray() : [];
                var candidates = fields.GetValueOrDefault("candidates") is object?[] supplied ? supplied.Cast<Dictionary<string, object?>>().ToArray() : [];
                var pages = (await c.List("import-calendar-page", S(a[3])!)).ToList();
                var records = await CosmosCalendar.Records(c, S(a[3])!, pages);
                var selected = S(a[0]) is { } text ? JsonSerializer.Deserialize<ImportSelection[]>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [] : [];
                var keys = items.Select(item => (string)item["key"]!).Where(key => !records.ContainsKey(key) || selected.Any(selection => selection.ConflictId == "duplicate:" + key && selection.Choice == "accept-import")).ToArray();
                if (!CosmosCalendar.Plan(items.Select(item => ((string)item["key"]!, Record(item, candidates, S(a[4])!, S(a[4])!))).ToArray(), records, pages, out var plannedPages) ||
                    !CosmosCalendar.RollbackFits(keys, records, pages, plannedPages))
                    return [CosmosRow.Map(("error", "import_page_limit"))];
            }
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
                {
                    var written = await CosmosImportCommands.Write("import", [a[0], trip, current.Text("fixture"), actor, now, current.Text("payload")], c);
                    if (written.Count == 0) return [];
                    var created = await c.Read("import", trip);
                    if (created?.Values.GetValueOrDefault("readiness") is Dictionary<string, object?> readiness)
                        current.Values["readiness_snapshot"] = readiness;
                    if (created is not null) current.Values["itinerary_snapshot"] = CosmosCalendar.Items(created, "itinerary");
                    if (created is not null) current.Values["reservation_snapshot"] = CosmosCalendar.Items(created, "reservations");
                    if (created is not null)
                    {
                        current.Values["source_snapshot"] = JsonSerializer.Deserialize<Dictionary<string, object?>[]>(JsonSerializer.Serialize(CosmosCalendar.Items(created, "sources")));
                        if (created.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> freshness)
                            current.Values["freshness_snapshot"] = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(freshness));
                    }
                }
            }
            else
            {
                current.Values["import_id"] = a[0];
                using var data = JsonDocument.Parse(current.Text("payload")!);
                var fields = CosmosRow.ValuesOf(data.RootElement);
                var items = ((object?[])fields["itinerary"]!).Cast<Dictionary<string, object?>>().ToArray();
                var pages = (await c.List("import-calendar-page", trip)).ToList();
                var records = await CosmosCalendar.Records(c, trip, pages);
                var snapshots = fields.GetValueOrDefault("knownOwners") is object?[] owners ? owners.Cast<Dictionary<string, object?>>()
                    .ToDictionary(item => (string)item["key"]!, item => item.GetValueOrDefault("draftId") as string, StringComparer.Ordinal) : [];
                if (snapshots.Any(pair => pair.Value != records.GetValueOrDefault(pair.Key)?.Text("draft_id"))) return [];
                if (fields.GetValueOrDefault("knownRevisions") is object?[] revisions && revisions.Cast<Dictionary<string, object?>>().Any(item =>
                    records.TryGetValue((string)item["key"]!, out var record) && record.Values.GetValueOrDefault("entry") is Dictionary<string, object?> entry &&
                    (CosmosRow.OptionalNumber(entry.GetValueOrDefault("revision")) ?? 1) != CosmosRow.OptionalNumber(item.GetValueOrDefault("revision")))) return [];
                var selected = current.Text("selections") is { } text ? JsonSerializer.Deserialize<ImportSelection[]>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [] : [];
                var candidates = fields.GetValueOrDefault("candidates") is object?[] supplied ? supplied.Cast<Dictionary<string, object?>>().ToArray() : [];
                var planned = items.Select(item => ((string)item["key"]!, Record(item, candidates, id, a[0]))).ToArray();
                var keys = items.Select(item => (string)item["key"]!).Where(key => !records.ContainsKey(key) || selected.Any(selection => selection.ConflictId == "duplicate:" + key && selection.Choice == "accept-import")).ToArray();
                if (!CosmosCalendar.Plan(planned, records, pages, out var plannedPages) || !CosmosCalendar.RollbackFits(keys, records, pages, plannedPages)) return [];
                var manual = await c.Read("manual-itinerary", trip);
                var template = await c.Read("template-itinerary", trip);
                var synthetic = await c.Read("import", trip);
                var calendar = await c.Read("import-calendar", trip);
                var sources = CosmosCalendar.Items(calendar, "sources").ToList();
                var knownSources = sources.Concat(CosmosCalendar.Items(synthetic, "sources")).Concat(CosmosTemplateItinerary.Sources(template)).ToArray();
                var sourceIds = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var raw in (object?[])fields["sources"]!)
                {
                    var source = (Dictionary<string, object?>)raw!;
                    var key = (string)source["key"]!;
                    var existingSource = knownSources.FirstOrDefault(item => (string)item["key"]! == key);
                    if (existingSource is not null) sourceIds[(string)source["id"]!] = (string)existingSource["id"]!;
                }
                foreach (var item in items.Concat(candidates))
                    if (item.GetValueOrDefault("sourceId") is string proposed && sourceIds.TryGetValue(proposed, out var resolved))
                        item["sourceId"] = resolved;
                var manualEntries = CosmosTemplateItinerary.Items(manual, "entries").Concat(CosmosTemplateItinerary.Items(template, "entries")).Concat(CosmosCalendar.Items(synthetic, "itinerary")).ToArray();
                if (items.Any(item => manualEntries.Any(entry => (string?)entry.GetValueOrDefault("key") == (string)item["key"]! ||
                    (string?)entry.GetValueOrDefault("id") == (string)item["key"]! || (string?)item.GetValueOrDefault("id") is { } id &&
                    ((string?)entry.GetValueOrDefault("key") == id || (string?)entry.GetValueOrDefault("id") == id)))) return [];
                var added = false;
                var rollback = new Dictionary<string, object?>(StringComparer.Ordinal);
                var entrySnapshots = new Dictionary<string, object?>(StringComparer.Ordinal);
                var ownedSources = new List<string>();
                foreach (var item in items)
                {
                    var key = (string)item["key"]!;
                    var existing = records.GetValueOrDefault(key);
                    var selection = selected.FirstOrDefault(value => value.ConflictId == "duplicate:" + key);
                    if (existing is not null && selection?.Choice != "accept-import") continue;
                    var record = Record(item, candidates, id, a[0]);
                    var page = await CosmosCalendar.Page(c, trip, key, records, pages, true, record);
                    if (page is null) throw new DataUnavailableException();
                    var pageRecords = CosmosCalendar.PageRecords(page);
                    var previous = existing?.Values;
                    if (previous is null)
                    {
                        var legacy = await c.Read("import-calendar", trip);
                        var old = CosmosCalendar.Items(legacy, "itinerary").FirstOrDefault(entry => (string)entry["key"]! == key);
                        if (old is not null) previous = CosmosRow.Map(("entry", old));
                    }
                    if (previous is not null) rollback[key] = CosmosCalendar.Prior(previous);
                    var entrySnapshot = Normalize(CosmosCalendar.Entry(item));
                    if (existing?.Values.GetValueOrDefault("entry") is Dictionary<string, object?> priorEntry)
                        entrySnapshot["revision"] = (CosmosRow.OptionalNumber(priorEntry.GetValueOrDefault("revision")) ?? 1) + 1;
                    else entrySnapshot["revision"] = 1;
                    record["entry"] = entrySnapshot;
                    pageRecords[key] = record;
                    c.Put(page);
                    records[key] = new("", "", trip, record);
                    entrySnapshots[key] = entrySnapshot;
                    added = true;
                }
                if (added)
                {
                    calendar ??= c.New("import-calendar", [trip], CosmosRow.Map(("sources", Array.Empty<object?>())), trip);
                    foreach (var raw in (object?[])fields["sources"]!)
                    {
                        var source = (Dictionary<string, object?>)raw!;
                        if (!knownSources.Any(item => (string)item["key"]! == (string)source["key"]!))
                        {
                            sources.Add(Normalize(source));
                            ownedSources.Add((string)source["id"]!);
                        }
                    }
                    calendar.Values["sources"] = sources.Cast<object?>().ToArray();
                    c.Put(calendar);
                    var legacy = await c.Read("import-records", trip);
                    if (legacy is not null && legacy.Values.GetValueOrDefault("records") is Dictionary<string, object?> old)
                    {
                        foreach (var key in items.Select(item => (string)item["key"]!)) old.Remove(key);
                        c.Put(legacy);
                    }
                }
                current.Values["created_import"] = added ? 1 : 0;
                current.Values["rollback"] = rollback;
                current.Values["itinerary_snapshot"] = entrySnapshots;
                current.Values["source_owners"] = ownedSources.Cast<object?>().ToArray();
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
                    var documents = CosmosCalendar.Items(existing, "documents");
                    var reservations = CosmosCalendar.Items(existing, "reservations");
                    var manual = await c.List("manual-reservation", trip);
                    if (manual.Any(row => row.Number("revision") > 1 && reservations.Any(reservation =>
                        (string?)reservation.GetValueOrDefault("id") == row.Text("id")))) return [];
                    if (current.Values.GetValueOrDefault("source_snapshot") is object?[] sources &&
                        !CosmosCalendar.SameItems(sources, CosmosCalendar.Items(existing, "sources"))) return [];
                    if (current.Values.GetValueOrDefault("freshness_snapshot") is Dictionary<string, object?> freshness &&
                        !CosmosCalendar.Same(freshness, existing.Values.GetValueOrDefault("freshness") as Dictionary<string, object?> ?? new())) return [];
                    if (current.Values.GetValueOrDefault("readiness_snapshot") is Dictionary<string, object?> snapshot &&
                        existing.Values.GetValueOrDefault("readiness") is Dictionary<string, object?> readiness && !CosmosCalendar.Same(snapshot, readiness)) return [];
                    if (current.Values.GetValueOrDefault("itinerary_snapshot") is object?[] imported)
                        foreach (var raw in imported.Cast<Dictionary<string, object?>>())
                        {
                            var actual = CosmosCalendar.Items(existing, "itinerary").FirstOrDefault(item => (string?)item.GetValueOrDefault("id") == (string?)raw.GetValueOrDefault("id"));
                            if (actual is not null && !CosmosCalendar.Same(raw, actual)) return [];
                        }
                    if (current.Values.GetValueOrDefault("reservation_snapshot") is object?[] reservationSnapshot)
                        foreach (var raw in reservationSnapshot.Cast<Dictionary<string, object?>>())
                        {
                            var actual = CosmosCalendar.Items(existing, "reservations").FirstOrDefault(item => (string?)item.GetValueOrDefault("id") == (string?)raw.GetValueOrDefault("id"));
                            if (actual is not null && !CosmosCalendar.Same(raw, actual)) return [];
                        }
                    foreach (var document in documents)
                    {
                        var key = (string)document["key"]!;
                        var doc = await c.Read("document", trip, key);
                        if (doc is not null && doc.Number("revision") > 1) return [];
                    }
                    foreach (var document in documents)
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
                var records = await CosmosCalendar.Records(c, trip);
                var rollback = current.Values.GetValueOrDefault("rollback") as Dictionary<string, object?> ?? new();
                var snapshots = current.Values.GetValueOrDefault("itinerary_snapshot") as Dictionary<string, object?> ?? new();
                var owned = records.Where(pair => pair.Value.Text("draft_id") == id).ToArray();
                if (snapshots.Keys.Any(key => !records.TryGetValue(key, out var record) || record.Text("draft_id") != id)) return [];
                foreach (var item in owned)
                {
                    if (snapshots.GetValueOrDefault(item.Key) is Dictionary<string, object?> snapshot &&
                        item.Value.Values.GetValueOrDefault("entry") is Dictionary<string, object?> actual && !CosmosCalendar.Same(snapshot, actual)) return [];
                }
                var pages = (await c.List("import-calendar-page", trip)).ToList();
                var restored = owned.Where(item => rollback.GetValueOrDefault(item.Key) is Dictionary<string, object?>)
                    .Select(item => (item.Key, (Dictionary<string, object?>)rollback[item.Key]!)).ToArray();
                if (!CosmosCalendar.Plan(restored, records, pages) || !CosmosCalendar.RollbackFits(owned.Select(item => item.Key), records, pages, 0, rollback)) return [];
                foreach (var item in owned)
                {
                    if (string.IsNullOrEmpty(item.Value.Key))
                    {
                        var legacy = await c.Read("import-records", trip);
                        if (legacy?.Values.GetValueOrDefault("records") is Dictionary<string, object?> old) old.Remove(item.Key);
                        var oldCalendar = await c.Read("import-calendar", trip);
                        if (oldCalendar is not null) oldCalendar.Values["itinerary"] = CosmosCalendar.Items(oldCalendar, "itinerary").Where(entry => (string)entry["key"]! != item.Key).Cast<object?>().ToArray();
                        if (legacy is not null) c.Put(legacy);
                        if (oldCalendar is not null) c.Put(oldCalendar);
                        continue;
                    }
                    var page = await CosmosCalendar.Page(c, trip, item.Key, records, pages, true);
                    if (page is null) return [];
                    var pageRecords = CosmosCalendar.PageRecords(page);
                    if (rollback.GetValueOrDefault(item.Key) is Dictionary<string, object?> prior)
                    {
                        if (prior.GetValueOrDefault("entry") is Dictionary<string, object?> priorEntry)
                        {
                            priorEntry["revision"] = Math.Max(CosmosRow.OptionalNumber(priorEntry.GetValueOrDefault("revision")) ?? 1,
                                CosmosRow.OptionalNumber(item.Value.Values.GetValueOrDefault("entry") is Dictionary<string, object?> currentEntry ? currentEntry.GetValueOrDefault("revision") : null) ?? 1) + 1;
                            if (prior.GetValueOrDefault("draft_id") is string priorDraftId)
                            {
                                var priorDraft = await c.Read("import-draft", trip, priorDraftId);
                                if (priorDraft?.Values.GetValueOrDefault("itinerary_snapshot") is Dictionary<string, object?> priorSnapshots)
                                    priorSnapshots[item.Key] = new Dictionary<string, object?>(priorEntry);
                                if (priorDraft is not null) c.Put(priorDraft);
                            }
                        }
                        pageRecords[item.Key] = prior;
                    }
                    else
                        foreach (var historical in pages)
                        {
                            var historicalRecords = CosmosCalendar.PageRecords(historical);
                            if (historicalRecords.Remove(item.Key)) c.Put(historical);
                        }
                    c.Put(page);
                }
                var calendar = await c.Read("import-calendar", trip);
                if (calendar is not null)
                {
                    var remaining = (await CosmosCalendar.Entries(c, trip, pages)).Length;
                    var freshness = calendar.Values.GetValueOrDefault("freshness") as Dictionary<string, object?>;
                    if (remaining == 0 && freshness is not { Count: > 0 } && current.Values.GetValueOrDefault("source_owners") is object?[] sourceOwners)
                        calendar.Values["sources"] = CosmosCalendar.Items(calendar, "sources").Where(source =>
                            !sourceOwners.Contains(source.GetValueOrDefault("id"))).Cast<object?>().ToArray();
                    c.Put(calendar);
                }
            }
            current.Values["state"] = "rolled_back";
        }
        current.Values["revision"] = current.Number("revision") + 1; current.Values["updated_at"] = now; c.Put(current);
        c.Audit(actor, trip, kind == "commit" ? "import.commit" : "import.rollback", now, current.Number("revision"));
        return [CosmosRow.Map(("id", a[0]))];
    }

    internal static Dictionary<string, object?> Normalize(Dictionary<string, object?> input)
    {
        var row = new Dictionary<string, object?>();
        foreach (var pair in input)
        {
            var key = string.Concat(pair.Key.Select((character, index) => char.IsUpper(character) ? (index == 0 ? "" : "_") + char.ToLowerInvariant(character) : character.ToString()));
            row[key] = pair.Value is bool flag ? flag ? 1 : 0 : pair.Value;
        }
        return row;
    }
    private static Dictionary<string, object?> Record(Dictionary<string, object?> item, IReadOnlyList<Dictionary<string, object?>> candidates, string? draftId, object? importId) =>
        CosmosRow.Map(("draft_id", draftId), ("import_id", importId), ("candidate_id", item.GetValueOrDefault("candidateId")),
            ("entry", Normalize(CosmosCalendar.Entry(item))), ("candidate", candidates.FirstOrDefault(candidate =>
                (string?)candidate.GetValueOrDefault("candidateId") == (string?)item.GetValueOrDefault("candidateId"))), ("prior", null));
    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosRow.OptionalNumber(value) ?? 0;
}

internal static class CosmosCalendar
{
    private const int PageRecordsLimit = 8;
    private const int PageBytesLimit = 256 * 1024 - 1024;
    private static readonly string[] EntryFields = ["id", "key", "title", "kind", "status", "sourceId", "sourceReference", "reservationId", "localDate", "startsAtUtc",
        "endsAtUtc", "timeZone", "dateOnly", "position", "revision"];

    internal static Dictionary<string, object?> Entry(Dictionary<string, object?> input) => input.Where(pair => EntryFields.Contains(pair.Key, StringComparer.Ordinal))
        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    internal static Dictionary<string, object?> Prior(Dictionary<string, object?> record) =>
        new(record.Where(pair => pair.Key is "draft_id" or "import_id" or "candidate_id" or "entry" or "candidate"), StringComparer.Ordinal);

    internal static bool Same(Dictionary<string, object?> left, Dictionary<string, object?> right) =>
        JsonSerializer.Serialize(left.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value)) ==
        JsonSerializer.Serialize(right.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value));

    internal static bool SameItems(object?[] left, IReadOnlyList<Dictionary<string, object?>> right) =>
        JsonSerializer.Serialize(left.Cast<Dictionary<string, object?>>().OrderBy(item => (string?)item.GetValueOrDefault("id"), StringComparer.Ordinal)) ==
        JsonSerializer.Serialize(right.OrderBy(item => (string?)item.GetValueOrDefault("id"), StringComparer.Ordinal));

    internal static async Task<Dictionary<string, CosmosRow>> Records(CosmosContext c, string trip, IReadOnlyList<CosmosRow>? pages = null)
    {
        var result = new Dictionary<string, CosmosRow>(StringComparer.Ordinal);
        var legacy = await c.Read("import-records", trip);
        if (legacy?.Values.GetValueOrDefault("records") is Dictionary<string, object?> old)
            foreach (var pair in old)
                if (pair.Value is Dictionary<string, object?> record) result[pair.Key] = new("", "", trip, record);
        var calendar = await c.Read("import-calendar", trip);
        foreach (var entry in Items(calendar, "itinerary"))
        {
            var key = (string)entry["key"]!;
            if (!result.ContainsKey(key)) result[key] = new("", "", trip, CosmosRow.Map(("draft_id", "legacy"), ("entry", entry)));
        }
        foreach (var page in (pages ?? await c.List("import-calendar-page", trip)).OrderBy(page => page.Number("page")).ThenBy(page => page.Key, StringComparer.Ordinal))
            foreach (var pair in PageRecords(page))
                if (pair.Value is Dictionary<string, object?> record) result[pair.Key] = new(page.Key, page.Type, trip, record);
                else if (pair.Value is null) result.Remove(pair.Key);
        return result;
    }

    internal static async Task<Dictionary<string, object?>[]> Entries(CosmosContext c, string trip, List<CosmosRow>? pages = null, Dictionary<string, CosmosRow>? records = null)
    {
        var legacy = await c.Read("import-calendar", trip);
        var result = Items(legacy, "itinerary").ToDictionary(item => (string)item["key"]!, item => item, StringComparer.Ordinal);
        pages ??= (await c.List("import-calendar-page", trip)).ToList();
        foreach (var pair in records ?? await Records(c, trip, pages))
            if (pair.Value.Values.GetValueOrDefault("entry") is Dictionary<string, object?> entry)
            {
                var values = new Dictionary<string, object?>(entry);
                if (pair.Value.Values.GetValueOrDefault("candidate") is Dictionary<string, object?> candidate &&
                    candidate.GetValueOrDefault("sourceTimeZone") is string sourceZone)
                    values["source_time_zone"] = sourceZone;
                result[pair.Key] = values;
            }
        foreach (var page in pages)
            foreach (var key in PageRecords(page).Keys)
                if (PageRecords(page)[key] is null) result.Remove(key);
        return result.Values.ToArray();
    }

    internal static int PageWrites(IEnumerable<string> keys, Dictionary<string, CosmosRow> records, IReadOnlyList<CosmosRow> pages)
    {
        var writes = new HashSet<string>(StringComparer.Ordinal);
        var absent = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (records.TryGetValue(key, out var record))
            {
                writes.Add(string.IsNullOrEmpty(record.Key) ? "legacy" : record.Key);
                continue;
            }
            var shard = Shard(key);
            absent[shard] = absent.GetValueOrDefault(shard) + 1;
        }
        foreach (var pair in absent)
        {
            var latest = pages.Where(page => page.Text("shard") == pair.Key).OrderByDescending(page => page.Number("page")).FirstOrDefault();
            var available = latest is null ? 0 : Math.Max(0, PageRecordsLimit - PageRecords(latest).Count);
            if (available > 0) writes.Add(latest!.Key);
            var remaining = Math.Max(0, pair.Value - available);
            var next = latest is null ? 0 : latest.Number("page") + 1;
            for (var index = 0; index < (remaining + PageRecordsLimit - 1) / PageRecordsLimit; index++) writes.Add(pair.Key + ":" + (next + index));
        }
        return writes.Count;
    }

    private static string Shard(string key)
    {
        var prefix = key.Length >= 2 && key[..2].All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f')
            ? key[..2] : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..2];
        return (Convert.ToInt32(prefix[..1], 16) * 2 + (Convert.ToInt32(prefix.AsSpan(1, 1).ToString(), 16) < 8 ? 0 : 1)).ToString();
    }

    internal static bool PageFits(string key, Dictionary<string, object?> incoming, Dictionary<string, CosmosRow> records, IReadOnlyList<CosmosRow> pages)
    {
        var page = records.TryGetValue(key, out var record) && !string.IsNullOrEmpty(record.Key) ? pages.FirstOrDefault(value => value.Key == record.Key) :
            pages.Where(value => value.Text("shard") == Shard(key)).OrderByDescending(value => value.Number("page")).FirstOrDefault();
        if (page is null || !records.ContainsKey(key) && (PageRecords(page).Count >= PageRecordsLimit ||
            JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>(PageRecords(page)) { [key] = incoming }).Length > PageBytesLimit))
            return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { [key] = incoming }).Length <= PageBytesLimit;
        var prospective = new Dictionary<string, object?>(PageRecords(page)) { [key] = incoming };
        return JsonSerializer.SerializeToUtf8Bytes(prospective).Length <= PageBytesLimit;
    }

    internal static bool RollbackFits(IEnumerable<string> keys, Dictionary<string, CosmosRow> records, IReadOnlyList<CosmosRow> pages, int plannedPages,
        Dictionary<string, object?>? prior = null)
    {
        var owned = keys.Distinct(StringComparer.Ordinal).ToArray();
        var drafts = owned.Select(key => prior is null ? records.GetValueOrDefault(key)?.Text("draft_id") :
            (prior.GetValueOrDefault(key) as Dictionary<string, object?>)?.GetValueOrDefault("draft_id") as string)
            .Where(draft => !string.IsNullOrEmpty(draft) && draft != "legacy").ToHashSet(StringComparer.Ordinal);
        var legacy = owned.Any(key => records.TryGetValue(key, out var record) && string.IsNullOrEmpty(record.Key));
        var pageWrites = prior is null ? Math.Max(plannedPages, PageWrites(owned, records, pages)) : PageWrites(owned, records, pages);
        return pageWrites + drafts.Count + 4 + (legacy ? 1 : 0) <= 100;
    }

    internal static bool Plan(IReadOnlyList<(string Key, Dictionary<string, object?> Record)> items, Dictionary<string, CosmosRow> records, IReadOnlyList<CosmosRow> pages) =>
        Plan(items, records, pages, out _);

    internal static bool Plan(IReadOnlyList<(string Key, Dictionary<string, object?> Record)> items, Dictionary<string, CosmosRow> records, IReadOnlyList<CosmosRow> pages, out int pageWrites)
    {
        pageWrites = 0;
        var projected = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        var virtualPages = new Dictionary<string, List<(string Key, Dictionary<string, object?> Records)>>(StringComparer.Ordinal);
        var writes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var existing = records.GetValueOrDefault(item.Key);
            if (existing is not null && !string.IsNullOrEmpty(existing.Key))
            {
                var page = pages.FirstOrDefault(value => value.Key == existing.Key);
                if (page is null) return false;
                if (!projected.ContainsKey(page.Key)) projected[page.Key] = new(PageRecords(page));
                var existingTarget = projected[page.Key];
                existingTarget[item.Key] = item.Record;
                if (JsonSerializer.SerializeToUtf8Bytes(existingTarget).Length > PageBytesLimit) return false;
                writes.Add(page.Key);
                continue;
            }
            var shard = Shard(item.Key);
            if (!virtualPages.TryGetValue(shard, out var shardPages))
            {
                shardPages = [];
                virtualPages[shard] = shardPages;
                var latest = pages.Where(value => value.Text("shard") == shard).OrderByDescending(value => value.Number("page")).FirstOrDefault();
                if (latest is not null) shardPages.Add((latest.Key, new(PageRecords(latest))));
            }
            var last = shardPages.LastOrDefault();
            var nextPage = pages.Where(value => value.Text("shard") == shard).Select(value => value.Number("page")).DefaultIfEmpty(-1).Max() + 1;
            if (last.Records is null || last.Records.Count >= PageRecordsLimit ||
                JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>(last.Records) { [item.Key] = item.Record }).Length > PageBytesLimit)
            {
                var key = shard + ":" + nextPage;
                while (shardPages.Any(value => value.Key == key)) key = shard + ":" + ++nextPage;
                last = (key, new());
                shardPages.Add(last);
            }
            var target = last.Records;
            target[item.Key] = item.Record;
            if (JsonSerializer.SerializeToUtf8Bytes(target).Length > PageBytesLimit) return false;
            writes.Add(last.Key);
        }
        pageWrites = writes.Count;
        return pageWrites <= 80;
    }

    internal static async Task<CosmosRow?> Page(CosmosContext c, string trip, string key, Dictionary<string, CosmosRow> records, List<CosmosRow>? all = null, bool reuseExisting = false, Dictionary<string, object?>? incoming = null)
    {
        if (reuseExisting && records.TryGetValue(key, out var existing) && !string.IsNullOrEmpty(existing.Key))
        {
            var page = (all ?? (await c.List("import-calendar-page", trip)).ToList()).First(value => value.Key == existing.Key);
            if (incoming is not null && !PageFits(key, incoming, records, [page])) return null;
            return page;
        }
        var shard = Shard(key);
        var collection = all ?? (await c.List("import-calendar-page", trip)).ToList();
        var pages = collection.Where(page => page.Text("shard") == shard).OrderBy(page => page.Number("page")).ToArray();
        var latest = pages.LastOrDefault();
        var next = latest is null ? 0 : latest.Number("page") + 1;
        var prospective = latest is null ? new() : new Dictionary<string, object?>(PageRecords(latest));
        if (incoming is not null) prospective[key] = incoming;
        if (latest is null || PageRecords(latest).Count >= PageRecordsLimit || JsonSerializer.SerializeToUtf8Bytes(prospective).Length > PageBytesLimit)
        {
            if (incoming is not null && JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { [key] = incoming }).Length > PageBytesLimit) return null;
            latest = c.New("import-calendar-page", [trip, shard, next.ToString()], CosmosRow.Map(("shard", shard), ("page", next), ("records", new Dictionary<string, object?>())), trip);
            collection.Add(latest);
        }
        return latest;
    }

    internal static Dictionary<string, object?> PageRecords(CosmosRow row) =>
        row.Values.GetValueOrDefault("records") as Dictionary<string, object?> ?? new();

    internal static Dictionary<string, object?>[] Items(CosmosRow? row, string field) => row?.Values.GetValueOrDefault(field) is object?[] items ?
        items.Cast<Dictionary<string, object?>>().ToArray() : [];
}
