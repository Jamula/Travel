using System.Security.Cryptography;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Travel.Api.Data;

namespace Travel.Api;

public static class TripImportReview
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaxContent = 256 * 1024;
    private const int MaxRequestBytes = 2 * 1024 * 1024;
    private const int MaxItems = 200;
    private static readonly Counter<long> Operations = Observability.Meter.CreateCounter<long>("travel.import.review.count");
    private static readonly Counter<long> Duplicates = Observability.Meter.CreateCounter<long>("travel.import.review.duplicates");
    private static readonly Counter<long> Conflicts = Observability.Meter.CreateCounter<long>("travel.import.review.conflicts");

    public static RouteGroupBuilder MapTripImportReview(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/imports/preview", (string tripId, HttpContext context,
            IWorkerGateway data, TimeProvider clock, CancellationToken token) => PreviewRequest(tripId, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import.preview"));
        api.MapGet("/trips/{tripId}/imports/{draftId}", (string tripId, string draftId, HttpContext context,
            IWorkerGateway data, CancellationToken token) => Read(tripId, draftId, context, data, token))
            .WithMetadata(new OperationName("trip.import.draft"));
        api.MapPost("/trips/{tripId}/imports/{draftId}/confirm", (string tripId, string draftId, ImportConfirmRequest body,
            HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) => Confirm(tripId, draftId, body, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import.confirm"));
        api.MapPost("/trips/{tripId}/imports/{draftId}/commit", (string tripId, string draftId, ImportCommitRequest body,
            HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) => Commit(tripId, draftId, body, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import.commit"));
        api.MapPost("/trips/{tripId}/imports/{draftId}/rollback", (string tripId, string draftId, ImportCommitRequest body,
            HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) => Rollback(tripId, draftId, body, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import.rollback"));
        return api;
    }

    private static async Task<IResult> PreviewRequest(string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (context.Request.ContentLength > MaxRequestBytes) return Http.Error(new ApiError(413, "calendar_too_large", "The import request exceeds the supported size."));
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await context.Request.Body.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + count > MaxRequestBytes) return Http.Error(new ApiError(413, "calendar_too_large", "The import request exceeds the supported size."));
            buffer.Write(chunk, 0, count);
        }
        try
        {
            var text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var body = JsonSerializer.Deserialize<ImportPreviewRequest>(text, JsonOptions);
            return body is null ? Invalid("invalid_import", "A supported import request is required.") : await Preview(tripId, body, context, data, clock, token);
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            if (buffer.Length > MaxContent) return Http.Error(new ApiError(413, "calendar_too_large", "The import request exceeds the supported size."));
            return Invalid("invalid_import", "The import request is malformed.");
        }
    }

    private static async Task<IResult> Preview(string tripId, ImportPreviewRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (body.Additional is { Count: > 0 }) return Invalid("invalid_import", "Only supported import fields are accepted.");
        var source = body.Source ?? (body.Fixture is not null || body.FixtureId is not null ? "synthetic" : null);
        if (source is not ("synthetic" or "icalendar" or "tripit-icalendar")) return Invalid("invalid_source", "A supported import source is required.");
        if (body.Scenario is not null && body.Scenario is not ("conflict" or "rollback" or "failure")) return Invalid("invalid_scenario", "The synthetic scenario is not supported.");
        if (source == "synthetic")
        {
            if ((body.Fixture ?? body.FixtureId) != TripImport.Fixture || body.Fixture is not null && body.FixtureId is not null && body.Fixture != body.FixtureId || body.Content is not null)
                return Invalid("invalid_fixture", "Only the synthetic SG-TEST fixture is supported.");
        }
        else if (body.Content is not null && (body.Content.Length > MaxContent || Encoding.UTF8.GetByteCount(body.Content) > MaxContent))
            return Http.Error(new ApiError(413, "calendar_too_large", "The calendar content exceeds the supported size."));
        else if (string.IsNullOrWhiteSpace(body.Content) || body.Fixture is not null || body.FixtureId is not null)
            return Invalid("invalid_calendar", "A bounded iCalendar source is required.");
        string payload;
        if (source == "synthetic") payload = TripImport.SyntheticPayload(tripId);
        else
        {
            var known = (await data.Query(ImportSql.Known, [tripId], token)).Rows.Select(row => row.Text("record_key")).ToHashSet(StringComparer.Ordinal);
            ImportDraft draft;
            try { draft = TripItCalendarParser.Parse(body.Content!, clock.GetUtcNow(), known); }
            catch (TripItCalendarParseException exception) { return Invalid(exception.Code, exception.Message); }
            if (draft.Items.Count > MaxItems) return Invalid("invalid_calendar", "The calendar exceeds the supported item limit.");
            payload = CalendarPayload(tripId, draft);
        }
        var id = TokenService.NewId();
        var now = Http.Stamp(clock.GetUtcNow());
        var row = (await data.Query(ImportSql.Preview, [id, tripId, Http.Principal(context).UserId, source == "synthetic" ? TripImport.Fixture : null,
            source == "synthetic" ? "synthetic" : "icalendar", now, now, payload, tripId, Http.Principal(context).UserId], token)).First;
        if (row is null) return Http.Error(Http.Conflict);
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "previewed"));
        return await Read(tripId, id, context, data, token, 201);
    }

    private static async Task<IResult> Read(string tripId, string draftId, HttpContext context, IWorkerGateway data, CancellationToken token, int status = 200)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (!Guid.TryParseExact(draftId, "D", out _)) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Draft, [tripId, draftId], token)).First;
        if (row is null) return Http.Error(Http.NotFound);
        var view = await View(row.Value, data, token);
        if (await Owner(tripId, context, data, token) is { } denied) return denied;
        if (status == 201)
        {
            if (view.Duplicates > 0) Duplicates.Add(view.Duplicates, new KeyValuePair<string, object?>("outcome", "visible"));
            if (view.Conflicts.Length > 0) Conflicts.Add(view.Conflicts.Length, new KeyValuePair<string, object?>("outcome", "visible"));
        }
        return Http.Json(view, status);
    }

    private static async Task<IResult> Confirm(string tripId, string draftId, ImportConfirmRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (!Guid.TryParseExact(draftId, "D", out _) || body.Revision < 1) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Draft, [tripId, draftId], token)).First;
        if (row is null) return Http.Error(Http.NotFound);
        if (row.Value.Text("state") != "draft" || row.Value.Number("revision") != body.Revision)
            return Http.Error(new ApiError(409, "import_revision", "Refresh this draft before confirming it."));
        var view = await View(row.Value, data, token);
        var selected = body.Selections ?? [];
        if (selected.Length > 200 || selected.Any(selection => selection is null || selection.ConflictId is null || selection.Choice is not ("keep-existing" or "accept-import")) ||
            selected.Select(selection => selection.ConflictId).Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            view.Conflicts.Any(conflict => !selected.Any(selection => selection.ConflictId == conflict.Id)) ||
            selected.Any(selection => !view.Conflicts.Any(conflict => conflict.Id == selection.ConflictId)))
            return Invalid("import_selection", "Explicitly select each import conflict before confirmation.");
        if (selected.Any(selection => selection.CandidateId is not null && !view.Conflicts.Any(conflict => conflict.Id == selection.ConflictId &&
                conflict.Candidates.Any(candidate => candidate.CandidateId == selection.CandidateId))) ||
            view.Conflicts.Any(conflict => conflict.Candidates.Length > 1 &&
                selected.Any(selection => selection.ConflictId == conflict.Id && selection.Choice == "accept-import" && selection.CandidateId is null)))
            return Invalid("import_selection", "Select an explicitly identified candidate for this conflict.");
        if (row.Value.Text("source") == "synthetic" && selected.Any(selection => selection.Choice == "accept-import"))
            return Invalid("import_selection", "The synthetic sources disagree and cannot confirm an imported value; choose keep-existing.");
        if (row.Value.Text("source") == "icalendar" && selected.Any(selection => selection.Choice == "keep-existing" &&
            view.Conflicts.Any(conflict => conflict.Id == selection.ConflictId && conflict.ExistingDraftId is null)))
            return Invalid("import_selection", "There is no existing record to keep; explicitly select a calendar candidate.");
        if (row.Value.Text("source") == "icalendar" && selected.Any(selection => selection.Choice == "accept-import" &&
            view.Conflicts.Any(conflict => conflict.Id == selection.ConflictId && conflict.ExistingDraftId == "manual")))
            return Invalid("import_selection", "A manual itinerary entry cannot be overwritten by this import; choose keep-existing.");
        var revisions = new List<(string Key, long Revision)>();
        if (row.Value.Text("source") == "icalendar")
            foreach (var key in view.Conflicts.Where(conflict => conflict.ExistingDraftId is not null).Select(conflict => conflict.Id["duplicate:".Length..]))
            {
                var entryId = Id(tripId, "itinerary", key);
                var entry = (await data.Query(ImportSql.ItineraryEntry, [tripId, entryId, key, entryId], token)).First;
                if (entry is { } current) revisions.Add((key, current.Number("revision")));
            }
        var selections = JsonSerializer.Serialize(selected.OrderBy(selection => selection.ConflictId, StringComparer.Ordinal), JsonOptions);
        var payload = ResolvePayload(row.Value.Text("payload"), selected, view, revisions);
        var updated = (await data.Query(ImportSql.Confirm, [selections, Http.Stamp(clock.GetUtcNow()), payload, tripId, draftId, body.Revision, tripId, Http.Principal(context).UserId], token)).First;
        if (updated is null) return Http.Error(new ApiError(409, "import_revision", "Refresh this draft before confirming it."));
        if (updated.Value.OptionalText("error") == "import_page_limit")
            return Http.Error(new ApiError(409, "import_page_limit", "This import spans too many existing Cosmos pages. Split it into smaller owner-reviewed batches."));
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "confirmed"));
        return await Read(tripId, draftId, context, data, token);
    }

    private static async Task<IResult> Commit(string tripId, string draftId, ImportCommitRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (!Guid.TryParseExact(draftId, "D", out _) || body.Revision < 1) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Draft, [tripId, draftId], token)).First;
        if (row is null) return Http.Error(Http.NotFound);
        var state = row.Value.Text("state");
        if (state == "committed" && (body.Revision == row.Value.Number("revision") || body.Revision == row.Value.Number("revision") - 1))
            return await CommittedReplay(tripId, row.Value, context, data, token);
        if (state != "confirmed" || row.Value.Number("revision") != body.Revision)
            return Http.Error(new ApiError(409, "import_not_confirmed", "The owner must confirm this exact draft revision before commit."));
        if (row.Value.Text("source") == "synthetic" && (await data.Query(ImportSql.Existing, [tripId], token)).First is null)
        {
            using var payload = JsonDocument.Parse(row.Value.Text("payload"));
            var proposed = payload.RootElement.GetProperty("itinerary").EnumerateArray().ToArray();
            var current = (await data.Query(ImportSql.Itinerary, [tripId], token)).Rows;
            if (current.Any(entry => proposed.Any(item => (item.Get("key") == entry.Text("key") || item.Get("id") == entry.Text("id") ||
                item.Get("key") == entry.Text("id") || item.Get("id") == entry.Text("key")) &&
                (item.Get("id") != entry.Text("id") || item.Get("key") != entry.Text("key")))))
                return Http.Error(new ApiError(409, "itinerary_collision", "An existing itinerary key conflicts with the synthetic fixture; no entries were overwritten."));
        }
        if (row.Value.Text("source") == "icalendar")
        {
            var review = await View(row.Value, data, token);
            if (!review.CanCommit)
                return Http.Error(new ApiError(409, "import_unsupported", "This draft contains review-only calendar candidates that cannot be committed safely. Start a new preview without them."));
        }
        if (body.Scenario is "rollback" or "failure")
        {
            Operations.Add(1, new KeyValuePair<string, object?>("outcome", "rollback"));
            return Http.Error(new ApiError(409, "import_rollback", "Synthetic failure: no import changes were committed."));
        }
        if (body.Scenario is not null) return Invalid("invalid_scenario", "The synthetic scenario is not supported.");
        var command = await data.Query(ImportSql.Command, [TokenService.NewId(), tripId, draftId, Http.Principal(context).UserId, body.Revision, "commit",
            Http.Stamp(clock.GetUtcNow()), draftId, tripId, body.Revision, "confirmed", tripId, Http.Principal(context).UserId, draftId, tripId, draftId, tripId, tripId, draftId, tripId, draftId], token);
        if (command.First is null)
            return await CompletedReplay(tripId, draftId, body.Revision, "committed", context, data, token,
                current => CommittedReplay(tripId, current, context, data, token),
                new ApiError(409, "import_revision", "Refresh this draft before committing it."));
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "committed"));
        return await Read(tripId, draftId, context, data, token);
    }

    private static async Task<IResult> Rollback(string tripId, string draftId, ImportCommitRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (!Guid.TryParseExact(draftId, "D", out _) || body.Revision < 1) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Draft, [tripId, draftId], token)).First;
        if (row is null) return Http.Error(Http.NotFound);
        var state = row.Value.Text("state");
        if (state == "rolled_back" && (body.Revision == row.Value.Number("revision") || body.Revision == row.Value.Number("revision") - 1))
            return await RolledBackReplay(tripId, row.Value, context, data, token);
        if (state != "committed" || row.Value.Number("revision") != body.Revision || row.Value.Number("created_import") != 1)
            return Http.Error(new ApiError(409, "import_rollback", "Only an import created by this draft can be rolled back."));
        var command = await data.Query(ImportSql.Command, [TokenService.NewId(), tripId, draftId, Http.Principal(context).UserId, body.Revision, "rollback",
            Http.Stamp(clock.GetUtcNow()), draftId, tripId, body.Revision, "committed", tripId, Http.Principal(context).UserId, draftId, tripId, draftId, tripId, tripId, draftId, tripId, draftId], token);
        if (command.First is null)
            return await CompletedReplay(tripId, draftId, body.Revision, "rolled_back", context, data, token,
                current => RolledBackReplay(tripId, current, context, data, token),
                new ApiError(409, "import_revision", "Refresh this draft before rolling it back."));
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "rollback"));
        return await Read(tripId, draftId, context, data, token);
    }

    private static async Task<IResult> CommittedReplay(string tripId, JsonElement row, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Owner(tripId, context, data, token) is { } denied) return denied;
        var replay = await View(row, data, token);
        if (await Owner(tripId, context, data, token) is { } lost) return lost;
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
        Duplicates.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
        return Http.Json(replay with { Imported = false, Duplicates = Math.Max(1, replay.Duplicates) });
    }

    private static async Task<IResult> RolledBackReplay(string tripId, JsonElement row, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Owner(tripId, context, data, token) is { } denied) return denied;
        var replay = await View(row, data, token);
        if (await Owner(tripId, context, data, token) is { } lost) return lost;
        return Http.Json(replay);
    }

    private static async Task<IResult> CompletedReplay(string tripId, string draftId, long revision, string state, HttpContext context, IWorkerGateway data,
        CancellationToken token, Func<JsonElement, Task<IResult>> replay, ApiError stale)
    {
        if (await Owner(tripId, context, data, token) is { } denied) return denied;
        var latest = (await data.Query(ImportSql.Draft, [tripId, draftId], token)).First;
        if (await Owner(tripId, context, data, token) is { } lost) return lost;
        if (latest is { } current && current.Text("state") == state && current.Number("revision") == revision + 1)
            return await replay(current);
        if (latest is { } advanced && state == "committed" && advanced.Text("state") == "rolled_back" && advanced.Number("revision") > revision)
            return await Read(tripId, draftId, context, data, token);
        return Http.Error(stale);
    }

    private static async Task<IResult?> Owner(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is not { } access) return Http.Error(Http.NotFound);
        return access == "owner" ? null : Denied("import");
    }

    private static async Task<ReviewView> View(JsonElement row, IWorkerGateway data, CancellationToken token)
    {
        using var payload = JsonDocument.Parse(row.Text("payload"));
        var root = payload.RootElement;
        var trip = row.Text("trip_id");
        var source = row.Text("source");
        var state = row.Text("state");
        var existing = source == "synthetic" ? (await data.Query(ImportSql.Existing, [trip], token)).First : null;
        var knownRows = source == "icalendar" ? (await data.Query(ImportSql.Known, [trip], token)).Rows : [];
        var ownKeys = knownRows.Where(item => item.Text("draft_id") == row.Text("id")).Select(item => item.Text("record_key")).ToHashSet(StringComparer.Ordinal);
        var owners = knownRows.Where(item => item.Text("draft_id") != row.Text("id"))
            .GroupBy(item => item.Text("record_key"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Text("draft_id"), StringComparer.Ordinal);
        if (source == "icalendar")
        {
            var calendar = root.TryGetProperty("candidates", out var all) ? all.EnumerateArray().ToArray() : [];
            foreach (var entry in (await data.Query(ImportSql.Itinerary, [trip], token)).Rows)
                foreach (var candidate in calendar)
                {
                    var key = candidate.Get("key");
                    var id = candidate.Optional("id");
                    if (entry.Text("key") == key && entry.Text("id") == id && (ownKeys.Contains(key) || knownRows.Any(item => item.Text("record_key") == key))) continue;
                    if (entry.Text("key") == key || entry.Text("id") == key || entry.Text("id") == id || entry.Text("key") == id) owners[key] = "manual";
                }
        }
        var known = owners.Keys.ToHashSet(StringComparer.Ordinal);
        var sources = root.GetProperty("sources").EnumerateArray().Select(item => new ReviewSource(item.Get("id"), item.Get("key"), item.Get("reference"), item.Get("type"),
            item.Get("status"), item.Optional("checkedAt"), Confidence(item) ?? (item.Get("status") == "confirmed" ? "confirmed" : "unverified"),
            Unknowns(item))).ToArray();
        var changes = new List<ReviewChange>();
        foreach (var section in new[] { "reservations", "itinerary", "documents", "transportation" })
            foreach (var item in root.GetProperty(section).EnumerateArray())
            {
                var key = item.Get("key");
                var duplicate = source == "synthetic" ? existing is not null && !(state is "committed" or "rolled_back" && row.Number("created_import") == 1) : known.Contains(key);
                var normalized = root.TryGetProperty("normalized", out var normalizedDraft) && normalizedDraft.TryGetProperty("items", out var normalizedItems)
                    ? normalizedItems.EnumerateArray().FirstOrDefault(candidate => candidate.Get("key") == key && (item.Optional("candidateId") is null || candidate.Get("key") == key))
                    : default;
                changes.Add(Change(section, item, duplicate, normalized));
            }
        var candidates = source == "icalendar" && root.TryGetProperty("candidates", out var allCandidates)
            ? allCandidates.EnumerateArray().Select(item => Change("itinerary", item, known.Contains(item.Get("key")), item)).ToArray() : [];
        var conflicts = root.GetProperty("conflicts").EnumerateArray().Select(item => new ReviewConflict(item.Get("id"), item.Optional("targetType") ?? "reservation",
            item.Get("targetId"), item.Get("sourceId"), item.Get("otherSourceId"), item.Get("detail"), candidates.Where(candidate => candidate.Key == item.Optional("key")).ToArray(),
            item.Optional("key") is { } key && owners.TryGetValue(key, out var owner) ? owner : null)).ToList();
        if (source == "icalendar" && state == "draft")
            foreach (var key in known.Where(key => candidates.Any(candidate => candidate.Key == key) && conflicts.All(conflict => conflict.Id != "duplicate:" + key)))
            {
                var sourceId = sources.First().Id;
                conflicts.Add(new("duplicate:" + key, "itinerary", Id(trip, "itinerary", key), sourceId, sourceId,
                    "A previously imported calendar record exists; choose whether to keep it or accept the import.", candidates.Where(candidate => candidate.Key == key).ToArray(), owners[key]));
            }
        if (source == "icalendar")
            foreach (var conflict in conflicts.Where(conflict => conflict.Id.StartsWith("duplicate:", StringComparison.Ordinal)).ToArray())
            {
                var key = conflict.Id["duplicate:".Length..];
                if (conflict.Candidates.Length == 0 && candidates.Any(candidate => candidate.Key == key))
                {
                    var index = conflicts.IndexOf(conflict);
                    conflicts[index] = conflict with { Candidates = candidates.Where(candidate => candidate.Key == key).ToArray() };
                }
            }
        for (var index = 0; index < conflicts.Count; index++)
        {
            var conflict = conflicts[index];
            if (source == "synthetic") conflicts[index] = conflict with { CanAcceptImport = false };
            else if (source == "icalendar" && conflict.Id.StartsWith("duplicate:", StringComparison.Ordinal))
            {
                var key = conflict.Id["duplicate:".Length..];
                var owner = owners.GetValueOrDefault(key);
                conflicts[index] = conflict with { ExistingDraftId = owner, CanKeepExisting = owner is not null, CanAcceptImport = owner != "manual" };
            }
        }
        var duplicates = changes.SelectMany(change => change.DuplicateKeys).Distinct(StringComparer.Ordinal).ToArray();
        if (root.TryGetProperty("duplicates", out var inFile))
            duplicates = duplicates.Concat(inFile.EnumerateArray().Select(item => item.GetString()!)).Distinct(StringComparer.Ordinal).ToArray();
        if (source == "icalendar") duplicates = duplicates.Concat(known.Where(key => candidates.Any(candidate => candidate.Key == key))).Distinct(StringComparer.Ordinal).ToArray();
        var imported = state == "committed" && row.Number("created_import") == 1;
        var count = source == "synthetic" && duplicates.Length > 0 ? 1 : duplicates.Length;
        var warnings = root.TryGetProperty("warnings", out var warning) ? warning.EnumerateArray().Select(item => item.GetString()!).ToArray() : [];
        var selections = row.OptionalText("selections") is { } text ? JsonSerializer.Deserialize<ImportSelection?[]>(text, JsonOptions) ?? [] : [];
        var canCommit = candidates.GroupBy(candidate => candidate.Key, StringComparer.Ordinal).All(group =>
        {
            var conflict = conflicts.FirstOrDefault(conflict => conflict.Id == "duplicate:" + group.Key);
            var selection = selections.FirstOrDefault(selection => selection?.ConflictId == conflict?.Id);
            if (selection?.Choice == "keep-existing" && conflict?.ExistingDraftId is not null) return true;
            var chosen = selection?.Choice == "accept-import" && selection.CandidateId is not null
                ? group.FirstOrDefault(candidate => candidate.CandidateId == selection.CandidateId) : group.First();
            return chosen?.ReviewOnly != true;
        });
        return new(row.Text("id"), trip, row.Number("revision"), state, row.OptionalText("import_id"), imported, count, sources, sources.FirstOrDefault(), changes.ToArray(),
            conflicts.ToArray(), duplicates, warnings, new(sources.Length, changes.Count(item => item.Kind == "reservations"), changes.Count(item => item.Kind == "itinerary"),
                changes.Count(item => item.Kind == "documents"), conflicts.Count, count), candidates,
            root.TryGetProperty("normalized", out var draft) ? draft.Deserialize<ImportDraft>(JsonOptions) : null, canCommit);
    }

    private static string Id(string trip, string kind, string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{trip}:icalendar:{kind}:{key}")).AsSpan(0, 16)).ToString("D");

    private static string CalendarPayload(string trip, ImportDraft draft)
    {
        var sourceId = Id(trip, "source", "icalendar");
        var sources = new object[] { new { id = sourceId, key = "icalendar", reference = draft.Source.Reference, type = draft.Source.Type.ToString(), status = "unverified",
            checkedAt = TripImport.UtcText(draft.Source.CheckedAt), url = (string?)null, confidence = "unverified", unknowns = Array.Empty<string>() } };
        var itinerary = new List<object>();
        var candidates = new List<object>();
        var conflicts = new List<object>();
        var duplicateKeys = draft.Duplicates?.Select(item => item.Key).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal) ?? [];
        if (draft.KnownDuplicates is not null) duplicateKeys.UnionWith(draft.KnownDuplicates);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (var item in draft.Items)
        {
            var key = item.Key;
            var candidate = CalendarEntry(trip, item, sourceId, draft.Source.Reference, Id(trip, "itinerary", key), ++position);
            candidates.Add(candidate);
            if (!emitted.Add(key)) { duplicateKeys.Add(key); continue; }
            if (candidate.ReviewOnly) continue;
            itinerary.Add(Projection(candidate));
        }
        foreach (var key in duplicateKeys)
            conflicts.Add(new { id = "duplicate:" + key, key, targetType = "itinerary", targetId = Id(trip, "itinerary", key), sourceId, otherSourceId = sourceId,
                detail = "Duplicate calendar records share a stable key; choose whether to keep the existing record or accept the import." });
        return JsonSerializer.Serialize(new { sources, reservations = Array.Empty<object>(), itinerary, documents = Array.Empty<object>(), conflicts,
            transportation = Array.Empty<object>(), readiness = new { }, duplicates = duplicateKeys.ToArray(), warnings = draft.Warnings.ToArray(), candidates, normalized = draft }, JsonOptions);
    }

    private static ReviewChange CalendarEntry(string trip, ImportItem item, string sourceId, string reference, string id, int position)
    {
        var date = item.Time?.LocalDate;
        var starts = item.Time?.StartsAtUtc;
        var ends = item.Time?.EndsAtUtc;
        var zone = item.Time?.TimeZone;
        if (starts is not null && zone is not null && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            if (item.Time?.LocalStart is { } wall && wall.Length >= 10) date = wall[..10];
            zone = "UTC";
        }
        if (starts is not null && item.Time?.LocalStart is { } sourceWall && sourceWall.Length >= 10) date = sourceWall[..10];
        if (starts is not null && zone is null) zone = "UTC";
        if (item.Time?.AllDay == true && item.Time.LocalEnd is { } endDate && date is not null &&
            DateOnly.TryParse(date, out var startDay) && DateOnly.TryParse(endDate, out var lastDay) && lastDay > startDay.AddDays(1))
            date = item.Time.LocalDate;
        var unknowns = item.UnknownFields.ToList();
        if (item.Time?.Floating == true && !unknowns.Contains("timezone", StringComparer.OrdinalIgnoreCase)) unknowns.Add("timezone");
        var reasons = new List<string>();
        if (item.Kind == ImportItemKind.Unknown) reasons.Add("The calendar event type is unknown and cannot be committed as an itinerary activity.");
        if (item.Cancelled) reasons.Add("Cancellation is review-only; it does not create an active itinerary entry.");
        if (item.Time is null) reasons.Add("No start time was supplied.");
        else if (item.Time.Floating) reasons.Add("A floating time has no timezone and cannot be persisted as an instant.");
        else if (item.Time.StartsAtUtc is null && !item.Time.AllDay) reasons.Add("The timezone could not be resolved to an instant.");
        if (item.Time is { AllDay: false, LocalEnd: not null, EndsAtUtc: null })
            reasons.Add("The supplied end time could not be resolved to an instant.");
        if (item.RecurrenceRule is not null || item.RecurrenceDates is { Count: > 0 } || item.ExcludedDates is { Count: > 0 })
            reasons.Add("Recurrence rules and dates cannot be expanded into the committed itinerary.");
        if (item.Time?.AllDay == true && item.Time.LocalEnd is { } localEnd && DateOnly.TryParse(date, out var first) &&
            DateOnly.TryParse(localEnd, out var last) && last > first.AddDays(1))
            reasons.Add("A multi-day all-day entry cannot be represented as one itinerary date.");
        return new(Kind(item.Kind), item.Key, string.IsNullOrWhiteSpace(item.Title.Value) ? "Calendar item" : item.Title.Value, Status(item), sourceId, reference,
            "create", [], unknowns.ToArray(), id, Kind(item.Kind), null, date, starts is { } start ? TripImport.UtcText(start) : null,
            ends is { } end ? TripImport.UtcText(end) : null, zone, item.Time?.AllDay == true, position, "candidate-" + position,
            item.Time?.LocalStart, item.Time?.LocalEnd, item.Time?.EndTimeZone, item.Time?.AllDay == true, item.Time?.Floating == true,
            item.Cancelled, item.Time?.TimeZone, item.RecurrenceRule, item.RecurrenceDates?.ToArray() ?? [], item.ExcludedDates?.ToArray() ?? [],
            item.Location.Value, item.Description.Value, item.Reference.Value, item.UnknownValues, reasons.Count > 0, reasons.ToArray());
    }

    private static Dictionary<string, object?> Projection(ReviewChange candidate)
    {
        var fields = CosmosRow.ValuesOf(JsonSerializer.SerializeToElement(candidate, JsonOptions));
        fields["kind"] = candidate.ItemKind;
        return fields;
    }

    private static ReviewChange Change(string section, JsonElement item, bool duplicate, JsonElement normalized)
    {
        var key = item.Get("key");
        return new(section, key, item.Get("title"), item.Get("status"), item.Get("sourceId"), item.Get("sourceReference"), duplicate ? "duplicate" : "create",
            duplicate ? [key] : [], item.TryGetProperty("unknowns", out var unknown) ? unknown.EnumerateArray().Select(value => value.GetString()!).ToArray() : [],
            item.Optional("id"), item.Optional("kind"), item.Optional("reservationId"), item.Optional("localDate"), item.Optional("startsAtUtc"), item.Optional("endsAtUtc"),
            item.Optional("timeZone"), item.TryGetProperty("dateOnly", out var dateOnly) && dateOnly.ValueKind == JsonValueKind.True, item.TryGetProperty("position", out var pos) ? pos.GetInt32() : 0,
            item.Optional("candidateId"), item.Optional("localStart"), item.Optional("localEnd"), item.Optional("endTimeZone"), item.TryGetProperty("allDay", out var allDay) && allDay.ValueKind == JsonValueKind.True,
            item.TryGetProperty("floating", out var floating) && floating.ValueKind == JsonValueKind.True, item.TryGetProperty("cancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True,
            item.Optional("sourceTimeZone"), item.Optional("recurrenceRule"),
            item.TryGetProperty("recurrenceDates", out var dates) ? dates.EnumerateArray().Select(value => value.GetString()!).ToArray() : [],
            item.TryGetProperty("excludedDates", out var excluded) ? excluded.EnumerateArray().Select(value => value.GetString()!).ToArray() : [],
            item.Optional("location"), item.Optional("description"), item.Optional("reference"), item.TryGetProperty("unknownValues", out var values) ? values.Deserialize<Dictionary<string,string[]>>(JsonOptions) : null,
            item.TryGetProperty("reviewOnly", out var reviewOnly) && reviewOnly.ValueKind == JsonValueKind.True,
            item.TryGetProperty("reviewReasons", out var reasons) ? reasons.EnumerateArray().Select(value => value.GetString()!).ToArray() : []);
    }

    private static string ResolvePayload(string payload, ImportSelection[] selected, ReviewView view, IReadOnlyList<(string Key, long Revision)>? revisions = null)
    {
        using var document = JsonDocument.Parse(payload);
        var root = CosmosRow.ValuesOf(document.RootElement);
        if (!root.TryGetValue("candidates", out var rawCandidates)) return payload;
        var candidates = ((object?[])rawCandidates!).Cast<Dictionary<string, object?>>().ToArray();
        var items = ((object?[])root["itinerary"]!).Cast<Dictionary<string, object?>>().ToList();
        foreach (var selection in selected.Where(item => item.ConflictId?.StartsWith("duplicate:", StringComparison.Ordinal) == true))
        {
            var key = selection.ConflictId!["duplicate:".Length..];
            var index = items.FindIndex(item => (string)item["key"]! == key);
            if (selection.Choice == "keep-existing")
            {
                if (index >= 0 && view.Conflicts.First(conflict => conflict.Id == selection.ConflictId).ExistingDraftId is not null) items.RemoveAt(index);
                continue;
            }
            var candidate = candidates.FirstOrDefault(item => (string)item["key"]! == key &&
                (selection.CandidateId is null || (string?)item.GetValueOrDefault("candidateId") == selection.CandidateId));
            if (candidate is null) continue;
            var projected = new Dictionary<string, object?>(candidate) { ["kind"] = candidate.GetValueOrDefault("itemKind") };
            if (index >= 0) items[index] = projected;
            else if (candidate.GetValueOrDefault("reviewOnly") is not true) items.Add(projected);
        }
        root["itinerary"] = items.Cast<object?>().ToArray();
        var projectedKeys = items.Select(item => (string)item["key"]!).ToHashSet(StringComparer.Ordinal);
        root["knownOwners"] = projectedKeys
            .Select(key => new { key, draftId = view.Conflicts.FirstOrDefault(conflict => conflict.Id == "duplicate:" + key)?.ExistingDraftId }).ToArray();
        if (revisions is not null) root["knownRevisions"] = revisions.Where(item => projectedKeys.Contains(item.Key))
            .Select(item => new { key = item.Key, revision = item.Revision }).ToArray();
        root["conflicts"] = view.Conflicts.Select(conflict => new { id = conflict.Id, key = conflict.Id.StartsWith("duplicate:", StringComparison.Ordinal) ? conflict.Id["duplicate:".Length..] : null,
            targetType = conflict.TargetType, targetId = conflict.TargetId, sourceId = conflict.SourceId, otherSourceId = conflict.OtherSourceId, detail = conflict.Detail }).ToArray();
        return JsonSerializer.Serialize(root, JsonOptions);
    }

    private static string Kind(ImportItemKind kind) => kind switch { ImportItemKind.Flight => "flight", ImportItemKind.Lodging => "lodging",
        ImportItemKind.GroundTransport => "transportation", ImportItemKind.Trip => "trip", ImportItemKind.Unknown => "unknown", _ => "activity" };
    private static string Status(ImportItem item) => item.Cancelled ? "unverified" : item.Status.Status switch
    { ImportFieldStatus.Confirmed => "optional", ImportFieldStatus.Suggested => "optional", ImportFieldStatus.Conflicted => "conflicted", _ => "unverified" };

    private static Task<string?> Access(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
        Guid.TryParseExact(tripId, "D", out _) ? AccessRole(tripId, context, data, token) : Task.FromResult<string?>(null);
    private static async Task<string?> AccessRole(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
        (await data.Query(Sql.Member, [tripId, Http.Principal(context).UserId], token)).First?.Text("role");
    private static IResult Denied(string operation)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(Http.Forbidden);
    }
    private static IResult Invalid(string code, string message) => Http.Error(new ApiError(400, code, message));

    public sealed record ReviewView(string DraftId, string TripId, long Revision, string State, string? ImportId, bool Imported, int Duplicates,
        ReviewSource[] Sources, ReviewSource? Source, ReviewChange[] Changes, ReviewConflict[] Conflicts, string[] DuplicateKeys, string[] Warnings, ReviewCounts Counts,
        ReviewChange[] Candidates, ImportDraft? Normalized, bool CanCommit);
    public sealed record ReviewSource(string Id, string Key, string Reference, string Type, string Status, string? CheckedAt, string Confidence, string[] Unknowns);
    public sealed record ReviewChange(string Kind, string Key, string Title, string Status, string SourceId, string SourceReference, string Action, string[] DuplicateKeys, string[] Unknowns,
        string? Id = null, string? ItemKind = null, string? ReservationId = null, string? LocalDate = null, string? StartsAtUtc = null, string? EndsAtUtc = null,
        string? TimeZone = null, bool DateOnly = false, int Position = 0, string? CandidateId = null, string? LocalStart = null, string? LocalEnd = null, string? EndTimeZone = null,
        bool AllDay = false, bool Floating = false, bool Cancelled = false, string? SourceTimeZone = null, string? RecurrenceRule = null, string[]? RecurrenceDates = null,
        string[]? ExcludedDates = null, string? Location = null, string? Description = null, string? Reference = null, IReadOnlyDictionary<string,string[]>? UnknownValues = null,
        bool ReviewOnly = false, string[]? ReviewReasons = null);
    public sealed record ReviewConflict(string Id, string TargetType, string TargetId, string SourceId, string OtherSourceId, string Detail, ReviewChange[] Candidates,
        string? ExistingDraftId = null, bool CanKeepExisting = true, bool CanAcceptImport = true);

    private static string? Confidence(JsonElement item)
    {
        if (!item.TryGetProperty("confidence", out var value)) return null;
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        return null;
    }

    private static string[] Unknowns(JsonElement item)
    {
        if (!item.TryGetProperty("unknowns", out var unknowns) || unknowns.ValueKind != JsonValueKind.Array) return [];
        return unknowns.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToArray();
    }
    public sealed record ReviewCounts(int Sources, int Reservations, int Itinerary, int Documents, int Conflicts, int Duplicates);
}

public sealed record ImportPreviewRequest(string? Fixture = null, string? FixtureId = null, string? Source = null, string? Content = null, string? Scenario = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record ImportConfirmRequest(long Revision, ImportSelection[]? Selections = null);
public sealed record ImportSelection(string? ConflictId, string? Choice, string? CandidateId = null);
public sealed record ImportCommitRequest(long Revision, string? Scenario = null);

internal static class ImportJson
{
    internal static string Get(this JsonElement value, string field) => value.GetProperty(field).GetString()!;
    internal static string? Optional(this JsonElement value, string field) => value.TryGetProperty(field, out var result) ? result.GetString() : null;
}
