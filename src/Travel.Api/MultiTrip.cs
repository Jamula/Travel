using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

public static class MultiTrip
{
    public static IEndpointRouteBuilder MapMultiTrip(this IEndpointRouteBuilder routes)
    {
        var api = routes is RouteGroupBuilder ? routes : routes.MapGroup("/api/v1");
        api.MapGet("/trips", (HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Dashboard(context, token)).WithMetadata(new OperationName("trip.list"));
        api.MapGet("/trips/dashboard", (HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Dashboard(context, token)).WithMetadata(new OperationName("trip.dashboard")).WithOrder(-2);
        api.MapGet("/dashboard", (HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Dashboard(context, token)).WithMetadata(new OperationName("trip.dashboard"));
        api.MapPost("/trips", (TripCreate body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Create(body, context, token)).WithMetadata(new OperationName("trip.create"));
        api.MapGet("/trips/{tripId}", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Trip(tripId, context, token)).WithMetadata(new OperationName("trip.read"));
        api.MapGet("/trips/{tripId}/details", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Trip(tripId, context, token)).WithMetadata(new OperationName("trip.read"));
        api.MapPatch("/trips/{tripId}", (string tripId, TripSettings body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Settings(tripId, body, context, token)).WithMetadata(new OperationName("trip.settings"));
        api.MapPatch("/trips/{tripId}/settings", (string tripId, TripSettings body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Settings(tripId, body, context, token)).WithMetadata(new OperationName("trip.settings"));
        api.MapPost("/trips/{tripId}/archive", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Lifecycle(tripId, true, context, token)).WithMetadata(new OperationName("trip.archive"));
        api.MapPost("/trips/{tripId}/restore", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Lifecycle(tripId, false, context, token)).WithMetadata(new OperationName("trip.restore"));
        api.MapPost("/trips/{tripId}/members", (string tripId, AddMember body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Member(tripId, body.UserId, body.Role, "add", context, token)).WithMetadata(new OperationName("member.add"));
        api.MapPut("/trips/{tripId}/members/{userId}", (string tripId, string userId, MemberRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Member(tripId, userId, body.Role, "change", context, token)).WithMetadata(new OperationName("member.change"));
        api.MapDelete("/trips/{tripId}/members/{userId}", (string tripId, string userId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Member(tripId, userId, null, "remove", context, token)).WithMetadata(new OperationName("member.remove"));
        api.MapGet("/templates", (HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Templates(context, token)).WithMetadata(new OperationName("template.list"));
        api.MapPost("/templates", (TemplateRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).TemplateCreate(body, context, token)).WithMetadata(new OperationName("template.create"));
        api.MapGet("/templates/{templateId}", (string templateId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Template(templateId, context, token)).WithMetadata(new OperationName("template.read"));
        api.MapPatch("/templates/{templateId}", (string templateId, TemplateRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).TemplateUpdate(templateId, body, context, token)).WithMetadata(new OperationName("template.update"));
        api.MapDelete("/templates/{templateId}", (string templateId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).TemplateDelete(templateId, context, token)).WithMetadata(new OperationName("template.delete"));
        api.MapPost("/trips/{tripId}/template", (string tripId, TemplateRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).TemplateFromTrip(tripId, body, context, token)).WithMetadata(new OperationName("template.create"));
        api.MapPost("/templates/{templateId}/trips", (string templateId, TripCreate body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Clone(templateId, body, context, token)).WithMetadata(new OperationName("template.clone"));
        api.MapPost("/trips/from-template", (CloneRequest body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Clone(body.TemplateId, new(body.Title, body.Slug, body.StartDate, body.EndDate), context, token)).WithMetadata(new OperationName("template.clone"));
        api.MapPost("/trips/from-template/{templateId}", (string templateId, TripCreate body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).Clone(templateId, body, context, token)).WithMetadata(new OperationName("template.clone"));
        api.MapGet("/trips/{tripId}/template-entries", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new MultiTripService(data, clock).ClonedEntries(tripId, context, token)).WithMetadata(new OperationName("trip.template_entries"));
        return routes;
    }
}

public sealed record TripCreate(string Title, string Slug, DateOnly? StartDate = null, DateOnly? EndDate = null);
public sealed class TripSettings
{
    private DateOnly? startDate, endDate;
    private decimal? budget;
    private string? currency, timeZone;
    private JsonElement? preferences;
    public string? Title { get; init; }
    public DateOnly? StartDate { get => startDate; init { startDate = value; HasStartDate = true; } }
    public DateOnly? EndDate { get => endDate; init { endDate = value; HasEndDate = true; } }
    public decimal? Budget { get => budget; init { budget = value; HasBudget = true; } }
    public string? Currency { get => currency; init { currency = value; HasCurrency = true; } }
    public string? TimeZone { get => timeZone; init { timeZone = value; HasTimeZone = true; } }
    public JsonElement? Preferences { get => preferences; init { preferences = value; HasPreferences = true; } }
    public JsonElement? TravelerPreferences { get => preferences; init { preferences = value; HasPreferences = true; } }
    public long? Revision { get; init; }
    [JsonIgnore] public bool HasStartDate { get; private set; }
    [JsonIgnore] public bool HasEndDate { get; private set; }
    [JsonIgnore] public bool HasBudget { get; private set; }
    [JsonIgnore] public bool HasCurrency { get; private set; }
    [JsonIgnore] public bool HasTimeZone { get; private set; }
    [JsonIgnore] public bool HasPreferences { get; private set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record LifecycleRequest(long? Revision = null)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    internal bool Valid => (Revision is null or >= 1) && Extra is not { Count: > 0 };
}
public sealed record AddMember(string UserId, string Role);
public sealed record TemplateRequest(string? Name, List<TemplateEntry>? Entries = null)
{
    public List<TemplateEntry>? Itinerary { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record TemplateEntry(string Title, int DayOffset = 0, int SortOrder = 0)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public sealed record CloneRequest(string TemplateId, string Title, string Slug, DateOnly? StartDate = null, DateOnly? EndDate = null);

// M02 can register this seam to map itinerary entries to safe template fields and clone actual itinerary records.
// The adapter must only return the allowlisted fields; never copy PII, booking references or private documents.
public interface ITripTemplateItinerary
{
    Task<IReadOnlyList<TemplateEntry>> ReadAsync(string tripId, CancellationToken token);
    Task CopyAsync(string targetTripId, IReadOnlyList<TemplateEntry> entries, CancellationToken token);
}

public sealed class MultiTripService(IWorkerGateway data, TimeProvider clock)
{
    private static readonly Regex SlugPattern = new("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex CurrencyPattern = new("^[A-Z]{3}$", RegexOptions.CultureInvariant);
    private static readonly Regex EmailPattern = new(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PhonePattern = new(@"(?:\+?\d[ -]?)?(?:\(\d{3}\)|\d{3})[ -]?\d{3}[ -]?\d{4}", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SafePreferences = new(StringComparer.OrdinalIgnoreCase)
    {
        "dietary", "dietaryPreferences", "accessibility", "pace", "interests", "transport", "transportation", "seating", "activity", "activities", "language", "notes"
    };
    private string Now => Http.Stamp(clock.GetUtcNow());

    public async Task<IResult> Dashboard(HttpContext context, CancellationToken token)
    {
        var rows = await data.Query(M03Sql.Trips, [Actor(context)], token);
        var trips = rows.Rows.Select(View).ToArray();
        return Http.Json(new { trips, upcoming = trips.Where(t => t.State == "upcoming").ToArray(),
            active = trips.Where(t => t.State == "active").ToArray(), archived = trips.Where(t => t.State == "archived").ToArray(),
            unscheduled = trips.Where(t => t.State == "unscheduled").ToArray(), past = trips.Where(t => t.State == "past").ToArray() });
    }

    public async Task<IResult> Create(TripCreate body, HttpContext context, CancellationToken token)
    {
        if (!ValidTrip(body.Title, body.Slug, body.StartDate, body.EndDate)) return Http.Error(Http.Invalid);
        var id = TokenService.NewId();
        var result = await data.Query(M03Sql.TripCreate, [TokenService.NewId(), Actor(context), id, body.Title.Trim(), body.Slug,
            Date(body.StartDate), Date(body.EndDate), Now, body.Slug], token);
        return result.First is null ? Http.Error(Http.Conflict) : await Trip(id, context, token, 201);
    }

    public async Task<IResult> Trip(string tripId, HttpContext context, CancellationToken token, int status = 200)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var row = (await data.Query(M03Sql.Trip, [Actor(context), tripId], token)).First;
        return row is { } value ? Http.Json(View(value), status) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Settings(string tripId, TripSettings body, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var access = await Access(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access == "viewer") return Denied("trip.settings");
        var row = (await data.Query(M03Sql.Trip, [Actor(context), tripId], token)).First;
        if (row is not { } current) return Http.Error(Http.NotFound);
        if (body.Revision is not long revision || revision < 1 || body.Extra is { Count: > 0 } ||
            body.Title is not null && !Text(body.Title, 120) || body.Currency is not null && !CurrencyPattern.IsMatch(body.Currency) ||
            body.Budget is < 0 or > 999999999999.99m || body.Budget is { } amount && decimal.Round(amount, 2) != amount ||
            body.TimeZone is not null && !Zone(body.TimeZone) || body.Preferences is { } preference && !Preferences(preference))
            return Http.Error(Http.Invalid);
        var start = body.HasStartDate ? body.StartDate : ParseDate(current.OptionalText("start_date"));
        var end = body.HasEndDate ? body.EndDate : ParseDate(current.OptionalText("end_date"));
        if (start.HasValue != end.HasValue || start.HasValue && end < start) return Http.Error(Http.Invalid);
        var result = await data.Query(M03Sql.Settings, [TokenService.NewId(), Actor(context), tripId, body.Title?.Trim(),
            Date(start), Date(end), revision, JsonSerializer.Serialize(new {
                budget = body.HasBudget ? body.Budget?.ToString("0.##", CultureInfo.InvariantCulture) : current.OptionalText("budget"),
                currency = body.HasCurrency ? body.Currency : current.OptionalText("currency"),
                timeZone = body.HasTimeZone ? body.TimeZone : current.OptionalText("time_zone"),
                preferences = body.HasPreferences ? body.Preferences is { ValueKind: not JsonValueKind.Null } p ? p.GetRawText() : null : current.OptionalText("preferences")
            }), Now, tripId, Actor(context), tripId, revision], token);
        return result.First is null ? Http.Error(Http.Conflict) : await Trip(tripId, context, token);
    }

    public async Task<IResult> Lifecycle(string tripId, LifecycleRequest? body, bool archive, HttpContext context, CancellationToken token, string? deniedOperation = null)
    {
        if (await LifecycleDenied(tripId, archive, context, token, deniedOperation) is { } denied) return denied;
        return body?.Valid == false ? Http.Error(Http.Invalid) : await ChangeLifecycle(tripId, body, archive, context, token);
    }

    public async Task<IResult> Lifecycle(string tripId, bool archive, HttpContext context, CancellationToken token, string? deniedOperation = null)
    {
        if (await LifecycleDenied(tripId, archive, context, token, deniedOperation) is { } denied) return denied;
        var body = await ReadLifecycle(context, token);
        return body?.Valid == false ? Http.Error(Http.Invalid) : await ChangeLifecycle(tripId, body, archive, context, token);
    }

    private async Task<IResult?> LifecycleDenied(string tripId, bool archive, HttpContext context, CancellationToken token, string? deniedOperation)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var access = await Access(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        return access == "owner" ? null : Denied(deniedOperation ?? (archive ? "trip.archive" : "trip.restore"));
    }

    private async Task<IResult> ChangeLifecycle(string tripId, LifecycleRequest? body, bool archive, HttpContext context, CancellationToken token)
    {
        var result = await data.Query(M03Sql.Lifecycle, [TokenService.NewId(), archive ? "trip_archive" : "trip_restore", Actor(context),
            tripId, body?.Revision, Now, tripId, Actor(context), body?.Revision, tripId, body?.Revision, tripId, archive ? 1 : 0, archive ? 1 : 0], token);
        return result.First is null ? Http.Error(Http.Conflict) : await Trip(tripId, context, token);
    }

    private static async Task<LifecycleRequest?> ReadLifecycle(HttpContext context, CancellationToken token)
    {
        if (context.Request.ContentLength is null or 0 && !context.Request.Headers.ContainsKey("Transfer-Encoding")) return null;
        if (!context.Request.HasJsonContentType()) throw new BadHttpRequestException("A lifecycle request must be JSON.");
        try
        {
            return await context.Request.ReadFromJsonAsync<LifecycleRequest>(token) ?? throw new BadHttpRequestException("A lifecycle request must be an object.");
        }
        catch (JsonException)
        {
            throw new BadHttpRequestException("A lifecycle request must be an object.");
        }
    }

    public async Task<IResult> Member(string tripId, string? userId, string? role, string operation, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        if (!Id(userId) || operation != "remove" && role is not ("owner" or "editor" or "viewer")) return Http.Error(Http.Invalid);
        var access = await Access(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("membership");
        if (operation == "add")
        {
            if ((await data.Query(Sql.Member, [tripId, userId], token)).First is not null) return Http.Error(Http.Conflict);
            var accessService = context.RequestServices.GetRequiredService<AccessService>();
            return await accessService.Invite(new(tripId, role!, userId), context, token, 202, requireNonmember: true);
        }
        if (operation == "remove")
            return await context.RequestServices.GetRequiredService<AccessService>().RemoveMember(tripId, userId!, context, token);
        var result = await data.Query(M03Sql.Member, [TokenService.NewId(), operation == "change" ? "member_change" : "member_remove",
            Actor(context), tripId, userId, role, Now, tripId, Actor(context), userId, operation, tripId, userId, operation, tripId, userId,
            operation, role, tripId, userId, tripId], token);
        if (result.First is not null && operation != "add" && role != "owner")
            await TripItService.CleanupOwnership(data, tripId, userId!, token, context.RequestServices?.GetService<ILogger<TripItCleanupService>>());
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { userId, role, removed = false });
    }

    public async Task<IResult> Templates(HttpContext context, CancellationToken token)
    {
        var rows = await data.Query(M03Sql.Templates, [Actor(context)], token);
        return Http.Json(new { templates = rows.Rows.Select(row => new { id = row.Text("id"), name = row.Text("name"),
            createdAt = row.Text("created_at"), updatedAt = row.Text("updated_at") }).ToArray() });
    }

    public async Task<IResult> Template(string templateId, HttpContext context, CancellationToken token)
    {
        if (!Id(templateId)) return Http.Error(Http.NotFound);
        var row = (await data.Query(M03Sql.Template, [templateId, Actor(context)], token)).First;
        if (row is not { } template) return Http.Error(Http.NotFound);
        var entries = await data.Query(M03Sql.TemplateEntries, [templateId], token);
        var items = entries.Rows.Select(Entry).ToArray();
        return Http.Json(new { id = template.Text("id"), name = template.Text("name"), createdAt = template.Text("created_at"),
            updatedAt = template.Text("updated_at"), entries = items, itinerary = items });
    }

    public async Task<IResult> TemplateCreate(TemplateRequest body, HttpContext context, CancellationToken token)
    {
        if (!ValidTemplate(body)) return Http.Error(Http.Invalid);
        var id = TokenService.NewId();
        var result = await data.Query(M03Sql.TemplateCreate, [TokenService.NewId(), Actor(context), id, body.Name!.Trim(),
            Entries(body.Entries ?? body.Itinerary ?? []), Now], token);
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { id, name = body.Name!.Trim() }, 201);
    }

    public async Task<IResult> TemplateFromTrip(string tripId, TemplateRequest body, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var access = await Access(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("template.create");
        if (!ValidTemplate(body) || (body.Entries ?? body.Itinerary) is { Count: > 0 }) return Http.Error(Http.Invalid);
        var adapter = context.RequestServices.GetService<ITripTemplateItinerary>();
        var source = adapter is null ? (await data.Query(M03Sql.ClonedEntries, [tripId], token)).Rows
            .Select(row => new TemplateEntry(row.Text("title"), (int)row.Number("day_offset"), (int)row.Number("sort_order"))).ToArray()
            : await adapter.ReadAsync(tripId, token);
        if (source is null || source.Any(entry => !ValidEntry(entry))) return Http.Error(Http.Invalid);
        var id = TokenService.NewId();
        var result = await data.Query(M03Sql.TemplateCreate, [TokenService.NewId(), Actor(context), id, body.Name!.Trim(),
            Entries(source), Now], token);
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { id, name = body.Name!.Trim() }, 201);
    }

    public async Task<IResult> TemplateUpdate(string templateId, TemplateRequest body, HttpContext context, CancellationToken token)
    {
        if (!Id(templateId)) return Http.Error(Http.NotFound);
        var access = (await data.Query(M03Sql.Template, [templateId, Actor(context)], token)).First;
        if (access is null) return Http.Error(Http.NotFound);
        if (!ValidTemplate(body, false)) return Http.Error(Http.Invalid);
        var result = await data.Query(M03Sql.TemplateUpdate, [TokenService.NewId(), Actor(context), templateId, body.Name?.Trim(),
            (body.Entries ?? body.Itinerary) is { } entries ? Entries(entries) : null, Now, templateId, Actor(context)], token);
        return result.First is null ? Http.Error(Http.NotFound) : await Template(templateId, context, token);
    }

    public async Task<IResult> TemplateDelete(string templateId, HttpContext context, CancellationToken token)
    {
        if (!Id(templateId)) return Http.Error(Http.NotFound);
        var result = await data.Query(M03Sql.TemplateDelete, [TokenService.NewId(), Actor(context), templateId, Now, templateId, Actor(context)], token);
        return result.First is null ? Http.Error(Http.NotFound) : Http.Json(new { id = templateId, deleted = true });
    }

    public async Task<IResult> Clone(string? templateId, TripCreate body, HttpContext context, CancellationToken token)
    {
        if (!Id(templateId)) return Http.Error(Http.NotFound);
        var template = (await data.Query(M03Sql.Template, [templateId, Actor(context)], token)).First;
        if (template is null) return Http.Error(Http.NotFound);
        if (!ValidTrip(body.Title, body.Slug, body.StartDate, body.EndDate)) return Http.Error(Http.Invalid);
        var tripId = TokenService.NewId();
        var result = await data.Query(M03Sql.Clone, [TokenService.NewId(), Actor(context), tripId, templateId, body.Title.Trim(), body.Slug,
            Date(body.StartDate), Date(body.EndDate), Now, templateId, Actor(context), body.Slug], token);
        if (result.First is null) return Http.Error(Http.Conflict);
        var adapter = context.RequestServices.GetService<ITripTemplateItinerary>();
        if (adapter is not null)
        {
            var entries = (await data.Query(M03Sql.ClonedEntries, [tripId], token)).Rows
                .Select(row => new TemplateEntry(row.Text("title"), (int)row.Number("day_offset"), (int)row.Number("sort_order"))).ToArray();
            try { await adapter.CopyAsync(tripId, entries, token); }
            catch (Exception exception) when (exception is DataUnavailableException or InvalidOperationException)
            {
                await data.Query(M03Sql.RollbackClone, [tripId, tripId], token);
                throw new DataUnavailableException();
            }
        }
        return await Trip(tripId, context, token, 201);
    }

    public async Task<IResult> ClonedEntries(string tripId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M03Sql.ClonedEntries, [tripId], token);
        return Http.Json(new { entries = rows.Rows.Select(Entry).ToArray() });
    }

    private TripView View(JsonElement row)
    {
        var start = ParseDate(row.OptionalText("start_date"));
        var end = ParseDate(row.OptionalText("end_date"));
        var archived = row.OptionalText("archived_at");
        var zone = row.OptionalText("time_zone");
        var state = State(start, end, archived, zone);
        var budget = row.OptionalText("budget");
        var preferences = row.OptionalText("preferences");
        return new(row.Text("id"), row.Text("slug"), row.Text("title"), row.Number("revision"), row.Text("role"), start, end,
            archived, state, budget is null ? null : decimal.Parse(budget, CultureInfo.InvariantCulture), row.OptionalText("currency"), zone,
            preferences is null ? null : JsonSerializer.Deserialize<JsonElement>(preferences));
    }

    public static string State(DateOnly? start, DateOnly? end, string? archived, string? zone, DateTimeOffset now)
    {
        if (archived is not null) return "archived";
        if (start is null || end is null) return "unscheduled";
        var instant = now;
        if (zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info))
            instant = TimeZoneInfo.ConvertTime(now, info);
        var date = DateOnly.FromDateTime(instant.DateTime);
        return date < start ? "upcoming" : date > end ? "past" : "active";
    }

    private string State(DateOnly? start, DateOnly? end, string? archived, string? zone) => State(start, end, archived, zone, clock.GetUtcNow());
    private async Task<string?> Access(string tripId, HttpContext context, CancellationToken token) =>
        (await data.Query(Sql.Member, [tripId, Actor(context)], token)).First?.Text("role");
    private static string Actor(HttpContext context) => Http.Principal(context).UserId;
    private static IResult Denied(string operation)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(Http.Forbidden);
    }
    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out _);
    private static bool Text(string? value, int max) => value is not null && value.Trim().Length >= 1 && value.Trim().Length <= max && !Sensitive(value);
    private static bool ValidTrip(string title, string slug, DateOnly? start, DateOnly? end) =>
        Text(title, 120) && slug is { Length: >= 1 and <= 60 } && SlugPattern.IsMatch(slug) &&
        start.HasValue == end.HasValue && (!start.HasValue || end >= start);
    private static bool ValidTemplate(TemplateRequest body, bool requireName = true) => (requireName || body.Name is not null ? Text(body.Name, 120) : (body.Entries ?? body.Itinerary) is not null) &&
        SafeExtras(body.Extra) && (body.Entries is null || body.Itinerary is null) &&
        ((body.Entries ?? body.Itinerary) is not { } entries || entries.Count <= 200 && entries.All(ValidEntry));
    private static bool ValidEntry(TemplateEntry entry) => entry is not null && Text(entry.Title, 160) && entry.DayOffset is >= 0 and <= 3650 &&
        entry.SortOrder is >= 0 and <= 10000 && SafeExtras(entry.Extra);
    private static bool SafeExtras(Dictionary<string, JsonElement>? extra) => extra is null ||
        extra.Count <= 30 && extra.Keys.All(key => key.Length is >= 1 and <= 100);
    private static bool Sensitive(string value) => EmailPattern.IsMatch(value) || PhonePattern.IsMatch(value) ||
        Regex.IsMatch(value, @"\b(?:passport|booking\s*(?:reference|number|code)|confirmation\s*(?:number|code)|record\s*locator|private\s*document)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static bool Preferences(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null) return true;
        if (value.ValueKind == JsonValueKind.String) return Text(value.GetString(), 500);
        if (value.ValueKind == JsonValueKind.Array) return value.GetArrayLength() <= 30 && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String && Text(item.GetString(), 500));
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() > 30) return false;
        return value.EnumerateObject().All(item => SafePreferences.Contains(item.Name) && item.Value.ValueKind == JsonValueKind.String &&
            Text(item.Value.GetString(), 500));
    }
    private static bool Zone(string value)
    {
        if (value.Length is < 1 or > 100 || value != "UTC" && !value.Contains('/')) return false;
        return TimeZoneInfo.TryFindSystemTimeZoneById(value, out _);
    }
    private static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly? ParseDate(string? value) => value is null ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Entries(IEnumerable<TemplateEntry> entries) => JsonSerializer.Serialize(entries.Select((entry, index) => new
        { id = TokenService.NewId(), title = entry.Title.Trim(), dayOffset = entry.DayOffset, sortOrder = entry.SortOrder == 0 ? index : entry.SortOrder }));
    private static object Entry(JsonElement row) => new { id = row.Text("id"), title = row.Text("title"),
        dayOffset = row.Number("day_offset"), sortOrder = row.Number("sort_order") };
}

public sealed record TripView(string Id, string Slug, string Title, long Revision, string Role, DateOnly? StartDate, DateOnly? EndDate,
    string? ArchivedAt, string State, decimal? Budget, string? Currency, string? TimeZone, JsonElement? Preferences)
{
    public string Status => State;
    public JsonElement? TravelerPreferences => Preferences;
}

internal static class M03Sql
{
    private const string TripColumns = """
        SELECT t.id,t.slug,t.title,t.revision,m.role,l.start_date,l.end_date,l.archived_at,s.budget,s.currency,s.time_zone,s.preferences
        FROM trips t JOIN trip_members m ON m.trip_id=t.id LEFT JOIN trip_lifecycle l ON l.trip_id=t.id
        LEFT JOIN trip_settings s ON s.trip_id=t.id
        """;
    public const string Trips = TripColumns + " WHERE m.user_id=? ORDER BY (l.archived_at IS NOT NULL),COALESCE(l.start_date,'9999-12-31'),t.slug";
    public const string Trip = TripColumns + " WHERE m.user_id=? AND t.id=?";
    public const string TripCreate = """
        INSERT INTO m03_commands(id,kind,actor_id,trip_id,title,slug,start_date,end_date,created_at)
        SELECT ?,'trip_create',?,?,?,?,?,?,? WHERE NOT EXISTS (SELECT 1 FROM trips WHERE slug=?) RETURNING trip_id
        """;
    public const string Settings = """
        INSERT INTO m03_commands(id,kind,actor_id,trip_id,title,start_date,end_date,revision,payload,created_at)
        SELECT ?,'trip_settings',?,?,?,?,?,?,?,? WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
          AND EXISTS (SELECT 1 FROM trips WHERE id=? AND revision=?) RETURNING trip_id
        """;
    public const string Lifecycle = """
        INSERT INTO m03_commands(id,kind,actor_id,trip_id,revision,created_at)
        SELECT ?,?,?,?,?,? WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND (? IS NULL OR EXISTS (SELECT 1 FROM trips WHERE id=? AND revision=?))
          AND EXISTS (SELECT 1 FROM trips t LEFT JOIN trip_lifecycle l ON l.trip_id=t.id WHERE t.id=? AND
            ((?=1 AND l.archived_at IS NULL) OR (?=0 AND l.archived_at IS NOT NULL))) RETURNING trip_id
        """;
    public const string Member = """
        INSERT INTO m03_commands(id,kind,actor_id,trip_id,target_user_id,role,created_at)
        SELECT ?,?,?,?,?,?,? WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM users WHERE id=?)
          AND ((?='add' AND NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?))
            OR (? IN ('change','remove') AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?)))
          AND (?='add' OR ?='owner' OR NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
            OR (SELECT COUNT(*) FROM trip_members WHERE trip_id=? AND role='owner')>1) RETURNING target_user_id
        """;
    public const string Templates = "SELECT id,name,created_at,updated_at FROM trip_templates WHERE owner_id=? ORDER BY name,id";
    public const string Template = "SELECT id,name,created_at,updated_at FROM trip_templates WHERE id=? AND owner_id=?";
    public const string TemplateEntries = "SELECT id,title,day_offset,sort_order FROM template_entries WHERE template_id=? ORDER BY sort_order,day_offset,id";
    public const string TemplateCreate = """
        INSERT INTO m03_commands(id,kind,actor_id,template_id,title,payload,created_at)
        VALUES (?,'template_create',?,?,?,?,?) RETURNING template_id
        """;
    public const string TemplateUpdate = """
        INSERT INTO m03_commands(id,kind,actor_id,template_id,title,payload,created_at)
        SELECT ?,'template_update',?,?,?,?,? WHERE EXISTS (SELECT 1 FROM trip_templates WHERE id=? AND owner_id=?) RETURNING template_id
        """;
    public const string TemplateDelete = """
        INSERT INTO m03_commands(id,kind,actor_id,template_id,created_at)
        SELECT ?,'template_delete',?,?,? WHERE EXISTS (SELECT 1 FROM trip_templates WHERE id=? AND owner_id=?) RETURNING template_id
        """;
    public const string Clone = """
        INSERT INTO m03_commands(id,kind,actor_id,trip_id,template_id,title,slug,start_date,end_date,created_at)
        SELECT ?,'template_clone',?,?,?,?,?,?,?,? WHERE EXISTS (SELECT 1 FROM trip_templates WHERE id=? AND owner_id=?)
          AND NOT EXISTS (SELECT 1 FROM trips WHERE slug=?) RETURNING trip_id
        """;
    public const string ClonedEntries = "SELECT id,title,day_offset,sort_order FROM trip_template_entries WHERE trip_id=? ORDER BY sort_order,day_offset,id";
    public const string RollbackClone = """
        DELETE FROM trips WHERE id=? AND EXISTS (SELECT 1 FROM m03_commands WHERE trip_id=? AND kind='template_clone') RETURNING id
        """;
}
