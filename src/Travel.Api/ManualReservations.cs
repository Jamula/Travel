using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

public static class ManualReservations
{
    internal const string SourceKey = "manual-reservation";
    internal const string SourceReference = "manual:reservation";
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Private = new(@"\b(?:passport|booking[_ -]*(?:reference|number|code)|confirmation[_ -]*(?:number|code)|record[_ -]*locator|private[_ -]*document)\b|\b(?:confirmation|pnr|(?:booking|reservation|ticket)[_ -]*(?:ref(?:erence)?|number|code))\s*[:=]\s*\S+|\b(?:passenger|traveler|traveller)[_ -]+(?:name|data|information|details|first[_ -]+name|last[_ -]+name|full[_ -]+name|dob|date[_ -]+of[_ -]+birth|passport)\b|\b(?:password|secret|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|session[_ -]?token|private[_ -]?token|bearer|authorization|booking[_ -]?(?:reference|number|code)|private[_ -]?document)\s*[:=]\s*\S+|\bBearer\s+\S+|https?://[^/\s:@]+:[^/\s@]+@|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}|\b\d{3}[-. ]\d{3}[-. ]\d{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ReferenceShape = new(@"\b(?:booking|reservation|confirmation|ticket)[ _-]*(?:ref(?:erence)?|number|code|no\b\.?)\s*[:#=]?\s*[A-Za-z0-9-]{3,}\b|\b(?:booking|reservation|confirmation|ticket)(?:\s*[:#=]\s*[A-Za-z0-9-]{3,}|(?:\s*[-_.]\s*|\s+)(?=[A-Za-z0-9-]*[0-9]|(?-i:[A-Z]{4,})\b)[A-Za-z0-9-]{3,})\b|\b(?:PNR|record[\s_-]+locator)(?:[\s_-]*[:#=][\s_-]*|[\s_-]+)[A-Za-z0-9-]{3,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static RouteGroupBuilder MapManualReservations(this RouteGroupBuilder api)
    {
        api.MapGet("/trips/{tripId}/reservation-editor", (string tripId, HttpContext context, IWorkerGateway data,
            CancellationToken token) => List(tripId, context, data, token))
            .WithMetadata(new OperationName("trip.reservation.editor"));
        api.MapPost("/trips/{tripId}/reservations", (string tripId, ManualReservationRequest body, HttpContext context,
            IWorkerGateway data, CancellationToken token) => Change(tripId, null, body, context, data, token))
            .WithMetadata(new OperationName("trip.reservation.create"));
        api.MapPatch("/trips/{tripId}/reservations/{key}", (string tripId, string key, ManualReservationRequest body, HttpContext context,
            IWorkerGateway data, CancellationToken token) => Change(tripId, key, body, context, data, token))
            .WithMetadata(new OperationName("trip.reservation.edit"));
        api.MapGet("/trips/{tripId}/reservations/{key}", (string tripId, string key, HttpContext context,
            IWorkerGateway data, CancellationToken token) => Read(tripId, key, context, data, token))
            .WithMetadata(new OperationName("trip.reservation.read"));
        return api;
    }

    internal static async Task<IResult> List(string tripId, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Role(tripId, context, data, token) is null) return Http.Error(Http.NotFound);
        var rows = (await data.Query(ManualReservationSql.List, [tripId], token)).Rows;
        var conflicts = (await data.Query(ImportSql.Conflicts, [tripId], token)).Rows.Select(row => new
        {
            id = row.Text("id"), targetType = row.Text("target_type"), targetId = row.Text("target_id"),
            sourceId = row.Text("source_id"), otherSourceId = row.Text("other_source_id"), detail = row.Text("detail")
        }).ToArray();
        return Http.Json(new { reservations = rows.Select(row => View(row, context)).ToArray(), conflicts });
    }

    private static async Task<IResult> Read(string tripId, string key, HttpContext context, IWorkerGateway data, CancellationToken token)
    {
        if (await Role(tripId, context, data, token) is null || !KeyPattern.IsMatch(key)) return Http.Error(Http.NotFound);
        var row = (await data.Query(ManualReservationSql.Read, [tripId, key], token)).First;
        return row is { } current ? Http.Json(View(current, context)) : Http.Error(Http.NotFound);
    }

    private static async Task<IResult> Change(string tripId, string? key, ManualReservationRequest body, HttpContext context,
        IWorkerGateway data, CancellationToken token)
    {
        var role = await Role(tripId, context, data, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") { Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "reservation")); return Http.Error(Http.Forbidden); }
        var create = key is null;
        if (create && body.Key is not null) return Http.Error(Http.Invalid);
        if (!TryToken(body.IdempotencyKey, context, out var commandKey)) return Http.Error(Http.Invalid);
        if (!create && (body.IdempotencyKey is not null || context.Request.Headers.ContainsKey("Idempotency-Key") ||
            context.Request.Headers.ContainsKey("X-Idempotency-Key"))) return Http.Error(Http.Invalid);
        if (create) key = "manual-" + Guid.NewGuid().ToString("N")[..12];
        if (!KeyPattern.IsMatch(key!) || body.Extra is { Count: > 0 } ||
            !Text(body.Title, 120) || !Text(body.Category, 40) || body.Status is not (null or "optional" or "unverified") ||
            body.Revision is < 1 || !create && body.Revision is null || !Times(body.StartsAtUtc, body.EndsAtUtc, body.TimeZone))
            return Http.Error(Http.Invalid);
        if (create && body.Revision is not (null or 1)) return Http.Error(Http.Invalid);
        var actor = Http.Principal(context).UserId;
        var fingerprint = create ? Fingerprint(body) : null;
        if (create)
        {
            var prior = (await data.Query(ManualReservationSql.CreateCommand, [tripId, actor, commandKey], token)).First;
            if (prior is { } committed) return Replay(committed, fingerprint!);
        }
        var current = (await data.Query(ManualReservationSql.Read, [tripId, key!], token)).First;
        if (create && current is not null) return Http.Error(Http.Conflict);
        if (!create && current is null) return Http.Error(Http.NotFound);
        if (!create && body.Status is not null && current!.Value.OptionalText("source_key") != SourceKey &&
            body.Status != current.Value.Text("status") && (current.Value.Text("status") != "confirmed" || body.Status != "unverified")) return Http.Error(Http.Invalid);
        if (body.Key is not null && body.Key != key) return Http.Error(Http.Invalid);
        var id = current?.Text("id") ?? TokenService.NewId();
        var revision = current is { } existing ? existing.Number("revision") : 0;
        if (!create && revision != body.Revision) return Http.Error(Http.Conflict);
        var expected = create ? 0 : revision;
        var source = SourceId(tripId);
        var status = body.Status ?? (create ? "unverified" : null);
        var now = Http.Stamp(context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());
        if (create)
        {
            var sourceRow = (await data.Query(ImportSql.Source, [tripId, SourceKey], token)).First;
            var snapshot = JsonSerializer.SerializeToElement(View(JsonSerializer.SerializeToElement(new
            {
                id, key, title = body.Title!.Trim(), category = body.Category!.Trim(), status, source_id = source, source_reference = SourceReference,
                source_key = SourceKey, source_status = sourceRow?.OptionalText("status") ?? "unverified",
                source_checked_at = sourceRow?.OptionalText("checked_at"), source_url = sourceRow?.OptionalText("url"),
                source_stale = sourceRow?.GetProperty("freshness_stale"), source_max_age_seconds = sourceRow?.GetProperty("freshness_max_age_seconds"),
                starts_at_utc = Utc(body.StartsAtUtc), ends_at_utc = Utc(body.EndsAtUtc), time_zone = body.TimeZone, revision = 1
            }), context), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var command = await data.Query(ManualReservationSql.Create, [TokenService.NewId(), tripId, actor, commandKey, fingerprint,
                snapshot.GetRawText(), now, tripId, actor, tripId, key, tripId, actor, commandKey], token);
            if (command.First is not null) return Http.Json(snapshot, 201);
            var raced = (await data.Query(ManualReservationSql.CreateCommand, [tripId, actor, commandKey], token)).First;
            return raced is { } winner ? Replay(winner, fingerprint!) : Http.Error(Http.Conflict);
        }
        var edit = await data.Query(ManualReservationSql.Command, [TokenService.NewId(), "edit", tripId,
            actor, id, key, body.Title!.Trim(), body.Category!.Trim(), status, Utc(body.StartsAtUtc),
            Utc(body.EndsAtUtc), body.TimeZone, source, expected, now, tripId, actor, "edit",
            tripId, key, "edit", tripId, key, expected], token);
        if (edit.First is null) return Http.Error(Http.Conflict);
        var updated = (await data.Query(ManualReservationSql.Read, [tripId, key!], token)).First;
        return updated is { } result ? Http.Json(View(result, context)) : Http.Error(Http.NotFound);
    }

    private static bool TryToken(string? body, HttpContext context, out string key)
    {
        var header = context.Request.Headers["Idempotency-Key"];
        if (header.Count == 0) header = context.Request.Headers["X-Idempotency-Key"];
        key = header.Count > 0 ? header.ToString() : body ?? TokenService.NewId();
        return header.Count <= 1 && (header.Count == 0 || body is null || body == key) &&
            Regex.IsMatch(key, "^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant) && !PrivateIdentifier(key);
    }

    private static string Fingerprint(ManualReservationRequest body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            title = body.Title!.Trim(), category = body.Category!.Trim(), status = body.Status ?? "unverified",
            startsAtUtc = Utc(body.StartsAtUtc), endsAtUtc = Utc(body.EndsAtUtc), timeZone = body.TimeZone, revision = 1
        })))).ToLowerInvariant();

    private static IResult Replay(JsonElement command, string fingerprint) =>
        command.Text("fingerprint") == fingerprint ? Http.Json(JsonSerializer.Deserialize<JsonElement>(command.Text("result")), 201) : Http.Error(Http.Conflict);

    private static async Task<string?> Role(string trip, HttpContext context, IWorkerGateway data, CancellationToken token) =>
        Guid.TryParseExact(trip, "D", out _) ? (await data.Query(Sql.Member, [trip, Http.Principal(context).UserId], token)).First?.Text("role") : null;

    private static object View(JsonElement row, HttpContext context)
    {
        var source = row.Text("source_status");
        var checkedAt = row.OptionalText("source_checked_at");
        var freshness = ReliabilityService.SourceState(source, checkedAt, row, "source_stale", "source_max_age_seconds",
            context.RequestServices.GetRequiredService<TimeProvider>());
        var key = row.OptionalText("source_key");
        var revision = row.Number("revision");
        var original = revision > 1 && key != SourceKey ? new
        {
            title = row.OptionalText("original_title"), category = row.OptionalText("original_category"), status = row.OptionalText("original_status"),
            startsAtUtc = row.OptionalText("original_starts_at_utc"), endsAtUtc = row.OptionalText("original_ends_at_utc"), timeZone = row.OptionalText("original_time_zone")
        } : null;
        var status = row.Text("status");
        var confirmed = status == "confirmed" && revision == 1 && freshness.Status == "confirmed";
        return new
        {
            id = row.Text("id"), key = row.Text("key"), title = row.Text("title"), category = row.Text("category"),
            status = status == "confirmed" && revision > 1 ? "unverified" : status, sourceId = row.Text("source_id"),
            sourceReference = row.Text("source_reference"), sourceStatus = freshness.Status, sourceCheckedAt = checkedAt,
            sourceStale = freshness.Stale, sourceUrl = SafeSourceUrl(row.OptionalText("source_url")), startsAtUtc = row.OptionalText("starts_at_utc"),
            endsAtUtc = row.OptionalText("ends_at_utc"), timeZone = row.OptionalText("time_zone"), revision,
            editableStatus = key == SourceKey, confirmed, original
        };
    }

    internal static string SourceId(string trip) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(trip + ":" + SourceKey)).AsSpan(0, 16)).ToString("D");
    internal static string? SafeSourceUrl(string? value) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        Uri.CheckHostName(uri.Host) == UriHostNameType.Dns && !PrivateSourcePath(Uri.UnescapeDataString(uri.AbsolutePath))
            ? uri.AbsoluteUri : null;
    // A percent escape that survives one decode could hide an identifier from the patterns.
    private static bool PrivateSourcePath(string path) => Regex.IsMatch(path, "%[0-9A-Fa-f]{2}") ||
        PrivateIdentifier(path) || PrivateIdentifier(path.Replace('/', ' '));
    private static bool PrivateIdentifier(string? value) => value is not null && (Private.IsMatch(value) ||
        ReferenceShape.IsMatch(value) || ReferenceShape.IsMatch(value.Replace('-', ' ').Replace('_', ' ')));
    private static bool Text(string? value, int max) => value is not null && value.Trim().Length is >= 1 && value.Trim().Length <= max && !PrivateIdentifier(value);
    private static bool Times(string? starts, string? ends, string? zone)
    {
        if (starts is null) return ends is null && zone is null;
        if (zone is null || zone.Length > 100) return false;
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(zone);
            var start = TripImport.ToUtc(starts);
            return ends is null || TripImport.ToUtc(ends) >= start;
        }
        catch (Exception exception) when (exception is FormatException or InvalidTimeZoneException or TimeZoneNotFoundException) { return false; }
    }
    private static string? Utc(string? value)
    {
        if (value is null) return null;
        var utc = TripImport.ToUtc(value);
        return utc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }
}

public sealed record ManualReservationRequest(string? Title, string? Category, string? Key = null, string? Status = null,
    string? StartsAtUtc = null, string? EndsAtUtc = null, string? TimeZone = null, long? Revision = null, string? IdempotencyKey = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
