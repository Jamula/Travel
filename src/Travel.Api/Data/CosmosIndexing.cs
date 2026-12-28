using System.Collections.ObjectModel;
using Microsoft.Azure.Cosmos;

namespace Travel.Api.Data;

public static class CosmosIndexing
{
    private const string ProgressHeader = "x-ms-documentdb-collection-index-transformation-progress";

    public static IndexingPolicy CreatePolicy()
    {
        var policy = new IndexingPolicy { Automatic = true, IndexingMode = IndexingMode.Consistent };
        policy.IncludedPaths.Clear();
        policy.ExcludedPaths.Clear();
        policy.CompositeIndexes.Clear();
        policy.IncludedPaths.Add(new IncludedPath { Path = "/*" });
        policy.ExcludedPaths.Add(new ExcludedPath { Path = "/data/?" });
        foreach (var trip in new[] { false, true })
        foreach (var interrupted in new[] { false, true })
            policy.CompositeIndexes.Add(Index(trip, interrupted));
        policy.CompositeIndexes.Add(new Collection<CompositePath>
        {
            new() { Path = "/type", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/tripId", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/collaborationActor", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/collaborationCreatedAt", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/collaborationId", Order = CompositePathSortOrder.Ascending }
        });
        policy.CompositeIndexes.Add(new Collection<CompositePath>
        {
            new() { Path = "/type", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/tripId", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/tripitOwnerId", Order = CompositePathSortOrder.Ascending },
            new() { Path = "/tripitGeneration", Order = CompositePathSortOrder.Ascending }
        });
        return policy;
    }

    public static bool Apply(ContainerProperties container)
    {
        var desired = CreatePolicy();
        var current = container.IndexingPolicy;
        if (current is null)
        {
            container.IndexingPolicy = desired;
            return true;
        }

        var changed = !current.Automatic || current.IndexingMode != desired.IndexingMode;
        current.Automatic = desired.Automatic;
        current.IndexingMode = desired.IndexingMode;
        if (!current.IncludedPaths.Any(path => path.Path == "/*"))
        {
            current.IncludedPaths.Add(new IncludedPath { Path = "/*" });
            changed = true;
        }
        if (!current.ExcludedPaths.Any(path => path.Path == "/data/?"))
        {
            current.ExcludedPaths.Add(new ExcludedPath { Path = "/data/?" });
            changed = true;
        }
        foreach (var index in desired.CompositeIndexes)
        {
            if (current.CompositeIndexes.Any(existing => SameIndex(existing, index))) continue;
            var conflicting = current.CompositeIndexes.FirstOrDefault(existing => existing.Select(path => path.Path)
                .SequenceEqual(index.Select(path => path.Path), StringComparer.Ordinal));
            if (conflicting is not null) current.CompositeIndexes.Remove(conflicting);
            current.CompositeIndexes.Add(index);
            changed = true;
        }
        return changed;
    }

    public static async Task EnsureContainerAsync(CosmosClient client, string databaseName, ContainerProperties desired, CancellationToken token)
    {
        var database = await client.CreateDatabaseIfNotExistsAsync(databaseName, cancellationToken: token);
        var response = await database.Database.CreateContainerIfNotExistsAsync(desired, cancellationToken: token);
        var container = response.Container;
        if (Apply(response.Resource))
            await container.ReplaceContainerAsync(response.Resource, new ContainerRequestOptions { IfMatchEtag = response.ETag }, token);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            var progress = await container.ReadContainerAsync(new ContainerRequestOptions { PopulateQuotaInfo = true }, timeout.Token);
            var value = progress.Headers[ProgressHeader];
            if (string.IsNullOrEmpty(value) || value == "100") return;
            if (!int.TryParse(value, out var percent) || percent is < 0 or > 100)
                throw new InvalidOperationException("Cosmos returned an invalid index transformation progress value.");
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
        }
    }

    private static Collection<CompositePath> Index(bool trip, bool interrupted)
    {
        var index = new Collection<CompositePath> { new() { Path = "/type", Order = CompositePathSortOrder.Ascending } };
        if (trip) index.Add(new CompositePath { Path = "/tripId", Order = CompositePathSortOrder.Ascending });
        index.Add(new CompositePath { Path = "/reminderState", Order = CompositePathSortOrder.Ascending });
        index.Add(new CompositePath { Path = interrupted ? "/reminderClaimedAt" : "/reminderDueAt", Order = CompositePathSortOrder.Ascending });
        index.Add(new CompositePath { Path = "/reminderId", Order = CompositePathSortOrder.Ascending });
        return index;
    }

    private static bool SameIndex(IEnumerable<CompositePath> current, IEnumerable<CompositePath> desired) =>
        current.Select(path => (path.Path, path.Order)).SequenceEqual(desired.Select(path => (path.Path, path.Order)));
}
