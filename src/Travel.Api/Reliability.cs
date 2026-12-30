using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Travel.Api.Data;

namespace Travel.Api;

public static class Reliability
{
    public static IServiceCollection AddReliability(this IServiceCollection services)
    {
        services.TryAddSingleton<ITravelNotificationDelivery, UnavailableTravelNotificationDelivery>();
        services.AddScoped<ReliabilityService>();
        return services;
    }

    public static IEndpointRouteBuilder MapReliability(this IEndpointRouteBuilder routes)
    {
        var api = routes is RouteGroupBuilder ? routes : routes.MapGroup("/api/v1");
        api.MapGet("/trips/{tripId}/reminders", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Reminders(tripId, context, token)).WithMetadata(new OperationName("reminder.list"));
        api.MapPost("/trips/{tripId}/reminders", (string tripId, ReminderRequest body, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Schedule(tripId, body, context, token)).WithMetadata(new OperationName("reminder.schedule"));
        api.MapGet("/trips/{tripId}/reminders/{reminderId}", (string tripId, string reminderId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Reminder(tripId, reminderId, context, token)).WithMetadata(new OperationName("reminder.read"));
        api.MapPost("/trips/{tripId}/reminders/dispatch", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Dispatch(tripId, context, token)).WithMetadata(new OperationName("reminder.dispatch"));
        api.MapPost("/trips/{tripId}/reminders/{reminderId}/retry", async (string tripId, string reminderId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            await service.Retry(tripId, reminderId, await ReadOptional<ReminderRetry>(context, token), context, token)).WithMetadata(new OperationName("reminder.retry"));
        api.MapGet("/trips/{tripId}/freshness", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Sources(tripId, context, token)).WithMetadata(new OperationName("freshness.list"));
        api.MapGet("/trips/{tripId}/freshness/{key}", (string tripId, string key, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Source(tripId, key, context, token)).WithMetadata(new OperationName("freshness.read"));
        api.MapPatch("/trips/{tripId}/freshness/{key}", (string tripId, string key, FreshnessRequest body, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Freshness(tripId, key, body, context, token)).WithMetadata(new OperationName("freshness.update"));
        api.MapPost("/trips/{tripId}/memories", (string tripId, ArchiveEntryRequest body, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.AddEntry(tripId, body, "memory", context, token)).WithMetadata(new OperationName("archive.memory.create"));
        api.MapPost("/trips/{tripId}/lessons", (string tripId, ArchiveEntryRequest body, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.AddEntry(tripId, body, "lesson", context, token)).WithMetadata(new OperationName("archive.lesson.create"));
        api.MapGet("/trips/{tripId}/memories", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Entries(tripId, "memory", false, context, token)).WithMetadata(new OperationName("archive.memories"));
        api.MapGet("/trips/{tripId}/lessons", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Entries(tripId, "lesson", false, context, token)).WithMetadata(new OperationName("archive.lessons"));
        api.MapGet("/trips/{tripId}/archive", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Archive(tripId, context, token)).WithMetadata(new OperationName("archive.read"));
        api.MapGet("/trips/{tripId}/archive/export", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Export(tripId, context, token)).WithMetadata(new OperationName("archive.export"));
        api.MapPost("/trips/{tripId}/archive/restore", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Restore(tripId, context, token)).WithMetadata(new OperationName("archive.restore"));
        api.MapGet("/trips/{tripId}/archive/memories", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Entries(tripId, "memory", true, context, token)).WithMetadata(new OperationName("archive.memories"));
        api.MapGet("/trips/{tripId}/archive/lessons", (string tripId, HttpContext context, ReliabilityService service, CancellationToken token) =>
            service.Entries(tripId, "lesson", true, context, token)).WithMetadata(new OperationName("archive.lessons"));
        return routes;
    }

    private static async Task<T?> ReadOptional<T>(HttpContext context, CancellationToken token) =>
        context.Request.ContentLength is null or 0 && !context.Request.Headers.ContainsKey("Transfer-Encoding") ? default :
        await context.Request.ReadFromJsonAsync<T>(token);
}

/// <summary>Travel owns notification delivery and retry policy. Re-submission must use the same key and may return Accepted for a replay.</summary>
public interface ITravelNotificationDelivery
{
    Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token);
}

public sealed record TravelNotificationRequest(string TripId, string ReminderId, string IdempotencyKey, string Kind, string Message, DateTimeOffset DueAt);
public sealed record TravelNotificationResult(TravelNotificationStatus Status);
public enum TravelNotificationStatus { Accepted, Unavailable, Rejected, Timeout, Failed }
public sealed class TravelNotificationException : Exception;

public sealed class UnavailableTravelNotificationDelivery : ITravelNotificationDelivery
{
    public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) =>
        Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Unavailable));
}

public sealed record ReminderRequest(string? Key, string? Kind, string? Message, string? DueAt, string? SourceKey = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record ReminderRetry(long? Attempt = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record FreshnessRequest(bool? Stale = null, int? MaxAgeSeconds = null, string? CheckedAt = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record ArchiveEntryRequest(string? Title, string? Body)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

internal sealed record SourceFreshness(string? Key, string Status, bool Confirmed, bool Stale, string? CheckedAt, string? LastVerifiedAt, int? MaxAgeSeconds, OfficialLink OfficialLink);
internal sealed record OfficialLink(string? Url, string Status, bool Confirmed, string Provenance);

public sealed class ReliabilityService(IWorkerGateway data, TimeProvider clock, ITravelNotificationDelivery notifications)
{
    private static readonly Regex Key = new("^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant);
    private static readonly Regex Kind = new("^[a-z][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex Secret = new(@"\b(?:password|secret|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|session[_ -]?token|private[_ -]?token|bearer|authorization|booking[_ -]?(?:reference|number|code)|private[_ -]?document)\s*[:=]\s*\S+|\bBearer\s+\S+|https?://[^/\s:@]+:[^/\s@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Counter<long> RemindersCount = Observability.Meter.CreateCounter<long>("travel.reminder.count");
    private static readonly Counter<long> FreshnessCount = Observability.Meter.CreateCounter<long>("travel.freshness.count");
    private static readonly Counter<long> ArchiveCount = Observability.Meter.CreateCounter<long>("travel.archive.count");
    private const int DispatchLimit = 100;
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);
    private string Now => Http.Stamp(clock.GetUtcNow());

    public async Task<IResult> Reminders(string tripId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M07Sql.Reminders, [tripId], token);
        return Http.Json(new { reminders = await ReminderViews(rows.Rows, token) });
    }

    public async Task<IResult> Reminder(string tripId, string reminderId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        if (!Id(reminderId)) return Http.Error(Http.NotFound);
        var row = (await data.Query(M07Sql.Reminder, [tripId, reminderId], token)).First;
        return row is { } value ? Http.Json(await ReminderView(value, token)) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Schedule(string tripId, ReminderRequest body, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("reminder.schedule");
        if (body.Extra is { Count: > 0 } || body.Key is null || !Key.IsMatch(body.Key) || body.Kind is null || !Kind.IsMatch(body.Kind) ||
            !Text(body.Message, 500) || !Timestamp(body.DueAt, out var due) || body.SourceKey is not null && !Key.IsMatch(body.SourceKey)) return Http.Error(Http.Invalid);
        var existing = (await data.Query(M07Sql.ReminderByKey, [tripId, body.Key], token)).First;
        if (existing is { } prior) return await Match(prior, body, due, token) ? Http.Json(await ReminderView(prior, token, preserveCommitted: true)) : Http.Error(Http.Conflict);
        var source = body.SourceKey is null ? null : (await data.Query(M07Sql.Source, [tripId, body.SourceKey], token)).First;
        if (body.SourceKey is not null && source is null) return Http.Error(Http.NotFound);
        var id = TokenService.NewId();
        var now = Now;
        var args = new object?[] { id, tripId, body.Key, body.Kind, body.Message!.Trim(), Stamp(due), DeliveryKey(id), now, now,
            tripId, Actor(context), tripId, body.Key };
        var row = (await data.Query(body.SourceKey is null ? M07Sql.Schedule : M07Sql.ScheduleWithSource,
            body.SourceKey is null ? args : [.. args, body.SourceKey], token)).First;
        if (row is { } created)
        {
            Record(RemindersCount, "schedule", "ok");
            return Http.Json(body.SourceKey is null ? ReminderView(created, null, Freshness(null, null, clock)) :
                ReminderView(created, body.SourceKey, Freshness(source, body.SourceKey, clock)), 201);
        }
        var winner = (await data.Query(M07Sql.ReminderByKey, [tripId, body.Key], token)).First;
        if (winner is { } raced) return await Match(raced, body, due, token) ? Http.Json(await ReminderView(raced, token, preserveCommitted: true)) : Http.Error(Http.Conflict);
        return Http.Error(await Access(tripId, context, token) is null ? Http.NotFound : Http.Conflict);
    }

    public async Task<IResult> Dispatch(string tripId, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("reminder.dispatch");
        var result = await DispatchDueAsync(tripId, DispatchLimit, token);
        return Http.Json(new { reminders = await ReminderViews(result, token, preserveCommitted: true) });
    }

    /// <summary>For scheduling; call without an HTTP principal. It never polls or retries failed delivery automatically.</summary>
    public async Task<IReadOnlyList<JsonElement>> DispatchDueAsync(string? tripId, int limit, CancellationToken token)
    {
        if (limit is < 1 or > DispatchLimit || tripId is not null && !Id(tripId)) throw new ArgumentOutOfRangeException(nameof(limit), "Use 1-100 and a valid optional trip ID.");
        await RecoverInterrupted(tripId, token);
        var rows = await data.Query(M07Sql.Due, [Now, tripId, tripId, limit], token);
        var result = new List<JsonElement>();
        foreach (var row in rows.Rows)
        {
            var id = row.Text("id");
            var ownerTrip = row.Text("trip_id");
            var now = Now;
            var claimed = (await data.Query(M07Sql.ClaimDue, [now, now, now, id, ownerTrip, now], token)).First;
            if (claimed is { } attempt) result.Add(await Deliver(attempt, token));
        }
        return result;
    }

    public async Task<IResult> Retry(string tripId, string reminderId, ReminderRetry? body, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("reminder.retry");
        if (!Id(reminderId) || body?.Extra is { Count: > 0 } || body?.Attempt is < 1) return Http.Error(Http.Invalid);
        await RecoverInterrupted(tripId, token);
        var current = (await data.Query(M07Sql.Reminder, [tripId, reminderId], token)).First;
        if (current is null) return Http.Error(Http.NotFound);
        if (current.Value.Text("state") is "accepted" or "submitting" || current.Value.Text("state") == "failed" &&
            body?.Attempt is { } previous && previous != current.Value.Number("attempts"))
        {
            Record(RemindersCount, "retry", "duplicate");
            return Http.Json(await ReminderView(current.Value, token, preserveCommitted: true));
        }
        if (current.Value.Text("state") != "failed" || TripImport.ToUtc(current.Value.Text("due_at")) > clock.GetUtcNow()) return Http.Error(Http.Conflict);
        var now = Now;
        var claimed = (await data.Query(M07Sql.Retry, [now, now, now, reminderId, tripId, now, body?.Attempt, body?.Attempt, tripId, Actor(context)], token)).First;
        if (claimed is null)
        {
            var latest = (await data.Query(M07Sql.Reminder, [tripId, reminderId], token)).First;
            if (latest is { } raced && raced.Text("state") is "accepted" or "submitting" || latest is { } other && body?.Attempt is { } attempt && attempt != other.Number("attempts"))
            {
                Record(RemindersCount, "retry", "duplicate");
                return Http.Json(await ReminderView(latest.Value, token, preserveCommitted: true));
            }
            return Http.Error(Http.Conflict);
        }
        Record(RemindersCount, "retry", "attempted");
        return Http.Json(await ReminderView(await Deliver(claimed.Value, token), token, preserveCommitted: true));
    }

    public async Task<IResult> Sources(string tripId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M07Sql.Sources, [tripId], token);
        Record(FreshnessCount, "read", "ok");
        return Http.Json(new { sources = rows.Rows.Select(row => SourceView(row)).ToArray() });
    }

    public async Task<IResult> Source(string tripId, string key, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        if (key is null || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        var row = (await data.Query(M07Sql.Source, [tripId, key], token)).First;
        Record(FreshnessCount, "read", row is null ? "not_found" : "ok");
        return row is { } value ? Http.Json(SourceView(value)) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Freshness(string tripId, string key, FreshnessRequest body, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("freshness.update");
        if (key is null || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        var current = (await data.Query(M07Sql.Source, [tripId, key], token)).First;
        if (current is null) return Http.Error(Http.NotFound);
        if (body.Extra is { Count: > 0 } || body.Stale is null && body.MaxAgeSeconds is null && body.CheckedAt is null ||
            body.MaxAgeSeconds is < 1 or > 31536000 || body.CheckedAt is not null && (!Timestamp(body.CheckedAt, out _) ||
                TripImport.ToUtc(body.CheckedAt) > clock.GetUtcNow())) return Http.Error(Http.Invalid);
        var stale = body.Stale ?? (body.CheckedAt is not null ? false : current.Value.TryGetProperty("stale", out var old) &&
            old.ValueKind != JsonValueKind.Null && old.GetInt64() == 1);
        var age = body.MaxAgeSeconds ?? (current.Value.TryGetProperty("max_age_seconds", out var prior) && prior.ValueKind != JsonValueKind.Null ? prior.GetInt32() : (int?)null);
        var now = Now;
        var updated = (await data.Query(M07Sql.Freshness, [TokenService.NewId(), stale ? 1 : 0, age,
            body.CheckedAt is null ? null : Stamp(TripImport.ToUtc(body.CheckedAt)), now, tripId, key, Actor(context)], token)).First;
        if (updated is null) return Http.Error(Http.Conflict);
        var row = (await data.Query(M07Sql.Source, [tripId, key], token)).First;
        Record(FreshnessCount, "update", "ok");
        return row is { } value ? Http.Json(SourceView(value)) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> AddEntry(string tripId, ArchiveEntryRequest body, string kind, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied("archive.entry.create");
        if (body.Extra is { Count: > 0 } || !Text(body.Title, 120) || !Text(body.Body, 2000) || kind is not ("memory" or "lesson")) return Http.Error(Http.Invalid);
        var now = Now;
        var row = (await data.Query(M07Sql.AddEntry, [TokenService.NewId(), tripId, kind, body.Title!.Trim(), body.Body!.Trim(), now, now, tripId, Actor(context)], token)).First;
        if (row is null) return Http.Error(Http.Conflict);
        Record(ArchiveCount, "entry.create", "ok");
        return Http.Json(EntryView(row.Value), 201);
    }

    public async Task<IResult> Entries(string tripId, string kind, bool archived, HttpContext context, CancellationToken token)
    {
        var access = await Access(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (archived && !await Archived(tripId, context, token)) return Http.Error(Http.Conflict);
        var entries = await EntryRows(tripId, kind, token);
        Record(ArchiveCount, kind == "memory" ? "memories" : "lessons", "ok");
        return Http.Json(kind == "memory" ? new { memories = entries } : (object)new { lessons = entries });
    }

    public async Task<IResult> Archive(string tripId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var snapshot = await Snapshot(tripId, context, token);
        if (snapshot is null) return Http.Error(Http.Conflict);
        Record(ArchiveCount, "read", "ok");
        return Http.Json(snapshot);
    }

    public async Task<IResult> Export(string tripId, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("archive.export");
        var snapshot = await Snapshot(tripId, context, token);
        if (snapshot is null) return Http.Error(Http.Conflict);
        Record(ArchiveCount, "export", "ok");
        return Http.Json(new { format = "travel-trip-archive", version = 1, tripId = snapshot.Id, slug = snapshot.Slug, title = snapshot.Title,
            startDate = snapshot.StartDate, endDate = snapshot.EndDate, archivedAt = snapshot.ArchivedAt, memories = snapshot.Memories,
            lessons = snapshot.Lessons, itinerary = snapshot.Itinerary, reservations = snapshot.Reservations, sources = snapshot.Sources });
    }

    public async Task<IResult> Restore(string tripId, LifecycleRequest? body, HttpContext context, CancellationToken token) =>
        RestoreResult(await new MultiTripService(data, clock).Lifecycle(tripId, body, false, context, token, "archive.restore"));

    public async Task<IResult> Restore(string tripId, HttpContext context, CancellationToken token) =>
        RestoreResult(await new MultiTripService(data, clock).Lifecycle(tripId, false, context, token, "archive.restore"));

    private static IResult RestoreResult(IResult result)
    {
        if (result is IStatusCodeHttpResult status)
        {
            var outcome = status.StatusCode switch { 200 => "ok", 400 => "invalid", 409 => "conflict", _ => null };
            if (outcome is not null) Record(ArchiveCount, "restore", outcome);
        }
        return result;
    }

    private async Task<JsonElement> Deliver(JsonElement row, CancellationToken token)
    {
        var trip = row.Text("trip_id");
        var id = row.Text("id");
        var attempt = row.Number("attempts");
        var request = new TravelNotificationRequest(trip, id, row.Text("idempotency_key"), row.Text("kind"), row.Text("message"), TripImport.ToUtc(row.Text("due_at")));
        var status = TravelNotificationStatus.Failed;
        try
        {
            status = (await notifications.SubmitAsync(request, token)).Status;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { status = TravelNotificationStatus.Timeout; }
        catch (HttpRequestException) { status = TravelNotificationStatus.Unavailable; }
        catch (TimeoutException) { status = TravelNotificationStatus.Timeout; }
        catch (TravelNotificationException) { status = TravelNotificationStatus.Failed; }
        catch (DataUnavailableException) { status = TravelNotificationStatus.Unavailable; }
        var failure = status switch
        {
            TravelNotificationStatus.Accepted => (string?)null, TravelNotificationStatus.Unavailable => "unavailable",
            TravelNotificationStatus.Rejected => "rejected", TravelNotificationStatus.Timeout => "timeout", _ => "provider_failure"
        };
        var finished = (await data.Query(M07Sql.Finish, [failure is null ? "accepted" : "failed", failure, Now, trip, id, attempt], token)).First;
        if (finished is null)
        {
            var latest = (await data.Query(M07Sql.Reminder, [trip, id], token)).First;
            if (latest is not { } current || current.Number("attempts") < attempt ||
                current.Text("state") is not ("submitting" or "accepted" or "failed") ||
                current.Number("attempts") == attempt && current.Text("state") == "submitting")
                throw new DataUnavailableException();
            Record(RemindersCount, "delivery", "superseded");
            return current;
        }
        Record(RemindersCount, "delivery", failure ?? "accepted");
        if (failure is not null) Record(RemindersCount, "failure", failure);
        return finished.Value;
    }

    private async Task RecoverInterrupted(string? tripId, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var threshold = Stamp(now.Subtract(ClaimLease));
        var timestamp = Stamp(now);
        var recovered = false;
        while (true)
        {
            var rows = await data.Query(M07Sql.Interrupted, [timestamp, threshold, tripId, tripId], token);
            if (rows.Rows.Count == 0) break;
            recovered = true;
            if (rows.Rows.Count < M07Sql.InterruptedBatchSize) break;
        }
        if (recovered) Record(RemindersCount, "recovery", "interrupted");
    }

    private async Task<ArchiveSnapshot?> Snapshot(string tripId, HttpContext context, CancellationToken token)
    {
        var trip = (await data.Query(M07Sql.Trip, [tripId, Actor(context)], token)).First;
        if (trip is not { } value || value.OptionalText("archived_at") is null) return null;
        var memories = await EntryRows(tripId, "memory", token);
        var lessons = await EntryRows(tripId, "lesson", token);
        var itinerary = (await data.Query(M07Sql.Itinerary, [tripId], token)).Rows.Select(row => new
        {
            id = row.Text("id"), key = row.Text("key"), title = SafeField(row.Text("title")) ?? "[redacted]", kind = row.Text("kind"), status = row.Text("status"),
            sourceReference = SafeField(row.Text("source_reference")), localDate = row.OptionalText("local_date"), startsAtUtc = row.OptionalText("starts_at_utc"),
            endsAtUtc = row.OptionalText("ends_at_utc"), timeZone = row.OptionalText("time_zone"), dateOnly = row.Boolean("date_only"), position = row.Number("position")
        }).ToArray();
        var reservations = (await data.Query(M07Sql.Reservations, [tripId], token)).Rows.Select(row => new
        {
            id = row.Text("id"), key = row.Text("key"), title = SafeField(row.Text("title")) ?? "[redacted]", category = row.Text("category"), status = row.Text("status"),
            sourceReference = SafeField(row.Text("source_reference")), startsAtUtc = row.OptionalText("starts_at_utc"), endsAtUtc = row.OptionalText("ends_at_utc"),
            timeZone = row.OptionalText("time_zone")
        }).ToArray();
        var sources = (await data.Query(M07Sql.Sources, [tripId], token)).Rows.Select(row => SourceView(row, false)).ToArray();
        return new(value.Text("id"), value.Text("slug"), SafeField(value.Text("title")) ?? "[redacted]", value.OptionalText("start_date"), value.OptionalText("end_date"),
            value.Text("archived_at"), memories, lessons, itinerary, reservations, sources);
    }

    private async Task<bool> Archived(string tripId, HttpContext context, CancellationToken token) =>
        (await data.Query(M07Sql.Trip, [tripId, Actor(context)], token)).First?.OptionalText("archived_at") is not null;

    private async Task<object[]> EntryRows(string tripId, string kind, CancellationToken token) =>
        (await data.Query(M07Sql.Entries, [tripId, kind, kind], token)).Rows.Select(EntryView).ToArray();

    private object SourceView(JsonElement row, bool includeLink = true)
    {
        var verifiedAt = row.OptionalText("checked_at");
        var age = OptionalNumber(row, "max_age_seconds");
        var (label, stale) = SourceState(row.Text("status"), verifiedAt, row, "stale", "max_age_seconds", clock);
        var common = new { id = row.Text("id"), key = row.Text("key"), reference = SafeField(row.Text("reference")), type = row.Text("type"), status = label,
            freshness = label, confirmed = label == "confirmed", stale, lastVerifiedAt = verifiedAt, checkedAt = verifiedAt, maxAgeSeconds = age };
        if (!includeLink) return common;
        var url = SafeUrl(row.OptionalText("url"));
        return new { common.id, common.key, common.reference, common.type, common.status, common.freshness, common.confirmed, common.stale,
            common.lastVerifiedAt, common.checkedAt, common.maxAgeSeconds, url, officialLink = OfficialLinkFor(url, label) };
    }

    internal static (string Status, bool Stale) SourceState(string status, string? verifiedAt, JsonElement row, string staleField, string ageField, TimeProvider clock)
    {
        var stale = row.TryGetProperty(staleField, out var flag) && flag.ValueKind != JsonValueKind.Null && flag.GetInt64() == 1;
        var age = OptionalNumber(row, ageField);
        var valid = Timestamp(verifiedAt, out var verified);
        if (valid)
        {
            var now = clock.GetUtcNow();
            if (verified > now) valid = false;
            if (valid && age is { } seconds && now - verified >= TimeSpan.FromSeconds(seconds)) stale = true;
        }
        if (status == "conflicted") return ("conflicted", stale);
        if (stale) return ("stale", true);
        if (!valid) return (status == "suggested" && (row.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.GetString() == "template" || row.TryGetProperty("source_type", out var sourceType) && sourceType.ValueKind == JsonValueKind.String &&
            sourceType.GetString() == "template") ? "suggested" : "unverified", false);
        return (status is "confirmed" or "suggested" ? status : "unverified", false);
    }

    internal static async Task<SourceFreshness> SourceFreshnessAsync(IWorkerGateway data, string tripId, string? key, TimeProvider clock, CancellationToken token)
    {
        if (key is null) return Freshness(null, key, clock);
        return Freshness((await data.Query(M07Sql.Source, [tripId, key], token)).First, key, clock);
    }

    private static SourceFreshness Freshness(JsonElement? row, string? key, TimeProvider clock)
    {
        if (row is not { } value) return new(key, "unverified", false, false, null, null, null, OfficialLinkFor(null, "unverified"));
        var verified = value.OptionalText("checked_at");
        var (status, stale) = SourceState(value.Text("status"), verified, value, "stale", "max_age_seconds", clock);
        return new(value.Text("key"), status, status == "confirmed", stale, verified, verified, OptionalNumber(value, "max_age_seconds"),
            OfficialLinkFor(SafeUrl(value.OptionalText("url")), status));
    }

    internal static string? SafeUrl(string? value)
    {
        if (value is null || value.Length > 2048 || value.Any(char.IsWhiteSpace) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        return uri.AbsoluteUri;
    }

    internal static OfficialLink OfficialLinkFor(string? url, string status)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals("www.ica.gov.sg", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.Equals("/enter-transit-depart/entering-singapore", StringComparison.Ordinal))
            return new(url, "unverified", false, "unverified");
        var label = status is "confirmed" or "stale" ? status : "unverified";
        return new(url, label, label == "confirmed", "official-domain");
    }

    private static int? OptionalNumber(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt32() : null;

    private async Task<object[]> ReminderViews(IReadOnlyList<JsonElement> rows, CancellationToken token, bool preserveCommitted = false)
    {
        if (rows.Count == 0) return [];
        var keys = new Dictionary<(string Trip, string Reminder), string?>();
        var missing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var trip = row.Text("trip_id");
            var id = row.Text("id");
            if (row.TryGetProperty("source_key", out _)) keys[(trip, id)] = row.OptionalText("source_key");
            else
            {
                if (!missing.TryGetValue(trip, out var ids)) missing[trip] = ids = [];
                ids.Add(id);
            }
        }
        foreach (var (trip, ids) in missing)
        {
            try
            {
                var linked = await data.Query(M07Sql.ReminderSources, [trip, JsonSerializer.Serialize(ids.Distinct())], token);
                foreach (var row in linked.Rows) keys[(trip, row.Text("reminder_id"))] = row.OptionalText("source_key");
            }
            catch (DataUnavailableException) when (preserveCommitted && !token.IsCancellationRequested)
            {
                Record(FreshnessCount, "enrichment", "unavailable");
            }
        }
        var sources = new Dictionary<(string Trip, string Key), SourceFreshness>();
        foreach (var group in rows.GroupBy(row => row.Text("trip_id"), StringComparer.Ordinal))
        {
            var trip = group.Key;
            var linked = group.Select(row => keys.GetValueOrDefault((trip, row.Text("id")))).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (linked.Count == 0) continue;
            try
            {
                var found = await data.Query(M07Sql.Sources, [trip], token);
                foreach (var row in found.Rows)
                {
                    var key = row.Text("key");
                    if (linked.Contains(key)) sources[(trip, key)] = Freshness(row, key, clock);
                }
            }
            catch (DataUnavailableException) when (preserveCommitted && !token.IsCancellationRequested)
            {
                Record(FreshnessCount, "enrichment", "unavailable");
            }
        }
        return rows.Select(row =>
        {
            var trip = row.Text("trip_id");
            var key = keys.GetValueOrDefault((trip, row.Text("id")));
            return ReminderView(row, key, key is null ? Freshness(null, null, clock) :
                sources.GetValueOrDefault((trip, key)) ?? Freshness(null, key, clock));
        }).ToArray();
    }

    private async Task<object> ReminderView(JsonElement row, CancellationToken token, bool preserveCommitted = false)
    {
        string? sourceKey = null;
        try { sourceKey = await ReminderSourceKey(row, token); }
        catch (DataUnavailableException) when (preserveCommitted && !token.IsCancellationRequested)
        { Record(FreshnessCount, "enrichment", "unavailable"); }
        var freshness = Freshness(null, sourceKey, clock);
        if (sourceKey is not null)
        {
            try { freshness = await SourceFreshnessAsync(data, row.Text("trip_id"), sourceKey, clock, token); }
            catch (DataUnavailableException) when (preserveCommitted && !token.IsCancellationRequested)
            { Record(FreshnessCount, "enrichment", "unavailable"); }
        }
        return ReminderView(row, sourceKey, freshness);
    }

    private static object ReminderView(JsonElement row, string? sourceKey, SourceFreshness freshness)
    {
        return new
        {
            id = row.Text("id"), tripId = row.Text("trip_id"), key = row.Text("key"), kind = row.Text("kind"), message = row.Text("message"),
            dueAt = row.Text("due_at"), idempotencyKey = row.Text("idempotency_key"), state = row.Text("state"), attempts = row.Number("attempts"),
            lastAttemptAt = row.OptionalText("last_attempt_at"), failure = row.OptionalText("last_failure"), retryable = row.Text("state") == "failed",
            createdAt = row.Text("created_at"), updatedAt = row.Text("updated_at"), sourceKey, sourceStatus = freshness.Status, sourceFreshness = freshness,
            officialLink = freshness.OfficialLink
        };
    }

    private static object EntryView(JsonElement row) => new
    {
        id = row.Text("id"), kind = row.Text("kind"), title = SafeField(row.Text("title")) ?? "[redacted]", body = SafeField(row.Text("body")) ?? "[redacted]",
        createdAt = row.Text("created_at"), updatedAt = row.Text("updated_at")
    };
    private static string DeliveryKey(string id) => "travel-reminder:" + id;
    private async Task<string?> ReminderSourceKey(JsonElement row, CancellationToken token) =>
        row.TryGetProperty("source_key", out _) ? row.OptionalText("source_key") :
        (await data.Query(M07Sql.ReminderSource, [row.Text("trip_id"), row.Text("id")], token)).First?.OptionalText("source_key");
    private async Task<bool> Match(JsonElement row, ReminderRequest request, DateTimeOffset due, CancellationToken token) =>
        row.Text("kind") == request.Kind && row.Text("message") == request.Message!.Trim() && TripImport.ToUtc(row.Text("due_at")) == due &&
        await ReminderSourceKey(row, token) == request.SourceKey;
    private static bool Timestamp(string? value, out DateTimeOffset due)
    {
        due = default;
        if (value is null || value.Length > 64 || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            !value.Contains('T') || !(value.EndsWith('Z') || value.Length >= 6 && (value[^6] == '+' || value[^6] == '-') && value[^3] == ':')) return false;
        due = parsed.ToUniversalTime();
        return true;
    }
    private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out _);
    private static bool Text(string? value, int max) => value is not null && value.Trim().Length is >= 1 && value.Trim().Length <= max && !Secret.IsMatch(value);
    private static string? SafeField(string? value) => value is not null && Secret.IsMatch(value) ? null : value;
    private static string Actor(HttpContext context) => Http.Principal(context).UserId;
    private async Task<string?> Access(string tripId, HttpContext context, CancellationToken token) =>
        Id(tripId) ? (await data.Query(M07Sql.Access, [tripId, Actor(context)], token)).First?.Text("role") : null;
    private static IResult Denied(string operation)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(Http.Forbidden);
    }
    private static void Record(Counter<long> counter, string operation, string outcome)
    {
        counter.Add(1, new("operation", operation), new("outcome", outcome));
        using var activity = Observability.Activities.StartActivity("reliability.operation");
        activity?.SetTag("operation", operation);
        activity?.SetTag("outcome", outcome);
    }

    private sealed record ArchiveSnapshot(string Id, string Slug, string Title, string? StartDate, string? EndDate, string ArchivedAt,
        object[] Memories, object[] Lessons, object[] Itinerary, object[] Reservations, object[] Sources)
    {
        public string TripId => Id;
    }
}
