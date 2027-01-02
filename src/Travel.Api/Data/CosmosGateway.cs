using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Data.Common;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Travel.Api.Data;

public sealed record CosmosItem(string Id, string Type, string? TripId, JsonElement Data, string? ETag = null);
public sealed record CosmosWrite(CosmosItem Item, bool Delete = false);
public enum CosmosReminderQuery { Due, Interrupted }
public enum CosmosCollaborationQuery { Commands, Remaining, Conflicts }
public sealed class InvitationScanPendingException : DataUnavailableException;

public interface ICosmosStore
{
    Task<bool> Health(CancellationToken token);
    Task<CosmosItem?> Get(string id, CancellationToken token);
    Task<CosmosItem?> GetStrong(string id, CancellationToken token) => throw new DataUnavailableException();
    async Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, CancellationToken token)
    {
        var items = new List<CosmosItem>();
        foreach (var id in ids)
            if (await Get(id, token) is { } item) items.Add(item);
        return items;
    }
    async Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, string? calendarTrip, CancellationToken token)
    {
        var items = (await Etags(ids, token)).ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (calendarTrip is not null)
            foreach (var item in await List("import-calendar-page", calendarTrip, token)) items[item.Id] = item;
        return items.Values.ToArray();
    }
    Task<bool> Exists(string id, CancellationToken token);
    Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token);
    Task<IReadOnlyList<CosmosItem>> SubjectGrants(CancellationToken token) => List("grant", null, token);
    Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token);
    async Task<CosmosItem?> LegacyInvite(string trip, string id, CancellationToken token)
    {
        return (await List("invite", trip, token)).FirstOrDefault(item => item.Data.OptionalText("id") == id);
    }
    async Task<IReadOnlyList<CosmosItem>> TripItOlder(string type, string trip, string owner, long generation, int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        return (await List(type, trip, token)).Where(item =>
            item.Data.TryGetProperty("owner_id", out var user) && user.GetString() == owner &&
            (!item.Data.TryGetProperty("generation", out var revision) || revision.ValueKind == JsonValueKind.Null ||
                revision.TryGetInt64(out var number) && number < generation))
            .OrderBy(item => item.Id, StringComparer.Ordinal).Take(limit).ToArray();
    }
    async Task<IReadOnlyList<CosmosItem>> ExpiredOidcContinuations(string user, string provider, string now, int limit, CancellationToken token)
    {
        if (limit is < 1 or > 98) throw new ArgumentOutOfRangeException(nameof(limit));
        return (await List("oidc-continuation", null, token)).Where(item =>
            item.Data.GetProperty("user_id").GetString() == user && item.Data.GetProperty("provider").GetString() == provider &&
            item.Data.GetProperty("expires_at").GetString() is { } expiry && string.CompareOrdinal(expiry, now) < 0).Take(limit).ToArray();
    }
    async Task<bool> HasActiveOidcContinuation(string user, string provider, string generation, string now, CancellationToken token)
    {
        return (await List("oidc-continuation", null, token)).Any(item =>
            item.Data.GetProperty("user_id").GetString() == user && item.Data.GetProperty("provider").GetString() == provider &&
            (item.Data.TryGetProperty("generation", out var current) ? current.GetString() : "initial") == generation &&
            item.Data.GetProperty("expires_at").GetString() is { } expiry && string.CompareOrdinal(expiry, now) > 0 &&
            (!item.Data.TryGetProperty("consumed_at", out var consumed) || consumed.ValueKind == JsonValueKind.Null));
    }
    Task<IReadOnlyList<CosmosItem>> Collaboration(CosmosCollaborationQuery query, string? tripId, string? actorId,
        IReadOnlyList<string>? commandIds, int limit, CancellationToken token) =>
        throw new NotSupportedException("The Cosmos store must implement targeted collaboration queries.");
    Task<int> BackfillCollaboration(int limit, CancellationToken token) => Task.FromResult(0);
    async Task<IReadOnlyList<CosmosItem>> Reminders(CosmosReminderQuery query, string threshold, string? tripId, int limit, CancellationToken token)
    {
        if (query is not (CosmosReminderQuery.Due or CosmosReminderQuery.Interrupted)) throw new ArgumentOutOfRangeException(nameof(query));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        return ReminderIndex.Filter(await List("reminder", tripId, token), query, threshold, limit);
    }
    Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token);
}

public sealed class CosmosCollaborationIndexService(ICosmosStore store, ILogger<CosmosCollaborationIndexService> logger) : BackgroundService
{
    private readonly TimeSpan interval = TimeSpan.FromMinutes(1);

    internal CosmosCollaborationIndexService(ICosmosStore store, ILogger<CosmosCollaborationIndexService> logger, TimeSpan interval) : this(store, logger) =>
        this.interval = interval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                try
                {
                    var attempted = await store.BackfillCollaboration(40, stoppingToken);
                    CosmosStore.CollaborationBackfillProgress.Add(attempted, new("operation", "collaboration.backfill"), new("outcome", "attempted"));
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (exception is DataUnavailableException or CosmosException or HttpRequestException)
                { logger.LogWarning("Collaboration index backfill {Operation} {Outcome}", "collaboration.backfill", "unavailable"); }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                { logger.LogError("Collaboration index backfill {Operation} {Outcome}", "collaboration.backfill", "failed"); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

public sealed class CosmosStore(Container container, ILogger<CosmosStore>? logger = null) : ICosmosStore
{
    private readonly Func<QueryDefinition, QueryRequestOptions, CancellationToken, Task<MembershipPage>>? membershipPages;

    internal CosmosStore(Func<QueryDefinition, QueryRequestOptions, CancellationToken, Task<MembershipPage>> membershipPages)
        : this(null!, null) => this.membershipPages = membershipPages;
    public const string Partition = "travel";
    private const int LegacyPageSize = 10;
    private const int LegacyPageLimit = 4;
    private const int LegacyInviteLimit = 100;
    private static readonly PartitionKey Key = new(Partition);
    private static readonly QueryRequestOptions Options = new() { PartitionKey = Key, MaxItemCount = 100 };
    private static readonly QueryRequestOptions LegacyOptions = new() { PartitionKey = Key, MaxItemCount = LegacyPageSize };
    internal static readonly Counter<long> CollaborationBackfillProgress = Observability.Meter.CreateCounter<long>("travel.collaboration.backfill.progress");
    private static readonly Counter<long> CollaborationScanResponses = Observability.Meter.CreateCounter<long>("travel.collaboration.scan.responses");
    private readonly ConcurrentDictionary<string, CollaborationScanState> collaborationScans = new(StringComparer.Ordinal);
    private readonly CollaborationBackfillState collaborationBackfill = new();
    private readonly ConcurrentDictionary<string, InvitationScanState> invitationScans = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim reminderIndexLock = new(1, 1);
    private bool reminderIndexReady;
    private const int LegacyMembershipLimit = 100;
    internal const int MembershipSnapshotPageSize = 1000;

    public async Task<bool> Health(CancellationToken token)
    {
        try { await container.ReadContainerAsync(cancellationToken: token); return true; }
        catch (CosmosException) { return false; }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public Task<CosmosItem?> Get(string id, CancellationToken token) => Get(id, null, token);

    public Task<CosmosItem?> GetStrong(string id, CancellationToken token) =>
        Get(id, new ItemRequestOptions { ConsistencyLevel = ConsistencyLevel.Strong }, token);

    private async Task<CosmosItem?> Get(string id, ItemRequestOptions? options, CancellationToken token)
    {
        try
        {
            var result = await container.ReadItemAsync<Dictionary<string, string>>(id, Key, options, token);
            return Decode(result.Resource, result.ETag);
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound) { return null; }
        catch (ArgumentException) when (options?.ConsistencyLevel == ConsistencyLevel.Strong) { throw new DataUnavailableException(); }
    }

    public Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, CancellationToken token) => Etags(ids, null, token);

    public async Task<IReadOnlyList<CosmosItem>> Etags(IReadOnlyList<string> ids, string? calendarTrip, CancellationToken token)
    {
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(EtagQuery(ids, calendarTrip),
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 100, ConsistencyLevel = ConsistencyLevel.Strong });
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults)
            foreach (var item in await iterator.ReadNextAsync(token))
                if (item.TryGetValue("id", out var id) && item.TryGetValue("_etag", out var etag))
                    result.Add(new(id, "", null, CosmosRow.Json(new { }), etag));
        return result;
    }

    internal static QueryDefinition EtagQuery(IReadOnlyList<string> ids, string? calendarTrip)
    {
        var query = new QueryDefinition("SELECT c.id,c._etag FROM c WHERE ARRAY_CONTAINS(@ids,c.id)" +
            (calendarTrip is null ? "" : " OR (c.type = @type AND c.tripId = @trip)")).WithParameter("@ids", ids.ToArray());
        return calendarTrip is null ? query : query.WithParameter("@type", "import-calendar-page").WithParameter("@trip", calendarTrip);
    }

    public async Task<bool> Exists(string id, CancellationToken token)
    {
        var query = new QueryDefinition("SELECT VALUE c.id FROM c WHERE c.id = @id").WithParameter("@id", id);
        using var iterator = container.GetItemQueryIterator<string>(query, requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 1 });
        while (iterator.HasMoreResults)
            if ((await iterator.ReadNextAsync(token)).Count > 0) return true;
        return false;
    }

    public async Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token)
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type" + (tripId is null ? "" : " AND c.tripId = @trip"))
            .WithParameter("@type", type);
        if (tripId is not null) query = query.WithParameter("@trip", tripId);
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query, requestOptions: Options);
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var item in page) result.Add(Decode(item, item.GetValueOrDefault("_etag")));
        }
        return result;
    }

    public async Task<IReadOnlyList<CosmosItem>> SubjectGrants(CancellationToken token)
    {
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(new QueryDefinition("SELECT * FROM c WHERE c.type = @type")
            .WithParameter("@type", "grant"), requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 100, ConsistencyLevel = ConsistencyLevel.Strong });
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults)
            foreach (var item in await iterator.ReadNextAsync(token)) result.Add(Decode(item, item.GetValueOrDefault("_etag")));
        return result;
    }

    public async Task<CosmosItem?> LegacyInvite(string trip, string id, CancellationToken token)
    {
        var key = JsonSerializer.Serialize(new[] { trip, id });
        using (var indexed = container.GetItemQueryIterator<Dictionary<string, string>>(InvitationIndex.Query(trip, id),
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 1 }))
        {
            while (indexed.HasMoreResults)
            {
                var page = await indexed.ReadNextAsync(token);
                foreach (var item in page)
                    if (Decode(item, item.GetValueOrDefault("_etag")) is { } match && match.Data.OptionalText("id") == id)
                    {
                        invitationScans.TryRemove(key, out _);
                        return match;
                    }
            }
        }
        var state = await AcquireInvitationScan(key, token);
        var complete = false;
        try
        {
            state.LastUsed = DateTime.UtcNow;
            var found = await InvitationIndex.FindLegacy(id, state, async (cursor, cancellation) =>
            {
                using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(InvitationIndex.LegacyQuery(trip), cursor,
                    new QueryRequestOptions { PartitionKey = Key, MaxItemCount = LegacyInviteLimit });
                if (!iterator.HasMoreResults) return ([], null);
                var page = await iterator.ReadNextAsync(cancellation);
                return (page.Select(item => Decode(item, item.GetValueOrDefault("_etag"))).ToArray(), page.ContinuationToken);
            }, token);
            state.Cursor = found.Cursor;
            complete = found.Complete;
            if (!complete) throw new InvitationScanPendingException();
            return found.Item;
        }
        finally
        {
            if (complete) invitationScans.TryRemove(new(key, state));
            state.Gate.Release();
        }
    }

    private async Task<InvitationScanState> AcquireInvitationScan(string key, CancellationToken token)
    {
        while (true)
        {
            var state = invitationScans.GetOrAdd(key, _ => new());
            if (invitationScans.Count > 64)
                foreach (var entry in invitationScans)
                {
                    if (entry.Value == state || entry.Value.LastUsed > DateTime.UtcNow.AddMinutes(-5) || !entry.Value.Gate.Wait(0)) continue;
                    try { invitationScans.TryRemove(new(entry.Key, entry.Value)); }
                    finally { entry.Value.Gate.Release(); }
                }
            await state.Gate.WaitAsync(token);
            if (invitationScans.TryGetValue(key, out var current) && ReferenceEquals(current, state)) return state;
            state.Gate.Release();
        }
    }

    public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
        ReadMembershipSnapshot(user, membershipPages ?? ReadMembershipPage, token);

    private async Task<MembershipPage> ReadMembershipPage(QueryDefinition query, QueryRequestOptions options, CancellationToken token)
    {
        if (container is null) throw new DataUnavailableException();
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query, requestOptions: options);
        if (!iterator.HasMoreResults) return new MembershipPage([], false);
        var page = await iterator.ReadNextAsync(token);
        return new MembershipPage(page.Resource.ToArray(), page.ContinuationToken is not null);
    }

    public async Task<IReadOnlyList<CosmosItem>> TripItOlder(string type, string trip, string owner, long generation, int limit, CancellationToken token)
    {
        if (type is not ("tripit-state" or "tripit-draft") || string.IsNullOrWhiteSpace(trip) || string.IsNullOrWhiteSpace(owner) ||
            generation < 0 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(type));
        var indexed = await ReadTripIt(TripItCleanupQuery(type, trip, owner, generation, limit), limit, token);
        if (indexed.Count >= limit) return indexed;
        using var legacy = container.GetItemQueryIterator<Dictionary<string, string>>(TripItLegacyQuery(type, trip),
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 100 });
        while (legacy.HasMoreResults)
        {
            var page = await legacy.ReadNextAsync(token);
            foreach (var item in page)
            {
                var id = item["id"];
                if (await BackfillTripIt(id, token) is { } updated && indexed.Count < limit &&
                    updated.Data.TryGetProperty("owner_id", out var user) && user.GetString() == owner &&
                    (!updated.Data.TryGetProperty("generation", out var revision) || revision.ValueKind == JsonValueKind.Null ||
                        revision.TryGetInt64(out var number) && number < generation))
                    indexed.Add(updated);
            }
        }
        return indexed;
    }

    internal static QueryDefinition TripItCleanupQuery(string type, string trip, string owner, long generation, int limit) =>
        new QueryDefinition("SELECT TOP @limit c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND c.tripitOwnerId = @owner AND c.tripitGeneration < @generation")
            .WithParameter("@limit", limit).WithParameter("@type", type).WithParameter("@trip", trip)
            .WithParameter("@owner", owner).WithParameter("@generation", TripItGeneration(generation));

    internal static QueryDefinition TripItLegacyQuery(string type, string trip) =>
        new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND NOT IS_DEFINED(c.tripitOwnerId)")
            .WithParameter("@type", type).WithParameter("@trip", trip);

    private async Task<List<CosmosItem>> ReadTripIt(QueryDefinition query, int limit, CancellationToken token)
    {
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query,
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = Math.Min(limit, 100) });
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults && result.Count < limit)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var item in page)
            {
                result.Add(Decode(item, item.GetValueOrDefault("_etag")));
                if (result.Count == limit) break;
            }
        }
        return result;
    }

    private async Task<CosmosItem?> BackfillTripIt(string id, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var current = await container.ReadItemAsync<Dictionary<string, string>>(id, Key, cancellationToken: token);
                if (!TripItIndexes(current.Resource)) return null;
                var saved = await container.ReplaceItemAsync(current.Resource, id, Key, new ItemRequestOptions { IfMatchEtag = current.ETag }, token);
                return Decode(saved.Resource, saved.ETag);
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) { }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound) { return null; }
        }
        throw new DataUnavailableException();
    }

    private static bool TripItIndexes(Dictionary<string, string> item)
    {
        if (item.GetValueOrDefault("type") is not ("tripit-state" or "tripit-draft")) return false;
        using var data = JsonDocument.Parse(item["data"]);
        if (!data.RootElement.TryGetProperty("owner_id", out var owner) || owner.ValueKind != JsonValueKind.String) return false;
        var generation = data.RootElement.TryGetProperty("generation", out var revision) && revision.TryGetInt64(out var number) ? number : 0;
        var ownerId = owner.GetString()!;
        var value = TripItGeneration(generation);
        if (item.TryGetValue("tripitOwnerId", out var existingOwner) && existingOwner == ownerId &&
            item.TryGetValue("tripitGeneration", out var existingGeneration) && existingGeneration == value) return false;
        item["tripitOwnerId"] = ownerId;
        item["tripitGeneration"] = value;
        return true;
    }

    private static string TripItGeneration(long value) => value.ToString("D20", System.Globalization.CultureInfo.InvariantCulture);

    internal readonly record struct MembershipPage(IReadOnlyList<Dictionary<string, string>> Rows, bool Incomplete);

    internal static QueryRequestOptions MembershipReadOptions() =>
        new() { PartitionKey = Key, MaxItemCount = MembershipSnapshotPageSize, ConsistencyLevel = ConsistencyLevel.Strong };

    internal static QueryDefinition MembershipSnapshotQuery(string user) =>
        new QueryDefinition("SELECT " +
            "((IS_DEFINED(c.memberUserId) OR STRINGTOOBJECT(c.data).user_id = @user) ? c.id : @blank) AS id," +
            "((IS_DEFINED(c.memberUserId) OR STRINGTOOBJECT(c.data).user_id = @user) ? c.tripId : @blank) AS tripId," +
            "((IS_DEFINED(c.memberUserId) OR STRINGTOOBJECT(c.data).user_id = @user) ? c.data : @blank) AS data," +
            "((IS_DEFINED(c.memberUserId) OR STRINGTOOBJECT(c.data).user_id = @user) ? c._etag : @blank) AS _etag," +
            "(IS_DEFINED(c.memberUserId) ? @indexed : @legacy) AS source," +
            "((IS_DEFINED(c.memberUserId) OR (IS_STRING(STRINGTOOBJECT(c.data).user_id) AND LENGTH(TRIM(STRINGTOOBJECT(c.data).user_id)) > 0)) ? @valid : @invalid) AS validUser " +
            "FROM c WHERE c.type = @type AND (c.memberUserId = @user OR NOT IS_DEFINED(c.memberUserId))")
            .WithParameter("@user", user).WithParameter("@type", "member").WithParameter("@blank", "")
            .WithParameter("@indexed", "indexed").WithParameter("@legacy", "legacy")
            .WithParameter("@valid", "true").WithParameter("@invalid", "false");

    // One Strong page is the snapshot. A second read can miss a membership that loses or gains memberUserId between the two requests.
    internal static async Task<IReadOnlyList<CosmosItem>> ReadMembershipSnapshot(string user,
        Func<QueryDefinition, QueryRequestOptions, CancellationToken, Task<MembershipPage>> read, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(user)) throw new DataUnavailableException();
        var options = MembershipReadOptions();
        if (options.ConsistencyLevel != ConsistencyLevel.Strong) throw new DataUnavailableException();
        MembershipPage page;
        try { page = await read(MembershipSnapshotQuery(user), options, token); }
        catch (Exception exception) when (exception is CosmosException or ArgumentException or HttpRequestException ||
            exception is TaskCanceledException && !token.IsCancellationRequested)
        { throw new DataUnavailableException(); }
        if (page.Incomplete) throw new DataUnavailableException();
        return ParseMembershipSnapshot(user, page.Rows, LegacyMembershipLimit);
    }

    internal static IReadOnlyList<CosmosItem> ParseMembershipSnapshot(string user, IReadOnlyList<Dictionary<string, string>> rows, int legacyLimit)
    {
        if (legacyLimit is < 1 or > LegacyMembershipLimit) throw new ArgumentOutOfRangeException(nameof(legacyLimit));
        var legacy = 0;
        var result = new Dictionary<string, CosmosItem>(StringComparer.Ordinal);
        foreach (var item in rows)
        {
            var source = item.GetValueOrDefault("source");
            if (source is not ("indexed" or "legacy") || item.GetValueOrDefault("validUser") != "true")
                throw new DataUnavailableException();
            if (source == "legacy" && ++legacy > legacyLimit) throw new DataUnavailableException();
            if (item.GetValueOrDefault("id") is not { Length: > 0 } id) continue;
            var data = item.GetValueOrDefault("data");
            if (string.IsNullOrEmpty(data)) throw new DataUnavailableException();
            var row = new Dictionary<string, string> { ["id"] = id, ["type"] = "member", ["data"] = data };
            if (item.GetValueOrDefault("tripId") is { Length: > 0 } trip) row["tripId"] = trip;
            var etag = item.GetValueOrDefault("_etag");
            var decoded = Decode(row, string.IsNullOrEmpty(etag) ? null : etag);
            if (decoded.Type != "member" || decoded.Data.OptionalText("user_id") != user) throw new DataUnavailableException();
            if (!result.TryAdd(id, decoded)) throw new DataUnavailableException();
        }
        return result.Values.ToArray();
    }

    public async Task<int> MigrateMembershipIndex(int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var query = new QueryDefinition("SELECT TOP @limit c.id FROM c WHERE c.type = @type AND NOT IS_DEFINED(c.memberUserId)")
            .WithParameter("@limit", limit).WithParameter("@type", "member");
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query,
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = limit, ConsistencyLevel = ConsistencyLevel.Strong });
        var changed = 0;
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var item in page)
                if (await BackfillMembership(item["id"], token)) changed++;
        }
        return changed;
    }

    private async Task<bool> BackfillMembership(string id, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var current = await container.ReadItemAsync<Dictionary<string, string>>(id, Key,
                    new ItemRequestOptions { ConsistencyLevel = ConsistencyLevel.Strong }, token);
                if (!BackfillMembershipIndex(current.Resource)) return false;
                RequireMembershipIndex(current.Resource);
                await container.ReplaceItemAsync(current.Resource, id, Key,
                    new ItemRequestOptions { IfMatchEtag = current.ETag, ConsistencyLevel = ConsistencyLevel.Strong }, token);
                return true;
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) { }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound) { return false; }
        }
        throw new DataUnavailableException();
    }

    internal static bool BackfillMembershipIndex(Dictionary<string, string> item)
    {
        if (item.GetValueOrDefault("type") != "member") return false;
        using var data = JsonDocument.Parse(item["data"]);
        if (!data.RootElement.TryGetProperty("user_id", out var user) || user.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(user.GetString())) throw new DataUnavailableException();
        var id = user.GetString()!;
        if (item.TryGetValue("memberUserId", out var existing) && existing == id) return false;
        item["memberUserId"] = id;
        return true;
    }

    internal static void RequireMembershipIndex(Dictionary<string, string> item)
    {
        if (item.GetValueOrDefault("type") != "member") return;
        if (!item.TryGetValue("memberUserId", out var id) || string.IsNullOrWhiteSpace(id)) throw new DataUnavailableException();
    }

    public async Task<IReadOnlyList<CosmosItem>> ExpiredOidcContinuations(string user, string provider, string now, int limit, CancellationToken token)
    {
        if (limit is < 1 or > 98) throw new ArgumentOutOfRangeException(nameof(limit));
        var query = ExpiredContinuationQuery(user, provider, now, limit);
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query, requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = limit });
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults && result.Count < limit)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var item in page)
            {
                result.Add(Decode(item, item.GetValueOrDefault("_etag")));
                if (result.Count == limit) break;
            }
        }
        return result;
    }

    public async Task<bool> HasActiveOidcContinuation(string user, string provider, string generation, string now, CancellationToken token)
    {
        var query = ActiveContinuationQuery(user, provider, generation, now);
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query, requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = 1 });
        return await HasAnyPage(() => iterator.HasMoreResults, async token => (await iterator.ReadNextAsync(token)).Count > 0, token);
    }

    internal static QueryDefinition ExpiredContinuationQuery(string user, string provider, string now, int limit) =>
        new QueryDefinition("SELECT TOP @limit * FROM c WHERE c.type = @type AND c.oidcUserId = @user AND c.oidcProvider = @provider AND c.oidcExpiresAt < @now")
            .WithParameter("@limit", limit).WithParameter("@type", "oidc-continuation").WithParameter("@user", user).WithParameter("@provider", provider).WithParameter("@now", now);

    internal static QueryDefinition ActiveContinuationQuery(string user, string provider, string generation, string now) =>
        new QueryDefinition("SELECT TOP @limit c.id FROM c WHERE c.type = @type AND c.oidcUserId = @user AND c.oidcProvider = @provider AND c.oidcGeneration = @generation AND c.oidcExpiresAt > @now AND NOT IS_DEFINED(c.oidcConsumedAt)")
            .WithParameter("@limit", 1).WithParameter("@type", "oidc-continuation").WithParameter("@user", user).WithParameter("@provider", provider)
            .WithParameter("@generation", generation).WithParameter("@now", now);

    internal static async Task<bool> HasAnyPage(Func<bool> hasMore, Func<CancellationToken, Task<bool>> readPage, CancellationToken token)
    {
        while (hasMore())
            if (await readPage(token)) return true;
        return false;
    }

    public async Task<IReadOnlyList<CosmosItem>> Reminders(CosmosReminderQuery query, string threshold, string? tripId, int limit, CancellationToken token)
    {
        await EnsureReminderIndex(token);
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(ReminderIndex.Query(query, threshold, tripId, limit),
            requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = limit });
        var result = new List<CosmosItem>();
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var item in page) result.Add(Decode(item, item.GetValueOrDefault("_etag")));
        }
        return result;
    }

    public async Task<IReadOnlyList<CosmosItem>> Collaboration(CosmosCollaborationQuery query, string? tripId, string? actorId,
        IReadOnlyList<string>? commandIds, int limit, CancellationToken token)
    {
        if (limit is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(limit));
        if (query is CosmosCollaborationQuery.Commands or CosmosCollaborationQuery.Remaining && (string.IsNullOrEmpty(tripId) || string.IsNullOrEmpty(actorId)))
            throw new ArgumentException("Trip and actor are required.");
        if (query == CosmosCollaborationQuery.Conflicts && (commandIds is null || commandIds.Count > 40 || commandIds.Any(string.IsNullOrEmpty)))
            throw new ArgumentException("Command IDs must be bounded.");
        if (query == CosmosCollaborationQuery.Conflicts && commandIds!.Count == 0) return [];
        var state = await AcquireCollaborationScan(query, tripId, actorId, commandIds, token);
        try
        {
            state.LastUsed = DateTime.UtcNow;
            var result = await CollaborationIndex.Discover(query, tripId, actorId, commandIds, limit, state,
                async cancellation =>
                {
                    using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(CollaborationIndex.Query(query, tripId, actorId, commandIds, limit),
                        requestOptions: new QueryRequestOptions { PartitionKey = Key, MaxItemCount = limit });
                    var indexed = new List<CosmosItem>();
                    while (iterator.HasMoreResults)
                    {
                        var page = await iterator.ReadNextAsync(cancellation);
                        foreach (var item in page) indexed.Add(Decode(item, item.GetValueOrDefault("_etag")));
                    }
                    return indexed;
                },
                async (global, continuation, cancellation) =>
                {
                    var definition = global ? CollaborationIndex.LegacyGlobalQuery(tripId) :
                        query == CosmosCollaborationQuery.Conflicts ? CollaborationIndex.LegacyTripQuery(tripId) :
                        CollaborationIndex.LegacyActorQuery(tripId, actorId);
                    using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(definition, continuation, LegacyOptions);
                    if (!iterator.HasMoreResults) return ([], null);
                    var page = await iterator.ReadNextAsync(cancellation);
                    var items = page.Select(item => Decode(item, item.GetValueOrDefault("_etag"))).ToArray();
                    return (items, page.ContinuationToken);
                }, token);
            return result;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or FormatException)
        {
            throw new DataUnavailableException();
        }
        finally
        {
            if (state.Complete) collaborationScans.TryRemove(new(state.Key, state));
            state.Gate.Release();
        }
    }

    private async Task<CollaborationScanState> AcquireCollaborationScan(CosmosCollaborationQuery query, string? trip, string? actor,
        IReadOnlyList<string>? ids, CancellationToken token)
    {
        var key = JsonSerializer.Serialize(new object?[] { query, trip, actor, ids?.Order(StringComparer.Ordinal).ToArray() });
        while (true)
        {
            var state = collaborationScans.GetOrAdd(key, value => new(value));
            if (collaborationScans.Count > 64)
                foreach (var entry in collaborationScans)
                {
                    if (entry.Value == state || entry.Value.LastUsed > DateTime.UtcNow.AddMinutes(-5) || !entry.Value.Gate.Wait(0)) continue;
                    try { collaborationScans.TryRemove(new(entry.Key, entry.Value)); }
                    finally { entry.Value.Gate.Release(); }
                }
            await state.Gate.WaitAsync(token);
            if (collaborationScans.TryGetValue(key, out var current) && ReferenceEquals(current, state)) return state;
            state.Gate.Release();
        }
    }

    public async Task<int> BackfillCollaboration(int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await collaborationBackfill.Gate.WaitAsync(token);
        try
        {
            return await CollaborationIndex.BackfillPagesWithRepairs(limit, collaborationBackfill,
                async (cursor, cancellation) =>
                {
                    using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(CollaborationIndex.BackfillQuery(), cursor,
                        new QueryRequestOptions { PartitionKey = Key, MaxItemCount = limit });
                    if (!iterator.HasMoreResults) return ([], null);
                    var page = await iterator.ReadNextAsync(cancellation);
                    return (page.Select(item => item["id"]).ToArray(), page.ContinuationToken);
                }, BackfillCollaborationItem, (outcome, count) =>
                {
                    if (outcome == "unavailable") logger?.LogWarning("Collaboration index backfill {Operation} {Outcome} {Count}", "collaboration.backfill.item", outcome, count);
                    else logger?.LogError("Collaboration index backfill {Operation} {Outcome} {Count}", "collaboration.backfill.item", outcome, count);
                }, token);
        }
        finally { collaborationBackfill.Gate.Release(); }
    }

    private async Task<bool> BackfillCollaborationItem(string id, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var current = await container.ReadItemAsync<Dictionary<string, string>>(id, Key, cancellationToken: token);
                if (CollaborationIndex.Backfill(current.Resource))
                {
                    if (!CollaborationIndex.Indexed(current.Resource)) throw new InvalidOperationException();
                    await container.ReplaceItemAsync(current.Resource, id, Key, new ItemRequestOptions { IfMatchEtag = current.ETag }, token);
                    return true;
                }
                if (!CollaborationIndex.Indexed(current.Resource)) throw new InvalidOperationException();
                return false;
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) { }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound) { return false; }
        }
        throw new DataUnavailableException();
    }

    private async Task EnsureReminderIndex(CancellationToken token)
    {
        if (reminderIndexReady) return;
        await reminderIndexLock.WaitAsync(token);
        try
        {
            if (reminderIndexReady) return;
            var query = new QueryDefinition("SELECT c.id FROM c WHERE c.type = @type AND " +
                "(NOT IS_DEFINED(c.reminderId) OR NOT IS_DEFINED(c.reminderState) OR NOT IS_DEFINED(c.reminderDueAt) OR " +
                "(c.reminderState = @submitting AND NOT IS_DEFINED(c.reminderClaimedAt)))").WithParameter("@type", "reminder")
                .WithParameter("@submitting", "submitting");
            using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query, requestOptions: Options);
            while (iterator.HasMoreResults)
            {
                var page = await iterator.ReadNextAsync(token);
                foreach (var item in page) await BackfillReminder(item["id"], token);
            }
            reminderIndexReady = true;
        }
        finally { reminderIndexLock.Release(); }
    }

    private async Task BackfillReminder(string id, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var current = await container.ReadItemAsync<Dictionary<string, string>>(id, Key, cancellationToken: token);
                if (!ReminderIndex.Backfill(current.Resource)) return;
                await container.ReplaceItemAsync(current.Resource, id, Key, new ItemRequestOptions { IfMatchEtag = current.ETag }, token);
                return;
            }
            catch (CosmosException exception) when (exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) { }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound) { return; }
        }
        throw new DataUnavailableException();
    }

    public async Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
    {
        if (writes.Count is < 1 or > 100) throw new DataUnavailableException();
        var batch = container.CreateTransactionalBatch(Key);
        foreach (var write in writes)
        {
            if (write.Delete)
                batch.DeleteItem(write.Item.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = write.Item.ETag });
            else if (write.Item.ETag is null)
                batch.CreateItem(Encode(write.Item));
            else
                batch.ReplaceItem(write.Item.Id, Encode(write.Item), new TransactionalBatchItemRequestOptions { IfMatchEtag = write.Item.ETag });
        }
        using var response = await batch.ExecuteAsync(cancellationToken: token);
        if (response.IsSuccessStatusCode) return true;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.TooManyRequests) return false;
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.FailedDependency)
            for (var index = 0; index < writes.Count; index++)
                if (response.GetOperationResultAtIndex<Dictionary<string, string>>(index).StatusCode is
                    HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.TooManyRequests) return false;
        throw new DataUnavailableException();
    }

    internal static Dictionary<string, string> EncodeDocument(CosmosItem item) => Encode(item);

    private static Dictionary<string, string> Encode(CosmosItem item)
    {
        var value = new Dictionary<string, string> { ["id"] = item.Id, ["partitionKey"] = Partition, ["type"] = item.Type, ["data"] = item.Data.GetRawText() };
        if (item.TripId is not null) value["tripId"] = item.TripId;
        if (item.Type == "invite" && item.Data.OptionalText("id") is { } inviteId) value["inviteId"] = inviteId;
        if (item.Type == "member")
        {
            if (!item.Data.TryGetProperty("user_id", out var user) || user.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(user.GetString())) throw new DataUnavailableException();
            value["memberUserId"] = user.GetString()!;
        }
        RequireMembershipIndex(value);
        if (item.Type == "reminder")
            foreach (var field in ReminderIndex.Fields)
                if (item.Data.TryGetProperty(field.Value, out var indexed) && indexed.ValueKind == JsonValueKind.String)
                    value[field.Key] = indexed.GetString()!;
        if (item.Type == "oidc-continuation")
        {
            if (item.Data.TryGetProperty("user_id", out var user) && user.ValueKind == JsonValueKind.String) value["oidcUserId"] = user.GetString()!;
            if (item.Data.TryGetProperty("provider", out var provider) && provider.ValueKind == JsonValueKind.String) value["oidcProvider"] = provider.GetString()!;
            if (item.Data.TryGetProperty("expires_at", out var expiry) && expiry.ValueKind == JsonValueKind.String) value["oidcExpiresAt"] = expiry.GetString()!;
            if (item.Data.TryGetProperty("generation", out var generation) && generation.ValueKind == JsonValueKind.String) value["oidcGeneration"] = generation.GetString()!;
            if (item.Data.TryGetProperty("consumed_at", out var consumed) && consumed.ValueKind == JsonValueKind.String) value["oidcConsumedAt"] = consumed.GetString()!;
        }
        if (item.Type is "collaboration" or "conflict")
            foreach (var field in CollaborationIndex.Fields(item.Type))
                if (item.Data.TryGetProperty(field.Value, out var indexed) && indexed.ValueKind == JsonValueKind.String)
                    value[field.Key] = indexed.GetString()!;
        if (item.Type is "tripit-state" or "tripit-draft") TripItIndexes(value);
        return value;
    }

    internal static class InvitationIndex
    {
        internal static QueryDefinition Query(string trip, string id) =>
            new QueryDefinition("SELECT TOP @limit c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND c.inviteId = @id")
                .WithParameter("@limit", 1).WithParameter("@type", "invite").WithParameter("@trip", trip).WithParameter("@id", id);

        internal static QueryDefinition LegacyQuery(string trip) =>
            new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND NOT IS_DEFINED(c.inviteId)")
                .WithParameter("@type", "invite").WithParameter("@trip", trip);

        internal static async Task<(CosmosItem? Item, string? Cursor, bool Complete)> FindLegacy(string id, InvitationScanState state,
            Func<string?, CancellationToken, Task<(IReadOnlyList<CosmosItem> Items, string? Continuation)>> page, CancellationToken token)
        {
            var scanned = 0;
            for (var number = 0; number < LegacyPageLimit; number++)
            {
                var read = await page(state.Cursor, token);
                foreach (var item in read.Items)
                    if (item.Data.OptionalText("id") == id)
                    {
                        state.Cursor = null;
                        return (item, null, true);
                    }
                scanned += read.Items.Count;
                state.Cursor = read.Continuation;
                if (state.Cursor is null) return (null, null, true);
                if (scanned >= LegacyInviteLimit) break;
            }
            return (null, state.Cursor, false);
        }
    }

    internal static class CollaborationIndex
    {
        internal static readonly IReadOnlyDictionary<string, string> Commands = new Dictionary<string, string>
        {
            ["collaborationActor"] = "actor_id", ["collaborationCreatedAt"] = "created_at", ["collaborationId"] = "id"
        };
        internal static readonly IReadOnlyDictionary<string, string> Conflicts = new Dictionary<string, string>
        {
            ["collaborationCommandId"] = "command_id"
        };
        internal static IReadOnlyDictionary<string, string> Fields(string type) => type == "collaboration" ? Commands : Conflicts;

        internal static QueryDefinition Query(CosmosCollaborationQuery query, string? trip, string? actor, IReadOnlyList<string>? ids, int limit)
        {
            if (limit is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(limit));
            if (query is CosmosCollaborationQuery.Commands or CosmosCollaborationQuery.Remaining && (string.IsNullOrEmpty(trip) || string.IsNullOrEmpty(actor)))
                throw new ArgumentException("Trip and actor are required.");
            if (query == CosmosCollaborationQuery.Conflicts && (ids is null || ids.Count > 40 || ids.Any(string.IsNullOrEmpty)))
                throw new ArgumentException("Command IDs must be bounded.");
            var definition = new QueryDefinition("SELECT TOP @limit c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type" +
                (query == CosmosCollaborationQuery.Conflicts ? " AND ARRAY_CONTAINS(@ids,c.collaborationCommandId)" :
                    " AND c.tripId = @trip AND c.collaborationActor = @actor" +
                    (query == CosmosCollaborationQuery.Commands ? " ORDER BY c.type ASC,c.tripId ASC,c.collaborationActor ASC,c.collaborationCreatedAt ASC,c.collaborationId ASC" : "")))
                .WithParameter("@limit", query == CosmosCollaborationQuery.Remaining ? 1 : limit)
                .WithParameter("@type", query == CosmosCollaborationQuery.Conflicts ? "conflict" : "collaboration");
            return query == CosmosCollaborationQuery.Conflicts ? definition.WithParameter("@ids", ids!.ToArray()) :
                definition.WithParameter("@trip", trip).WithParameter("@actor", actor);
        }

        internal static QueryDefinition LegacyQuery(CosmosCollaborationQuery query, string? trip)
        {
            if (query == CosmosCollaborationQuery.Conflicts)
                return new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND NOT IS_DEFINED(c.collaborationCommandId)")
                    .WithParameter("@type", "conflict");
            return new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND " +
                "(NOT IS_DEFINED(c.collaborationActor) OR NOT IS_DEFINED(c.collaborationCreatedAt) OR NOT IS_DEFINED(c.collaborationId))")
                .WithParameter("@type", "collaboration").WithParameter("@trip", trip);
        }

        internal static QueryDefinition LegacyTripQuery(string? trip) =>
            new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND NOT IS_DEFINED(c.collaborationCommandId) AND c.tripId = @trip")
                .WithParameter("@type", "conflict").WithParameter("@trip", trip);

        internal static QueryDefinition LegacyActorQuery(string? trip, string? actor) =>
            new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND c.tripId = @trip AND " +
                "(NOT IS_DEFINED(c.collaborationActor) OR c.collaborationActor = @actor) AND " +
                "(NOT IS_DEFINED(c.collaborationActor) OR NOT IS_DEFINED(c.collaborationCreatedAt) OR NOT IS_DEFINED(c.collaborationId))")
                .WithParameter("@type", "collaboration").WithParameter("@trip", trip).WithParameter("@actor", actor);

        internal static QueryDefinition LegacyGlobalQuery(string? trip) =>
            (trip is null ? new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND NOT IS_DEFINED(c.collaborationCommandId)") :
                new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data,c._etag FROM c WHERE c.type = @type AND NOT IS_DEFINED(c.collaborationCommandId)" +
                    " AND (NOT IS_DEFINED(c.tripId) OR c.tripId != @trip)").WithParameter("@trip", trip)).WithParameter("@type", "conflict");

        internal static QueryDefinition BackfillQuery() =>
            new QueryDefinition("SELECT c.id FROM c WHERE (c.type = @commands AND " +
                "(NOT IS_DEFINED(c.collaborationActor) OR NOT IS_DEFINED(c.collaborationCreatedAt) OR NOT IS_DEFINED(c.collaborationId))) OR " +
                "(c.type = @conflicts AND NOT IS_DEFINED(c.collaborationCommandId))")
                .WithParameter("@commands", "collaboration").WithParameter("@conflicts", "conflict");

        internal static bool LegacyMatch(CosmosCollaborationQuery query, CosmosItem item, string? actor, IReadOnlyList<string>? ids) =>
            query == CosmosCollaborationQuery.Conflicts ? ids?.Contains(item.Data.Text("command_id"), StringComparer.Ordinal) == true :
                item.Data.OptionalText("actor_id") == actor;

        internal static CosmosItem[] Merge(IEnumerable<CosmosItem> indexed, IEnumerable<CosmosItem> legacy, int limit) =>
            indexed.Concat(legacy).DistinctBy(item => item.Id).OrderBy(item => item.Data.Text("created_at"), StringComparer.Ordinal)
                .ThenBy(item => item.Data.Text("id"), StringComparer.Ordinal).Take(limit).ToArray();

        internal static async Task<IReadOnlyList<CosmosItem>> Discover(CosmosCollaborationQuery query, string? trip, string? actor,
            IReadOnlyList<string>? ids, int limit, CollaborationScanState state, Func<CancellationToken, Task<IReadOnlyList<CosmosItem>>> indexed,
            Func<bool, string?, CancellationToken, Task<(IReadOnlyList<CosmosItem> Items, string? Continuation)>> legacy, CancellationToken token)
        {
            try
            {
                var result = await DiscoverCore(query, trip, actor, ids, limit, state, indexed, legacy, token);
                CollaborationScanResponses.Add(1, new("operation", "collaboration.scan"), new("outcome", "ok"));
                return result;
            }
            catch (CollaborationScanPendingException)
            {
                CollaborationScanResponses.Add(1, new("operation", "collaboration.scan"), new("outcome", "pending"));
                throw;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                CollaborationScanResponses.Add(1, new("operation", "collaboration.scan"), new("outcome", "failure"));
                throw;
            }
        }

        private static async Task<IReadOnlyList<CosmosItem>> DiscoverCore(CosmosCollaborationQuery query, string? trip, string? actor,
            IReadOnlyList<string>? ids, int limit, CollaborationScanState state, Func<CancellationToken, Task<IReadOnlyList<CosmosItem>>> indexed,
            Func<bool, string?, CancellationToken, Task<(IReadOnlyList<CosmosItem> Items, string? Continuation)>> legacy, CancellationToken token)
        {
            if (state.Complete) state.Reset();
            var initial = await ReadIndexed();
            if (query == CosmosCollaborationQuery.Remaining && initial.Count > 0) { state.Complete = true; return initial; }
            if (query == CosmosCollaborationQuery.Conflicts && Found(ids!, initial)) { state.Complete = true; return initial; }

            var global = query == CosmosCollaborationQuery.Conflicts && trip is null;
            if (state.Started) global = state.Global;
            for (var page = 0; page < LegacyPageLimit; page++)
            {
                var scanned = await legacy(global, state.Cursor, token);
                var matches = scanned.Items.Where(item => LegacyMatch(query, item, actor, ids)).ToArray();
                var staged = new Dictionary<string, CosmosItem>(state.Matches, StringComparer.Ordinal);
                foreach (var item in matches)
                {
                    staged[item.Id] = item;
                    if (query == CosmosCollaborationQuery.Remaining) break;
                }
                if (query == CosmosCollaborationQuery.Commands)
                    staged = Merge([], staged.Values, limit).ToDictionary(item => item.Id, StringComparer.Ordinal);
                state.Matches.Clear();
                foreach (var match in staged) state.Matches[match.Key] = match.Value;
                state.Started = true;
                state.Global = global;
                state.Cursor = scanned.Continuation;
                if (query == CosmosCollaborationQuery.Remaining && state.Matches.Count > 0) break;
                if (query == CosmosCollaborationQuery.Conflicts && Found(ids!, initial.Concat(state.Matches.Values))) break;
                if (scanned.Continuation is not null) continue;
                if (query == CosmosCollaborationQuery.Conflicts && !global)
                {
                    global = true;
                    state.Global = true;
                    state.Cursor = null;
                    continue;
                }
                state.Complete = true;
                break;
            }

            var refreshed = await ReadIndexed();
            if (query == CosmosCollaborationQuery.Remaining)
            {
                if (refreshed.Count > 0 || state.Matches.Count > 0) { state.Complete = true; return refreshed.Count > 0 ? refreshed : state.Matches.Values.ToArray(); }
            }
            else if (query == CosmosCollaborationQuery.Conflicts)
            {
                if (Found(ids!, refreshed) || Found(ids!, refreshed.Concat(state.Matches.Values))) { state.Complete = true; return MergeConflicts(refreshed, state.Matches.Values); }
            }
            else if (state.Complete) return Merge(refreshed, state.Matches.Values, limit);
            if (!state.Complete) throw new CollaborationScanPendingException();
            return query == CosmosCollaborationQuery.Conflicts ? MergeConflicts(refreshed, state.Matches.Values) : [];

            async Task<IReadOnlyList<CosmosItem>> ReadIndexed()
            {
                try { return await indexed(token); }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    state.Reset();
                    state.Complete = true;
                    throw;
                }
            }
        }

        internal static Task<int> BackfillPages(int limit, CollaborationBackfillState state,
            Func<string?, CancellationToken, Task<(IReadOnlyList<string> Items, string? Continuation)>> page,
            Func<string, CancellationToken, Task> repair, Action<string, int> failed, CancellationToken token) =>
            BackfillPagesWithRepairs(limit, state, page, async (id, cancellation) => { await repair(id, cancellation); return true; }, failed, token);

        internal static async Task<int> BackfillPagesWithRepairs(int limit, CollaborationBackfillState state,
            Func<string?, CancellationToken, Task<(IReadOnlyList<string> Items, string? Continuation)>> page,
            Func<string, CancellationToken, Task<bool>> repair, Action<string, int> failed, CancellationToken token)
        {
            var attempted = 0;
            var failures = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                for (var number = 0; number < LegacyPageLimit && attempted < limit; number++)
                {
                    while (attempted < limit && state.Buffered.TryDequeue(out var buffered)) await Process(buffered);
                    if (attempted == limit) break;
                    var scanned = await page(state.Cursor, token);
                    foreach (var id in scanned.Items)
                    {
                        if (attempted < limit) await Process(id);
                        else state.Buffered.Enqueue(id);
                    }
                    state.Cursor = scanned.Continuation;
                    if (scanned.Continuation is null) break;
                }
                return attempted;
            }
            finally
            {
                foreach (var failure in failures) failed(failure.Key, failure.Value);
            }

            async Task Process(string id)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (await repair(id, token))
                        CollaborationBackfillProgress.Add(1, new("operation", "collaboration.backfill"), new("outcome", "repaired"));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception exception) when (!token.IsCancellationRequested)
                {
                    var outcome = exception is DataUnavailableException or CosmosException or HttpRequestException or OperationCanceledException ? "unavailable" :
                        exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException ? "invalid" : "failed";
                    failures[outcome] = failures.GetValueOrDefault(outcome) + 1;
                    CollaborationBackfillProgress.Add(1, new("operation", "collaboration.backfill"), new("outcome", outcome));
                }
                attempted++;
            }
        }

        private static bool Found(IReadOnlyList<string> ids, IEnumerable<CosmosItem> items)
        {
            var found = items.Select(item => item.Data.OptionalText("command_id")).Where(value => value is not null).ToHashSet(StringComparer.Ordinal);
            return ids.All(found.Contains);
        }

        private static CosmosItem[] MergeConflicts(IEnumerable<CosmosItem> refreshed, IEnumerable<CosmosItem> legacy) =>
            refreshed.Concat(legacy).DistinctBy(item => item.Id).ToArray();

        internal static bool Backfill(Dictionary<string, string> item)
        {
            if (!item.TryGetValue("type", out var type) || type is not ("collaboration" or "conflict")) return false;
            using var data = JsonDocument.Parse(item["data"]);
            var changed = false;
            foreach (var field in Fields(type))
                if (data.RootElement.TryGetProperty(field.Value, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()!;
                    if (!item.TryGetValue(field.Key, out var current) || current != text)
                    { item[field.Key] = text; changed = true; }
                }
            return changed;
        }

        internal static bool Indexed(Dictionary<string, string> item) =>
            !item.TryGetValue("type", out var type) || type is not ("collaboration" or "conflict") || Fields(type).Keys.All(item.ContainsKey);
    }

    private static CosmosItem Decode(Dictionary<string, string> value, string? etag)
    {
        using var data = JsonDocument.Parse(value["data"]);
        return new(value["id"], value["type"], value.GetValueOrDefault("tripId"), data.RootElement.Clone(), etag);
    }
}

internal sealed class CollaborationScanState(string key)
{
    internal string Key { get; } = key;
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal DateTime LastUsed { get; set; } = DateTime.UtcNow;
    internal bool Started { get; set; }
    internal bool Global { get; set; }
    internal bool Complete { get; set; }
    internal string? Cursor { get; set; }
    internal Dictionary<string, CosmosItem> Matches { get; } = new(StringComparer.Ordinal);
    internal void Reset() { Started = false; Global = false; Complete = false; Cursor = null; Matches.Clear(); }
}

internal sealed class CollaborationBackfillState
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal string? Cursor { get; set; }
    internal Queue<string> Buffered { get; } = new();
}

internal sealed class InvitationScanState
{
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal DateTime LastUsed { get; set; } = DateTime.UtcNow;
    internal string? Cursor { get; set; }
}

internal static class ReminderIndex
{
    internal static readonly IReadOnlyDictionary<string, string> Fields = new Dictionary<string, string>
    {
        ["reminderId"] = "id", ["reminderState"] = "state", ["reminderDueAt"] = "due_at", ["reminderClaimedAt"] = "claimed_at"
    };

    internal static bool Backfill(Dictionary<string, string> item)
    {
        using var data = JsonDocument.Parse(item["data"]);
        var changed = false;
        foreach (var field in Fields)
        {
            if (data.RootElement.TryGetProperty(field.Value, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()!;
                if (!item.TryGetValue(field.Key, out var current) || current != text)
                {
                    item[field.Key] = text;
                    changed = true;
                }
            }
            else if (item.Remove(field.Key)) changed = true;
        }
        return changed;
    }

    internal static QueryDefinition Query(CosmosReminderQuery query, string threshold, string? tripId, int limit)
    {
        if (query is not (CosmosReminderQuery.Due or CosmosReminderQuery.Interrupted)) throw new ArgumentOutOfRangeException(nameof(query));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var interrupted = query == CosmosReminderQuery.Interrupted;
        var field = interrupted ? "reminderClaimedAt" : "reminderDueAt";
        var definition = new QueryDefinition("SELECT TOP @limit c.id,c.type,c.tripId,c.data,c._etag FROM c " +
            "WHERE c.type = @type" + (tripId is null ? "" : " AND c.tripId = @trip") + " AND c.reminderState = @state AND " +
            (interrupted ? "IS_STRING(c.reminderClaimedAt) AND " : "") + "c." + field + " <= @threshold" +
            " ORDER BY c.type ASC," + (tripId is null ? "" : "c.tripId ASC,") + "c.reminderState ASC,c." + field + " ASC,c.reminderId ASC")
            .WithParameter("@limit", limit).WithParameter("@type", "reminder")
            .WithParameter("@state", interrupted ? "submitting" : "pending").WithParameter("@threshold", threshold);
        return tripId is null ? definition : definition.WithParameter("@trip", tripId);
    }

    internal static IReadOnlyList<CosmosItem> Filter(IReadOnlyList<CosmosItem> items, CosmosReminderQuery query, string threshold, int limit)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var interrupted = query == CosmosReminderQuery.Interrupted;
        var state = interrupted ? "submitting" : "pending";
        var field = interrupted ? "claimed_at" : "due_at";
        return items.Where(item => item.Type == "reminder" && item.Data.Text("state") == state &&
                item.Data.OptionalText(field) is { } value && string.CompareOrdinal(value, threshold) <= 0)
            .OrderBy(item => item.Data.Text(field), StringComparer.Ordinal).ThenBy(item => item.Data.Text("id"), StringComparer.Ordinal).Take(limit).ToArray();
    }
}

public static class CosmosRegistration
{
    public static IServiceCollection AddTravelDataGateway(this IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment, TravelOptions options)
    {
        if (options.DataProvider == "worker")
            return services.AddWorkerGateway();
        var connection = ResolveConnectionString(configuration, options);
        var endpoint = options.CosmosEndpoint;
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(connection))
            return services.AddSingleton<IWorkerGateway, UnavailableGateway>();
        var emulator = environment.IsDevelopment() && (IsEmulatorConnection(connection) || IsEmulatorEndpoint(endpoint));
        if (!string.IsNullOrWhiteSpace(connection) && (!environment.IsDevelopment() || !IsEmulatorConnection(connection)))
            return services.AddSingleton<IWorkerGateway, UnavailableGateway>();
        services.AddSingleton<CosmosClient>(_ =>
        {
            Observability.EnableCosmosTracing();
            var clientOptions = CreateClientOptions();
            if (emulator)
            {
                clientOptions.ConnectionMode = ConnectionMode.Gateway;
                clientOptions.LimitToEndpoint = true;
                clientOptions.HttpClientFactory = () => new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (request, _, _, _) => request.RequestUri?.IsLoopback == true
                });
            }
            return string.IsNullOrWhiteSpace(connection)
                ? new CosmosClient(endpoint!, CreateCredential(configuration, options), clientOptions)
                : new CosmosClient(connection, clientOptions);
        });
        services.AddCosmosGateway(options.CosmosDatabase, options.CosmosContainer);
        services.AddHostedService<CosmosCollaborationIndexService>();
        return services;
    }

    internal static CosmosClientOptions CreateClientOptions() =>
        new() { ApplicationName = "Travel", ConsistencyLevel = ConsistencyLevel.Session,
            CosmosClientTelemetryOptions = new() { DisableDistributedTracing = false } };

    public static string? ResolveConnectionString(IConfiguration configuration, TravelOptions options) =>
        options.CosmosConnectionString ?? configuration.GetConnectionString("cosmos");

    private static TokenCredential CreateCredential(IConfiguration configuration, TravelOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.CosmosClientCertificate)) return new DefaultAzureCredential();
        var tenant = configuration["AZURE_TENANT_ID"];
        var client = configuration["AZURE_CLIENT_ID"];
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(client))
            throw new InvalidOperationException("Travel Cosmos certificate authentication requires AZURE_TENANT_ID and AZURE_CLIENT_ID.");
        try
        {
            var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(options.CosmosClientCertificate),
                password: null, keyStorageFlags: X509KeyStorageFlags.EphemeralKeySet);
            if (!certificate.HasPrivateKey) throw new InvalidOperationException("Travel Cosmos certificate authentication requires a private key.");
            return new ClientCertificateCredential(tenant, client, certificate);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            throw new InvalidOperationException("Travel Cosmos certificate authentication requires a valid protected PFX certificate.", exception);
        }
    }

    private static bool IsEmulatorEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback && (uri.Scheme == "https" || uri.Scheme == "http");

    public static bool IsEmulatorConnection(string? connection)
    {
        if (string.IsNullOrWhiteSpace(connection)) return false;
        try
        {
            var values = new DbConnectionStringBuilder { ConnectionString = connection };
            return values.TryGetValue("AccountEndpoint", out var endpoint) &&
                Uri.TryCreate(endpoint?.ToString(), UriKind.Absolute, out var uri) && uri.IsLoopback &&
                (uri.Scheme == "https" || uri.Scheme == "http");
        }
        catch (ArgumentException) { return false; }
    }

    public static IServiceCollection AddCosmosGateway(this IServiceCollection services, string database, string container)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(container);
        services.TryAddSingleton<ICosmosStore>(provider => new CosmosStore(provider.GetRequiredService<CosmosClient>().GetContainer(database, container),
            provider.GetService<ILogger<CosmosStore>>()));
        services.RemoveAll<IWorkerGateway>();
        services.AddSingleton<IWorkerGateway, CosmosGateway>();
        return services;
    }
}

public sealed class CosmosGateway(ICosmosStore store) : IWorkerGateway
{
    public static bool IsSupported(string sql) => CosmosCommands.IsSupported(sql);
    public static bool IsSupported(string sql, int parameterCount) => CosmosCommands.IsSupported(sql, parameterCount);

    public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("query");
        activity?.SetTag("data.system", "cosmos");
        if (!CosmosCommands.TryResolve(sql, parameters, out var command))
        {
            Observability.DataResult(activity, "query_unsupported", "failure");
            throw new DataUnavailableException();
        }
        try
        {
            var result = command.Read ? await Read(command, parameters, cancellationToken) : await Mutate(command, parameters, cancellationToken);
            Observability.DataResult(activity, "query", "ok");
            return result;
        }
        catch (Exception exception) when (exception is CosmosException or HttpRequestException or JsonException or InvalidOperationException ||
            command.Name == "memberships" && exception is ArgumentException ||
            exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Observability.DataResult(activity, "query", "failure");
            throw new DataUnavailableException();
        }
        catch (Exception exception) when (exception is CollaborationScanPendingException or InvitationScanPendingException)
        {
            Observability.DataResult(activity, "query", "pending");
            throw;
        }
        catch (DataUnavailableException)
        {
            Observability.DataResult(activity, "query", "failure");
            throw;
        }
    }

    public async Task<bool> Health(CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("health");
        activity?.SetTag("data.system", "cosmos");
        var available = await store.Health(cancellationToken);
        Observability.DataResult(activity, "health", available ? "ok" : "failure");
        return available;
    }

    public async Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_get");
        activity?.SetTag("data.system", "cosmos");
        try
        {
            if (string.IsNullOrWhiteSpace(key)) throw new DataUnavailableException();
            var row = await store.Get(CosmosRow.Id("blob", key), cancellationToken);
            if (row is null) { Observability.DataResult(activity, "document_get", "not_found"); return null; }
            var content = Convert.FromBase64String(row.Data.GetProperty("content").GetString()!);
            Observability.DataResult(activity, "document_get", "ok");
            return content;
        }
        catch (Exception exception) when (exception is CosmosException or HttpRequestException or FormatException or InvalidOperationException or JsonException ||
            exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Observability.DataResult(activity, "document_get", "failure");
            throw new DataUnavailableException();
        }
    }

    public async Task<bool> DocumentExists(string key, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_exists");
        activity?.SetTag("data.system", "cosmos");
        try
        {
            if (string.IsNullOrWhiteSpace(key)) throw new DataUnavailableException();
            var exists = await store.Exists(CosmosRow.Id("blob", key), cancellationToken);
            Observability.DataResult(activity, "document_exists", exists ? "ok" : "not_found");
            return exists;
        }
        catch (Exception exception) when (exception is CosmosException or HttpRequestException || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Observability.DataResult(activity, "document_exists", "failure");
            throw new DataUnavailableException();
        }
    }

    public async Task PutDocument(string key, byte[] content, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_put");
        activity?.SetTag("data.system", "cosmos");
        if (string.IsNullOrWhiteSpace(key) || content is null || content.Length > 1_048_576) throw new DataUnavailableException();
        try
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                var row = await store.Get(CosmosRow.Id("blob", key), cancellationToken);
                var value = CosmosRow.Json(new Dictionary<string, object?> { ["content"] = Convert.ToBase64String(content) });
                var item = new CosmosItem(CosmosRow.Id("blob", key), "blob", null, value, row?.ETag);
                if (await store.Commit([new(item)], cancellationToken)) { Observability.DataResult(activity, "document_put", "ok"); return; }
            }
            throw new DataUnavailableException();
        }
        catch (Exception exception) when (exception is CosmosException or HttpRequestException ||
            exception is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Observability.DataResult(activity, "document_put", "failure");
            throw new DataUnavailableException();
        }
    }

    private async Task<QueryResult> Read(CosmosCommand command, object?[] args, CancellationToken token)
    {
        if (command.Name == "health") return await store.Health(token) ? CosmosRow.Result(CosmosRow.Map(("ok", 1))) : new([]);
        var context = new CosmosContext(store, token, command.Name is "mcp-authenticate" or "mcp-external-authenticate" or "mcp-bound-grant" or
            "tripit-owner-role" or "tripit-state" or "tripit-generation");
        return CosmosRow.Result(await CosmosCommands.Read(command, args, context));
    }

    private async Task<QueryResult> Mutate(CosmosCommand command, object?[] args, CancellationToken token)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var context = new CosmosContext(store, token, command.Name is "grant-bound" or "mcp-bind" or "mcp-unbind" or "mcp-revoke" or
                "tripit-save-draft" or "tripit-delete-draft");
            var coordinator = await context.Read("coordinator", "global");
            if (coordinator is null)
            {
                coordinator = context.New("coordinator", ["global"], CosmosRow.Map(("revision", 0L)));
            }
            var rows = await CosmosCommands.Write(command, args, context);
            if (command.Name == "identity-unlink" && rows.Count == 0)
            {
                // A conditional write fences concurrent continuation creation even when a Session-consistency query misses it.
                context.Put(coordinator);
                if (await store.Commit(context.Writes, token)) return CosmosRow.Result(rows);
                continue;
            }
            if (context.Writes.Count == 0) return CosmosRow.Result(rows);
            coordinator.Values["revision"] = CosmosRow.Number(coordinator, "revision") + 1;
            context.Put(coordinator);
            if (await store.Commit(context.Writes, token)) return CosmosRow.Result(rows);
        }
        throw new DataUnavailableException();
    }
}

internal sealed class CosmosRow(string id, string type, string? tripId, Dictionary<string, object?> values, string? etag = null)
{
    public string Key { get; } = id;
    public string Type { get; } = type;
    public string? TripId { get; } = tripId;
    public Dictionary<string, object?> Values { get; } = values;
    public string? ETag { get; } = etag;
    public string? Text(string name) => Values.GetValueOrDefault(name) as string;
    public long Number(string name) => Number(this, name);
    public bool Flag(string name) => Number(name) != 0;
    public CosmosItem Item => new(Key, Type, TripId, Json(Values), ETag);

    public static string Id(string type, params string[] keys) =>
        type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();
    public static Dictionary<string, object?> Map(params (string, object?)[] fields) => fields.ToDictionary(field => field.Item1, field => field.Item2);
    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);
    public static QueryResult Result(params object?[] rows) => new(rows.Where(row => row is not null)
        .Select(row => row is CosmosRow value ? Json(value.Values) : Json(row)).ToArray());
    public static QueryResult Result(IEnumerable<object?> rows) => Result(rows.ToArray());
    public static Dictionary<string, object?> ValuesOf(JsonElement value) => (Dictionary<string, object?>)ConvertValue(value)!;
    public static object? ConvertValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(field => field.Name, field => ConvertValue(field.Value)),
        JsonValueKind.Array => value.EnumerateArray().Select(ConvertValue).ToArray(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var number) ? (object)number : value.GetDecimal(),
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };
    public static string? Text(object? value) => value as string;
    public static long? OptionalNumber(object? value) => value switch
    {
        long number => number, int small => small, decimal exact when exact == decimal.Truncate(exact) => (long)exact,
        JsonElement json when json.ValueKind == JsonValueKind.Number => json.GetInt64(), _ => null
    };
    public static long Number(CosmosRow row, string name) => OptionalNumber(row.Values.GetValueOrDefault(name)) ?? 0;
    public static bool Equal(object? left, object? right) => Equals(left, right);
    public static string[] Keys(params string?[] keys) => keys.Select(key => key ?? "").ToArray();
}

internal sealed class CosmosContext(ICosmosStore store, CancellationToken token, bool strong = false)
{
    private readonly Dictionary<string, CosmosRow?> items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CosmosWrite> writes = new(StringComparer.Ordinal);
    public IReadOnlyList<CosmosWrite> Writes => writes.Values.ToArray();
    public async Task<IReadOnlyList<CosmosItem>> Etags(string trip, params string[] ids) => await store.Etags(ids, trip, token);

    public async Task<CosmosRow?> Read(string type, params string[] keys)
    {
        var id = CosmosRow.Id(type, keys);
        if (items.TryGetValue(id, out var cached)) return cached;
        return await PointRead(id);
    }

    public async Task<CosmosRow?> Fresh(string type, params string[] keys)
    {
        var id = CosmosRow.Id(type, keys);
        if (writes.TryGetValue(id, out var change)) return change.Delete ? null : items[id];
        return await PointRead(id);
    }

    private async Task<CosmosRow?> PointRead(string id)
    {
        var item = strong ? await store.GetStrong(id, token) : await store.Get(id, token);
        var row = item is null ? null : new CosmosRow(item.Id, item.Type, item.TripId, CosmosRow.ValuesOf(item.Data), item.ETag);
        items[id] = row;
        return row;
    }

    public async Task<IReadOnlyList<CosmosRow>> List(string type, string? trip = null)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.List(type, trip, token))
            if (Cache(item) is { } row) result.Add(row);
        foreach (var change in writes.Values.Where(write => write.Item.Type == type && (trip is null || write.Item.TripId == trip) && !write.Delete))
            if (result.All(row => row.Key != change.Item.Id))
                result.Add(items[change.Item.Id]!);
        return result.Where(row => !writes.TryGetValue(row.Key, out var change) || !change.Delete).ToArray();
    }

    // Select candidates from the Strong query, not grant rows cached by a Session list earlier in the command.
    public async Task<IReadOnlyList<CosmosRow>> SubjectGrants()
    {
        IReadOnlyList<CosmosItem> candidates;
        try { candidates = await store.SubjectGrants(token); }
        catch (ArgumentException) { throw new DataUnavailableException(); }
        return candidates.Select(item => new CosmosRow(item.Id, item.Type, item.TripId, CosmosRow.ValuesOf(item.Data), item.ETag)).ToArray();
    }

    public async Task<IReadOnlyList<CosmosRow>> TripItOlder(string type, string trip, string owner, long generation, int limit)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.TripItOlder(type, trip, owner, generation, limit, token))
            if (Cache(item) is { } row && (!writes.TryGetValue(row.Key, out var change) || !change.Delete)) result.Add(row);
        return result;
    }

    public async Task<IReadOnlyList<CosmosRow>> Memberships(string user)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.Memberships(user, token))
            if (Cache(item) is { } row) result.Add(row);
        return result;
    }

    public async Task<IReadOnlyList<CosmosRow>> Reminders(CosmosReminderQuery query, string threshold, string? trip, int limit)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.Reminders(query, threshold, trip, limit, token))
            if (Cache(item) is { } row) result.Add(row);
        return result;
    }

    public async Task<IReadOnlyList<CosmosRow>> ExpiredContinuations(string user, string provider, string now, int limit)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.ExpiredOidcContinuations(user, provider, now, limit, token))
            if (Cache(item) is { } row) result.Add(row);
        return result;
    }
    public Task<bool> HasActiveContinuation(string user, string provider, string generation, string now) =>
        store.HasActiveOidcContinuation(user, provider, generation, now, token);
    public async Task<IReadOnlyList<CosmosRow>> Collaboration(CosmosCollaborationQuery query, string? trip, string? actor,
        IReadOnlyList<string>? commandIds, int limit)
    {
        var result = new List<CosmosRow>();
        foreach (var item in await store.Collaboration(query, trip, actor, commandIds, limit, token))
            if (Cache(item) is { } row && (!writes.TryGetValue(row.Key, out var change) || !change.Delete)) result.Add(row);
        return result;
    }

    private CosmosRow? Cache(CosmosItem item)
    {
        if (items.TryGetValue(item.Id, out var cached)) return cached;
        var row = new CosmosRow(item.Id, item.Type, item.TripId, CosmosRow.ValuesOf(item.Data), item.ETag);
        items[item.Id] = row;
        return row;
    }

    public CosmosRow New(string type, string[] keys, Dictionary<string, object?> values, string? trip = null)
    {
        var row = new CosmosRow(CosmosRow.Id(type, keys), type, trip, values);
        items[row.Key] = row;
        writes[row.Key] = new(row.Item);
        return row;
    }

    public void Put(CosmosRow row) => writes[row.Key] = new(row.Item);
    public void Tombstone(CosmosRow row, string hash)
    {
        var marker = new CosmosRow(row.Key, "collaboration-marker", null, CosmosRow.Map(("marker", hash)), row.ETag);
        items[row.Key] = marker;
        writes[row.Key] = new(marker.Item);
    }
    public void Delete(CosmosRow row)
    {
        if (row.ETag is null) throw new DataUnavailableException();
        items[row.Key] = null;
        writes[row.Key] = new(row.Item, true);
    }

    public async Task<CosmosRow?> User(string? id) => id is null ? null : await Read("user", id);
    public async Task<CosmosRow?> Trip(string? id) => id is null ? null : await Read("trip", id);
    public async Task<CosmosRow?> Member(string? trip, string? user) => trip is null || user is null ? null : await Read("member", trip, user);
    public async Task<CosmosRow?> Session(string? id) => id is null ? null : await Read("session", id);
    public async Task<CosmosRow?> Invite(string? hash) => hash is null ? null : await Read("invite", hash);
    public async Task<CosmosRow?> LegacyInvite(string trip, string id)
    {
        var item = await store.LegacyInvite(trip, id, token);
        return item is null ? null : Cache(item);
    }
    public async Task<CosmosRow?> Recovery(string? hash) => hash is null ? null : await Read("recovery", hash);
    public async Task<bool> Slug(string slug) => await Read("slug", slug) is not null;
    public void Reserve(string slug, string trip) => New("slug", [slug], CosmosRow.Map(("trip_id", trip)));
    public async Task<bool> Owner(string? trip, string? user) => (await Member(trip, user))?.Text("role") == "owner";
    public async Task<bool> Editor(string? trip, string? user) => (await Member(trip, user))?.Text("role") is "owner" or "editor";
    public async Task<int> Owners(string trip) => (await List("member", trip)).Count(row => row.Text("role") == "owner");
    public async Task<bool> Command(string id)
    {
        var row = await Read("command", id);
        if (row is not null) return false;
        New("command", [id], CosmosRow.Map(("id", id)));
        return true;
    }
    public async Task<bool> SessionHash(string hash) => (await List("session")).Any(row => row.Text("token_hash") == hash);
    public void Audit(string actor, string? trip, string action, string now, long? revision = null)
    {
        var id = Guid.NewGuid().ToString("D");
        New("audit", [id], CosmosRow.Map(("id", id), ("actor_id", actor), ("trip_id", trip), ("action", action),
            ("revision", revision), ("created_at", now)), trip);
    }
}
