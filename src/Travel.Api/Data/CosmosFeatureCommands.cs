using System.Text.Json;

namespace Travel.Api.Data;

internal static class CosmosFeatureCommands
{
    internal static async Task<IReadOnlyList<object?>> Read(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "tripit-state" or "tripit-generation" or "tripit-draft" or "tripit-session-active" or "tripit-cleanup-pending" or
                "tripit-revocations-pending" or "tripit-owner-revocations-pending":
                return await CosmosTripIt.Read(n, a, c);
            case "templates":
                return (await c.List("template")).Where(row => row.Text("owner_id") == S(a[0])).OrderBy(row => row.Text("name"), StringComparer.Ordinal)
                    .ThenBy(row => row.Text("id"), StringComparer.Ordinal).Select(row => (object?)Project(row, "id", "name", "created_at", "updated_at")).ToArray();
            case "template":
                var template = await c.Read("template", S(a[0])!);
                return template is not null && template.Text("owner_id") == S(a[1]) ? [Project(template, "id", "name", "created_at", "updated_at")] : [];
            case "template-entries" or "cloned-entries":
                var owner = await c.Read(n == "template-entries" ? "template" : "trip", S(a[0])!);
                return SortedEntries(owner, n == "template-entries" ? "entries" : "cloned_entries");
            case "template-itinerary" or "template-start" or "template-source":
                return await CosmosTemplateItinerary.Read(n, a, c);
            case "integration-trip":
                return await c.Trip(S(a[0])) is { } trip ? [CosmosRow.Map(("id", trip.Text("id")))] : [];
            case "integration-revoked":
                var revoked = await c.Read("integration-credential", S(a[0])!, S(a[1])!, S(a[2])!);
                return revoked is null ? [] : [Project(revoked, "revoked_at")];
            case "integration-state":
                var state = await c.Read("integration-state", S(a[0])!, S(a[1])!, S(a[2])!, S(a[3])!);
                return state is null ? [] : [Project(state, "event_id", "sequence", "occurred_at", "status")];
            case "integration-read-fallback":
                var fallback = await c.Read("integration-fallback", S(a[0])!, S(a[1])!, S(a[2])!);
                return fallback is null ? [] : [Project(fallback, "source", "checked_at", "automatic_sync")];
            case "m07-trip":
                var access = await c.Member(S(a[0]), S(a[1]));
                return access is not null && await c.Trip(S(a[0])) is { } current ?
                    [Project(current, "id", "slug", "title", "start_date", "end_date", "archived_at")] : [];
            case "reminder" or "reminder-key":
                var reminder = n == "reminder" ? await c.Read("reminder", S(a[0])!, S(a[1])!) :
                    (await c.List("reminder", S(a[0]))).FirstOrDefault(row => row.Text("key") == S(a[1]));
                return reminder is null ? [] : [ReminderOutput(reminder)];
            case "reminder-source":
                var linked = await c.Read("reminder", S(a[0])!, S(a[1])!);
                return linked?.Text("source_key") is { } linkedKey ? [CosmosRow.Map(("source_key", linkedKey))] : [];
            case "reminder-sources":
                var ids = JsonSerializer.Deserialize<string[]>(S(a[1])!) ?? [];
                var selected = (await c.List("reminder", S(a[0]))).Where(row => row.Text("trip_id") == S(a[0]) &&
                    ids.Contains(row.Text("id"), StringComparer.Ordinal) && row.Text("source_key") is not null);
                return selected.Select(row => (object?)CosmosRow.Map(("reminder_id", row.Text("id")), ("source_key", row.Text("source_key")))).ToArray();
            case "reminders" or "due":
                var reminders = n == "due" ? await c.Reminders(CosmosReminderQuery.Due, S(a[0])!, S(a[1]), (int)N(a[3])) :
                    (await c.List("reminder", S(a[0]))).OrderBy(row => row.Text("due_at"), StringComparer.Ordinal)
                        .ThenBy(row => row.Text("id"), StringComparer.Ordinal).ToArray();
                return reminders.Select(row => (object?)ReminderOutput(row)).ToArray();
            case "entries" or "entry":
                var entries = await c.List("archive", S(a[0]));
                if (n == "entry") return entries.Where(row => row.Text("id") == S(a[1])).Select(row => (object?)Project(row, "id", "kind", "title", "body", "created_at", "updated_at")).ToArray();
                return entries.Where(row => a[1] is null || row.Text("kind") == S(a[1])).OrderBy(row => row.Text("created_at"), StringComparer.Ordinal)
                    .ThenBy(row => row.Text("id"), StringComparer.Ordinal).Select(row => (object?)Project(row, "id", "kind", "title", "body", "created_at", "updated_at")).ToArray();
            case "archive-reservations":
                return await CosmosManualReservations.Archive(S(a[0])!, c);
            case "itinerary" or "itinerary-entry" or "itinerary-command" or "reservations" or "sources" or "source" or "import-documents" or "import-document" or "import-conflicts" or "transportation" or "readiness" or "suggestions" or "suggestions-snapshot" or "suggestion-version" or "archive-itinerary" or "freshness-sources" or "freshness-source":
                return await CosmosImportCommands.Read(n, a, c);
            case "import-draft" or "import-existing" or "import-known":
                return await CosmosImportReviewCommands.Read(n, a, c);
            case "manual-reservations" or "manual-reservation" or "manual-reservation-create-command":
                return await CosmosManualReservations.Read(n, a, c);
            default: return await CosmosCollaborationCommands.Read(n, a, c);
        }
    }

    internal static async Task<IReadOnlyList<object?>> Write(string n, object?[] a, CosmosContext c)
    {
        switch (n)
        {
            case "tripit-save-state" or "tripit-complete" or "tripit-revoke" or "tripit-delete-state" or "tripit-delete-requests" or
                "tripit-delete-owner-state" or "tripit-delete-owner-drafts" or "tripit-save-draft" or "tripit-delete-draft" or "tripit-cleanup-owner" or
                "tripit-save-revocation" or "tripit-finish-revocation":
                return await CosmosTripIt.Write(n, a, c);
            case "manual-reservation-command":
                return await CosmosManualReservations.Write(a, c);
            case "manual-reservation-create":
                return await CosmosManualReservations.Create(a, c);
            case "m03-create" or "clone":
                var clone = n == "clone";
                var template = clone ? await c.Read("template", S(a[3])!) : null;
                var tripId = S(a[2])!;
                var title = S(a[clone ? 4 : 3])!;
                var slug = S(a[clone ? 5 : 4])!;
                var actor = S(a[1])!;
                var now = S(a[clone ? 8 : 7])!;
                if (await c.Slug(slug) || await c.User(actor) is null || clone && (template is null || template.Text("owner_id") != actor) || !await c.Command(S(a[0])!)) return [];
                c.New("trip", [tripId], CosmosRow.Map(("id", tripId), ("slug", slug), ("title", title), ("revision", 1),
                    ("created_at", now), ("updated_at", now), ("updated_by", actor), ("start_date", a[clone ? 6 : 5]),
                    ("end_date", a[clone ? 7 : 6]), ("archived_at", null), ("budget", null), ("currency", null), ("time_zone", null),
                    ("preferences", null), ("cloned_entries", clone ? CloneEntries(template) : []), ("clone_command", clone ? a[0] : null)), tripId);
                c.Reserve(slug, tripId);
                c.New("member", [tripId, actor], CosmosRow.Map(("trip_id", tripId), ("user_id", actor), ("role", "owner"), ("created_at", now)), tripId);
                c.Audit(actor, tripId, clone ? "template.clone" : "trip.create", now, 1);
                return [CosmosRow.Map(("trip_id", tripId))];
            case "m03-settings":
                var settings = await c.Trip(S(a[2]));
                if (settings is null || settings.Number("revision") != N(a[6]) || !await c.Editor(S(a[9]), S(a[10])) || !await c.Command(S(a[0])!)) return [];
                if (a[3] is not null && settings.Text("title") != S(a[3])) c.Audit(S(a[1])!, S(a[2]), "trip.edit", S(a[8])!, settings.Number("revision") + 1);
                if (a[3] is not null) settings.Values["title"] = a[3];
                settings.Values["start_date"] = a[4]; settings.Values["end_date"] = a[5];
                var payload = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(S(a[7])!)!;
                foreach (var pair in payload)
                    settings.Values[pair.Key is "timeZone" ? "time_zone" : pair.Key] = pair.Value is JsonElement value ? CosmosRow.ConvertValue(value) : pair.Value;
                settings.Values["revision"] = settings.Number("revision") + 1; settings.Values["updated_at"] = a[8]; settings.Values["updated_by"] = a[1]; c.Put(settings);
                c.Audit(S(a[1])!, S(a[2]), "trip.settings", S(a[8])!, settings.Number("revision"));
                return [CosmosRow.Map(("trip_id", a[2]))];
            case "m03-lifecycle":
                var lifecycle = await c.Trip(S(a[3]));
                var archive = S(a[1]) == "trip_archive";
                if (lifecycle is null || !await c.Owner(S(a[6]), S(a[7])) || a[4] is not null && lifecycle.Number("revision") != N(a[4]) ||
                    archive && lifecycle.Text("archived_at") is not null || !archive && lifecycle.Text("archived_at") is null || !await c.Command(S(a[0])!)) return [];
                lifecycle.Values["archived_at"] = archive ? a[5] : null;
                lifecycle.Values["revision"] = lifecycle.Number("revision") + 1; lifecycle.Values["updated_at"] = a[5]; lifecycle.Values["updated_by"] = a[2]; c.Put(lifecycle);
                c.Audit(S(a[2])!, S(a[3]), archive ? "trip.archive" : "trip.restore", S(a[5])!, lifecycle.Number("revision"));
                return [CosmosRow.Map(("trip_id", a[3]))];
            case "m03-member":
                var operation = S(a[1])!;
                var member = await c.Member(S(a[3]), S(a[4]));
                if (!await c.Owner(S(a[7]), S(a[8])) || await c.User(S(a[9])) is null ||
                    operation == "member_add" && member is not null || operation != "member_add" && member is null ||
                    operation != "member_add" && S(a[5]) != "owner" && member?.Text("role") == "owner" && await c.Owners(S(a[3])!) <= 1 ||
                    !await c.Command(S(a[0])!)) return [];
                var lostOwnership = operation != "member_add" && member?.Text("role") == "owner" && S(a[5]) != "owner";
                if (operation == "member_add")
                    c.New("member", [S(a[3])!, S(a[4])!], CosmosRow.Map(("trip_id", a[3]), ("user_id", a[4]), ("role", a[5]), ("created_at", a[6])), S(a[3]));
                else if (operation == "member_change")
                {
                    if (member!.Text("role") != S(a[5])) await CosmosInvitations.Invalidate(c, S(a[3])!, S(a[4])!, S(a[0])!);
                    member.Values["role"] = a[5]; c.Put(member);
                }
                else { await CosmosInvitations.Invalidate(c, S(a[3])!, S(a[4])!, S(a[0])!); c.Delete(member!); }
                if (lostOwnership)
                    await CosmosTripIt.LoseOwnership(c, S(a[3])!, S(a[4])!);
                c.Audit(S(a[2])!, S(a[3]), operation == "member_add" ? "member.add" : operation == "member_change" ? "member.role" : "member.remove", S(a[6])!);
                return [CosmosRow.Map(("target_user_id", a[4]))];
            case "template-create" or "template-update" or "template-delete":
                var existing = n == "template-create" ? null : await c.Read("template", S(a[2])!);
                if (n == "template-create" && await c.User(S(a[1])) is null || n != "template-create" && (existing?.Text("owner_id") != S(a[1]) || S(a[n == "template-delete" ? 4 : 6]) != S(a[2]) || S(a[n == "template-delete" ? 5 : 7]) != S(a[1])) ||
                    !await c.Command(S(a[0])!)) return [];
                if (n == "template-delete") c.Delete(existing!);
                else if (n == "template-create")
                    c.New("template", [S(a[2])!], CosmosRow.Map(("id", a[2]), ("owner_id", a[1]), ("name", a[3]), ("created_at", a[5]), ("updated_at", a[5]),
                        ("entries", ParseEntries(S(a[4])))));
                else
                {
                    if (a[3] is not null) existing!.Values["name"] = a[3];
                    if (a[4] is not null) existing!.Values["entries"] = ParseEntries(S(a[4]));
                    existing!.Values["updated_at"] = a[5]; c.Put(existing);
                }
                c.Audit(S(a[1])!, null, n == "template-create" ? "template.create" : n == "template-update" ? "template.update" : "template.delete", S(a[n == "template-delete" ? 3 : 5])!);
                return [CosmosRow.Map(("template_id", a[2]))];
            case "rollback-clone":
                var rollback = await c.Trip(S(a[0]));
                if (rollback?.Text("clone_command") is null) return [];
                var command = await c.Read("command", rollback.Text("clone_command")!);
                if (command is not null) c.Delete(command);
                var slugItem = await c.Read("slug", rollback.Text("slug")!);
                if (slugItem is not null) c.Delete(slugItem);
                foreach (var row in await c.List("member", S(a[0]))) c.Delete(row);
                var itinerary = await c.Read("template-itinerary", S(a[0])!);
                if (itinerary is not null) c.Delete(itinerary);
                c.Delete(rollback);
                return [CosmosRow.Map(("id", a[0]))];
            case "template-source-create" or "template-copy" or "template-cleanup-entries" or "template-cleanup-source":
                return await CosmosTemplateItinerary.Write(n, a, c);
            case "integration-revoke":
                var credential = await c.Read("integration-credential", S(a[0])!, S(a[2])!, S(a[3])!);
                if (credential is null) c.New("integration-credential", [S(a[0])!, S(a[2])!, S(a[3])!],
                    CosmosRow.Map(("trip_id", a[0]), ("kind", a[1]), ("provider", a[2]), ("credential_id", a[3]), ("revoked_at", a[4])), S(a[0]));
                return [CosmosRow.Map(("revoked_at", credential?.Text("revoked_at") ?? a[4]))];
            case "integration-event":
                if (await c.Trip(S(a[9])) is null) return [];
                var evt = await c.Read("integration-event", S(a[0])!, S(a[1])!, S(a[2])!, S(a[3])!);
                if (evt is not null) { evt.Values["attempts"] = evt.Number("attempts") + 1; c.Put(evt); }
                else
                {
                    evt = c.New("integration-event", [S(a[0])!, S(a[1])!, S(a[2])!, S(a[3])!],
                        CosmosRow.Map(("trip_id", a[0]), ("kind", a[1]), ("provider", a[2]), ("event_id", a[3]), ("sequence", a[4]),
                            ("occurred_at", a[5]), ("subject_id", a[6]), ("status", a[7]), ("event_hash", a[8]), ("attempts", 1)), S(a[0]));
                    var previous = await c.Read("integration-state", S(a[0])!, S(a[1])!, S(a[2])!, S(a[6])!);
                    if (previous is null)
                        c.New("integration-state", [S(a[0])!, S(a[1])!, S(a[2])!, S(a[6])!],
                            CosmosRow.Map(("event_id", a[3]), ("sequence", a[4]), ("occurred_at", a[5]), ("status", a[7])), S(a[0]));
                    else if (N(a[4]) > previous.Number("sequence"))
                    {
                        previous.Values["event_id"] = a[3]; previous.Values["sequence"] = a[4]; previous.Values["occurred_at"] = a[5]; previous.Values["status"] = a[7]; c.Put(previous);
                    }
                }
                return [CosmosRow.Map(("event_hash", evt.Text("event_hash")), ("attempts", evt.Number("attempts")))];
            case "integration-fallback":
                if (await c.Trip(S(a[5])) is null) return [];
                var prior = await c.Read("integration-fallback", S(a[0])!, S(a[1])!, S(a[2])!);
                if (prior is null) prior = c.New("integration-fallback", [S(a[0])!, S(a[1])!, S(a[2])!],
                    CosmosRow.Map(("source", a[3]), ("checked_at", a[4]), ("automatic_sync", 0)), S(a[0]));
                else { prior.Values["source"] = a[3]; prior.Values["checked_at"] = a[4]; prior.Values["automatic_sync"] = 0; c.Put(prior); }
                return [Project(prior, "source", "checked_at", "automatic_sync")];
            case "schedule" or "schedule-source":
                var source = n == "schedule-source" ? (await CosmosImportCommands.Read("source", [a[1], a[13]], c)).FirstOrDefault() : null;
                if (n == "schedule-source" && source is null || !await c.Owner(S(a[9]), S(a[10])) ||
                    (await c.List("reminder", S(a[1]))).Any(row => row.Text("key") == S(a[2])) ||
                    (await c.List("reminder")).Any(row => row.Text("idempotency_key") == S(a[6])) ||
                    S(a[2]) != S(a[12]) || S(a[1]) != S(a[11])) return [];
                var scheduled = c.New("reminder", [S(a[1])!, S(a[0])!], CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("key", a[2]), ("kind", a[3]),
                    ("message", a[4]), ("due_at", a[5]), ("idempotency_key", a[6]), ("created_at", a[7]), ("updated_at", a[8]), ("state", "pending"),
                    ("attempts", 0), ("claimed_at", null), ("last_attempt_at", null), ("last_failure", null), ("attempt_history", new Dictionary<string, object?>()),
                    ("source_key", n == "schedule-source" ? a[13] : null)), S(a[1]));
                return [ReminderOutput(scheduled)];
            case "retry" or "claim" or "finish" or "interrupted":
                return await Reminder(n, a, c);
            case "add-entry":
                if (!await c.Editor(S(a[7]), S(a[8]))) return [];
                var entry = c.New("archive", [S(a[1])!, S(a[0])!], CosmosRow.Map(("id", a[0]), ("trip_id", a[1]), ("kind", a[2]), ("title", a[3]),
                    ("body", a[4]), ("created_at", a[5]), ("updated_at", a[6])), S(a[1]));
                return [Project(entry, "id", "kind", "title", "body", "created_at", "updated_at")];
            case "import" or "update-source" or "freshness" or "itinerary-create" or "itinerary-edit":
                return await CosmosImportCommands.Write(n, a, c);
            case "import-preview" or "import-confirm" or "import-command":
                return await CosmosImportReviewCommands.Write(n, a, c);
            default: return await CosmosCollaborationCommands.Write(n, a, c);
        }
    }

    private static async Task<IReadOnlyList<object?>> Reminder(string n, object?[] a, CosmosContext c)
    {
        if (n == "interrupted")
        {
            var rows = new List<object?>();
            foreach (var item in await c.Reminders(CosmosReminderQuery.Interrupted, S(a[1])!, S(a[2]), M07Sql.InterruptedBatchSize))
            {
                var history = ReminderAttempts(item);
                item.Values["state"] = "failed"; item.Values["last_failure"] = "interrupted"; item.Values["claimed_at"] = null; item.Values["updated_at"] = a[0];
                if (history.GetValueOrDefault(item.Number("attempts").ToString()) is Dictionary<string, object?> failed)
                { failed["state"] = "failed"; failed["failure"] = "interrupted"; failed["finished_at"] = a[0]; }
                c.Put(item); rows.Add(CosmosRow.Map(("id", item.Text("id"))));
            }
            return rows;
        }
        var trip = S(a[n == "finish" ? 3 : 4]);
        var id = S(a[n == "finish" ? 4 : 3]);
        var row = await c.Read("reminder", trip!, id!);
        if (row is null) return [];
        if (n == "finish")
        {
            if (row.Text("state") != "submitting" || row.Number("attempts") != N(a[5])) return [];
            var attempts = ReminderAttempts(row);
            row.Values["state"] = a[0]; row.Values["last_failure"] = a[1]; row.Values["claimed_at"] = null; row.Values["updated_at"] = a[2];
            if (attempts.GetValueOrDefault(row.Number("attempts").ToString()) is Dictionary<string, object?> finished)
            { finished["state"] = a[0]; finished["failure"] = a[1]; finished["finished_at"] = a[2]; }
        }
        else
        {
            if (row.Text("state") != (n == "claim" ? "pending" : "failed") || Compare(row.Text("due_at"), S(a[5])) > 0 ||
                n == "retry" && (a[6] is not null && row.Number("attempts") != N(a[6]) || !await c.Owner(S(a[8]), S(a[9])))) return [];
            var attempts = ReminderAttempts(row);
            row.Values["state"] = "submitting"; row.Values["attempts"] = row.Number("attempts") + 1;
            row.Values["claimed_at"] = a[0]; row.Values["last_attempt_at"] = a[1]; row.Values["updated_at"] = a[2];
            attempts[row.Number("attempts").ToString()] = CosmosRow.Map(("idempotency_key", row.Text("idempotency_key")),
                ("state", "submitting"), ("started_at", a[0]), ("finished_at", null), ("failure", null));
        }
        c.Put(row);
        return [ReminderOutput(row)];
    }

    private static Dictionary<string, object?> ReminderAttempts(CosmosRow row)
    {
        if (row.Values.GetValueOrDefault("attempt_history") is not Dictionary<string, object?> attempts)
            row.Values["attempt_history"] = attempts = new();
        foreach (var attempt in attempts.Values.OfType<Dictionary<string, object?>>())
            attempt["idempotency_key"] = row.Text("idempotency_key");
        var current = row.Number("attempts").ToString();
        var state = row.Text("state");
        if (row.Number("attempts") > 0 && state is "submitting" or "accepted" or "failed" && attempts.GetValueOrDefault(current) is not Dictionary<string, object?>)
        {
            attempts[current] = CosmosRow.Map(("idempotency_key", row.Text("idempotency_key")), ("state", state),
                ("started_at", row.Text("claimed_at") ?? row.Text("last_attempt_at")),
                ("finished_at", state == "submitting" ? null : row.Text("updated_at")),
                ("failure", state == "failed" ? row.Text("last_failure") : null));
        }
        return attempts;
    }

    private static Dictionary<string, object?> ReminderOutput(CosmosRow row) => Project(row, "id", "trip_id", "key", "kind", "message", "due_at",
        "idempotency_key", "state", "attempts", "claimed_at", "last_attempt_at", "last_failure", "created_at", "updated_at", "source_key");
    internal static string? S(object? value) => CosmosCommands.S(value);
    internal static long N(object? value) => CosmosCommands.N(value);
    internal static int Compare(string? left, string? right) => left is null ? -1 : right is null ? 1 : string.CompareOrdinal(left, right);
    internal static Dictionary<string, object?> Project(CosmosRow row, params string[] names) =>
        names.ToDictionary(name => name, name => row.Values.GetValueOrDefault(name));
    internal static object?[] ParseEntries(string? value)
    {
        if (value is null) return [];
        using var json = JsonDocument.Parse(value);
        return json.RootElement.EnumerateArray().Select(item =>
        {
            var fields = CosmosRow.ValuesOf(item);
            return (object?)CosmosRow.Map(("id", fields.GetValueOrDefault("id")), ("title", fields.GetValueOrDefault("title")),
                ("day_offset", fields.GetValueOrDefault("dayOffset")), ("sort_order", fields.GetValueOrDefault("sortOrder")));
        }).ToArray();
    }
    private static object?[] CloneEntries(CosmosRow? template) => Entries(template, "entries").Select(item =>
    {
        var fields = (Dictionary<string, object?>)item!;
        return (object?)CosmosRow.Map(("id", Guid.NewGuid().ToString("D")), ("title", fields.GetValueOrDefault("title")),
            ("day_offset", fields.GetValueOrDefault("day_offset")), ("sort_order", fields.GetValueOrDefault("sort_order")));
    }).ToArray();
    internal static object?[] Entries(CosmosRow? row, string field) => row?.Values.GetValueOrDefault(field) switch
    {
        object?[] entries => entries, IEnumerable<object?> list => list.ToArray(), _ => []
    };
    internal static object?[] SortedEntries(CosmosRow? row, string field) => Entries(row, field).Select(item => item is JsonElement element ? CosmosRow.ConvertValue(element) : item)
        .OrderBy(item => CosmosRow.OptionalNumber(item is Dictionary<string, object?> fields ? fields.GetValueOrDefault("sort_order") : null) ?? 0)
        .ThenBy(item => CosmosRow.OptionalNumber(item is Dictionary<string, object?> fields ? fields.GetValueOrDefault("day_offset") : null) ?? 0)
        .ThenBy(item => item is Dictionary<string, object?> fields ? fields.GetValueOrDefault("id") as string : null, StringComparer.Ordinal).ToArray();
}
