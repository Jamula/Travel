using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class ItineraryRequest
{
    private readonly HashSet<string> fields = new(StringComparer.Ordinal);
    private string? key, title, kind, status, localDate, startsAtUtc, endsAtUtc, timeZone, idempotencyKey;
    private bool? dateOnly;
    private int? position;
    private long? revision;
    private T Set<T>(ref T field, T value, string name) { fields.Add(name); field = value; return field; }
    public bool Has(string name) => fields.Contains(name);
    public string? Key { get => key; init => Set(ref key, value, nameof(Key)); }
    public string? Title { get => title; init => Set(ref title, value, nameof(Title)); }
    public string? Kind { get => kind; init => Set(ref kind, value, nameof(Kind)); }
    public string? Status { get => status; init => Set(ref status, value, nameof(Status)); }
    public bool? DateOnly { get => dateOnly; init => Set(ref dateOnly, value, nameof(DateOnly)); }
    public string? LocalDate { get => localDate; init => Set(ref localDate, value, nameof(LocalDate)); }
    public string? StartsAtUtc { get => startsAtUtc; init => Set(ref startsAtUtc, value, nameof(StartsAtUtc)); }
    public string? EndsAtUtc { get => endsAtUtc; init => Set(ref endsAtUtc, value, nameof(EndsAtUtc)); }
    public string? TimeZone { get => timeZone; init => Set(ref timeZone, value, nameof(TimeZone)); }
    public int? Position { get => position; init => Set(ref position, value, nameof(Position)); }
    public long? Revision { get => revision; init => Set(ref revision, value, nameof(Revision)); }
    public string? IdempotencyKey { get => idempotencyKey; init => Set(ref idempotencyKey, value, nameof(IdempotencyKey)); }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

internal static class ItineraryEditor
{
    private static readonly Regex Key = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Kind = new("^[a-z][a-z0-9_-]{0,39}$", RegexOptions.CultureInvariant);
    private static readonly Regex CommandKey = new("^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant);
    private static readonly Regex PrivateText = new(@"\b(?:booking|reservation|confirmation|ticket)[ _-]*(?:ref(?:erence)?|number|code|no\b\.?)\s*[:#=]?\s*[A-Za-z0-9-]{3,}\b|\b(?:booking|reservation|confirmation|ticket)(?:\s*[:#=]\s*[A-Za-z0-9-]{3,}|(?:\s*[-_.]\s*|\s+)(?=[A-Za-z0-9-]*[0-9]|(?-i:[A-Z]{4,})\b)[A-Za-z0-9-]{3,})\b|\b(?:PNR|record[\s_-]+locator)(?:[\s_-]*[:#=][\s_-]*|[\s_-]+)[A-Za-z0-9-]{3,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Manual = "manual";

    internal static async Task<IResult> Read(string trip, string entry, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Access(trip, context, data, token) is null || !Key.IsMatch(entry)) return Http.Error(Http.NotFound);
        var row = (await data.Query(ImportSql.ItineraryEntry, [trip, entry, entry, entry], token)).First;
        return row is { } current ? Http.Json(TripImport.ItineraryView(current, Clock(context))) : Http.Error(Http.NotFound);
    }

    internal static async Task<IResult> Create(string trip, ItineraryRequest request, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        var role = await Access(trip, context, data, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied();
        if (request.Extra is { Count: > 0 }) return Invalid("Only safe itinerary fields are supported; booking and private references are not accepted.");
        if (request.Key is not null && !Key.IsMatch(request.Key) || request.Has(nameof(request.Key)) && request.Key is null ||
            request.Has(nameof(request.Revision)) && request.Revision is not null && request.Revision != 1 ||
            request.IdempotencyKey is not null && !CommandKey.IsMatch(request.IdempotencyKey) ||
            PrivateIdentifier(request.Key) || PrivateIdentifier(request.IdempotencyKey)) return Invalid("An itinerary key, revision or idempotency key is invalid.");
        var actor = Http.Principal(context).UserId;
        var key = request.IdempotencyKey ?? TokenService.NewId();
        var prior = await Prior(trip, actor, key, data, token);
        var fingerprint = Fingerprint("create", null, request);
        if (prior is { } existing) return await Replay(existing, fingerprint, trip, context, data, token);
        var fields = Normalize(request, null);
        if (fields is null) return Invalid("Provide a safe title, a valid date or timestamp, time zone and nonnegative position; booking references are not accepted.");
        if (fields.Status == "confirmed") return Invalid("A confirmed itinerary entry requires a confirmed, fresh source; manual entries remain unverified.");
        var entries = (await data.Query(ImportSql.Itinerary, [trip], token)).Rows;
        if (!request.Has(nameof(request.Position))) fields.Position = entries.Count == 0 ? 0 : (int)Math.Min(int.MaxValue, entries.Max(row => row.Number("position")) + 1);
        var entry = TokenService.NewId();
        var entryKey = request.Key ?? TokenService.NewId();
        if (entries.Any(row => row.Text("key") == entryKey || row.Text("id") == entryKey || row.Text("key") == entry)) return Http.Error(Http.Conflict);
        var source = ManualId(trip);
        var row = (await data.Query(ImportSql.ItineraryCreate, [TokenService.NewId(), trip, actor, key, fingerprint, entry, entryKey, source,
            JsonSerializer.Serialize(fields, Json), Http.Stamp(Clock(context).GetUtcNow()), trip, actor, trip, entry, entryKey, entryKey, entry, trip, actor, key], token)).First;
        if (row is null)
        {
            var raced = await Prior(trip, actor, key, data, token);
            if (raced is { } winner) return await Replay(winner, fingerprint, trip, context, data, token);
            return Http.Error(await Access(trip, context, data, token) is null ? Http.NotFound : Http.Conflict);
        }
        return await Saved(row.Value, trip, context, data, token, 201);
    }

    internal static async Task<IResult> Edit(string trip, string entry, ItineraryRequest request, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        var role = await Access(trip, context, data, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied();
        if (!Key.IsMatch(entry)) return Http.Error(Http.NotFound);
        var current = (await data.Query(ImportSql.ItineraryEntry, [trip, entry, entry, entry], token)).First;
        if (current is null) return Http.Error(Http.NotFound);
        var row = current.Value;
        if (request.Extra is { Count: > 0 }) return Invalid("Only safe itinerary fields are supported; booking and private references are not accepted.");
        if (request.Revision is null or < 1 || request.IdempotencyKey is not null && !CommandKey.IsMatch(request.IdempotencyKey) ||
            request.Has(nameof(request.Key)) && request.Key != row.Text("key") || PrivateIdentifier(request.IdempotencyKey) ||
            PrivateIdentifier(request.Key)) return Invalid("A current revision and valid itinerary key or idempotency key are required.");
        var actor = Http.Principal(context).UserId;
        var key = request.IdempotencyKey ?? TokenService.NewId();
        var fingerprint = Fingerprint("edit", row.Text("id"), request);
        var prior = await Prior(trip, actor, key, data, token);
        if (prior is { } existing) return await Replay(existing, fingerprint, trip, context, data, token);
        if (row.Number("revision") != request.Revision) return Conflict(request.Revision.Value, row.Number("revision"));
        var fields = Normalize(request, row);
        if (fields is null) return Invalid("Provide a safe title, a valid date or timestamp, time zone and nonnegative position; booking references are not accepted.");
        var explicitConfirmation = request.Has(nameof(request.Status)) && request.Status == "confirmed";
        if (explicitConfirmation &&
            TripImport.ItineraryView(row, Clock(context)).SourceStatus != "confirmed")
            return Invalid("A confirmed itinerary entry requires a confirmed, fresh source; manual entries remain unverified.");
        if (fields.Status == "confirmed" && !explicitConfirmation) fields.PreserveConfirmed = true;
        var result = (await data.Query(ImportSql.ItineraryEdit, [TokenService.NewId(), trip, actor, key, fingerprint, row.Text("id"), row.Text("key"),
            request.Revision, JsonSerializer.Serialize(fields, Json), Http.Stamp(Clock(context).GetUtcNow()), trip, actor, trip, row.Text("id"),
            request.Revision, trip, actor, key], token)).First;
        if (result is null)
        {
            var raced = await Prior(trip, actor, key, data, token);
            if (raced is { } winner) return await Replay(winner, fingerprint, trip, context, data, token);
            var latest = (await data.Query(ImportSql.ItineraryEntry, [trip, row.Text("id"), row.Text("key"), row.Text("id")], token)).First;
            if (latest is null) return Http.Error(await Access(trip, context, data, token) is null ? Http.NotFound : Http.Conflict);
            if (explicitConfirmation && latest.Value.Number("revision") == request.Revision &&
                TripImport.ItineraryView(latest.Value, Clock(context)).SourceStatus != "confirmed")
                return Invalid("A confirmed itinerary entry requires a confirmed, fresh source; manual entries remain unverified.");
            return Conflict(request.Revision.Value, latest.Value.Number("revision"));
        }
        return await Saved(result.Value, trip, context, data, token);
    }

    private static Fields? Normalize(ItineraryRequest request, JsonElement? current)
    {
        var title = request.Has(nameof(request.Title)) ? request.Title : current?.Text("title");
        var kind = request.Has(nameof(request.Kind)) ? request.Kind : current?.Text("kind") ?? "activity";
        var status = request.Has(nameof(request.Status)) ? request.Status : current?.Text("status") ?? "unverified";
        var dateOnly = request.Has(nameof(request.DateOnly)) ? request.DateOnly : current?.Boolean("date_only");
        if (dateOnly is null) dateOnly = request.Has(nameof(request.LocalDate)) && request.LocalDate is not null && request.StartsAtUtc is null;
        if (request.Has(nameof(request.LocalDate)) && request.LocalDate is not null && request.Has(nameof(request.StartsAtUtc)) &&
            request.StartsAtUtc is null && !request.Has(nameof(request.DateOnly))) dateOnly = true;
        var date = request.Has(nameof(request.LocalDate)) ? request.LocalDate : current?.OptionalText("local_date");
        var start = request.Has(nameof(request.StartsAtUtc)) ? request.StartsAtUtc : current?.OptionalText("starts_at_utc");
        var end = request.Has(nameof(request.EndsAtUtc)) ? request.EndsAtUtc : current?.OptionalText("ends_at_utc");
        var zone = request.Has(nameof(request.TimeZone)) ? request.TimeZone : current?.OptionalText("time_zone");
        var preserveLocalDate = current is { } existing && zone is not null &&
            existing.OptionalText("starts_at_utc") is not null && existing.OptionalText("local_date") is not null &&
            !request.Has(nameof(request.StartsAtUtc)) &&
            !request.Has(nameof(request.LocalDate)) && !request.Has(nameof(request.DateOnly)) &&
            (existing.OptionalText("source_time_zone") == zone && !ValidZone(zone) && !request.Has(nameof(request.TimeZone)) ||
                existing.OptionalText("source_time_zone") is not null && existing.OptionalText("time_zone") == zone);
        var position = request.Has(nameof(request.Position)) ? request.Position : current is { } row ? (int)row.Number("position") : 0;
        if (title is null || title.Trim().Length is < 1 or > 160 || title.Any(char.IsControl) || PrivateIdentifier(title) ||
            kind is null || !Kind.IsMatch(kind) || PrivateIdentifier(kind) ||
            status is not ("confirmed" or "optional" or "unverified" or "conflicted") ||
            position is null or < 0 || zone is not null && (zone.Length is < 1 or > 100 || !ValidZone(zone) && !preserveLocalDate)) return null;
        if (dateOnly == true)
        {
            if (request.Has(nameof(request.DateOnly)) && request.DateOnly == true && current is not null && !current.Value.Boolean("date_only"))
            {
                if (!request.Has(nameof(request.StartsAtUtc))) start = null;
                if (!request.Has(nameof(request.EndsAtUtc))) end = null;
                if (!request.Has(nameof(request.LocalDate)) && date is null && current.Value.OptionalText("starts_at_utc") is { } oldStart &&
                    zone is not null) date = TripImport.LocalDate(TripImport.ToUtc(oldStart), zone);
            }
            if (date is null || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                start is not null || end is not null) return null;
        }
        else
        {
            if (request.Has(nameof(request.DateOnly)) && request.DateOnly == false && current is not null && current.Value.Boolean("date_only") &&
                !request.Has(nameof(request.LocalDate))) date = null;
            if (!preserveLocalDate && (request.Has(nameof(request.StartsAtUtc)) || request.Has(nameof(request.TimeZone))) && !request.Has(nameof(request.LocalDate))) date = null;
            if (start is null || start.Length > 64 || !Timestamp(start) || end is not null && (end.Length > 64 || !Timestamp(end)) || zone is null) return null;
            var starts = TripImport.ToUtc(start);
            if (end is not null && TripImport.ToUtc(end) < starts) return null;
            var local = preserveLocalDate ? date : TripImport.LocalDate(starts, zone);
            if (preserveLocalDate && (local is null || !DateOnly.TryParseExact(local, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))) return null;
            if (date is not null && date != local) return null;
            date = local;
            var fractional = start.Contains('.') || end?.Contains('.') == true;
            start = Stamp(starts, fractional);
            end = end is null ? null : Stamp(TripImport.ToUtc(end), fractional);
        }
        return new(title.Trim(), kind, status, dateOnly == true, date, start, end, zone, position.Value);
    }

    private static bool ValidZone(string zone)
    {
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(zone); return true; }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    private static bool Timestamp(string value)
    {
        try { _ = TripImport.ToUtc(value); return true; } catch (FormatException) { return false; }
    }

    private static bool PrivateIdentifier(string? value) => value is not null && (PrivateText.IsMatch(value) ||
        PrivateText.IsMatch(value.Replace('-', ' ').Replace('_', ' ')));

    private static string Stamp(DateTimeOffset value, bool fractional = false) => value.UtcDateTime.ToString(!fractional && value.Ticks % TimeSpan.TicksPerSecond == 0 ?
        "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string Fingerprint(string operation, string? entry, ItineraryRequest request) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            operation, entry, request.Key, request.Title, request.Kind, request.Status, request.DateOnly, request.LocalDate, request.StartsAtUtc,
            request.EndsAtUtc, request.TimeZone, request.Position, request.Revision,
            fields = new[] { nameof(request.Key), nameof(request.Title), nameof(request.Kind), nameof(request.Status), nameof(request.DateOnly),
                nameof(request.LocalDate), nameof(request.StartsAtUtc), nameof(request.EndsAtUtc), nameof(request.TimeZone), nameof(request.Position), nameof(request.Revision) }
                .Where(request.Has).ToArray()
        }, Json)))).ToLowerInvariant();

    private static string ManualId(string trip) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(trip + ":" + Manual)).AsSpan(0, 16)).ToString("D");
    private static TimeProvider Clock(HttpContext context) => context.RequestServices.GetRequiredService<TimeProvider>();
    private static async Task<string?> Access(string trip, HttpContext context, IWorkerGateway data, CancellationToken token) =>
        Guid.TryParseExact(trip, "D", out _) ? (await data.Query(Sql.Member, [trip, Http.Principal(context).UserId], token)).First?.Text("role") : null;
    private static IResult Denied()
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "trip.itinerary.edit"));
        return Http.Error(Http.Forbidden);
    }
    private static IResult Invalid(string message) => Http.Error(new ApiError(400, "invalid_itinerary", message));
    private static IResult Conflict(long expected, long current) => Results.Json(new
    {
        error = new { code = "conflict", message = "The itinerary revision changed. Refresh and explicitly retry with the current revision." },
        expectedRevision = expected, currentRevision = current
    }, statusCode: 409);
    private static async Task<JsonElement?> Prior(string trip, string actor, string key, IWorkerGateway data, CancellationToken token) =>
        (await data.Query(ImportSql.ItineraryCommand, [trip, actor, key], token)).First;
    private static async Task<IResult> Replay(JsonElement prior, string fingerprint, string trip, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (prior.Text("fingerprint") != fingerprint) return Http.Error(Http.Conflict);
        return await Saved(prior, trip, context, data, token);
    }
    private static async Task<IResult> Saved(JsonElement command, string trip, HttpContext context, IWorkerGateway data, CancellationToken token, int status = 200)
    {
        var entry = command.Text("entry_id");
        var row = (await data.Query(ImportSql.ItineraryEntry, [trip, entry, entry, entry], token)).First;
        return row is { } current ? Http.Json(TripImport.ItineraryView(current, Clock(context)), status) : Http.Error(Http.NotFound);
    }

    private sealed record Fields(string Title, string Kind, string Status, bool DateOnly, string? LocalDate, string? StartsAtUtc, string? EndsAtUtc,
        string? TimeZone, int Position)
    {
        public int Position { get; set; } = Position;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? PreserveConfirmed { get; set; }
    }
}
