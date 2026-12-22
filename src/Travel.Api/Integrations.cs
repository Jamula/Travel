using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

[JsonConverter(typeof(JsonStringEnumConverter<IntegrationKind>))]
public enum IntegrationKind { Email, Calendar, Travel, Loyalty, CreditCard }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationEventStatus>))]
public enum IntegrationEventStatus { Unverified, Suggested, Confirmed, Cancelled, Conflicted }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationFailure>))]
public enum IntegrationFailure
{
    InvalidRequest, Forbidden, NotFound, Conflict, InvalidSignature, Revoked, CredentialUnavailable,
    ProviderUnavailable, RateLimited, Timeout, ServerError, Unavailable, InvalidResponse
}
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationEventOutcome>))]
public enum IntegrationEventOutcome { Accepted, Duplicate, OutOfOrder }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationSuggestionType>))]
public enum IntegrationSuggestionType { Benefit, Credit, Spending }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationSuggestionStatus>))]
public enum IntegrationSuggestionStatus { Sourced, Unverified }

public sealed record IntegrationDelivery(string Provider, IntegrationKind Kind, string CredentialId, string EventId,
    long Sequence, DateTimeOffset OccurredAt, string? Signature, string Payload, string? SubjectId = null,
    IntegrationEventStatus Status = IntegrationEventStatus.Unverified)
{
    public IntegrationEvent Event => new(EventId, Sequence, OccurredAt, Kind, Provider, SubjectId, Status, Payload);
}

public sealed record IntegrationEvent(string EventId, long Sequence, DateTimeOffset OccurredAt, IntegrationKind Kind,
    string Provider, string? SubjectId, IntegrationEventStatus Status, [property: JsonIgnore] string Payload);

public sealed record IntegrationState(string EventId, long Sequence, DateTimeOffset OccurredAt, IntegrationEventStatus Status);
public sealed record IntegrationEventResult(IntegrationEventOutcome Outcome, IntegrationState State);
public sealed record IntegrationSnapshot(IntegrationKind Kind, string Provider, string? SubjectId, DateTimeOffset CheckedAt,
    IReadOnlyList<IntegrationEvent> Events);
public sealed record IntegrationRevocation(string Provider, IntegrationKind Kind, string CredentialId, DateTimeOffset RevokedAt);
public sealed record IntegrationFallbackRequest(string Provider, string Source, DateTimeOffset CheckedAt, bool AutomaticSync = false);
public sealed record IntegrationFallback(string Provider, string Source, DateTimeOffset CheckedAt, bool AutomaticSync = false);
public sealed record IntegrationSuggestionRequest(IntegrationKind Kind, string Provider, IntegrationSuggestionType Type,
    IntegrationSuggestionSource? Source = null);
public sealed record IntegrationSuggestionSource(string Provider, IntegrationKind Kind, IntegrationSuggestionType Type,
    string Reference, DateTimeOffset CheckedAt);
public sealed record IntegrationSuggestion(IntegrationSuggestionStatus Status, string? SourceReference, DateTimeOffset? CheckedAt,
    bool Guaranteed = false, bool SpendingExecuted = false);
public sealed record IntegrationProviderRequest(string Provider, IntegrationKind Kind, string? SubjectId = null);
public sealed record IntegrationFetchRequest(string CredentialId, string? SubjectId = null);

public sealed record IntegrationResult<T>(T? Value, IntegrationFailure? Failure, int Attempts = 1, bool Retryable = false) where T : class
{
    public bool Succeeded => Value is not null && Failure is null;
    public bool BookingConfirmed => false;
    public static IntegrationResult<T> Ok(T value, int attempts = 1) => new(value, null, attempts);
    public static IntegrationResult<T> Fail(IntegrationFailure failure, int attempts = 1) =>
        new(null, failure, attempts, IntegrationContracts.Transient(failure));
}

public sealed class IntegrationCredential(string id, string provider, string secret)
{
    public string Id { get; } = id;
    public string Provider { get; } = provider;
    internal string Secret { get; } = secret;
    public override string ToString() => "[redacted]";
}

public interface IIntegrationCredentialStore
{
    Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token);
}

public interface IIntegrationProviderTransport
{
    Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, CancellationToken token);
}

public interface IIntegrationAdapter
{
    IntegrationKind Kind { get; }
    string Provider { get; }
    Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential,
        IIntegrationProviderTransport transport, CancellationToken token);
}

public sealed class IntegrationProviderException(IntegrationFailure failure, TimeSpan? retryAfter = null)
    : Exception("Provider operation failed.")
{
    public IntegrationFailure Failure { get; } = failure;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record IntegrationRetryPolicy
{
    public int MaxAttempts { get; }
    public TimeSpan InitialDelay { get; }
    public TimeSpan MaxDelay { get; }
    public TimeSpan AttemptTimeout { get; }

    public IntegrationRetryPolicy(int MaxAttempts = 3, TimeSpan? InitialDelay = null, TimeSpan? MaxDelay = null, TimeSpan? AttemptTimeout = null)
    {
        if (MaxAttempts is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(MaxAttempts));
        this.MaxAttempts = MaxAttempts;
        this.InitialDelay = InitialDelay ?? TimeSpan.FromMilliseconds(250);
        this.MaxDelay = MaxDelay ?? TimeSpan.FromSeconds(5);
        this.AttemptTimeout = AttemptTimeout ?? TimeSpan.FromSeconds(10);
        if (this.InitialDelay < TimeSpan.Zero || this.MaxDelay < this.InitialDelay || this.MaxDelay > TimeSpan.FromSeconds(30) ||
            this.AttemptTimeout <= TimeSpan.Zero || this.AttemptTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(InitialDelay));
    }
}

public static class IntegrationSignature
{
    public static string Sign(IntegrationCredential credential, IntegrationEvent evt)
    {
        if (string.IsNullOrWhiteSpace(credential.Secret)) throw new ArgumentException("A server credential secret is required.", nameof(credential));
        if (credential.Provider != evt.Provider) throw new ArgumentException("The credential must belong to the provider.", nameof(credential));
        var bytes = HMACSHA256.HashData(Encoding.UTF8.GetBytes(credential.Secret), Encoding.UTF8.GetBytes(Canonical(evt)));
        return "hmac-sha256:" + Convert.ToHexString(bytes);
    }

    public static bool Valid(IntegrationCredential credential, IntegrationEvent evt, string? signature)
    {
        if (credential.Provider != evt.Provider || string.IsNullOrWhiteSpace(credential.Secret) || signature is null || signature.Length != 76 ||
            !signature.StartsWith("hmac-sha256:", StringComparison.Ordinal)) return false;
        var encoded = signature[12..];
        if (!encoded.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F')) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(encoded), HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(credential.Secret), Encoding.UTF8.GetBytes(Canonical(evt))));
    }

    internal static string Hash(IntegrationEvent evt) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(evt))));

    private static string Canonical(IntegrationEvent evt) => string.Join('\n', evt.Provider, IntegrationContracts.Kind(evt.Kind),
        evt.EventId, evt.Sequence.ToString(CultureInfo.InvariantCulture), evt.OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        evt.SubjectId ?? "", IntegrationContracts.Status(evt.Status), evt.Payload);
}

public static class IntegrationContracts
{
    private static readonly Regex Identifier = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex Reference = new("^[A-Za-z0-9_.:/-]{1,256}$", RegexOptions.CultureInvariant);

    public static string Kind(IntegrationKind kind) => kind switch
    {
        IntegrationKind.Email => "email", IntegrationKind.Calendar => "calendar", IntegrationKind.Travel => "travel",
        IntegrationKind.Loyalty => "loyalty", IntegrationKind.CreditCard => "credit-card", _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static IntegrationKind? ParseKind(string? value) => value switch
    {
        "email" => IntegrationKind.Email, "calendar" => IntegrationKind.Calendar, "travel" => IntegrationKind.Travel,
        "loyalty" => IntegrationKind.Loyalty, "credit-card" => IntegrationKind.CreditCard, _ => null
    };

    public static string Status(IntegrationEventStatus status) => status switch
    {
        IntegrationEventStatus.Unverified => "unverified", IntegrationEventStatus.Suggested => "suggested",
        IntegrationEventStatus.Confirmed => "confirmed", IntegrationEventStatus.Cancelled => "cancelled",
        IntegrationEventStatus.Conflicted => "conflicted", _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static IntegrationEventStatus ParseStatus(string value) => value switch
    {
        "unverified" => IntegrationEventStatus.Unverified, "suggested" => IntegrationEventStatus.Suggested,
        "confirmed" => IntegrationEventStatus.Confirmed, "cancelled" => IntegrationEventStatus.Cancelled,
        "conflicted" => IntegrationEventStatus.Conflicted, _ => throw new FormatException("Unsupported provider event status.")
    };

    public static string FailureCode(IntegrationFailure failure) => failure switch
    {
        IntegrationFailure.InvalidRequest => "invalid_request", IntegrationFailure.Forbidden => "forbidden",
        IntegrationFailure.NotFound => "not_found", IntegrationFailure.Conflict => "conflict",
        IntegrationFailure.InvalidSignature => "invalid_signature", IntegrationFailure.Revoked => "revoked",
        IntegrationFailure.CredentialUnavailable => "credential_unavailable", IntegrationFailure.ProviderUnavailable => "provider_unavailable",
        IntegrationFailure.RateLimited => "rate_limited", IntegrationFailure.Timeout => "timeout",
        IntegrationFailure.ServerError => "server_error", IntegrationFailure.Unavailable => "unavailable",
        IntegrationFailure.InvalidResponse => "invalid_response", _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    public static bool ValidIdentifier(string? value) => value is not null && Identifier.IsMatch(value);
    public static bool ValidReference(string? value) => value is not null && Reference.IsMatch(value);
    public static bool ValidKind(IntegrationKind kind) => Enum.IsDefined(kind);
    public static bool ValidEvent(IntegrationEvent? evt) => evt is not null && ValidKind(evt.Kind) && ValidIdentifier(evt.Provider) &&
        ValidIdentifier(evt.EventId) && evt.Sequence > 0 && Enum.IsDefined(evt.Status) && (evt.SubjectId is null || ValidIdentifier(evt.SubjectId)) &&
        evt.Payload is not null && evt.Payload.Length <= 32768 && evt.OccurredAt != default;

    public static IntegrationFailure? SuggestionFailure(IntegrationSuggestionRequest request)
    {
        if (!ValidKind(request.Kind) || !ValidIdentifier(request.Provider) || !Enum.IsDefined(request.Type) ||
            request.Type switch
            {
                IntegrationSuggestionType.Benefit => request.Kind is not (IntegrationKind.Loyalty or IntegrationKind.Travel),
                IntegrationSuggestionType.Credit or IntegrationSuggestionType.Spending => request.Kind is not IntegrationKind.CreditCard,
                _ => true
            }) return IntegrationFailure.InvalidRequest;
        return null;
    }

    public static IntegrationSuggestion Suggest(IntegrationSuggestionRequest request, DateTimeOffset now)
    {
        if (SuggestionFailure(request) is { } failure) throw new ArgumentOutOfRangeException(nameof(request), FailureCode(failure));
        var source = request.Source;
        return source is not null && source.Provider == request.Provider && source.Kind == request.Kind && source.Type == request.Type &&
            ValidReference(source.Reference) && source.CheckedAt != default && source.CheckedAt <= now
                ? new(IntegrationSuggestionStatus.Sourced, source.Reference, source.CheckedAt)
                : new(IntegrationSuggestionStatus.Unverified, null, null);
    }

    public static IntegrationFallback? Fallback(IntegrationFallbackRequest request, DateTimeOffset now) =>
        ValidIdentifier(request.Provider) && ValidReference(request.Source) && !request.AutomaticSync &&
        request.CheckedAt != default && request.CheckedAt <= now
            ? new(request.Provider, request.Source, request.CheckedAt) : null;

    public static IntegrationFailure NormalizedFailure(IntegrationFailure failure) => failure is IntegrationFailure.RateLimited or
        IntegrationFailure.Timeout or IntegrationFailure.ServerError or IntegrationFailure.Unavailable or IntegrationFailure.InvalidResponse or
        IntegrationFailure.CredentialUnavailable or IntegrationFailure.Revoked or IntegrationFailure.ProviderUnavailable or
        IntegrationFailure.InvalidRequest ? failure : IntegrationFailure.Unavailable;

    public static bool Transient(IntegrationFailure failure) => failure is IntegrationFailure.RateLimited or IntegrationFailure.Timeout or
        IntegrationFailure.ServerError or IntegrationFailure.Unavailable;
}

public sealed class IntegrationService(IWorkerGateway data, IIntegrationCredentialStore credentials,
    IEnumerable<IIntegrationAdapter> adapters, TimeProvider clock, IntegrationRetryPolicy? retry = null,
    IIntegrationProviderTransport? transport = null)
{
    private readonly IReadOnlyList<IIntegrationAdapter> adapters = ValidateAdapters(adapters);
    private readonly IntegrationRetryPolicy retry = retry ?? new IntegrationRetryPolicy();
    private readonly IIntegrationProviderTransport transport = transport ?? UnavailableIntegrationTransport.Instance;

    public async Task<IntegrationResult<IntegrationEventResult>> IngestAsync(string tripId, IntegrationDelivery delivery, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(delivery.Kind, "ingest");
        if (!IntegrationContracts.ValidKind(delivery.Kind) || !IntegrationContracts.ValidIdentifier(tripId) ||
            !IntegrationContracts.ValidIdentifier(delivery.Provider) || !IntegrationContracts.ValidIdentifier(delivery.CredentialId) ||
            !IntegrationContracts.ValidEvent(delivery.Event))
            return Fail<IntegrationEventResult>(activity, IntegrationFailure.InvalidRequest);
        if ((await data.Query(IntegrationSql.Trip, [tripId], token)).First is null)
            return Fail<IntegrationEventResult>(activity, IntegrationFailure.NotFound);
        if (await Revoked(tripId, delivery.Provider, delivery.CredentialId, token))
            return Fail<IntegrationEventResult>(activity, IntegrationFailure.Revoked);
        var credential = await Credential(delivery.Provider, delivery.CredentialId, token);
        if (credential is null) return Fail<IntegrationEventResult>(activity, IntegrationFailure.CredentialUnavailable);
        if (!IntegrationSignature.Valid(credential, delivery.Event, delivery.Signature))
            return Fail<IntegrationEventResult>(activity, IntegrationFailure.InvalidSignature);
        var evt = delivery.Event;
        var hash = IntegrationSignature.Hash(evt);
        var row = (await data.Query(IntegrationSql.Event, [tripId, IntegrationContracts.Kind(evt.Kind), evt.Provider, evt.EventId,
            evt.Sequence, Http.Stamp(evt.OccurredAt), evt.SubjectId ?? "", IntegrationContracts.Status(evt.Status), hash, tripId], token)).First;
        if (row is null) return Fail<IntegrationEventResult>(activity, IntegrationFailure.NotFound);
        if (row.Value.Text("event_hash") != hash) return Fail<IntegrationEventResult>(activity, IntegrationFailure.Conflict);
        if (row.Value.Number("attempts") > 1)
        {
            var state = await State(tripId, evt, token);
            if (state is null) return Fail<IntegrationEventResult>(activity, IntegrationFailure.NotFound);
            IntegrationTelemetry.Finish(activity, "duplicate");
            return IntegrationResult<IntegrationEventResult>.Ok(new(IntegrationEventOutcome.Duplicate, state));
        }
        var current = await State(tripId, evt, token);
        if (current is null) return Fail<IntegrationEventResult>(activity, IntegrationFailure.NotFound);
        var outcome = current.EventId == evt.EventId ? IntegrationEventOutcome.Accepted : IntegrationEventOutcome.OutOfOrder;
        IntegrationTelemetry.Finish(activity, outcome == IntegrationEventOutcome.Accepted ? "ok" : "out_of_order");
        return IntegrationResult<IntegrationEventResult>.Ok(new(outcome, current));
    }

    public async Task<IntegrationResult<IntegrationSnapshot>> FetchAsync(string tripId, string actorId, IntegrationKind kind, string provider,
        string credentialId, string? subjectId = null, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(kind, "fetch");
        if (!IntegrationContracts.ValidKind(kind) || !IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) ||
            !IntegrationContracts.ValidIdentifier(provider) || !IntegrationContracts.ValidIdentifier(credentialId) ||
            subjectId is not null && !IntegrationContracts.ValidIdentifier(subjectId))
            return Fail<IntegrationSnapshot>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationSnapshot>(activity, IntegrationFailure.Forbidden);
        if (adapters.FirstOrDefault(adapter => adapter.Kind == kind && adapter.Provider == provider) is not { } adapter)
            return Fail<IntegrationSnapshot>(activity, IntegrationFailure.ProviderUnavailable);
        var attempts = 0;
        var failure = IntegrationFailure.Unavailable;
        var delay = retry.InitialDelay;
        while (attempts < retry.MaxAttempts)
        {
            token.ThrowIfCancellationRequested();
            if (await Revoked(tripId, provider, credentialId, token))
                return Fail<IntegrationSnapshot>(activity, IntegrationFailure.Revoked, attempts);
            var credential = await Credential(provider, credentialId, token);
            if (credential is null) return Fail<IntegrationSnapshot>(activity, IntegrationFailure.CredentialUnavailable, attempts);
            attempts++;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(retry.AttemptTimeout);
            try
            {
                var fetched = await adapter.FetchAsync(new(provider, kind, subjectId), credential, transport, timeout.Token);
                if (fetched is null || fetched.Count > 1000 || fetched.Any(evt => !IntegrationContracts.ValidEvent(evt) ||
                    evt.Kind != kind || evt.Provider != provider || subjectId is not null && evt.SubjectId != subjectId) ||
                    fetched.Select(evt => evt.EventId).Distinct(StringComparer.Ordinal).Count() != fetched.Count)
                {
                    failure = IntegrationFailure.InvalidResponse;
                    break;
                }
                IntegrationTelemetry.Finish(activity, "ok", attempts);
                return IntegrationResult<IntegrationSnapshot>.Ok(new(kind, provider, subjectId, clock.GetUtcNow(), fetched.ToArray()), attempts);
            }
            catch (IntegrationProviderException exception)
            {
                failure = IntegrationContracts.NormalizedFailure(exception.Failure);
                if (IntegrationContracts.Transient(failure) && exception.RetryAfter is { } after && after > delay) delay = after;
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException && !token.IsCancellationRequested)
            {
                failure = IntegrationFailure.Timeout;
            }
            catch (HttpRequestException)
            {
                failure = IntegrationFailure.Unavailable;
            }
            if (attempts >= retry.MaxAttempts || !IntegrationContracts.Transient(failure)) break;
            IntegrationTelemetry.Retry(activity, failure);
            var wait = delay > retry.MaxDelay ? retry.MaxDelay : delay;
            await Task.Delay(wait, clock, token);
            delay = delay == TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(retry.MaxDelay.Ticks, delay.Ticks * 2));
        }
        return Fail<IntegrationSnapshot>(activity, failure, attempts);
    }

    public async Task<IntegrationResult<IntegrationRevocation>> RevokeAsync(string tripId, string actorId, IntegrationKind kind,
        string provider, string credentialId, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(kind, "revoke");
        if (!IntegrationContracts.ValidKind(kind) || !IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) ||
            !IntegrationContracts.ValidIdentifier(provider) || !IntegrationContracts.ValidIdentifier(credentialId))
            return Fail<IntegrationRevocation>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationRevocation>(activity, IntegrationFailure.Forbidden);
        var row = (await data.Query(IntegrationSql.Revoke, [tripId, IntegrationContracts.Kind(kind), provider, credentialId,
            Http.Stamp(clock.GetUtcNow())], token)).First;
        if (row is null) return Fail<IntegrationRevocation>(activity, IntegrationFailure.NotFound);
        IntegrationTelemetry.Finish(activity, "ok");
        return IntegrationResult<IntegrationRevocation>.Ok(new(provider, kind, credentialId,
            DateTimeOffset.Parse(row.Value.Text("revoked_at"), CultureInfo.InvariantCulture)));
    }

    public async Task<IntegrationResult<IntegrationFallback>> SelectFallbackAsync(string tripId, string actorId, IntegrationKind kind,
        IntegrationFallbackRequest request, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(kind, "fallback");
        if (!IntegrationContracts.ValidKind(kind) || !IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId))
            return Fail<IntegrationFallback>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationFallback>(activity, IntegrationFailure.Forbidden);
        if (IntegrationContracts.Fallback(request, clock.GetUtcNow()) is not { } fallback)
            return Fail<IntegrationFallback>(activity, IntegrationFailure.InvalidRequest);
        var row = (await data.Query(IntegrationSql.Fallback, [tripId, IntegrationContracts.Kind(kind), request.Provider, request.Source,
            Http.Stamp(request.CheckedAt), tripId], token)).First;
        if (row is null) return Fail<IntegrationFallback>(activity, IntegrationFailure.NotFound);
        IntegrationTelemetry.Finish(activity, "ok");
        return IntegrationResult<IntegrationFallback>.Ok(fallback);
    }

    public async Task<IntegrationResult<IntegrationFallback>> FallbackAsync(string tripId, string actorId, IntegrationKind kind,
        string provider, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(kind, "fallback");
        if (!IntegrationContracts.ValidKind(kind) || !IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) ||
            !IntegrationContracts.ValidIdentifier(provider)) return Fail<IntegrationFallback>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationFallback>(activity, IntegrationFailure.Forbidden);
        var row = (await data.Query(IntegrationSql.ReadFallback, [tripId, IntegrationContracts.Kind(kind), provider], token)).First;
        if (row is null) return Fail<IntegrationFallback>(activity, IntegrationFailure.NotFound);
        IntegrationTelemetry.Finish(activity, "ok");
        return IntegrationResult<IntegrationFallback>.Ok(new(provider, row.Value.Text("source"),
            DateTimeOffset.Parse(row.Value.Text("checked_at"), CultureInfo.InvariantCulture), row.Value.Boolean("automatic_sync")));
    }

    public async Task<IntegrationResult<IntegrationState>> StateAsync(string tripId, string actorId, IntegrationKind kind,
        string provider, string? subjectId = null, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(kind, "ingest");
        if (!IntegrationContracts.ValidKind(kind) || !IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) ||
            !IntegrationContracts.ValidIdentifier(provider) || subjectId is not null && !IntegrationContracts.ValidIdentifier(subjectId))
            return Fail<IntegrationState>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationState>(activity, IntegrationFailure.Forbidden);
        var state = await State(tripId, kind, provider, subjectId, token);
        if (state is null) return Fail<IntegrationState>(activity, IntegrationFailure.NotFound);
        IntegrationTelemetry.Finish(activity, "ok");
        return IntegrationResult<IntegrationState>.Ok(state);
    }

    public async Task<IntegrationResult<IntegrationSuggestion>> SuggestAsync(string tripId, string actorId,
        IntegrationSuggestionRequest request, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(request.Kind, "suggest");
        if (!IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) ||
            IntegrationContracts.SuggestionFailure(request) is not null)
            return Fail<IntegrationSuggestion>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationSuggestion>(activity, IntegrationFailure.Forbidden);
        var suggestion = IntegrationContracts.Suggest(request, clock.GetUtcNow());
        IntegrationTelemetry.Finish(activity, suggestion.Status == IntegrationSuggestionStatus.Sourced ? "sourced" : "unverified");
        return IntegrationResult<IntegrationSuggestion>.Ok(suggestion);
    }

    public async Task<IntegrationResult<IntegrationLoyaltyPlan>> PlanLoyaltyAsync(string tripId, string actorId,
        IntegrationLoyaltyPlanRequest request, CancellationToken token = default)
    {
        using var activity = IntegrationTelemetry.Start(IntegrationKind.Loyalty, "plan");
        if (!IntegrationContracts.ValidIdentifier(tripId) || !IntegrationContracts.ValidIdentifier(actorId) || !IntegrationLoyaltyPlanning.Valid(request))
            return Fail<IntegrationLoyaltyPlan>(activity, IntegrationFailure.InvalidRequest);
        if (await Access(tripId, actorId, token) is not true) return Fail<IntegrationLoyaltyPlan>(activity, IntegrationFailure.Forbidden);
        var plan = await IntegrationLoyaltyPlanning.Plan(data, tripId, request, clock, token);
        if (plan is null) return Fail<IntegrationLoyaltyPlan>(activity, IntegrationFailure.InvalidRequest);
        var outcome = plan.Accounts.Any(account => account.Verification == IntegrationSuggestionStatus.Sourced) ||
            plan.Itinerary.Any(entry => entry.Rewards.Any(reward => reward.Source is not null)) ? "sourced" : "unverified";
        IntegrationTelemetry.Finish(activity, outcome);
        return IntegrationResult<IntegrationLoyaltyPlan>.Ok(plan);
    }

    private async Task<IntegrationCredential?> Credential(string provider, string credentialId, CancellationToken token)
    {
        IntegrationCredential? credential;
        try
        {
            credential = await credentials.GetAsync(provider, credentialId, token);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException or
            OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
        return credential?.Id == credentialId && credential.Provider == provider && !string.IsNullOrWhiteSpace(credential.Secret) ? credential : null;
    }

    private static IReadOnlyList<IIntegrationAdapter> ValidateAdapters(IEnumerable<IIntegrationAdapter> adapters)
    {
        var registered = adapters.ToArray();
        if (registered.GroupBy(adapter => (adapter.Kind, adapter.Provider)).Any(group => group.Count() > 1))
            throw new InvalidOperationException("Each integration kind and provider must have exactly one adapter.");
        return registered;
    }

    private async Task<bool?> Access(string tripId, string actorId, CancellationToken token) =>
        (await data.Query(Sql.Member, [tripId, actorId], token)).First?.Text("role") == "owner";

    private async Task<bool> Revoked(string tripId, string provider, string credentialId, CancellationToken token) =>
        (await data.Query(IntegrationSql.Revoked, [tripId, provider, credentialId], token)).First is not null;

    private Task<IntegrationState?> State(string tripId, IntegrationEvent evt, CancellationToken token) =>
        State(tripId, evt.Kind, evt.Provider, evt.SubjectId, token);

    private async Task<IntegrationState?> State(string tripId, IntegrationKind kind, string provider, string? subjectId, CancellationToken token)
    {
        var row = (await data.Query(IntegrationSql.State, [tripId, IntegrationContracts.Kind(kind), provider, subjectId ?? ""], token)).First;
        return row is { } value ? new(value.Text("event_id"), value.Number("sequence"),
            DateTimeOffset.Parse(value.Text("occurred_at"), CultureInfo.InvariantCulture), IntegrationContracts.ParseStatus(value.Text("status"))) : null;
    }

    private static IntegrationResult<T> Fail<T>(Activity? activity, IntegrationFailure failure, int attempts = 1) where T : class
    {
        IntegrationTelemetry.Finish(activity, IntegrationContracts.FailureCode(failure), attempts);
        return IntegrationResult<T>.Fail(failure, attempts);
    }

}

public static class IntegrationTelemetry
{
    public const string MeterName = "Travel.Api";
    private static readonly Counter<long> Calls = Observability.Meter.CreateCounter<long>("travel.integration.count");
    private static readonly Counter<long> Retries = Observability.Meter.CreateCounter<long>("travel.integration.retries");
    private static readonly Histogram<double> Duration = Observability.Meter.CreateHistogram<double>("travel.integration.duration", "ms");

    public static Activity? Start(IntegrationKind kind, string operation)
    {
        if (!IntegrationContracts.ValidKind(kind) || operation is not ("ingest" or "fetch" or "revoke" or "fallback" or "suggest" or "plan")) return null;
        var activity = Observability.Activities.StartActivity("integration." + operation, ActivityKind.Client) ??
            new Activity("integration." + operation).SetStartTime(DateTime.UtcNow);
        activity.SetTag("operation", "integration." + IntegrationContracts.Kind(kind) + "." + operation);
        return activity;
    }

    public static void Finish(Activity? activity, string outcome, int attempts = 1)
    {
        if (activity is null) return;
        var operation = activity.GetTagItem("operation")?.ToString() ?? "unknown";
        activity.SetTag("outcome", outcome);
        Calls.Add(1, new("operation", operation), new("outcome", outcome));
        Duration.Record((DateTime.UtcNow - activity.StartTimeUtc).TotalMilliseconds, new("operation", operation), new("outcome", outcome));
    }

    public static void Retry(Activity? activity, IntegrationFailure failure)
    {
        if (activity is null) return;
        var operation = activity.GetTagItem("operation")?.ToString() ?? "unknown";
        Retries.Add(1, new("operation", operation), new("outcome", IntegrationContracts.FailureCode(failure)));
    }
}

internal sealed class UnavailableIntegrationTransport : IIntegrationProviderTransport
{
    public static readonly UnavailableIntegrationTransport Instance = new();
    public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, CancellationToken token) =>
        throw new IntegrationProviderException(IntegrationFailure.ProviderUnavailable);
}
