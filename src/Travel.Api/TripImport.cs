using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

public static class TripImport
{
    public const string Fixture = "SG-TEST";
    private const string Zone = "Asia/Singapore";
    private const string DietarySource = "dietary";
    private static readonly Counter<long> Imports = Observability.Meter.CreateCounter<long>("travel.import.count");
    private static readonly Counter<long> Duplicates = Observability.Meter.CreateCounter<long>("travel.import.duplicates");
    private static readonly Counter<long> Conflicts = Observability.Meter.CreateCounter<long>("travel.import.conflicts");
    private static readonly Regex Key = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ItemStatuses = ["confirmed", "optional", "unverified", "conflicted"];
    private static readonly string[] SourceStatuses = ["confirmed", "suggested", "unverified", "conflicted"];

    // The parent composes this inside the authenticated /api/v1 group; no service registration is required.
    public static RouteGroupBuilder MapTripImport(this RouteGroupBuilder api)
    {
        api.MapGet("/trips/{tripId}/imports/capability", (string tripId, HttpContext context, IWorkerGateway data,
            EndpointDataSource endpoints, CancellationToken token) => ImportCapability(tripId, context, data, endpoints, token))
            .WithMetadata(new OperationName("trip.import.capability"));
        api.MapPost("/trips/{tripId}/import", (string tripId, ImportRequest body, HttpContext context, IWorkerGateway data,
            TimeProvider clock, CancellationToken token) => Import(tripId, body, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import"));
        api.MapPost("/trips/{tripId}/imports", (string tripId, ImportRequest body, HttpContext context, IWorkerGateway data,
            TimeProvider clock, CancellationToken token) => Import(tripId, body, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import"));
        api.MapGet("/trips/{tripId}/itinerary", (string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Read(tripId, context, data, token, "itinerary")).WithMetadata(new OperationName("trip.itinerary"));
        api.MapPost("/trips/{tripId}/itinerary", (string tripId, ItineraryRequest body, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Create(tripId, body, context, data, token)).WithMetadata(new OperationName("trip.itinerary.create"));
        api.MapPost("/trips/{tripId}/itinerary/entries", (string tripId, ItineraryRequest body, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Create(tripId, body, context, data, token)).WithMetadata(new OperationName("trip.itinerary.create"));
        api.MapGet("/trips/{tripId}/itinerary/{entryId}", (string tripId, string entryId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Read(tripId, entryId, context, data, token)).WithMetadata(new OperationName("trip.itinerary.read"));
        api.MapPatch("/trips/{tripId}/itinerary/{entryId}", (string tripId, string entryId, ItineraryRequest body, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Edit(tripId, entryId, body, context, data, token)).WithMetadata(new OperationName("trip.itinerary.edit"));
        api.MapPut("/trips/{tripId}/itinerary/{entryId}", (string tripId, string entryId, ItineraryRequest body, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Edit(tripId, entryId, body, context, data, token)).WithMetadata(new OperationName("trip.itinerary.edit"));
        api.MapPatch("/trips/{tripId}/itinerary/entries/{entryId}", (string tripId, string entryId, ItineraryRequest body, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            ItineraryEditor.Edit(tripId, entryId, body, context, data, token)).WithMetadata(new OperationName("trip.itinerary.edit"));
        api.MapGet("/trips/{tripId}/reservations", (string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Read(tripId, context, data, token, "reservations")).WithMetadata(new OperationName("trip.reservations"));
        api.MapGet("/trips/{tripId}/sources", (string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Read(tripId, context, data, token, "sources")).WithMetadata(new OperationName("trip.sources"));
        api.MapPost("/trips/{tripId}/sources", (string tripId, ImportSourceRequest body, HttpContext context,
            IWorkerGateway data, CancellationToken token) => UpdateSource(tripId, body.Key ?? "", body, context, data, token))
            .WithMetadata(new OperationName("trip.source.update"));
        api.MapGet("/trips/{tripId}/sources/{key}", (string tripId, string key, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Source(tripId, key, context, data, token)).WithMetadata(new OperationName("trip.source.read"));
        api.MapPut("/trips/{tripId}/sources/{key}", (string tripId, string key, ImportSourceRequest body, HttpContext context,
            IWorkerGateway data, CancellationToken token) => UpdateSource(tripId, key, body, context, data, token))
            .WithMetadata(new OperationName("trip.source.update"));
        api.MapPatch("/trips/{tripId}/sources/{key}", (string tripId, string key, ImportSourceRequest body, HttpContext context,
            IWorkerGateway data, CancellationToken token) => UpdateSource(tripId, key, body, context, data, token))
            .WithMetadata(new OperationName("trip.source.update"));
        api.MapDelete("/trips/{tripId}/sources/{key}", (string tripId, string key, HttpContext context, IWorkerGateway data,
            CancellationToken token) => DeleteSource(tripId, key, context, data, token)).WithMetadata(new OperationName("trip.source.delete"));
        api.MapGet("/trips/{tripId}/documents", (string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Read(tripId, context, data, token, "documents")).WithMetadata(new OperationName("trip.documents"));
        api.MapGet("/trips/{tripId}/documents/{key}/metadata", (string tripId, string key, HttpContext context,
            IWorkerGateway data, CancellationToken token) => Document(tripId, key, context, data, token))
            .WithMetadata(new OperationName("trip.document.metadata"));
        api.MapGet("/trips/{tripId}/readiness", (string tripId, HttpContext context, IWorkerGateway data, CancellationToken token) =>
            Read(tripId, context, data, token, "readiness")).WithMetadata(new OperationName("trip.readiness"));
        return api;
    }

    public static WebApplication MapTripImport(this WebApplication app)
    {
        app.MapGroup("/api/v1").MapTripImport();
        return app;
    }

    public static IEndpointRouteBuilder MapTripImport(this IEndpointRouteBuilder routes)
    {
        if (routes is RouteGroupBuilder group) return group.MapTripImport();
        return routes.MapGroup("/api/v1").MapTripImport();
    }

    public static DateTimeOffset ToUtc(string value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var result) && value.Contains('T') && (value.EndsWith('Z') || value.Length >= 6 &&
        (value[^6] == '+' || value[^6] == '-') && value[^3] == ':')
        ? result.ToUniversalTime() : throw new FormatException("A timestamp must include an explicit offset.");

    public static string LocalDate(DateTimeOffset utc, string zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.FindSystemTimeZoneById(zone)).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string UtcText(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static async Task<IResult> ImportCapability(string tripId, HttpContext context, IWorkerGateway data,
        EndpointDataSource endpoints, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        var staged = endpoints.Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Select(endpoint => endpoint.RoutePattern.RawText).ToArray();
        var available = staged.Any(path => StagedRoute(path, "preview")) && staged.Any(path => StagedRoute(path, "confirm")) &&
            staged.Any(path => StagedRoute(path, "commit"));
        return Http.Json(new { available });
    }

    private static bool StagedRoute(string? path, string action)
    {
        if (path is null) return false;
        var imports = path.IndexOf("/imports/", StringComparison.OrdinalIgnoreCase);
        if (imports < 0 || !path[..imports].Contains("/trips/{", StringComparison.OrdinalIgnoreCase) || !path[..imports].EndsWith('}')) return false;
        var suffix = path[(imports + "/imports/".Length)..].TrimEnd('/');
        return action == "preview" ? suffix.Equals(action, StringComparison.OrdinalIgnoreCase) :
            suffix.StartsWith('{') && suffix.EndsWith("}/" + action, StringComparison.OrdinalIgnoreCase) && suffix.Count(character => character == '/') == 1;
    }
    internal static string SyntheticPayload(string tripId) => JsonSerializer.Serialize(Synthetic(tripId), JsonOptions);

    private static async Task<IResult> Import(string tripId, ImportRequest body, HttpContext context, IWorkerGateway data,
        TimeProvider clock, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("import");
        if (body.Additional is { Count: > 0 })
            return Invalid("malformed_record", "Malformed synthetic import: only the named fixture and supported scenarios are accepted.");
        var fixture = body.Fixture ?? body.FixtureId;
        if (fixture != Fixture || body.Fixture is not null && body.FixtureId is not null && body.Fixture != body.FixtureId)
            return Invalid("invalid_fixture", "Only the synthetic SG-TEST fixture is supported.");
        if (body.Scenario is not null && body.Scenario is not ("malformed" or "missing-reference" or "missing-trip" or "conflict"))
            return Invalid("invalid_fixture", "The synthetic scenario is not supported.");
        var payload = Synthetic(tripId);
        if (body.Scenario == "malformed")
            return Invalid("malformed_record", "Malformed synthetic record: itinerary title is required.");
        if (body.Scenario == "missing-reference")
            return Invalid("missing_reference", "Missing synthetic source reference: the referenced source does not belong to this trip.");
        if (body.Scenario == "missing-trip")
            return Invalid("missing_reference", "Missing synthetic trip reference: a target trip is required.");
        if (!Validate(payload, out var error)) return Invalid(error!.Value.Code, error.Value.Message);
        if (await ItineraryCollision(tripId, payload, data, token))
            return ItineraryCollisionError();
        using var activity = Observability.Activities.StartActivity("import.reconcile");
        activity?.SetTag("operation", "trip.import");
        var row = (await data.Query(ImportSql.Import, [TokenService.NewId(), tripId, Fixture, Http.Principal(context).UserId,
            Http.Stamp(clock.GetUtcNow()), JsonSerializer.Serialize(payload, JsonOptions)], token)).First;
        if (row is null) return await ItineraryCollision(tripId, payload, data, token, true) ? ItineraryCollisionError() : Http.Error(Http.Conflict);
        var runs = row.Value.Number("runs");
        var conflicts = payload.Conflicts.Length;
        Imports.Add(1, new KeyValuePair<string, object?>("outcome", runs == 1 ? "imported" : "duplicate"));
        if (runs > 1) Duplicates.Add(1, new KeyValuePair<string, object?>("outcome", "duplicate"));
        if (conflicts > 0 && runs == 1) Conflicts.Add(conflicts, new KeyValuePair<string, object?>("outcome", "explicit"));
        activity?.SetTag("outcome", runs == 1 ? "imported" : "duplicate");
        return Http.Json(new
        {
            fixture = Fixture, tripId, importId = row.Value.Text("id"), imported = runs == 1, duplicates = runs > 1 ? 1 : 0,
            trips = 1, reservations = payload.Reservations.Length, itineraryEntries = payload.Itinerary.Length,
            documents = payload.Documents.Length, conflicts
        }, runs == 1 ? 201 : 200);
    }

    private static async Task<IResult> Read(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token, string kind)
    {
        if (await Access(tripId, context, data, token) is null) return Http.Error(Http.NotFound);
        if (kind == "readiness")
        {
            var readiness = (await data.Query(ImportSql.Readiness, [tripId], token)).First;
            var dietary = (await data.Query(ImportSql.Source, [tripId, DietarySource], token)).First;
            var legs = await data.Query(ImportSql.Transportation, [tripId], token);
            return Http.Json(ReadinessView(tripId, readiness, dietary, legs.Rows, Clock(context)));
        }
        if (kind == "itinerary")
        {
            var entries = (await data.Query(ImportSql.Itinerary, [tripId], token)).Rows.Select(row => ItineraryView(row, Clock(context))).ToArray();
            var days = entries.GroupBy(entry => entry.Day).Select(group => new { day = group.Key, entries = group.ToArray() }).ToArray();
            return Http.Json(new { itinerary = entries, days });
        }
        if (kind == "reservations")
        {
            var reservations = (await data.Query(ImportSql.Reservations, [tripId], token)).Rows.Select(row => ReservationView(row, Clock(context))).ToArray();
            var conflicts = (await data.Query(ImportSql.Conflicts, [tripId], token)).Rows.Select(ConflictView).ToArray();
            return Http.Json(new { reservations, conflicts });
        }
        if (kind == "sources")
            return Http.Json(new { sources = (await data.Query(ImportSql.Sources, [tripId], token)).Rows.Select(row => SourceView(row, Clock(context))).ToArray() });
        var rows = (await data.Query(ImportSql.Documents, [tripId], token)).Rows;
        var documents = new object[rows.Count];
        var clock = Clock(context);
        await Parallel.ForEachAsync(Enumerable.Range(0, rows.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (index, cancellationToken) => { documents[index] = await DocumentView(rows[index], clock, data, cancellationToken); });
        return Http.Json(new { documents });
    }

    private static async Task<IResult> Document(string tripId, string key, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is null || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Document, [tripId, key], token)).First;
        return row is { } result ? Http.Json(await DocumentView(result, Clock(context), data, token)) : Http.Error(Http.NotFound);
    }

    private static async Task<IResult> Source(string tripId, string key, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Access(tripId, context, data, token) is null || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.Source, [tripId, key], token)).First;
        return row is { } result ? Http.Json(SourceView(result, Clock(context))) : Http.Error(Http.NotFound);
    }

    private static async Task<IResult> UpdateSource(string tripId, string key, ImportSourceRequest body, HttpContext context,
        IWorkerGateway data, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("source");
        if (!Key.IsMatch(key)) return Http.Error(Http.NotFound);
        if ((await data.Query(ImportSql.Source, [tripId, key], token)).First is null) return Http.Error(Http.NotFound);
        if (body.CheckedAt is null || !Timestamp(body.CheckedAt)) return Invalid("invalid_freshness", "Source freshness must be a timestamp with an explicit offset.");
        var checkedAt = ToUtc(body.CheckedAt);
        var clock = Clock(context);
        if (checkedAt > clock.GetUtcNow()) return Invalid("invalid_freshness", "Source freshness cannot be in the future.");
        var timestamp = checkedAt.Ticks % TimeSpan.TicksPerSecond == 0 ? UtcText(checkedAt) :
            checkedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        var row = (await data.Query(ImportSql.UpdateSource, [timestamp, Http.Stamp(clock.GetUtcNow()), tripId, key, tripId, Http.Principal(context).UserId], token)).First;
        if (row is null) return Http.Error(Http.NotFound);
        var refreshed = (await data.Query(ImportSql.Source, [tripId, key], token)).First;
        return refreshed is { } result ? Http.Json(SourceView(result, clock)) : Http.Error(Http.NotFound);
    }

    private static async Task<IResult> DeleteSource(string tripId, string key, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        var access = await Access(tripId, context, data, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("source");
        if (!Key.IsMatch(key) || (await data.Query(ImportSql.Source, [tripId, key], token)).First is null) return Http.Error(Http.NotFound);
        return Http.Error(new ApiError(409, "source_preserved", "Synthetic provenance is immutable; sources cannot be deleted."));
    }

    private static async Task<string?> Access(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (!Guid.TryParseExact(tripId, "D", out _)) return null;
        return (await data.Query(Sql.Member, [tripId, Http.Principal(context).UserId], token)).First?.Text("role");
    }

    private static IResult Denied(string operation)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(Http.Forbidden);
    }

    private static IResult Invalid(string code, string message)
    {
        Imports.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
        return Http.Error(new ApiError(400, code, message));
    }

    private static async Task<bool> ItineraryCollision(string trip, FixtureData payload, IWorkerGateway data, CancellationToken token, bool includeExact = false)
    {
        var itinerary = (await data.Query(ImportSql.Itinerary, [trip], token)).Rows;
        return itinerary.Any(row => payload.Itinerary.Any(item =>
            (item.Key == row.Text("key") || item.Id == row.Text("id") || item.Key == row.Text("id") || item.Id == row.Text("key")) &&
            (includeExact || item.Id != row.Text("id") || item.Key != row.Text("key"))));
    }

    private static IResult ItineraryCollisionError() =>
        Http.Error(new ApiError(409, "itinerary_collision", "An existing itinerary key conflicts with the synthetic fixture; no entries were overwritten."));

    private static TimeProvider Clock(HttpContext context) => context.RequestServices.GetRequiredService<TimeProvider>();

    private static object SourceView(JsonElement row, TimeProvider clock)
    {
        var status = row.Text("status");
        var verified = row.OptionalText("checked_at");
        var freshness = ReliabilityService.SourceState(status, verified, row, "freshness_stale", "freshness_max_age_seconds", clock);
        var url = ReliabilityService.SafeUrl(row.OptionalText("url"));
        return new { id = row.Text("id"), key = row.Text("key"), reference = row.Text("reference"), type = row.Text("type"),
            status = freshness.Status, checkedAt = verified, url, freshness = freshness.Status,
            confirmed = freshness.Status == "confirmed", stale = freshness.Stale, lastVerifiedAt = verified,
            officialLink = ReliabilityService.OfficialLinkFor(url, freshness.Status) };
    }

    private static string NestedSource(JsonElement row, TimeProvider clock) =>
        ReliabilityService.SourceState(row.OptionalText("source_status") ?? "unverified", row.OptionalText("source_checked_at"), row, "source_stale", "source_max_age_seconds", clock).Status;

    private static object ReservationView(JsonElement row, TimeProvider clock) => new
    {
        id = row.Text("id"), key = row.Text("key"), title = row.Text("title"), category = row.Text("category"), reference = row.Text("reference"),
        status = row.Text("status"), sourceId = row.Text("source_id"), sourceReference = row.Text("source_reference"),
        sourceStatus = NestedSource(row, clock), startsAtUtc = row.OptionalText("starts_at_utc"), endsAtUtc = row.OptionalText("ends_at_utc"),
        timeZone = row.OptionalText("time_zone")
    };

    internal static ItineraryViewData ItineraryView(JsonElement row, TimeProvider clock)
    {
        var dateOnly = row.Boolean("date_only");
        var starts = row.OptionalText("starts_at_utc");
        var zone = row.OptionalText("time_zone");
        var sourceZone = row.OptionalText("source_time_zone");
        var day = dateOnly || row.OptionalText("local_date") is not null ? row.Text("local_date") : LocalDate(ToUtc(starts!), zone!);
        return new(row.Text("id"), row.Text("key"), row.Text("title"), row.Text("kind"), row.Text("status"), row.Text("source_id"),
            row.Text("source_reference"), row.OptionalText("reservation_id"), NestedSource(row, clock), dateOnly, day, starts,
            row.OptionalText("ends_at_utc"), zone, row.Number("position"), day, row.Number("revision") == 0 ? 1 : row.Number("revision"), sourceZone);
    }

    private static async Task<object> DocumentView(JsonElement row, TimeProvider clock, IWorkerGateway data, CancellationToken token)
    {
        var sourceStatus = NestedSource(row, clock);
        var sourceUrl = ReliabilityService.SafeUrl(row.OptionalText("source_url"));
        return new
        {
            id = row.Text("id"), key = row.Text("key"), title = row.Text("title"), mediaType = row.Text("media_type"), status = row.Text("status"),
            sourceId = row.OptionalText("source_id"), sourceReference = row.OptionalText("source_reference"), sourceStatus,
            sourceUrl, sourceType = row.OptionalText("source_type"), sourceCheckedAt = row.OptionalText("source_checked_at"),
            sourceExpiresAt = SourceExpiresAt(row, "source_checked_at", "source_max_age_seconds"),
            officialLink = ReliabilityService.OfficialLinkFor(sourceUrl, sourceStatus),
            contentAvailable = await data.DocumentExists(row.Text("object_key"), token)
        };
    }

    private static string? SourceExpiresAt(JsonElement row, string checkedField, string ageField) =>
        row.OptionalText(checkedField) is { } verified && Timestamp(verified) && row.TryGetProperty(ageField, out var age) && age.ValueKind != JsonValueKind.Null
            ? ExpiryText(ToUtc(verified).AddSeconds(age.GetInt64())) : null;

    private static string ExpiryText(DateTimeOffset expiry) => expiry.Ticks % TimeSpan.TicksPerSecond == 0 ? UtcText(expiry) :
        expiry.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static object ReadinessView(string tripId, JsonElement? readiness, JsonElement? dietary, IReadOnlyList<JsonElement> legs, TimeProvider clock)
    {
        string? Field(string field) => readiness?.OptionalText(field);
        var status = Field("entry_status") ?? "unverified";
        var sourceEvidence = Field("source_id") is not null && Field("source_status") is { } sourceStatus
            ? ReliabilityService.SourceState(sourceStatus, Field("source_checked_at"), readiness!.Value, "source_stale", "source_max_age_seconds", clock)
            : ("unverified", false);
        var source = sourceEvidence.Item1;
        var checkedAt = Field("source_id") is not null ? Field("source_checked_at") : Field("checked_at");
        var sourceKey = Field("source_key");
        var url = ReliabilityService.SafeUrl(Field("source_id") is not null ? Field("linked_source_url") : Field("source_url"));
        var sourceCheckedAt = Field("source_id") is not null ? Field("source_checked_at") : null;
        var freshness = new SourceFreshness(sourceKey, source, source == "confirmed",
            sourceEvidence.Item2, sourceCheckedAt, sourceCheckedAt,
            readiness is { } ageRow && ageRow.TryGetProperty("source_max_age_seconds", out var age) && age.ValueKind != JsonValueKind.Null ? age.GetInt32() : null,
            ReliabilityService.OfficialLinkFor(url, source));
        var entryStatus = status == "confirmed" && source != "confirmed" ? "unverified" : status;
        var options = Field("suitable_options") is { } encoded ? (JsonSerializer.Deserialize<string[]>(encoded, JsonOptions) ?? [])
            .Where(option => !string.IsNullOrWhiteSpace(option)).ToArray() : [];
        var dietarySourceId = Reference(dietary?.OptionalText("id"));
        var dietaryReference = Reference(dietary?.OptionalText("reference"));
        var dietaryCheckedAt = dietary?.OptionalText("checked_at");
        var dietaryVerified = !string.IsNullOrWhiteSpace(dietaryCheckedAt) && Timestamp(dietaryCheckedAt) && ToUtc(dietaryCheckedAt) <= clock.GetUtcNow();
        var dietaryEvidence = Evidence(dietary, "status", "checked_at", "freshness_stale", "freshness_max_age_seconds", clock);
        if (dietaryEvidence.Status == "suggested" && !dietaryVerified) dietaryEvidence.Status = "unverified";
        var dietaryStatus = dietarySourceId is not null && dietaryReference is not null && dietaryVerified &&
            dietaryEvidence.Status is "confirmed" or "suggested" && !string.IsNullOrWhiteSpace(Field("dietary_requirement")) &&
            options.Length > 0 ? dietaryEvidence.Status : "unverified";
        var transfers = legs.Select(leg => LegView(leg, clock)).ToArray();
        return new
        {
            tripId, displayTimeZone = Field("display_time_zone"), dietaryRequirement = Field("dietary_requirement"),
            suitableOptions = dietaryStatus == "unverified" ? [] : options, dietaryStatus, dietaryEvidenceStatus = dietaryEvidence.Status,
            dietaryStale = dietaryEvidence.Stale, serverTime = ExpiryText(clock.GetUtcNow()),
            dietaryEligibility = "unverified", dietarySourceId, dietarySourceReference = dietaryReference,
            dietarySourceUrl = SafeUrl(dietary?.OptionalText("url")), dietaryCheckedAt, dietaryExpiresAt = dietaryEvidence.ExpiresAt,
            entryRequirement = Field("entry_requirement"), entryStatus,
            entryEligibility = entryStatus == "confirmed" && source == "confirmed" ? "confirmed" : "unverified",
            sourceId = Field("source_id"), sourceReference = Field("source_reference"),
            sourceUrl = url, sourceStatus = source, sourceType = Field("source_type"), checkedAt, sourceFreshness = freshness, officialLink = freshness.OfficialLink,
            sourceExpiresAt = readiness is { } row ? SourceExpiresAt(row, "source_checked_at", "source_max_age_seconds") : null,
            transferStatus = transfers.Length == 0 || transfers.Any(transfer => transfer.VerificationStatus == "unverified") ? "unverified" :
                transfers.Any(transfer => transfer.VerificationStatus == "suggested") ? "suggested" : "confirmed",
            transferBuffers = transfers
        };
    }

    private static object ConflictView(JsonElement row) => new
    {
        id = row.Text("id"), targetType = row.Text("target_type"), targetId = row.Text("target_id"),
        sourceId = row.Text("source_id"), otherSourceId = row.Text("other_source_id"), detail = row.Text("detail")
    };

    private static LegViewData LegView(JsonElement row, TimeProvider clock)
    {
        var source = Evidence(row, "source_status", "source_checked_at", "source_stale", "source_max_age_seconds", clock);
        var conflict = row.OptionalText("status") == "conflicted" || source.Status == "conflicted" || row.OptionalText("reservation_status") == "conflicted" ||
            row.TryGetProperty("reservation_conflict", out var flag) && flag.ValueKind != JsonValueKind.Null && flag.GetInt64() != 0;
        var linked = row.OptionalText("reservation_id");
        var unconfirmedReservation = linked is not null && row.OptionalText("reservation_status") != "confirmed";
        var evidence = conflict ? "conflicted" : source.Status;
        var status = row.OptionalText("status") ?? "unverified";
        var reference = Reference(row.OptionalText("source_reference"));
        var sourced = reference is not null && reference == Reference(row.OptionalText("source_matched_reference"));
        var buffer = row.TryGetProperty("buffer_minutes", out var actual) && actual.ValueKind == JsonValueKind.Number ? actual.GetInt64() : (long?)null;
        var required = row.TryGetProperty("required_buffer_minutes", out var minimum) && minimum.ValueKind == JsonValueKind.Number ? minimum.GetInt64() : (long?)null;
        var timed = Timestamp(row.OptionalText("starts_at_utc") ?? "") && Timestamp(row.OptionalText("ends_at_utc") ?? "") &&
            ValidTimed(row.OptionalText("starts_at_utc"), row.OptionalText("ends_at_utc"), row.OptionalText("time_zone"));
        var verified = sourced && evidence == "confirmed" && !unconfirmedReservation && status is "confirmed" or "optional" && timed && buffer >= 0 && required >= 0;
        var verification = conflict || unconfirmedReservation || !sourced || status == "unverified" || evidence is "stale" or "unverified" || !timed ||
            buffer is null || required is null || buffer < 0 || required < 0 ? "unverified" :
            status == "optional" || evidence == "suggested" ? "suggested" : verified ? "confirmed" : "unverified";
        return new(row.Text("id"), row.Text("key"), row.Text("title"), row.OptionalText("source_id"), reference, row.OptionalText("reservation_id"),
            row.OptionalText("origin"), row.OptionalText("destination"), row.OptionalText("starts_at_utc"), row.OptionalText("ends_at_utc"),
            row.OptionalText("time_zone"), buffer, required, verification == "unverified" ? "unverified" : buffer >= required ? "sufficient" : "insufficient",
            status == "conflicted" || conflict || status == "confirmed" && !verified ? "unverified" : status, evidence, verification, source.Stale, row.OptionalText("source_checked_at"),
            SafeUrl(row.OptionalText("source_url")), status == "confirmed" && verified && !conflict, source.ExpiresAt);
    }

    private static (string Status, bool Stale, string? ExpiresAt) Evidence(JsonElement? row, string status, string checkedAt, string stale, string age, TimeProvider clock)
    {
        if (row is not { } value) return ("unverified", false, null);
        var raw = value.TryGetProperty(status, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        var verified = value.OptionalText(checkedAt);
        var valid = !string.IsNullOrWhiteSpace(verified) && Timestamp(verified);
        var maxAge = value.TryGetProperty(age, out var maximum) && maximum.ValueKind == JsonValueKind.Number ? maximum.GetInt64() : (long?)null;
        var expiry = valid && maxAge is >= 0 && maxAge <= 31536000 ? ToUtc(verified!).AddSeconds(maxAge.Value) : (DateTimeOffset?)null;
        var evidence = ReliabilityService.SourceState(raw ?? "unverified", verified, value, stale, age, clock);
        return (evidence.Status, evidence.Stale, expiry is { } sourceExpiry ? ExpiryText(sourceExpiry) : null);
    }

    private static string? SafeUrl(string? value) => ReliabilityService.SafeUrl(value);

    private static string? Reference(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool Timestamp(string value)
    {
        try { _ = ToUtc(value); return true; } catch (FormatException) { return false; }
    }

    private static bool Validate(FixtureData data, out (string Code, string Message)? error)
    {
        error = null;
        var sources = data.Sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
        var reservations = data.Reservations.ToDictionary(reservation => reservation.Id, StringComparer.Ordinal);
        if (data.Sources.Any(source => !Key.IsMatch(source.Key) || !SourceStatuses.Contains(source.Status) ||
            source.CheckedAt is not null && !Timestamp(source.CheckedAt)) ||
            data.Reservations.Any(item => !Key.IsMatch(item.Key) || !ItemStatuses.Contains(item.Status) || !ValidTimed(item.StartsAtUtc, item.EndsAtUtc, item.TimeZone)) ||
            data.Itinerary.Any(item => !Key.IsMatch(item.Key) || string.IsNullOrWhiteSpace(item.Title) || !ItemStatuses.Contains(item.Status) ||
                item.DateOnly && (item.LocalDate is null || !DateOnly.TryParseExact(item.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    item.StartsAtUtc is not null || item.EndsAtUtc is not null) ||
                !item.DateOnly && (item.StartsAtUtc is null || !ValidTimed(item.StartsAtUtc, item.EndsAtUtc, item.TimeZone))) ||
            data.Documents.Any(item => !Key.IsMatch(item.Key) || !ItemStatuses.Contains(item.Status)) ||
            data.Transportation.Any(item => !Key.IsMatch(item.Key) || !ItemStatuses.Contains(item.Status) ||
                !ValidTimed(item.StartsAtUtc, item.EndsAtUtc, item.TimeZone) || item.BufferMinutes < 0 || item.RequiredBufferMinutes < 0))
        {
            error = ("malformed_record", "Malformed synthetic record: a field, timestamp, or status is invalid.");
            return false;
        }
        bool Reference(string id, string reference) => sources.TryGetValue(id, out var source) && source.Reference == reference;
        if (data.Reservations.Any(item => !Reference(item.SourceId, item.SourceReference)) ||
            data.Itinerary.Any(item => !Reference(item.SourceId, item.SourceReference) || item.ReservationId is not null && !reservations.ContainsKey(item.ReservationId)) ||
            data.Documents.Any(item => !Reference(item.SourceId, item.SourceReference)) ||
            data.Transportation.Any(item => !Reference(item.SourceId, item.SourceReference) || item.ReservationId is not null && !reservations.ContainsKey(item.ReservationId)) ||
            data.Readiness.SourceId is not null && !Reference(data.Readiness.SourceId, data.Readiness.SourceReference ?? "") ||
            data.Conflicts.Any(item => !reservations.ContainsKey(item.TargetId) || !sources.ContainsKey(item.SourceId) || !sources.ContainsKey(item.OtherSourceId) ||
                item.SourceId == item.OtherSourceId))
        {
            error = ("missing_reference", "Missing synthetic source or relationship reference.");
            return false;
        }
        if (data.Conflicts.Any(item => reservations[item.TargetId].Status == "confirmed") ||
            data.Reservations.Any(item => item.Status == "confirmed" && sources[item.SourceId].Status != "confirmed") ||
            data.Itinerary.Any(item => item.Status == "confirmed" && sources[item.SourceId].Status != "confirmed"))
        {
            error = ("source_conflict", "A conflicting or unverified source cannot silently confirm a synthetic item.");
            return false;
        }
        return true;
    }

    private static bool ValidTimed(string? starts, string? ends, string? zone)
    {
        if (starts is null) return ends is null && zone is null;
        if (!Timestamp(starts) || ends is not null && !Timestamp(ends) || zone is null) return false;
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(zone);
            return ends is null || ToUtc(ends) >= ToUtc(starts);
        }
        catch (TimeZoneNotFoundException) { return false; }
        catch (InvalidTimeZoneException) { return false; }
    }

    private static FixtureData Synthetic(string tripId)
    {
        string Id(string kind, string key) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{tripId}:{Fixture}:{kind}:{key}")).AsSpan(0, 16)).ToString("D");
        var hotel = Id("source", "hotel");
        var flight = Id("source", "flight");
        var flightConflict = Id("source", "flight-conflict");
        var optional = Id("source", "optional");
        var research = Id("source", "research");
        var dietary = Id("source", DietarySource);
        var official = Id("source", "official");
        var hotelReservation = Id("reservation", "hotel");
        var flightReservation = Id("reservation", "flight");
        const string checkedAt = "2026-12-21T00:00:00Z";
        const string officialUrl = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";
        return new(
            [
                new(hotel, "hotel", "SG-TEST:hotel", "synthetic-confirmation", "confirmed", checkedAt, null),
                new(flight, "flight", "SG-TEST:flight", "synthetic-research", "unverified", checkedAt, null),
                new(flightConflict, "flight-conflict", "SG-TEST:flight-conflict", "synthetic-conflict", "conflicted", checkedAt, null),
                new(optional, "optional", "SG-TEST:optional", "synthetic-suggestion", "suggested", checkedAt, null),
                new(research, "research", "SG-TEST:research", "synthetic-research", "unverified", checkedAt, null),
                new(dietary, DietarySource, "SG-TEST:dietary", "synthetic-dietary-suggestion", "suggested", checkedAt, null),
                new(official, "official", "SG-TEST:official-entry", "synthetic-official-link", "suggested", checkedAt, officialUrl)
            ],
            [
                new(hotelReservation, "hotel", "Synthetic hotel", "hotel", "SG-TEST-R1", "confirmed", hotel, "SG-TEST:hotel",
                    "2027-04-02T14:00:00Z", "2027-04-04T04:00:00Z", Zone),
                new(flightReservation, "flight", "Synthetic flight - reconcile", "flight", "SG-TEST-R2", "conflicted", flight, "SG-TEST:flight",
                    "2027-04-02T01:30:00Z", null, Zone)
            ],
            [
                new(Id("itinerary", "arrival"), "arrival", "Synthetic arrival", "arrival", "confirmed", hotel, "SG-TEST:hotel", hotelReservation,
                    null, "2027-04-02T01:30:00Z", null, Zone, false, 1),
                new(Id("itinerary", "optional"), "optional", "Synthetic optional activity", "activity", "optional", optional, "SG-TEST:optional", null,
                    "2027-04-03", null, null, null, true, 2),
                new(Id("itinerary", "research"), "research", "Synthetic unverified planning", "activity", "unverified", research, "SG-TEST:research", null,
                    null, "2027-04-03T03:45:00Z", null, "America/New_York", false, 3)
            ],
            [new(Id("document", "sg-test-itinerary"), "sg-test-itinerary", "Synthetic itinerary metadata", "application/pdf", "unverified", hotel, "SG-TEST:hotel")],
            [new(Id("conflict", "flight"), flightReservation, flight, flightConflict, "Synthetic flight sources disagree; not confirmed.")],
            [new(Id("transportation", "transfer"), "transfer", "Synthetic airport transfer", hotel, "SG-TEST:hotel", flightReservation,
                "Synthetic airport", "Synthetic hotel", "2027-04-02T02:00:00Z", "2027-04-02T02:45:00Z", Zone, 30, 90, "unverified")],
            new(Zone, "vegetarian", ["Synthetic vegetarian set menu", "Synthetic plant-based option"], "Synthetic entry requirement",
                "unverified", official, "SG-TEST:official-entry", officialUrl, checkedAt));
    }

    private sealed record SourceData(string Id, string Key, string Reference, string Type, string Status, string? CheckedAt, string? Url);
    private sealed record ReservationData(string Id, string Key, string Title, string Category, string Reference, string Status, string SourceId,
        string SourceReference, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone);
    private sealed record EntryData(string Id, string Key, string Title, string Kind, string Status, string SourceId, string SourceReference,
        string? ReservationId, string? LocalDate, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, bool DateOnly, int Position);
    private sealed record DocumentData(string Id, string Key, string Title, string MediaType, string Status, string SourceId, string SourceReference);
    private sealed record ConflictData(string Id, string TargetId, string SourceId, string OtherSourceId, string Detail);
    private sealed record LegData(string Id, string Key, string Title, string SourceId, string SourceReference, string? ReservationId,
        string Origin, string Destination, string StartsAtUtc, string EndsAtUtc, string TimeZone, int BufferMinutes, int RequiredBufferMinutes, string Status);
    private sealed record ReadinessData(string DisplayTimeZone, string DietaryRequirement, string[] SuitableOptions, string EntryRequirement,
        string EntryStatus, string? SourceId, string? SourceReference, string? SourceUrl, string? CheckedAt);
    private sealed record FixtureData(SourceData[] Sources, ReservationData[] Reservations, EntryData[] Itinerary, DocumentData[] Documents,
        ConflictData[] Conflicts, LegData[] Transportation, ReadinessData Readiness);
    private sealed record LegViewData(string Id, string Key, string Title, string? SourceId, string? SourceReference, string? ReservationId,
        string? Origin, string? Destination, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, long? BufferMinutes, long? RequiredBufferMinutes,
        string BufferStatus, string Status, string EvidenceStatus, string VerificationStatus, bool Stale, string? CheckedAt, string? SourceUrl, bool BookingConfirmed, string? ExpiresAt);
    internal sealed record ItineraryViewData(string Id, string Key, string Title, string Kind, string Status, string SourceId, string SourceReference,
        string? ReservationId, string SourceStatus, bool DateOnly, string Day, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, long Position, string LocalDate, long Revision, string? SourceTimeZone = null);
}

public sealed record ImportRequest(string? Fixture, string? Scenario = null, string? FixtureId = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record ImportSourceRequest(string? CheckedAt, string? Key = null);
