using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Travel.Api.Data;

namespace Travel.Api;

[JsonConverter(typeof(JsonStringEnumConverter<IntegrationLoyaltyUnit>))]
public enum IntegrationLoyaltyUnit { Miles, Points }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationLoyaltyFreshness>))]
public enum IntegrationLoyaltyFreshness { Unknown, Current, Stale }
[JsonConverter(typeof(JsonStringEnumConverter<IntegrationLoyaltyExpiryState>))]
public enum IntegrationLoyaltyExpiryState { Unknown, Active, ExpiresToday, Expired }

public sealed record IntegrationLoyaltySource(string Reference,
    [property: JsonConverter(typeof(IntegrationLoyaltyTimestampConverter))] DateTimeOffset CheckedAt, int? MaxAgeSeconds = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record IntegrationLoyaltyAccountRequest(string Provider, string Program, IntegrationLoyaltyUnit? Unit,
    decimal? Balance = null, string? Status = null, DateOnly? StatusExpiresOn = null, DateOnly? BalanceExpiresOn = null,
    IntegrationLoyaltySource? Source = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record IntegrationLoyaltyRewardRequest(string ItineraryKey, string Provider, string Program,
    IntegrationLoyaltyUnit? Unit, decimal? Amount, IntegrationLoyaltySource? Source = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
}
public sealed record IntegrationLoyaltyPlanRequest(IReadOnlyList<IntegrationLoyaltyAccountRequest>? Accounts = null,
    IReadOnlyList<IntegrationLoyaltyRewardRequest>? Rewards = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Additional { get; init; }
}

public sealed record IntegrationLoyaltyProvenance(string Reference, DateTimeOffset CheckedAt, IntegrationLoyaltyFreshness Freshness,
    long AgeSeconds, int? MaxAgeSeconds);
public sealed record IntegrationLoyaltyExpiry(DateOnly? Date, IntegrationLoyaltyExpiryState State);
public sealed record IntegrationLoyaltyAccount(string Provider, string Program, IntegrationLoyaltyUnit Unit, decimal? Balance,
    string? Status, IntegrationLoyaltyExpiry StatusExpiry, IntegrationLoyaltyExpiry BalanceExpiry,
    IntegrationSuggestionStatus Verification, IntegrationLoyaltyProvenance? Source);
public sealed record IntegrationLoyaltyReward(string ItineraryKey, string Provider, string Program, IntegrationLoyaltyUnit Unit,
    decimal Amount, IntegrationSuggestionStatus Verification, bool Estimated, bool Guaranteed, IntegrationLoyaltyProvenance? Source);
public sealed record IntegrationLoyaltyItinerary(string Key, string Title, string Kind, string? LocalDate, string SourceReference,
    DateTimeOffset? SourceCheckedAt, IReadOnlyList<IntegrationLoyaltyReward> Rewards, string? StartsAtUtc, string? EndsAtUtc,
    string? TimeZone, string SourceStatus);
public sealed record IntegrationLoyaltyPlan(IReadOnlyList<IntegrationLoyaltyAccount> Accounts,
    IReadOnlyList<IntegrationLoyaltyItinerary> Itinerary, bool Persisted, bool SpendingExecuted, bool RedemptionExecuted,
    bool TransferExecuted, bool ProviderVerified);

internal sealed class IntegrationLoyaltyTimestampConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("A loyalty source timestamp must include an explicit offset.");
        try { return TripImport.ToUtc(reader.GetString()!); }
        catch (FormatException) { throw new JsonException("A loyalty source timestamp must include an explicit offset."); }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

internal static class IntegrationLoyaltyPlanning
{
    private static readonly Regex Label = new(@"\A[\p{L}\p{N}][\p{L}\p{N} _&+'.-]{0,63}\z", RegexOptions.CultureInvariant);

    internal static bool Valid(IntegrationLoyaltyPlanRequest request)
    {
        if (request.Accounts is { Count: > 100 } || request.Rewards is { Count: > 200 } || request.Additional is { Count: > 0 }) return false;
        var accounts = request.Accounts ?? [];
        var rewards = request.Rewards ?? [];
        if (accounts.Any(account => account is null || account.Additional is { Count: > 0 } || !Account(account.Provider, account.Program, account.Unit) || account.Balance < 0 ||
                account.Status is not null && !Label.IsMatch(account.Status) || !ValidSource(account.Source)) ||
            rewards.Any(reward => reward is null || reward.Additional is { Count: > 0 } || !ItineraryKey(reward.ItineraryKey) || !Account(reward.Provider, reward.Program, reward.Unit) ||
                reward.Amount is null or < 0 || !ValidSource(reward.Source))) return false;
        if (accounts.Select(account => (account.Provider, account.Program.ToUpperInvariant())).Distinct().Count() != accounts.Count ||
            rewards.GroupBy(reward => (reward.ItineraryKey, reward.Provider, reward.Program.ToUpperInvariant()))
                .Any(group => group.Count() > 1 || group.Select(reward => reward.Unit).Distinct().Count() > 1)) return false;
        return !rewards.Any(reward => accounts.Any(account => account.Provider == reward.Provider &&
            string.Equals(account.Program, reward.Program, StringComparison.OrdinalIgnoreCase) && account.Unit != reward.Unit));
    }

    internal static bool ItineraryKey(string? key) => IntegrationContracts.ValidIdentifier(key) && key!.Length <= 64;

    internal static async Task<IntegrationLoyaltyPlan?> Plan(IWorkerGateway data, string tripId, IntegrationLoyaltyPlanRequest request,
        TimeProvider clock, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var rewards = request.Rewards ?? [];
        var entries = (await data.Query(ImportSql.Itinerary, [tripId], token)).Rows;
        var keys = entries.Select(entry => entry.Text("key")).ToHashSet(StringComparer.Ordinal);
        if (rewards.Any(reward => !keys.Contains(reward.ItineraryKey))) return null;
        var grouped = rewards.ToLookup(reward => reward.ItineraryKey, StringComparer.Ordinal);
        var itinerary = entries.Select(entry =>
        {
            var key = entry.Text("key");
            var checkedAt = entry.OptionalText("source_checked_at");
            var starts = entry.OptionalText("starts_at_utc");
            var zone = entry.OptionalText("time_zone");
            var day = entry.OptionalText("local_date") ?? (starts is not null && zone is not null ? TripImport.LocalDate(TripImport.ToUtc(starts), zone) : null);
            var freshness = ReliabilityService.SourceState(entry.Text("source_status"), checkedAt, entry, "source_stale", "source_max_age_seconds", clock);
            return new IntegrationLoyaltyItinerary(key, entry.Text("title"), entry.Text("kind"), day,
                entry.Text("source_reference"), checkedAt is null ? null : TripImport.ToUtc(checkedAt),
                grouped[key].Select(reward => Reward(reward, now)).ToArray(), starts, entry.OptionalText("ends_at_utc"), zone, freshness.Status);
        }).ToArray();
        var accounts = (request.Accounts ?? []).Select(account => AccountView(account, now)).ToArray();
        return new(accounts, itinerary, false, false, false, false, false);
    }

    private static IntegrationLoyaltyAccount AccountView(IntegrationLoyaltyAccountRequest account, DateTimeOffset now)
    {
        var source = Provenance(account.Source, now);
        var hasFacts = account.Balance is not null || account.Status is not null || account.StatusExpiresOn is not null || account.BalanceExpiresOn is not null;
        var verification = hasFacts && source is not null && source.Freshness != IntegrationLoyaltyFreshness.Stale ?
            IntegrationSuggestionStatus.Sourced : IntegrationSuggestionStatus.Unverified;
        return new(account.Provider, account.Program, account.Unit!.Value, account.Balance, account.Status,
            Expiry(account.StatusExpiresOn, now), Expiry(account.BalanceExpiresOn, now), verification, source);
    }

    private static IntegrationLoyaltyReward Reward(IntegrationLoyaltyRewardRequest reward, DateTimeOffset now) =>
        new(reward.ItineraryKey, reward.Provider, reward.Program, reward.Unit!.Value, reward.Amount!.Value,
            IntegrationSuggestionStatus.Unverified, true, false, Provenance(reward.Source, now));

    private static IntegrationLoyaltyProvenance? Provenance(IntegrationLoyaltySource? source, DateTimeOffset now)
    {
        if (source is null || !IntegrationContracts.ValidReference(source.Reference) || source.CheckedAt == default || source.CheckedAt > now) return null;
        var age = now - source.CheckedAt;
        var seconds = age.Ticks / TimeSpan.TicksPerSecond;
        var freshness = source.MaxAgeSeconds is not { } maximum ? IntegrationLoyaltyFreshness.Unknown :
            age >= TimeSpan.FromSeconds(maximum) ? IntegrationLoyaltyFreshness.Stale : IntegrationLoyaltyFreshness.Current;
        return new(source.Reference, source.CheckedAt, freshness, seconds, source.MaxAgeSeconds);
    }

    private static IntegrationLoyaltyExpiry Expiry(DateOnly? date, DateTimeOffset now)
    {
        if (date is not { } value) return new(null, IntegrationLoyaltyExpiryState.Unknown);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return new(value, value < today ? IntegrationLoyaltyExpiryState.Expired : value == today ?
            IntegrationLoyaltyExpiryState.ExpiresToday : IntegrationLoyaltyExpiryState.Active);
    }

    private static bool Account(string? provider, string? program, IntegrationLoyaltyUnit? unit) =>
        IntegrationContracts.ValidIdentifier(provider) && program is not null && Label.IsMatch(program) &&
        unit is IntegrationLoyaltyUnit.Miles or IntegrationLoyaltyUnit.Points;

    private static bool ValidSource(IntegrationLoyaltySource? source) =>
        source is null || source.Additional is not { Count: > 0 } && source.MaxAgeSeconds is null or >= 1 and <= 31536000;
}
