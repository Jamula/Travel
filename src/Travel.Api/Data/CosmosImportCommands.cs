using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosImportCommands
{
    private static readonly string[] Fields = ["sources", "reservations", "itinerary", "documents", "conflicts", "transportation"];

    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[0])!;
        if (n == "suggestion-version")
        {
            var ids = SnapshotIds(trip);
            var items = await c.Etags(trip, ids);
            if (!items.Any(item => item.Id == ids[0])) return [];
            return [CosmosRow.Map(("version", SnapshotVersion(trip, items.Select(item => (item.Id, item.ETag)))))];
        }
        if (n == "itinerary-command")
        {
            var command = await c.Read("itinerary-command", trip, S(a[1])!, S(a[2])!);
            return command is null ? [] : [Project(command.Values, "id", "entry_id", "operation", "fingerprint")];
        }
        var import = await c.Read("import", trip);
        if (n == "readiness")
        {
            var readiness = import?.Values.GetValueOrDefault("readiness") as Dictionary<string, object?>;
            if (readiness is null) return [];
            var result = new Dictionary<string, object?>(readiness) { ["trip_id"] = trip };
            var linked = Items(import, "sources").FirstOrDefault(item => Text(item, "id") == Text(readiness, "source_id"));
            result["source_key"] = linked is null ? null : Text(linked, "key");
            if (result.GetValueOrDefault("suitable_options") is object?[] options) result["suitable_options"] = JsonSerializer.Serialize(options);
            if (linked is not null)
            {
                result["source_status"] = Text(linked, "status");
                result["source_type"] = Text(linked, "type");
                result["source_checked_at"] = Text(linked, "checked_at");
                result["linked_source_url"] = Text(linked, "url");
                if (import?.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> current &&
                    current.GetValueOrDefault(Text(linked, "id")!) is Dictionary<string, object?> freshnessState)
                {
                    result["source_stale"] = freshnessState.GetValueOrDefault("stale");
                    result["source_max_age_seconds"] = freshnessState.GetValueOrDefault("max_age_seconds");
                }
            }
            return [result];
        }
        var source = n is "source" or "freshness-source" ? S(a[1]) : null;
        var key = n == "import-document" ? S(a[1]) : null;
        var section = n switch
        {
            "itinerary" or "itinerary-entry" or "suggestions" or "suggestions-snapshot" or "archive-itinerary" => "itinerary",
            "reservations" or "archive-reservations" => "reservations",
            "sources" or "source" or "freshness-sources" or "freshness-source" => "sources",
            "import-documents" or "import-document" => "documents",
            "import-conflicts" => "conflicts", "transportation" => "transportation", _ => ""
        };
        var list = Items(import, section);
        if (section == "documents")
        {
            var known = list.Select(item => Text(item, "key")).ToHashSet(StringComparer.Ordinal);
            var uploaded = (await c.List("document", trip)).Where(item => !known.Contains(item.Text("key"))).Select(item =>
                CosmosRow.Map(("id", trip + ":" + item.Text("key")), ("key", item.Text("key")), ("title", item.Text("key")),
                    ("media_type", "application/octet-stream"), ("status", "unverified"), ("object_key", item.Text("object_key")))).ToArray();
            list = list.Concat(uploaded).ToArray();
        }
        var calendar = section is "sources" or "itinerary" ? await c.Read("import-calendar", trip) : null;
        if (section == "sources") list = list.Concat(Items(calendar, section)).ToArray();
        var pages = n == "suggestions-snapshot" ? (await c.List("import-calendar-page", trip)).ToList() : null;
        if (section == "itinerary") list = list.Concat(await CosmosCalendar.Entries(c, trip, pages)).ToArray();
        if (n == "reservations")
        {
            var importedKeys = list.Select(item => Text(item, "key")).ToHashSet(StringComparer.Ordinal);
            list = list.Concat((await c.List("manual-reservation", trip)).Where(row => !importedKeys.Contains(row.Text("key")) &&
                row.Text("source_key") == ManualReservations.SourceKey).Select(row =>
                {
                    var values = new Dictionary<string, object?>(row.Values);
                    values["reference"] = "";
                    return values;
                })).ToArray();
        }
        var state = section is "sources" or "itinerary" ? await c.Read("template-itinerary", trip) : null;
        var manual = section is "sources" or "itinerary" ? await c.Read("manual-itinerary", trip) : null;
        if (section is "sources" or "itinerary")
            list = list.Concat(section == "sources" ? CosmosTemplateItinerary.Sources(state).Concat(ManualSources(manual)) :
                CosmosTemplateItinerary.Items(state, "entries").Concat(CosmosTemplateItinerary.Items(manual, "entries"))).ToArray();
        var manualSource = section == "sources" || n == "reservations" ? await c.Read("manual-reservation-source", trip) : null;
        if (section == "sources" && manualSource is not null) list = list.Append(manualSource.Values).ToArray();
        var freshness = import?.Values.GetValueOrDefault("freshness") as Dictionary<string, object?>;
        if (state?.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> templateFreshness)
        {
            freshness = freshness is null ? new() : new(freshness);
            foreach (var pair in templateFreshness) freshness[pair.Key] = pair.Value;
        }
        if (manual?.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> manualFreshness)
        {
            freshness = freshness is null ? new() : new(freshness);
            foreach (var pair in manualFreshness) freshness[pair.Key] = pair.Value;
        }
        if (calendar?.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> calendarFreshness)
        {
            freshness = freshness is null ? new() : new(freshness);
            foreach (var pair in calendarFreshness) freshness[pair.Key] = pair.Value;
        }
        if (manualSource?.Values.GetValueOrDefault("freshness") is Dictionary<string, object?> reservationFreshness)
        {
            freshness = freshness is null ? new() : new(freshness);
            foreach (var pair in reservationFreshness) freshness[pair.Key] = pair.Value;
        }
        if (n is "sources" or "source" or "freshness-sources" or "freshness-source")
        {
            list = list.Where(item => source is null || Text(item, "key") == source).OrderBy(item => Text(item, "key"), StringComparer.Ordinal).ToArray();
            if (n is "freshness-sources" or "freshness-source")
            {
                return list.Select(item =>
                {
                    var values = new Dictionary<string, object?>(item);
                    var current = freshness?.GetValueOrDefault(Text(item, "id")!) as Dictionary<string, object?>;
                    values["stale"] = current?.GetValueOrDefault("stale"); values["max_age_seconds"] = current?.GetValueOrDefault("max_age_seconds");
                    values["updated_at"] = current?.GetValueOrDefault("updated_at");
                    return (object?)values;
                }).ToArray();
            }
            return list.Select(item =>
            {
                var values = new Dictionary<string, object?>(item);
                var current = freshness?.GetValueOrDefault(Text(item, "id")!) as Dictionary<string, object?>;
                values["freshness_stale"] = current?.GetValueOrDefault("stale");
                values["freshness_max_age_seconds"] = current?.GetValueOrDefault("max_age_seconds");
                return (object?)Project(values, "id", "key", "reference", "type", "status", "checked_at", "url", "freshness_stale", "freshness_max_age_seconds");
            }).ToArray();
        }
        if (n == "import-document") list = list.Where(item => Text(item, "key") == key).ToArray();
        if (n == "itinerary-entry") list = list.Where(item => Text(item, "id") == S(a[1]) || Text(item, "key") == S(a[2]))
            .OrderBy(item => Text(item, "id") == S(a[1]) ? 0 : 1).ThenBy(item => Number(item, "position"))
            .ThenBy(item => Text(item, "key"), StringComparer.Ordinal).Take(1).ToArray();
        if (n is "itinerary" or "itinerary-entry" or "reservations" or "suggestions" or "suggestions-snapshot" or "import-documents" or "import-document")
        {
            var sources = Items(import, "sources").Concat(Items(calendar, "sources")).Concat(CosmosTemplateItinerary.Sources(state)).Concat(ManualSources(manual)).ToArray();
            if (n == "reservations" && manualSource is not null)
                sources = sources.Append(manualSource.Values).ToArray();
            if (n is "suggestions" or "suggestions-snapshot")
                list = list.Where(item => Text(item, "reservation_id") is null && !string.IsNullOrWhiteSpace(Text(item, "source_id")) &&
                    !string.IsNullOrWhiteSpace(Text(item, "source_reference")) &&
                    sources.Any(value => Text(value, "id") == Text(item, "source_id") && Text(value, "reference") == Text(item, "source_reference") &&
                        (a[1] is null || Text(value, "key") == S(a[1])))).ToArray();
            list = list.Select(item =>
            {
                var values = new Dictionary<string, object?>(item);
                var matched = sources.FirstOrDefault(value => Text(value, "id") == Text(item, "source_id"));
                var current = matched is null ? null : freshness?.GetValueOrDefault(Text(matched, "id")!) as Dictionary<string, object?>;
                values["source_status"] = matched is null ? null : Text(matched, "status");
                if (section is "documents" or "itinerary" or "reservations") values["source_type"] = matched is null ? null : Text(matched, "type");
                values["source_checked_at"] = matched is null ? null : Text(matched, "checked_at");
                if (section == "documents") values["source_url"] = matched is null ? null : Text(matched, "url");
                values["source_stale"] = current?.GetValueOrDefault("stale");
                values["source_max_age_seconds"] = current?.GetValueOrDefault("max_age_seconds");
                if (section == "documents" && values.GetValueOrDefault("object_key") is null) values["object_key"] = trip + "." + Text(item, "key");
                return values;
            }).ToArray();
        }
        if (n == "transportation")
        {
            var sources = Items(import, "sources");
            var reservations = Items(import, "reservations");
            var conflicts = Items(import, "conflicts");
            list = list.Select(item =>
            {
                var values = new Dictionary<string, object?>(item);
                var matched = sources.FirstOrDefault(value => Text(value, "id") == Text(item, "source_id"));
                var current = matched is null ? null : freshness?.GetValueOrDefault(Text(matched, "id")!) as Dictionary<string, object?>;
                var reservation = reservations.FirstOrDefault(value => Text(value, "id") == Text(item, "reservation_id"));
                values["source_status"] = matched is null ? null : Text(matched, "status");
                values["source_matched_reference"] = matched is null ? null : Text(matched, "reference");
                values["source_checked_at"] = matched is null ? null : Text(matched, "checked_at");
                values["source_url"] = matched is null ? null : Text(matched, "url");
                values["source_stale"] = current?.GetValueOrDefault("stale");
                values["source_max_age_seconds"] = current?.GetValueOrDefault("max_age_seconds");
                values["reservation_status"] = reservation is null ? null : Text(reservation, "status");
                values["reservation_conflict"] = conflicts.Any(value => Text(value, "target_id") == Text(item, "reservation_id")) ? 1 : 0;
                return values;
            }).ToArray();
        }
        if (n is "itinerary" or "suggestions" or "suggestions-snapshot" or "archive-itinerary")
            list = list.OrderBy(item => Number(item, "position")).ThenBy(item => Text(item, "key"), StringComparer.Ordinal).ToArray();
        if (n is "suggestions" or "suggestions-snapshot")
        {
            if (a.Length == 5)
                list = list.Where(item => Number(item, "position") > CosmosCommands.N(a[3]) ||
                    Number(item, "position") == CosmosCommands.N(a[3]) && string.CompareOrdinal(Text(item, "key"), S(a[4])) > 0).ToArray();
            list = list.Where(item => McpService.MatchesSuggestion(Text(item, "title") ?? "", S(a[2]))).Take(20).ToArray();
        }
        if (n is "reservations" or "archive-reservations" or "import-documents" or "transportation")
            list = list.OrderBy(item => Text(item, "key"), StringComparer.Ordinal).ToArray();
        if (n == "import-conflicts") list = list.OrderBy(item => Text(item, "target_id"), StringComparer.Ordinal).ThenBy(item => Text(item, "source_id"), StringComparer.Ordinal).ToArray();
        var names = n switch
        {
            "itinerary" or "itinerary-entry" => new[] { "id", "key", "title", "kind", "status", "source_id", "source_reference", "reservation_id", "local_date",
                "starts_at_utc", "ends_at_utc", "time_zone", "source_time_zone", "date_only", "position", "source_status", "source_type", "source_checked_at", "source_stale", "source_max_age_seconds", "revision" },
            "reservations" => ["id", "key", "title", "category", "reference", "status", "source_id", "source_reference", "starts_at_utc", "ends_at_utc", "time_zone",
                "source_status", "source_type", "source_checked_at", "source_stale", "source_max_age_seconds"],
            "import-documents" or "import-document" => ["id", "key", "object_key", "title", "media_type", "status", "source_id", "source_reference",
                "source_status", "source_type", "source_checked_at", "source_url", "source_stale", "source_max_age_seconds"],
            "import-conflicts" => ["id", "target_type", "target_id", "source_id", "other_source_id", "detail"],
            "transportation" => ["id", "key", "title", "source_id", "source_reference", "reservation_id", "origin", "destination", "starts_at_utc", "ends_at_utc",
                "time_zone", "buffer_minutes", "required_buffer_minutes", "status", "source_status", "source_matched_reference", "source_checked_at",
                "source_url", "source_stale", "source_max_age_seconds", "reservation_status", "reservation_conflict"],
            "suggestions" or "suggestions-snapshot" => ["title", "source_id", "source_reference", "source_status", "source_type", "source_checked_at", "source_stale", "source_max_age_seconds", "position", "key"],
            "archive-itinerary" => ["id", "key", "title", "kind", "status", "source_reference", "local_date", "starts_at_utc", "ends_at_utc", "time_zone", "date_only", "position"],
            "archive-reservations" => ["id", "key", "title", "category", "status", "source_reference", "starts_at_utc", "ends_at_utc", "time_zone"],
            _ => []
        };
        if (n == "suggestions-snapshot")
        {
            var current = await c.Trip(trip);
            if (current is null) return [];
            var legacy = await c.Read("import-records", trip);
            var version = SnapshotVersion(trip, new[] { current, import, state, manual, calendar, legacy }.Where(item => item is not null)
                .Select(item => (item!.Key, item.ETag)).Concat(pages!.Select(item => (item.Key, item.ETag))));
            if (list.Length == 0) return [CosmosRow.Map(("title", null), ("snapshot_version", version))];
            return list.Select(item =>
            {
                var values = Project(item, names);
                values["snapshot_version"] = version;
                return (object?)values;
            }).ToArray();
        }
        return names.Length == 0 ? list.Cast<object?>().ToArray() : list.Select(item =>
        {
            if (n is "itinerary" or "itinerary-entry" && !item.ContainsKey("revision")) item["revision"] = 1;
            return (object?)Project(item, names);
        }).ToArray();
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        if (n is "itinerary-create" or "itinerary-edit") return await Itinerary(n, a, c);
        if (n == "import")
        {
            var trip = S(a[1])!;
            if (S(a[2]) != "SG-TEST" || !await c.Owner(trip, S(a[3])) || await c.Trip(trip) is null) return [];
            var existing = await c.Read("import", trip);
            if (existing is not null)
            {
                existing.Values["runs"] = existing.Number("runs") + 1; c.Put(existing);
                return [CosmosRow.Map(("id", existing.Text("id")), ("trip_id", trip), ("fixture", a[2]), ("runs", existing.Number("runs")))];
            }
            if (await c.Read("import-id", S(a[0])!) is not null) throw new DataUnavailableException();
            using var json = JsonDocument.Parse(S(a[5])!);
            var fields = CosmosRow.ValuesOf(json.RootElement);
            var template = await c.Read("template-itinerary", trip);
            var manual = await c.Read("manual-itinerary", trip);
            var previous = CosmosTemplateItinerary.Items(template, "entries").Concat(CosmosTemplateItinerary.Items(manual, "entries")).ToArray();
            if (fields.GetValueOrDefault("itinerary") is object?[] proposed && proposed.Cast<Dictionary<string, object?>>().Any(item =>
                previous.Any(old => (Text(old, "key") == Text(item, "key") || Text(old, "id") == Text(item, "id") ||
                    Text(old, "id") == Text(item, "key") || Text(old, "key") == Text(item, "id"))))) return [];
            var data = new Dictionary<string, object?> { ["id"] = a[0], ["trip_id"] = trip, ["fixture"] = a[2], ["runs"] = 1, ["actor_id"] = a[3],
                ["created_at"] = a[4], ["freshness"] = new Dictionary<string, object?>() };
            foreach (var section in Fields)
            {
                if (fields.GetValueOrDefault(section) is not object?[] items) throw new DataUnavailableException();
                var normalized = items.Select(value => Normalize(value is Dictionary<string, object?> item ? item : throw new DataUnavailableException())).ToArray();
                Validate(section, normalized);
                data[section] = normalized;
            }
            if (fields.GetValueOrDefault("readiness") is not Dictionary<string, object?> readiness) throw new DataUnavailableException();
            data["readiness"] = Normalize(readiness);
            if (data["readiness"] is not Dictionary<string, object?> readyFields || Text(readyFields, "display_time_zone") is null ||
                Text(readyFields, "dietary_requirement") is null || Text(readyFields, "entry_requirement") is null ||
                Text(readyFields, "entry_status") is not ("confirmed" or "optional" or "unverified" or "conflicted") ||
                readyFields.GetValueOrDefault("suitable_options") is not object?[]) throw new DataUnavailableException();
            var sources = (object?[])data["sources"]!;
            var sourceMap = sources.Cast<Dictionary<string, object?>>().ToDictionary(row => Text(row, "id")!, StringComparer.Ordinal);
            foreach (var section in new[] { "reservations", "itinerary", "documents", "transportation" })
                foreach (var item in ((object?[])data[section]!).Cast<Dictionary<string, object?>>())
                    if (!sourceMap.TryGetValue(Text(item, "source_id")!, out var source) || Text(source, "reference") != Text(item, "source_reference")) throw new DataUnavailableException();
            if (data["readiness"] is Dictionary<string, object?> ready && Text(ready, "source_id") is { } sourceId &&
                (!sourceMap.TryGetValue(sourceId, out var readinessSource) || Text(readinessSource, "reference") != Text(ready, "source_reference"))) throw new DataUnavailableException();
            if (((object?[])data["conflicts"]!).Cast<Dictionary<string, object?>>().Any(item =>
                ((object?[])data["reservations"]!).Cast<Dictionary<string, object?>>().Any(reservation => Text(reservation, "id") == Text(item, "target_id") && Text(reservation, "status") == "confirmed")))
                throw new DataUnavailableException();
            foreach (var document in ((object?[])data["documents"]!).Cast<Dictionary<string, object?>>())
            {
                var key = Text(document, "key")!;
                var doc = await c.Read("document", trip, key);
                if (doc is not null) throw new DataUnavailableException();
                c.New("document", [trip, key], CosmosRow.Map(("trip_id", trip), ("key", key), ("object_key", trip + "." + key),
                    ("created_by", a[3]), ("created_at", a[4]), ("revision", 1)), trip);
                c.Audit(S(a[3])!, trip, "document.write", S(a[4])!);
            }
            c.New("import", [trip], data, trip);
            c.New("import-id", [S(a[0])!], CosmosRow.Map(("id", a[0]), ("trip_id", trip)));
            c.Audit(S(a[3])!, trip, "import.synthetic", S(a[4])!);
            return [CosmosRow.Map(("id", a[0]), ("trip_id", trip), ("fixture", a[2]), ("runs", 1))];
        }
        var tripId = S(a[n == "freshness" ? 5 : 2])!;
        var importRow = await c.Read("import", tripId);
        var sourceKey = S(a[n == "freshness" ? 6 : 3]);
        var selected = Items(importRow, "sources").FirstOrDefault(item => Text(item, "key") == sourceKey);
        CosmosRow? state = null;
        if (selected is null)
        {
            state = await c.Read("template-itinerary", tripId);
            selected = CosmosTemplateItinerary.Sources(state).FirstOrDefault(item => Text(item, "key") == sourceKey);
        }
        if (selected is null)
        {
            state = await c.Read("manual-itinerary", tripId);
            selected = ManualSources(state).FirstOrDefault(item => Text(item, "key") == sourceKey);
        }
        if (selected is null)
        {
            state = await c.Read("import-calendar", tripId);
            selected = Items(state, "sources").FirstOrDefault(item => Text(item, "key") == sourceKey);
        }
        if (selected is null)
        {
            state = await c.Read("manual-reservation-source", tripId);
            if (state is not null && state.Text("key") == sourceKey) selected = state.Values;
            else state = null;
        }
        if (selected is null) return [];
        var target = state ?? importRow!;
        if (n == "update-source")
        {
            if (!await c.Owner(S(a[4]), S(a[5]))) return [];
            selected["checked_at"] = a[0];
            var freshness = target.Values.GetValueOrDefault("freshness") as Dictionary<string, object?> ?? new();
            var id = Text(selected, "id")!;
            if (freshness.GetValueOrDefault(id) is Dictionary<string, object?> current) current["stale"] = 0;
            else freshness[id] = CosmosRow.Map(("stale", 0), ("max_age_seconds", null), ("updated_at", a[1]));
            target.Values["freshness"] = freshness;
        }
        else
        {
            if (!await c.Owner(S(a[5]), S(a[7]))) return [];
            var freshness = target.Values.GetValueOrDefault("freshness") as Dictionary<string, object?> ?? new();
            var id = Text(selected, "id")!;
            freshness[id] = CosmosRow.Map(("stale", a[1]), ("max_age_seconds", a[2]), ("updated_at", a[4]));
            target.Values["freshness"] = freshness;
            if (a[3] is not null) selected["checked_at"] = a[3];
        }
        c.Put(target);
        return n == "freshness" ? [CosmosRow.Map(("source_id", Text(selected, "id")))] : [selected];
    }

    private static async Task<IReadOnlyList<object?>> Itinerary(string n, object?[] a, CosmosContext c)
    {
        var trip = S(a[1])!; var actor = S(a[2])!; var key = S(a[3])!; var entry = S(a[5])!; var entryKey = S(a[6])!;
        if (!await c.Editor(trip, actor) || await c.Read("itinerary-command", trip, actor, key) is not null) return [];
        var imported = await c.Read("import", trip);
        var template = await c.Read("template-itinerary", trip);
        var manual = await c.Read("manual-itinerary", trip);
        var calendar = await c.Read("import-calendar", trip);
        var calendarRecords = await CosmosCalendar.Records(c, trip);
        var entries = Items(imported, "itinerary").Concat(CosmosTemplateItinerary.Items(template, "entries")).Concat(CosmosTemplateItinerary.Items(manual, "entries"))
            .Concat(await CosmosCalendar.Entries(c, trip)).ToArray();
        var operation = n == "itinerary-create" ? "create" : "edit";
        var payload = S(a[8])!;
        using var json = JsonDocument.Parse(payload);
        var fields = CosmosRow.ValuesOf(json.RootElement);
        var values = new Dictionary<string, object?>();
        foreach (var pair in fields)
        {
            if (pair.Key == "preserveConfirmed") continue;
            var name = pair.Key switch { "localDate" => "local_date", "startsAtUtc" => "starts_at_utc", "endsAtUtc" => "ends_at_utc",
                "timeZone" => "time_zone", "dateOnly" => "date_only", _ => pair.Key };
            values[name] = name == "date_only" && pair.Value is bool flag ? flag ? 1 : 0 : pair.Value;
        }
        if (operation == "create")
        {
            if (entries.Any(item => Text(item, "id") == entry || Text(item, "key") == entryKey || Text(item, "id") == entryKey || Text(item, "key") == entry)) return [];
            if (manual is null) manual = c.New("manual-itinerary", [trip], CosmosRow.Map(("entries", Array.Empty<object?>()), ("source", null)), trip);
            var source = ManualSources(manual).FirstOrDefault();
            if (source is null)
            {
                source = CosmosRow.Map(("id", a[7]), ("key", "manual"), ("reference", "manual"), ("type", "manual"), ("status", "unverified"));
                manual.Values["source"] = source;
            }
            if (Text(source, "reference") != "manual" || Text(source, "type") != "manual" || Text(source, "status") != "unverified") return [];
            values["id"] = entry; values["key"] = entryKey; values["source_id"] = Text(source, "id"); values["source_reference"] = "manual"; values["revision"] = 1;
            manual.Values["entries"] = CosmosTemplateItinerary.Items(manual, "entries").Append(values).Cast<object?>().ToArray();
            c.Put(manual);
        }
        else
        {
            var current = entries.FirstOrDefault(item => Text(item, "id") == entry);
            if (current is null || (Number(current, "revision") == 0 ? 1 : Number(current, "revision")) != N(a[7])) return [];
            if (Text(values, "status") == "confirmed" && fields.GetValueOrDefault("preserveConfirmed") is not true)
            {
                var source = Items(imported, "sources").Concat(CosmosTemplateItinerary.Sources(template)).Concat(ManualSources(manual)).Concat(Items(calendar, "sources"))
                    .FirstOrDefault(item => Text(item, "id") == Text(current, "source_id"));
                if (source is null || Text(source, "status") != "confirmed" || Text(source, "checked_at") is not { } checkedAt) return [];
                var freshness = new[] { manual, template, imported, calendar }.Select(row => row?.Values.GetValueOrDefault("freshness") as Dictionary<string, object?>)
                    .Select(value => value?.GetValueOrDefault(Text(source, "id")!) as Dictionary<string, object?>).FirstOrDefault(value => value is not null);
                if (freshness is not null && (Number(freshness, "stale") == 1 || CosmosRow.OptionalNumber(freshness.GetValueOrDefault("max_age_seconds")) is { } age &&
                    TripImport.ToUtc(S(a[9])!) - TripImport.ToUtc(checkedAt) >= TimeSpan.FromSeconds(age))) return [];
            }
            foreach (var pair in values) current[pair.Key] = pair.Value;
            current["revision"] = N(a[7]) + 1;
            if (Items(imported, "itinerary").Any(item => Text(item, "id") == entry)) c.Put(imported!);
            else if (CosmosTemplateItinerary.Items(template, "entries").Any(item => Text(item, "id") == entry)) c.Put(template!);
            else if (CosmosTemplateItinerary.Items(manual, "entries").Any(item => Text(item, "id") == entry)) c.Put(manual!);
            else
            {
                var record = calendarRecords.FirstOrDefault(pair => pair.Value.Values.GetValueOrDefault("entry") is Dictionary<string, object?> item && Text(item, "id") == entry);
                if (record.Value is not null && !string.IsNullOrEmpty(record.Value.Key))
                {
                    var page = (await c.List("import-calendar-page", trip)).First(row => row.Key == record.Value.Key);
                    var stored = record.Value.Values.GetValueOrDefault("entry") as Dictionary<string, object?>;
                    if (stored is not null) foreach (var pair in current) stored[pair.Key] = pair.Value;
                    c.Put(page);
                }
                else if (calendar is not null)
                {
                    var stored = Items(calendar, "itinerary").FirstOrDefault(item => Text(item, "id") == entry);
                    if (stored is not null) foreach (var pair in current) stored[pair.Key] = pair.Value;
                    c.Put(calendar);
                }
            }
        }
        c.New("itinerary-command", [trip, actor, key], CosmosRow.Map(("id", a[0]), ("entry_id", entry), ("operation", operation),
            ("fingerprint", a[4])), trip);
        c.Audit(actor, trip, operation == "create" ? "itinerary.create" : "itinerary.edit", S(a[9])!,
            operation == "create" ? 1 : N(a[7]) + 1);
        return [CosmosRow.Map(("id", a[0]), ("entry_id", entry), ("operation", operation), ("fingerprint", a[4]))];
    }

    private static Dictionary<string, object?>[] ManualSources(CosmosRow? state) =>
        state?.Values.GetValueOrDefault("source") is Dictionary<string, object?> source ? [source] : [];
    private static string[] SnapshotIds(string trip) => [CosmosRow.Id("trip", trip), CosmosRow.Id("import", trip),
        CosmosRow.Id("template-itinerary", trip), CosmosRow.Id("manual-itinerary", trip),
        CosmosRow.Id("import-calendar", trip), CosmosRow.Id("import-records", trip)];
    private static string SnapshotVersion(string trip, IEnumerable<(string Id, string? ETag)> items) =>
        string.Join("|", items.Where(item => item.Id != CosmosRow.Id("trip", trip)).OrderBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => item.Id + "=" + item.ETag));

    private static void Validate(string section, Dictionary<string, object?>[] items)
    {
        foreach (var item in items)
        {
            if (Text(item, "id") is null || section == "conflicts" && (Text(item, "target_id") is null || Text(item, "source_id") is null || Text(item, "other_source_id") is null) ||
                section != "conflicts" && Text(item, "key") is null) throw new DataUnavailableException();
            if (section == "sources" && (Text(item, "reference") is null || Text(item, "status") is null)) throw new DataUnavailableException();
            if (section is "reservations" or "itinerary" && (string.IsNullOrWhiteSpace(Text(item, "title")) || Text(item, "source_id") is null || Text(item, "source_reference") is null)) throw new DataUnavailableException();
            if (section == "sources" && Text(item, "status") is not ("confirmed" or "suggested" or "unverified" or "conflicted") ||
                section is "reservations" or "itinerary" or "documents" or "transportation" && Text(item, "status") is not ("confirmed" or "optional" or "unverified" or "conflicted"))
                throw new DataUnavailableException();
            if (section == "itinerary" && (Number(item, "date_only") == 1 && (Text(item, "local_date") is null || !DateOnly.TryParseExact(Text(item, "local_date"), "yyyy-MM-dd", out _)) ||
                Number(item, "date_only") == 0 && (Text(item, "starts_at_utc") is null || Text(item, "time_zone") is null))) throw new DataUnavailableException();
        }
    }

    private static Dictionary<string, object?> Normalize(Dictionary<string, object?> input)
    {
        var row = new Dictionary<string, object?>();
        foreach (var field in input)
        {
            var name = string.Concat(field.Key.Select((character, index) => char.IsUpper(character) ? (index == 0 ? "" : "_") + char.ToLowerInvariant(character) : character.ToString()));
            if (AllowedFields.Contains(name) == false) continue;
            if (name == "suitable_options" && field.Value is object?[] options) row[name] = options;
            else if (field.Value is JsonElement value) row[name] = CosmosRow.ConvertValue(value);
            else row[name] = field.Value;
        }
        if (row.TryGetValue("date_only", out var date) && date is bool flag) row["date_only"] = flag ? 1 : 0;
        if (row.TryGetValue("target_id", out _) && !row.ContainsKey("target_type")) row["target_type"] = "reservation";
        return row;
    }

    private static readonly HashSet<string> AllowedFields = ["id", "key", "reference", "type", "status", "checked_at", "url", "title", "category",
        "source_id", "source_reference", "starts_at_utc", "ends_at_utc", "time_zone", "kind", "reservation_id", "local_date", "date_only",
        "position", "media_type", "target_id", "other_source_id", "detail", "origin", "destination", "buffer_minutes", "required_buffer_minutes",
        "display_time_zone", "dietary_requirement", "suitable_options", "entry_requirement", "entry_status", "source_url"];

    private static Dictionary<string, object?>[] Items(CosmosRow? row, string field) => row?.Values.GetValueOrDefault(field) is object?[] items ?
        items.Cast<Dictionary<string, object?>>().ToArray() : [];
    private static string? Text(Dictionary<string, object?> row, string name) => row.GetValueOrDefault(name) as string;
    private static long Number(Dictionary<string, object?> row, string name) => CosmosRow.OptionalNumber(row.GetValueOrDefault(name)) ?? 0;
    private static Dictionary<string, object?> Project(Dictionary<string, object?> row, params string[] names) =>
        names.ToDictionary(name => name, name => row.GetValueOrDefault(name));
    private static string? S(object? value) => CosmosCommands.S(value);
    private static long N(object? value) => CosmosCommands.N(value);
}
