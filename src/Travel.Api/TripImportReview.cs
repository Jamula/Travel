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
    private const int MaxItems = 200;
    private static readonly Counter<long> Operations = Observability.Meter.CreateCounter<long>("travel.import.review.count");
    private static readonly Counter<long> Duplicates = Observability.Meter.CreateCounter<long>("travel.import.review.duplicates");
    private static readonly Counter<long> Conflicts = Observability.Meter.CreateCounter<long>("travel.import.review.conflicts");

    public static RouteGroupBuilder MapTripImportReview(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/imports/preview", (string tripId, ImportPreviewRequest body, HttpContext context,
            IWorkerGateway data, TimeProvider clock, CancellationToken token) => Preview(tripId, body, context, data, clock, token))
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
        else if (string.IsNullOrWhiteSpace(body.Content) || body.Content.Length > MaxContent || Encoding.UTF8.GetByteCount(body.Content) > MaxContent || body.Fixture is not null || body.FixtureId is not null)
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
        return row is null ? Http.Error(Http.NotFound) : Http.Json(await View(row.Value, data, token), status);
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
        if (selected.Length > 200 || selected.Any(selection => selection.ConflictId is null || selection.Choice is not ("keep-existing" or "accept-import")) ||
            selected.Select(selection => selection.ConflictId).Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            view.Conflicts.Any(conflict => !selected.Any(selection => selection.ConflictId == conflict.Id)) ||
            selected.Any(selection => !view.Conflicts.Any(conflict => conflict.Id == selection.ConflictId)))
            return Invalid("import_selection", "Explicitly select each import conflict before confirmation.");
        var selections = JsonSerializer.Serialize(selected.OrderBy(selection => selection.ConflictId, StringComparer.Ordinal), JsonOptions);
        var payload = ResolvePayload(row.Value.Text("payload"), selected);
        var updated = (await data.Query(ImportSql.Confirm, [selections, Http.Stamp(clock.GetUtcNow()), payload, tripId, draftId, body.Revision, tripId, Http.Principal(context).UserId], token)).First;
        if (updated is null) return Http.Error(new ApiError(409, "import_revision", "Refresh this draft before confirming it."));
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
        {
            var replay = await View(row.Value, data, token);
            Operations.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
            Duplicates.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
            return Http.Json(replay with { Imported = false, Duplicates = Math.Max(1, replay.Duplicates) });
        }
        if (state != "confirmed" || row.Value.Number("revision") != body.Revision)
            return Http.Error(new ApiError(409, "import_not_confirmed", "The owner must confirm this exact draft revision before commit."));
        if (body.Scenario is "rollback" or "failure")
        {
            Operations.Add(1, new KeyValuePair<string, object?>("outcome", "rollback"));
            return Http.Error(new ApiError(409, "import_rollback", "Synthetic failure: no import changes were committed."));
        }
        if (body.Scenario is not null) return Invalid("invalid_scenario", "The synthetic scenario is not supported.");
        var command = await data.Query(ImportSql.Command, [TokenService.NewId(), tripId, draftId, Http.Principal(context).UserId, body.Revision, "commit",
            Http.Stamp(clock.GetUtcNow()), draftId, tripId, body.Revision, "confirmed", tripId, Http.Principal(context).UserId], token);
        if (command.First is null) return Http.Error(new ApiError(409, "import_revision", "Refresh this draft before committing it."));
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
            return Http.Json(await View(row.Value, data, token));
        if (state != "committed" || row.Value.Number("revision") != body.Revision || row.Value.Number("created_import") != 1)
            return Http.Error(new ApiError(409, "import_rollback", "Only an import created by this draft can be rolled back."));
        var command = await data.Query(ImportSql.Command, [TokenService.NewId(), tripId, draftId, Http.Principal(context).UserId, body.Revision, "rollback",
            Http.Stamp(clock.GetUtcNow()), draftId, tripId, body.Revision, "committed", tripId, Http.Principal(context).UserId], token);
        if (command.First is null) return Http.Error(new ApiError(409, "import_revision", "Refresh this draft before rolling it back."));
        Operations.Add(1, new KeyValuePair<string, object?>("outcome", "rollback"));
        return await Read(tripId, draftId, context, data, token);
    }

    private static async Task<ReviewView> View(JsonElement row, IWorkerGateway data, CancellationToken token)
    {
        using var payload = JsonDocument.Parse(row.Text("payload"));
        var root = payload.RootElement;
        var trip = row.Text("trip_id");
        var source = row.Text("source");
        var state = row.Text("state");
        var existing = source == "synthetic" ? (await data.Query(ImportSql.Existing, [trip], token)).First : null;
        var known = source == "icalendar" ? (await data.Query(ImportSql.Known, [trip], token)).Rows.Where(item => item.Text("draft_id") != row.Text("id"))
            .Select(item => item.Text("record_key")).ToHashSet(StringComparer.Ordinal) : [];
        var sources = root.GetProperty("sources").EnumerateArray().Select(item => new ReviewSource(item.Get("id"), item.Get("key"), item.Get("reference"), item.Get("type"),
            item.Get("status"), item.Optional("checkedAt"), item.Optional("confidence") ?? (item.Get("status") == "confirmed" ? "confirmed" : "unverified"),
            item.TryGetProperty("unknowns", out var unknowns) ? unknowns.EnumerateArray().Select(value => value.GetString()!).ToArray() : [])).ToArray();
        var changes = new List<ReviewChange>();
        foreach (var section in new[] { "reservations", "itinerary", "documents", "transportation" })
            foreach (var item in root.GetProperty(section).EnumerateArray())
            {
                var key = item.Get("key");
                var duplicate = source == "synthetic" ? existing is not null && !(state is "committed" or "rolled_back" && row.Number("created_import") == 1) : known.Contains(key);
                changes.Add(new(section, key, item.Get("title"), item.Get("status"), item.Get("sourceId"), item.Get("sourceReference"), duplicate ? "duplicate" : "create",
                    duplicate ? [key] : [], item.TryGetProperty("unknowns", out var unknown) ? unknown.EnumerateArray().Select(value => value.GetString()!).ToArray() : []));
            }
        var conflicts = root.GetProperty("conflicts").EnumerateArray().Select(item => new ReviewConflict(item.Get("id"), item.Optional("targetType") ?? "reservation",
            item.Get("targetId"), item.Get("sourceId"), item.Get("otherSourceId"), item.Get("detail"))).ToArray();
        var duplicates = changes.SelectMany(change => change.DuplicateKeys).Distinct(StringComparer.Ordinal).ToArray();
        if (root.TryGetProperty("duplicates", out var inFile))
            duplicates = duplicates.Concat(inFile.EnumerateArray().Select(item => item.GetString()!)).Distinct(StringComparer.Ordinal).ToArray();
        var imported = state == "committed" && row.Number("created_import") == 1;
        var count = source == "synthetic" && duplicates.Length > 0 ? 1 : duplicates.Length;
        var warnings = root.TryGetProperty("warnings", out var warning) ? warning.EnumerateArray().Select(item => item.GetString()!).ToArray() : [];
        if (state == "draft")
        {
            if (count > 0) Duplicates.Add(count, new KeyValuePair<string, object?>("outcome", "visible"));
            if (conflicts.Length > 0) Conflicts.Add(conflicts.Length, new KeyValuePair<string, object?>("outcome", "visible"));
        }
        return new(row.Text("id"), trip, row.Number("revision"), state, row.OptionalText("import_id"), imported, count, sources, sources.FirstOrDefault(), changes.ToArray(),
            conflicts, duplicates, warnings, new(sources.Length, changes.Count(item => item.Kind == "reservations"), changes.Count(item => item.Kind == "itinerary"),
                changes.Count(item => item.Kind == "documents"), conflicts.Length, count));
    }

    private static string CalendarPayload(string trip, ImportDraft draft)
    {
        string Id(string kind, string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{trip}:icalendar:{kind}:{key}")).AsSpan(0, 16)).ToString("D");
        var sourceId = Id("source", "icalendar");
        var sources = new object[] { new { id = sourceId, key = "icalendar", reference = draft.Source.Reference, type = draft.Source.Type.ToString(), status = "unverified",
            checkedAt = TripImport.UtcText(draft.Source.CheckedAt), url = (string?)null, confidence = "unverified", unknowns = Array.Empty<string>() } };
        var itinerary = new List<object>();
        var alternatives = new List<object>();
        var conflicts = new List<object>();
        var duplicateKeys = draft.Duplicates?.Select(item => item.Key).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal) ?? [];
        if (draft.KnownDuplicates is not null) duplicateKeys.UnionWith(draft.KnownDuplicates);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (var item in draft.Items)
        {
            var key = item.Key;
            if (!emitted.Add(key))
            {
                if (item.Time?.LocalDate is not null || item.Time?.StartsAtUtc is not null)
                    alternatives.Add(CalendarEntry(trip, item, sourceId, draft.Source.Reference, Id("itinerary", key), ++position));
                duplicateKeys.Add(key);
                continue;
            }
            if (item.Time?.LocalDate is null && item.Time?.StartsAtUtc is null) continue;
            itinerary.Add(CalendarEntry(trip, item, sourceId, draft.Source.Reference, Id("itinerary", key), ++position));
        }
        foreach (var key in duplicateKeys)
            conflicts.Add(new { id = "duplicate:" + key, targetType = "itinerary", targetId = Id("itinerary", key), sourceId, otherSourceId = sourceId,
                detail = "Duplicate calendar records share a stable key; choose whether to keep the existing record or accept the import." });
        return JsonSerializer.Serialize(new { sources, reservations = Array.Empty<object>(), itinerary, documents = Array.Empty<object>(), conflicts,
            transportation = Array.Empty<object>(), readiness = new { }, duplicates = duplicateKeys.ToArray(), warnings = draft.Warnings.ToArray(), alternatives }, JsonOptions);
    }

    private static object CalendarEntry(string trip, ImportItem item, string sourceId, string reference, string id, int position)
    {
        var date = item.Time?.AllDay == true || item.Time?.Floating == true ? item.Time.LocalDate : null;
        var starts = item.Time?.StartsAtUtc;
        var ends = item.Time?.EndsAtUtc;
        var zone = item.Time?.TimeZone;
        if (starts is not null && zone is null) zone = "UTC";
        var unknowns = item.UnknownFields.ToList();
        if (item.Time?.Floating == true && !unknowns.Contains("timezone", StringComparer.OrdinalIgnoreCase)) unknowns.Add("timezone");
        return new { id, key = item.Key, title = string.IsNullOrWhiteSpace(item.Title.Value) ? "Calendar item" : item.Title.Value,
            kind = Kind(item.Kind), status = Status(item), sourceId, sourceReference = reference, reservationId = (string?)null, localDate = date,
            startsAtUtc = starts is { } start ? TripImport.UtcText(start) : null, endsAtUtc = ends is { } end ? TripImport.UtcText(end) : null,
            timeZone = zone, dateOnly = date is not null, position, unknowns = unknowns.ToArray() };
    }

    private static string ResolvePayload(string payload, ImportSelection[] selected)
    {
        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty("alternatives", out var alternatives) || alternatives.GetArrayLength() == 0) return payload;
        var root = CosmosRow.ValuesOf(document.RootElement);
        var items = ((object?[])root["itinerary"]!).Cast<Dictionary<string, object?>>().ToList();
        foreach (var selection in selected.Where(item => item.Choice == "accept-import" && item.ConflictId?.StartsWith("duplicate:", StringComparison.Ordinal) == true))
        {
            var key = selection.ConflictId!["duplicate:".Length..];
            var alternative = alternatives.EnumerateArray().LastOrDefault(item => item.Get("key") == key);
            if (alternative.ValueKind != JsonValueKind.Object) continue;
            var replacement = CosmosRow.ValuesOf(alternative);
            var index = items.FindIndex(item => (string)item["key"]! == key);
            if (index >= 0) items[index] = replacement;
        }
        root["itinerary"] = items.Cast<object?>().ToArray();
        return JsonSerializer.Serialize(root, JsonOptions);
    }

    private static string Kind(ImportItemKind kind) => kind switch { ImportItemKind.Flight => "flight", ImportItemKind.Lodging => "lodging",
        ImportItemKind.GroundTransport => "transportation", ImportItemKind.Trip => "trip", _ => "activity" };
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
        ReviewSource[] Sources, ReviewSource? Source, ReviewChange[] Changes, ReviewConflict[] Conflicts, string[] DuplicateKeys, string[] Warnings, ReviewCounts Counts);
    public sealed record ReviewSource(string Id, string Key, string Reference, string Type, string Status, string? CheckedAt, string Confidence, string[] Unknowns);
    public sealed record ReviewChange(string Kind, string Key, string Title, string Status, string SourceId, string SourceReference, string Action, string[] DuplicateKeys, string[] Unknowns);
    public sealed record ReviewConflict(string Id, string TargetType, string TargetId, string SourceId, string OtherSourceId, string Detail);
    public sealed record ReviewCounts(int Sources, int Reservations, int Itinerary, int Documents, int Conflicts, int Duplicates);
}

public sealed record ImportPreviewRequest(string? Fixture = null, string? FixtureId = null, string? Source = null, string? Content = null, string? Scenario = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record ImportConfirmRequest(long Revision, ImportSelection[]? Selections = null);
public sealed record ImportSelection(string? ConflictId, string? Choice);
public sealed record ImportCommitRequest(long Revision, string? Scenario = null);

internal static class ImportJson
{
    internal static string Get(this JsonElement value, string field) => value.GetProperty(field).GetString()!;
    internal static string? Optional(this JsonElement value, string field) => value.TryGetProperty(field, out var result) ? result.GetString() : null;
}
