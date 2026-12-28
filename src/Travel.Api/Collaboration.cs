using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

public static class Collaboration
{
    public static IEndpointRouteBuilder MapCollaboration(this IEndpointRouteBuilder routes)
    {
        var api = routes is RouteGroupBuilder ? routes : routes.MapGroup("/api/v1");
        api.MapGet("/trips/{tripId}/messages", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Messages(tripId, context, token)).WithMetadata(new OperationName("collaboration.messages"));
        api.MapGet("/trips/{tripId}/suggestions", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Messages(tripId, context, token, "suggestion")).WithMetadata(new OperationName("collaboration.suggestions"));
        api.MapPost("/trips/{tripId}/messages", (string tripId, CollaborationMessage body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Create(tripId, body, context, token)).WithMetadata(new OperationName("collaboration.message.create"));
        api.MapPost("/trips/{tripId}/suggestions", (string tripId, CollaborationMessage body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Create(tripId, body, context, token, "suggestion")).WithMetadata(new OperationName("collaboration.message.create"));
        api.MapGet("/trips/{tripId}/messages/{messageId}", (string tripId, string messageId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Message(tripId, messageId, context, token)).WithMetadata(new OperationName("collaboration.message.read"));
        api.MapPatch("/trips/{tripId}/messages/{messageId}", (string tripId, string messageId, CollaborationMessage body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).EditMessage(tripId, messageId, body, context, token)).WithMetadata(new OperationName("collaboration.message.edit"));
        api.MapPatch("/trips/{tripId}/collaboration", (string tripId, CollaborationEdit body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).EditTrip(tripId, body, context, token)).WithMetadata(new OperationName("collaboration.trip.edit"));
        api.MapPatch("/trips/{tripId}/revision", (string tripId, CollaborationEdit body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).EditTrip(tripId, body, context, token)).WithMetadata(new OperationName("collaboration.trip.edit"));
        api.MapGet("/trips/{tripId}/history", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).History(tripId, context, token)).WithMetadata(new OperationName("collaboration.history"));
        api.MapGet("/trips/{tripId}/audit", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).History(tripId, context, token)).WithMetadata(new OperationName("collaboration.history"));
        api.MapGet("/trips/{tripId}/conflicts", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Conflicts(tripId, context, token)).WithMetadata(new OperationName("collaboration.conflicts"));
        api.MapGet("/trips/{tripId}/collaboration/messages", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Messages(tripId, context, token)).WithMetadata(new OperationName("collaboration.messages"));
        api.MapPost("/trips/{tripId}/collaboration/messages", (string tripId, CollaborationMessage body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Create(tripId, body, context, token)).WithMetadata(new OperationName("collaboration.message.create"));
        api.MapGet("/trips/{tripId}/collaboration/history", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).History(tripId, context, token)).WithMetadata(new OperationName("collaboration.history"));
        api.MapGet("/trips/{tripId}/collaboration/conflicts", (string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Conflicts(tripId, context, token)).WithMetadata(new OperationName("collaboration.conflicts"));
        api.MapDelete("/trips/{tripId}/collaboration/derived-data/{userId}", (string tripId, string userId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Purge(tripId, userId, context, token)).WithMetadata(new OperationName("collaboration.purge"));
        api.MapGet("/auth/external-identities", (HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Identities(context, token)).WithMetadata(new OperationName("identity.list"));
        api.MapPost("/auth/external-identities/link", (ExternalIdentityLink body, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Link(body, context, token)).WithMetadata(new OperationName("identity.link"));
        api.MapDelete("/auth/external-identities/{provider}", (string provider, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token) =>
            new CollaborationService(data, clock).Unlink(provider, context, token)).WithMetadata(new OperationName("identity.unlink"));
        return routes;
    }
}

public sealed record CollaborationMessage(string? Body, string? Kind = null, long? Revision = null, string? IdempotencyKey = null);
public sealed record CollaborationEdit(string? Title, long Revision, string? IdempotencyKey = null);
public sealed record ExternalIdentityLink(string? Provider, string? Proof);
public sealed record ExternalIdentity(string Provider, string Subject);

// Register an implementation only when a provider is selected. Proofs are provider-defined; never persist them.
// Verification must establish possession of the subject; linking never provisions a user or grants a trip role.
public interface IExternalIdentityProvider
{
    Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token);
}

public sealed class CollaborationService(IWorkerGateway data, TimeProvider clock)
{
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant);
    private static readonly Regex ProviderPattern = new("^[a-z][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Counter<long> Replays = Observability.Meter.CreateCounter<long>("travel.collaboration.replays");
    private static readonly Counter<long> ConflictCount = Observability.Meter.CreateCounter<long>("travel.collaboration.conflicts");
    private string Now => Http.Stamp(clock.GetUtcNow());

    public async Task<IResult> Messages(string tripId, HttpContext context, CancellationToken token, string? kind = null)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M04Sql.Messages, [tripId, kind, kind], token);
        return Http.Json(new { messages = rows.Rows.Select(Message).ToArray(), suggestions = kind == "suggestion" ? rows.Rows.Select(Message).ToArray() : [] });
    }

    public async Task<IResult> Message(string tripId, string messageId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        if (!Id(messageId)) return Http.Error(Http.NotFound);
        var row = (await data.Query(M04Sql.Message, [tripId, messageId], token)).First;
        return row is { } value ? Http.Json(Message(value)) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Create(string tripId, CollaborationMessage body, HttpContext context, CancellationToken token, string? routeKind = null)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied("collaboration.message.create");
        var kind = routeKind ?? body.Kind ?? "message";
        if (kind is not ("message" or "suggestion") || routeKind is not null && body.Kind is not null && body.Kind != routeKind ||
            !Text(body.Body, 2000) || body.Revision is < 1 || !TryKey(body.IdempotencyKey, context, out var key)) return Http.Error(Http.Invalid);
        var resource = TokenService.NewId();
        var fingerprint = Fingerprint("message.create", kind, body.Body!.Trim(), body.Revision);
        return await Command(tripId, "message.create", key, fingerprint, resource, body.Revision, kind, body.Body.Trim(), context, token);
    }

    public async Task<IResult> EditMessage(string tripId, string messageId, CollaborationMessage body, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied("collaboration.message.edit");
        if (!Id(messageId)) return Http.Error(Http.NotFound);
        var current = (await data.Query(M04Sql.Message, [tripId, messageId], token)).First;
        if (current is null) return Http.Error(Http.NotFound);
        if (body.Kind is not null && body.Kind != current.Value.Text("kind") || !Text(body.Body, 2000) || body.Revision is null or < 1 ||
            !TryKey(body.IdempotencyKey, context, out var key)) return Http.Error(Http.Invalid);
        var fingerprint = Fingerprint("message.edit", messageId, body.Body!.Trim(), body.Revision);
        return await Command(tripId, "message.edit", key, fingerprint, messageId, body.Revision, null, body.Body.Trim(), context, token);
    }

    public async Task<IResult> EditTrip(string tripId, CollaborationEdit body, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role == "viewer") return Denied("collaboration.trip.edit");
        if (!Text(body.Title, 120) || body.Revision < 1 || !TryKey(body.IdempotencyKey, context, out var key)) return Http.Error(Http.Invalid);
        var fingerprint = Fingerprint("trip.edit", tripId, body.Title!.Trim(), body.Revision);
        return await Command(tripId, "trip.edit", key, fingerprint, tripId, body.Revision, null, body.Title.Trim(), context, token);
    }

    public async Task<IResult> History(string tripId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M04Sql.History, [tripId], token);
        return Http.Json(new { history = rows.Rows.Select(row => new { id = row.Text("id"), actorId = row.OptionalText("actor_id"),
            action = row.Text("action"), revision = row.TryGetProperty("revision", out var revision) && revision.ValueKind != JsonValueKind.Null ? revision.GetInt64() : (long?)null,
            createdAt = row.Text("created_at") }).ToArray() });
    }

    public async Task<IResult> Conflicts(string tripId, HttpContext context, CancellationToken token)
    {
        if (await Access(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var rows = await data.Query(M04Sql.Conflicts, [tripId], token);
        return Http.Json(new { conflicts = rows.Rows.Select(Conflict).ToArray() });
    }

    public async Task<IResult> Purge(string tripId, string userId, HttpContext context, CancellationToken token)
    {
        var role = await Access(tripId, context, token);
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner") return Denied("collaboration.purge");
        if (!Id(userId)) return Http.Error(Http.NotFound);
        var target = (await data.Query(M04Sql.PurgeTarget, [userId, tripId, userId], token)).First;
        if (target is null || !target.Value.Boolean("exists_user")) return Http.Error(Http.NotFound);
        if (target.Value.Boolean("member")) return Http.Error(Http.Conflict);
        var actor = Actor(context);
        var candidates = (await data.Query(M04Sql.PurgeCandidates, [tripId, userId], token)).Rows;
        var selections = JsonSerializer.Serialize(candidates.Select(row => new { id = row.Text("id"), key = row.Text("key"), hash = ReplayHash(tripId, userId, row.Text("key")) }));
        var purge = (await data.Query(M04Sql.Purge, [TokenService.NewId(), tripId, actor, userId, Now, selections, selections, tripId, userId, tripId, actor, userId, tripId, userId], token)).First;
        if (purge is null) return Http.Error(Http.Conflict);
        var purged = purge.Value.Number("purged");
        var remaining = (await data.Query(M04Sql.PurgeRemaining, [tripId, userId, tripId, actor, userId, tripId, userId], token)).First;
        return remaining is { } row ? Http.Json(new { userId, purged, remaining = row.Boolean("remaining") }) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Identities(HttpContext context, CancellationToken token)
    {
        var rows = await data.Query(M04Sql.Identities, [Actor(context)], token);
        return Http.Json(new { identities = rows.Rows.Select(row => new { id = row.Text("id"), provider = row.Text("provider"),
            linkedAt = row.Text("linked_at") }).ToArray() });
    }

    public async Task<IResult> Link(ExternalIdentityLink body, HttpContext context, CancellationToken token)
    {
        if (body.Provider is null || !ProviderPattern.IsMatch(body.Provider) || body.Proof is not { Length: > 0 and <= 2048 } || string.IsNullOrWhiteSpace(body.Proof))
            return Http.Error(Http.Invalid);
        var provider = context.RequestServices.GetService<IExternalIdentityProvider>();
        if (provider is null) return Http.Error(Http.Unavailable);
        var identity = await provider.VerifyAsync(body.Provider, body.Proof, token);
        if (identity is null || identity.Provider != body.Provider || identity.Subject is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(identity.Subject))
            return Http.Error(Http.Forbidden);
        return await LinkIdentity(identity, Actor(context), token);
    }

    internal async Task<IResult> LinkIdentity(ExternalIdentity identity, string actor, CancellationToken token)
    {
        if (identity.Subject is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(identity.Subject))
            return Http.Error(Http.Forbidden);
        var subject = TokenService.Hash(identity.Provider + ":" + identity.Subject);
        var matches = (await data.Query(M04Sql.Identity, [identity.Provider, subject, actor, identity.Provider], token)).Rows;
        var matched = matches.FirstOrDefault(value => value.Text("provider") == identity.Provider && value.Text("subject_hash") == subject);
        if (matched.ValueKind == JsonValueKind.Object)
        {
            if (matched.Text("user_id") != actor || matched.Text("provider") != identity.Provider || matched.Text("subject_hash") != subject) return Http.Error(Http.Conflict);
            return Http.Json(new { id = matched.Text("id"), userId = actor, provider = identity.Provider, linked = true });
        }
        if (matches.Any(value => value.Text("user_id") == actor && value.Text("provider") == identity.Provider)) return Http.Error(Http.Conflict);
        var row = (await data.Query(M04Sql.IdentityLink, [TokenService.NewId(), actor, identity.Provider, subject, Now, identity.Provider, subject, actor, identity.Provider], token)).First;
        if (row is not { } linked) return Http.Error(Http.Conflict);
        return Http.Json(new { id = linked.Text("id"), userId = actor, provider = identity.Provider, linked = true }, 201);
    }

    public async Task<IResult> Unlink(string provider, HttpContext context, CancellationToken token)
    {
        if (!ProviderPattern.IsMatch(provider)) return Http.Error(Http.Invalid);
        var actor = Actor(context);
        var row = (await data.Query(M04Sql.IdentityUnlink, [TokenService.NewId(), actor, provider, Now], token)).First;
        return row is not { } unlinked || !unlinked.Boolean("linked") ? Http.Error(Http.NotFound) : Http.Json(new { provider, linked = false });
    }

    private async Task<IResult> Command(string tripId, string operation, string key, string fingerprint, string resource, long? revision,
        string? kind, string body, HttpContext context, CancellationToken token)
    {
        var actor = Actor(context);
        var hash = ReplayHash(tripId, actor, key);
        var existing = (await data.Query(M04Sql.Command, [tripId, actor, key, hash], token)).First;
        if (existing is { } prior)
        {
            if (prior.OptionalText("marker") is not null) return Http.Error(Http.Conflict);
            if (prior.Text("fingerprint") != fingerprint) return Http.Error(Http.Conflict);
            Replays.Add(1, new KeyValuePair<string, object?>("operation", operation));
            return await CommandResult(prior, tripId, token, 200);
        }
        var sql = operation switch { "message.create" => M04Sql.Create, "message.edit" => M04Sql.EditMessage, _ => M04Sql.EditTrip };
        object?[] args = operation switch
        {
            "message.create" => [TokenService.NewId(), tripId, actor, operation, key, fingerprint, resource, revision, Now, kind, body,
                revision, tripId, revision, tripId, actor, hash],
            "message.edit" => [TokenService.NewId(), tripId, actor, operation, key, fingerprint, resource, revision, Now, kind, body,
                tripId, resource, revision, tripId, actor, tripId, resource, hash],
            _ => [TokenService.NewId(), tripId, actor, operation, key, fingerprint, resource, revision, Now, kind, body,
                tripId, revision, tripId, actor, hash]
        };
        var row = (await data.Query(sql, args, token)).First;
        if (row is null)
        {
            var winner = (await data.Query(M04Sql.Command, [tripId, actor, key, hash], token)).First;
            if (winner is { } raced && raced.OptionalText("marker") is null && raced.Text("fingerprint") == fingerprint)
            {
                Replays.Add(1, new KeyValuePair<string, object?>("operation", operation));
                return await CommandResult(raced, tripId, token, 200);
            }
            return Http.Error(await Access(tripId, context, token) is null ? Http.NotFound : Http.Conflict);
        }
        return await CommandResult(row.Value, tripId, token, operation == "message.create" ? 201 : 200);
    }

    private async Task<IResult> CommandResult(JsonElement row, string tripId, CancellationToken token, int status)
    {
        var operation = row.Text("operation");
        if (row.Text("status") == "conflicted")
        {
            var conflict = (await data.Query(M04Sql.Conflict, [row.Text("id")], token)).First;
            if (conflict is not { } value) return Http.Error(Http.Conflict);
            ConflictCount.Add(1, new KeyValuePair<string, object?>("operation", operation));
            return Results.Json(new { error = new { code = "conflict", message = "The revision changed. Refresh and explicitly retry with the current revision." },
                conflict = Conflict(value) }, statusCode: 409);
        }
        var resource = row.Text("resource_id");
        if (operation == "trip.edit")
        {
            var trip = (await data.Query(M04Sql.Trip, [tripId], token)).First;
            return trip is { } current ? Http.Json(new { id = tripId, title = current.Text("title"), revision = current.Number("revision"),
                archivedAt = current.OptionalText("archived_at") }, status) : Http.Error(Http.NotFound);
        }
        var message = (await data.Query(M04Sql.Message, [tripId, resource], token)).First;
        return message is { } valueMessage ? Http.Json(Message(valueMessage), status) : Http.Error(Http.NotFound);
    }

    private async Task<string?> Access(string tripId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return null;
        return (await data.Query(Sql.Member, [tripId, Actor(context)], token)).First?.Text("role");
    }

    private static string Actor(HttpContext context) => Http.Principal(context).UserId;
    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out _);
    private static bool Text(string? value, int max) => value is not null && value.Trim().Length >= 1 && value.Trim().Length <= max && value.Length <= max * 2 &&
        !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
    private static bool TryKey(string? body, HttpContext context, out string key)
    {
        var header = context.Request.Headers["Idempotency-Key"];
        if (header.Count == 0) header = context.Request.Headers["X-Idempotency-Key"];
        key = header.Count > 0 ? header.ToString() : body ?? TokenService.NewId();
        return header.Count <= 1 && (header.Count == 0 || body is null || body == key) && KeyPattern.IsMatch(key);
    }
    private static string Fingerprint(string operation, string target, string text, long? revision) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { operation, target, text, revision?.ToString() ?? "" }))));
    internal static string ReplayHash(string trip, string actor, string key) => TokenService.Hash(string.Join('\0', trip, actor, key));
    private static object Message(JsonElement row) => new { id = row.Text("id"), tripId = row.Text("trip_id"), authorId = row.Text("author_id"),
        kind = row.Text("kind"), body = row.Text("body"), revision = row.Number("revision"), createdAt = row.Text("created_at"), updatedAt = row.Text("updated_at") };
    private static object Conflict(JsonElement row) => new { id = row.Text("id"), tripId = row.Text("trip_id"), actorId = row.Text("actor_id"),
        commandId = row.Text("command_id"), resourceId = row.Text("resource_id"), operation = row.Text("operation"),
        expectedRevision = row.Number("expected_revision"), currentRevision = row.Number("current_revision"), createdAt = row.Text("created_at") };
    private static IResult Denied(string operation)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(Http.Forbidden);
    }
}

internal static class M04Sql
{
    public const string Messages = "SELECT * FROM collaboration_messages WHERE trip_id=? AND (? IS NULL OR kind=?) ORDER BY created_at,id";
    public const string Message = "SELECT * FROM collaboration_messages WHERE trip_id=? AND id=?";
    public const string Trip = "SELECT t.title,t.revision,l.archived_at FROM trips t LEFT JOIN trip_lifecycle l ON l.trip_id=t.id WHERE t.id=?";
    public const string Command = """
        SELECT c.*,m.id AS marker FROM (SELECT 1) dummy
        LEFT JOIN collaboration_commands c ON c.trip_id=? AND c.actor_id=? AND c.key=?
        LEFT JOIN collaboration_replay_markers m ON m.id=?
        WHERE c.id IS NOT NULL OR m.id IS NOT NULL
        """;
    public const string Conflicts = "SELECT * FROM collaboration_conflicts WHERE trip_id=? ORDER BY created_at,id";
    public const string Conflict = "SELECT * FROM collaboration_conflicts WHERE command_id=?";
    public const string History = "SELECT id,actor_id,action,revision,created_at FROM audit_events WHERE trip_id=? ORDER BY created_at,id";
    public const string PurgeTarget = """
        SELECT EXISTS(SELECT 1 FROM users WHERE id=?) AS exists_user,
          EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?) AS member
        """;
    public const string PurgeCandidates = "SELECT id,key FROM collaboration_commands WHERE trip_id=? AND actor_id=? ORDER BY created_at,id LIMIT 40";
    public const string Purge = """
        INSERT INTO collaboration_purge_commands(id,trip_id,actor_id,target_user_id,created_at,commands,purged)
        SELECT ?,?,?,?,?,?,(SELECT COUNT(*) FROM collaboration_commands c JOIN json_each(?) j ON c.id=json_extract(j.value,'$.id')
          WHERE c.trip_id=? AND c.actor_id=?)
        WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM users WHERE id=?)
          AND NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?)
        RETURNING purged
        """;
    public const string PurgeRemaining = """
        SELECT EXISTS(SELECT 1 FROM collaboration_commands WHERE trip_id=? AND actor_id=? LIMIT 1) AS remaining
        WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM users WHERE id=?)
          AND NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?)
        """;
    public const string Identities = "SELECT id,provider,linked_at FROM external_identity_links WHERE user_id=? ORDER BY provider";
    public const string Identity = "SELECT id,user_id,provider,subject_hash FROM external_identity_links WHERE (provider=? AND subject_hash=?) OR (user_id=? AND provider=?)";
    public const string IdentitySignIn = """
        INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at)
        SELECT ?,i.user_id,?,?,?,? FROM external_identity_links i JOIN users u ON u.id=i.user_id
        WHERE i.provider=? AND i.subject_hash=?
          AND NOT EXISTS (SELECT 1 FROM sessions WHERE id=? OR token_hash=?)
        RETURNING id,user_id
        """;
    public const string IdentityLink = """
        INSERT INTO external_identity_commands(id,user_id,provider,subject_hash,created_at)
        SELECT ?,?,?,?,? WHERE NOT EXISTS (SELECT 1 FROM external_identity_links WHERE provider=? AND subject_hash=?)
          AND NOT EXISTS (SELECT 1 FROM external_identity_links WHERE user_id=? AND provider=?)
        ON CONFLICT DO NOTHING RETURNING id
        """;
    public const string IdentityUnlink = """
        WITH request AS (SELECT ? AS id, ? AS user_id, ? AS provider, ? AS created_at)
        INSERT INTO oidc_continuations(id,kind,user_id,provider,created_at,linked)
        SELECT id,'unlink',user_id,provider,created_at,EXISTS (SELECT 1 FROM external_identity_links WHERE user_id=request.user_id AND provider=request.provider)
        FROM request WHERE EXISTS (SELECT 1 FROM external_identity_links WHERE user_id=request.user_id AND provider=request.provider)
          OR EXISTS (SELECT 1 FROM oidc_continuations WHERE kind='link' AND user_id=request.user_id AND provider=request.provider
            AND consumed_at IS NULL AND expires_at>request.created_at
            AND generation=COALESCE((SELECT generation FROM oidc_generations WHERE user_id=request.user_id AND provider=request.provider),'initial'))
        RETURNING linked
        """;
    public const string ContinuationCreate = """
        INSERT INTO oidc_continuations(id,kind,user_id,provider,session_id,expires_at,created_at,generation)
        SELECT ?,'link',?,?,?,?,?,COALESCE((SELECT generation FROM oidc_generations WHERE user_id=? AND provider=?),'initial')
        WHERE EXISTS (SELECT 1 FROM sessions WHERE id=? AND user_id=? AND revoked_at IS NULL AND expires_at>?)
        ON CONFLICT(id) DO NOTHING RETURNING id
        """;
    public const string ContinuationBind = """
        UPDATE oidc_continuations SET subject_hash=?,link_id=?,expires_at=?
        WHERE kind='link' AND id=? AND user_id=? AND provider=? AND session_id=? AND subject_hash IS NULL AND consumed_at IS NULL AND expires_at>?
          AND generation=COALESCE((SELECT generation FROM oidc_generations WHERE user_id=? AND provider=?),'initial')
        RETURNING id
        """;
    public const string ContinuationComplete = """
        UPDATE oidc_continuations SET consumed_at=?,result=CASE
          WHEN EXISTS (SELECT 1 FROM external_identity_links WHERE provider=? AND subject_hash=? AND user_id=?) THEN 'linked'
          WHEN EXISTS (SELECT 1 FROM external_identity_links WHERE (provider=? AND subject_hash=?) OR (user_id=? AND provider=?)) THEN 'conflict'
          ELSE 'linked' END
        WHERE kind='link' AND id=? AND user_id=? AND provider=? AND session_id=? AND subject_hash=? AND expires_at>? AND consumed_at IS NULL
          AND EXISTS (SELECT 1 FROM sessions WHERE id=? AND user_id=? AND revoked_at IS NULL AND expires_at>?)
          AND generation=COALESCE((SELECT generation FROM oidc_generations WHERE user_id=? AND provider=?),'initial')
        RETURNING id,result
        """;
    private const string Insert = """
        INSERT INTO collaboration_commands(id,trip_id,actor_id,operation,key,fingerprint,resource_id,revision,created_at,message_kind,body,status)
        SELECT ?,?,?,?,?,?,?,?,?,?,?,
        """;
    private const string ConflictStatus = "CASE WHEN ";
    private const string Tail = " THEN 'applied' ELSE 'conflicted' END WHERE ";
    public const string Create = Insert + ConflictStatus + "? IS NULL OR EXISTS (SELECT 1 FROM trips WHERE id=? AND revision=?)" + Tail + """
        EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
        AND NOT EXISTS (SELECT 1 FROM collaboration_replay_markers WHERE id=?)
        ON CONFLICT(trip_id,actor_id,key) DO NOTHING RETURNING *
        """;
    public const string EditMessage = Insert + ConflictStatus + "EXISTS (SELECT 1 FROM collaboration_messages WHERE trip_id=? AND id=? AND revision=?)" + Tail + """
        EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
        AND EXISTS (SELECT 1 FROM collaboration_messages WHERE trip_id=? AND id=?)
        AND NOT EXISTS (SELECT 1 FROM collaboration_replay_markers WHERE id=?)
        ON CONFLICT(trip_id,actor_id,key) DO NOTHING RETURNING *
        """;
    public const string EditTrip = Insert + ConflictStatus + "EXISTS (SELECT 1 FROM trips WHERE id=? AND revision=?)" + Tail + """
        EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
        AND NOT EXISTS (SELECT 1 FROM collaboration_replay_markers WHERE id=?)
        ON CONFLICT(trip_id,actor_id,key) DO NOTHING RETURNING *
        """;
}
