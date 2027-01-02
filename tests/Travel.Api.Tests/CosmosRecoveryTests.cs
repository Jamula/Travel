using System.Net;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosRecoveryTests
{
    private const string Now = "2026-12-21T00:00:00Z";
    private const string Expiry = "2099-01-01T00:00:00Z";
    private const string TripSlug = "m01-synthetic-recovery";
    private const string DocumentKey = "synthetic";
    private const string Document = "synthetic-recovery-document";
    private static readonly string Owner = Id(1);
    private static readonly string Editor = Id(2);
    private static readonly string Viewer = Id(3);
    private static readonly string Trip = Id(10);
    private static readonly string ObjectKey = Trip + "." + DocumentKey;
    private static readonly byte[] Payload = [1, 2, 3, 4];

    [TestMethod]
    public async Task Fake_Cosmos_snapshot_restores_synthetic_records_roles_and_private_document_in_fresh_store()
    {
        var source = new CosmosGatewayTests.FakeCosmosStore();
        await Seed(new CosmosGateway(source));
        var before = await Evidence(new CosmosGateway(source));
        var exported = source.Snapshot();
        var artifact = Serialize(exported);
        Assert.AreEqual(before, await Evidence(new CosmosGateway(source)));
        Assert.IsTrue(await source.Commit(exported.Select(item => new CosmosWrite(item, true)).ToArray(), default));
        Assert.AreEqual(0, source.Snapshot().Length);
        Assert.AreEqual(0, (await new CosmosGateway(source).Query(Sql.Memberships, [Owner], default)).Rows.Count);

        var target = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(target);
        Assert.IsTrue(await gateway.Health(default));
        Assert.AreEqual(0, (await gateway.Query(Sql.Trips, [Owner], default)).Rows.Count);
        var restored = Deserialize(artifact);
        AssertSnapshot(restored);
        Assert.IsTrue(await target.Commit(restored.Select(item => new CosmosWrite(item)).ToArray(), default));
        Assert.AreEqual(before, await Evidence(gateway));
        Assert.AreEqual(Canonical(exported), Canonical(target.Snapshot()));
        AssertPrivateArtifact(artifact);
        Assert.IsFalse(await target.Commit(restored.Select(item => new CosmosWrite(item)).ToArray(), default));
        Assert.AreEqual(before, await Evidence(gateway));
        Assert.AreEqual(Canonical(exported), Canonical(target.Snapshot()));
    }

    [TestMethod]
    [TestCategory("Emulator")]
    public async Task Emulator_Cosmos_snapshot_restores_synthetic_records_roles_and_private_document_after_source_deletion()
    {
        var connection = Environment.GetEnvironmentVariable("TRAVEL_TEST_COSMOS");
        if (string.IsNullOrWhiteSpace(connection)) Assert.Inconclusive("Set TRAVEL_TEST_COSMOS to a disposable localhost Cosmos emulator connection.");
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection(connection), "This test only accepts a localhost Cosmos emulator connection.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var client = new CosmosClient(connection, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () => new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (request, _, _, _) => request.RequestUri?.IsLoopback == true
            })
        });
        var name = "travel-recovery-" + Guid.NewGuid().ToString("N");
        var database = (await client.CreateDatabaseAsync(name, throughput: 400, cancellationToken: timeout.Token)).Database;
        Exception? failure = null;
        try
        {
            var source = (await database.CreateContainerAsync(new ContainerProperties("source", "/partitionKey"), cancellationToken: timeout.Token)).Container;
            var target = (await database.CreateContainerAsync(new ContainerProperties("target", "/partitionKey"), cancellationToken: timeout.Token)).Container;
            var sourceGateway = new CosmosGateway(new CosmosStore(source));
            await Seed(sourceGateway, timeout.Token);
            var before = await Evidence(sourceGateway, timeout.Token);
            var exported = await Export(source, timeout.Token);
            var artifact = Serialize(exported);
            Assert.AreEqual(Canonical(exported), Canonical(await Export(source, timeout.Token)));
            await source.DeleteContainerAsync(cancellationToken: timeout.Token);
            var missing = await Assert.ThrowsExactlyAsync<CosmosException>(() => source.ReadContainerAsync(cancellationToken: timeout.Token));
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);

            var targetStore = new CosmosStore(target);
            var targetGateway = new CosmosGateway(targetStore);
            Assert.AreEqual(0, (await targetGateway.Query(Sql.Trips, [Owner], timeout.Token)).Rows.Count);
            var restored = Deserialize(artifact);
            AssertSnapshot(restored);
            Assert.IsTrue(await targetStore.Commit(restored.Select(item => new CosmosWrite(item)).ToArray(), timeout.Token));
            Assert.AreEqual(before, await Evidence(targetGateway, timeout.Token));
            Assert.AreEqual(Canonical(exported), Canonical(await Export(target, timeout.Token)));
            AssertPrivateArtifact(artifact);
            Assert.IsFalse(await targetStore.Commit(restored.Select(item => new CosmosWrite(item)).ToArray(), timeout.Token));
            Assert.AreEqual(before, await Evidence(targetGateway, timeout.Token));
            Assert.AreEqual(Canonical(exported), Canonical(await Export(target, timeout.Token)));
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await Cleanup(token => database.DeleteAsync(cancellationToken: token), failure);
        }
    }

    [TestMethod]
    public async Task Cleanup_uses_a_fresh_bounded_token_and_preserves_the_original_failure()
    {
        using var original = new CancellationTokenSource();
        await original.CancelAsync();
        var failure = new OperationCanceledException(original.Token);
        CancellationToken? first = null;
        CancellationToken? second = null;
        await Cleanup(token =>
        {
            first = token;
            return Task.FromException(new InvalidOperationException("Synthetic cleanup failure"));
        }, failure);
        var reported = await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
        {
            try { throw failure; }
            catch (Exception exception)
            {
                await Cleanup(token =>
                {
                    second = token;
                    return Task.FromException(new InvalidOperationException("Synthetic cleanup failure"));
                }, exception);
                throw;
            }
        });
        foreach (var token in new[] { first, second })
        {
            Assert.IsTrue(token.HasValue);
            Assert.IsTrue(token.Value.CanBeCanceled);
            Assert.IsFalse(token.Value.IsCancellationRequested);
        }
        Assert.AreSame(failure, reported);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            Cleanup(_ => Task.FromException(new InvalidOperationException("Synthetic cleanup failure"))));
    }

    private static async Task Cleanup(Func<CancellationToken, Task> action, Exception? failure = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try { await action(timeout.Token); }
        catch (Exception exception) when (failure is not null)
        {
            Console.Error.WriteLine($"Cosmos recovery fixture cleanup failed ({exception.GetType().Name}).");
        }
    }

    private static async Task Seed(CosmosGateway gateway, CancellationToken token = default)
    {
        var owner = await gateway.Query(Sql.Bootstrap, [Id(11), Owner, Trip, TokenService.Hash("synthetic-owner-recovery"),
            TokenService.Hash("synthetic-owner-session"), Id(100), TokenService.Hash("synthetic-owner-csrf"), "Synthetic owner",
            Expiry, Expiry, "Synthetic recovery trip", TripSlug, TokenService.Hash("synthetic-owner-recovery"), Now], token);
        Assert.AreEqual(1, owner.Rows.Count);
        await Invite(gateway, Editor, "editor", 20, token);
        await Invite(gateway, Viewer, "viewer", 30, token);
        Assert.AreEqual(1, (await gateway.Query(Sql.SaveDocument, [Trip, DocumentKey, ObjectKey, Owner, Now], token)).Rows.Count);
        await gateway.PutDocument(ObjectKey, Payload, token);
    }

    private static async Task Invite(CosmosGateway gateway, string user, string role, int index, CancellationToken token)
    {
        var invite = TokenService.Hash($"synthetic-{role}-invite");
        var command = await gateway.Query(Sql.Invite, [Id(index), Trip, Owner, null, role, invite, Expiry, Now, Trip, Owner, null, null, null, role, Trip, null, Trip, null, Trip, null, Now], token);
        Assert.AreEqual(1, command.Rows.Count);
        var redeemed = await gateway.Query(Sql.Redeem, [Id(index + 1), user, TokenService.Hash($"synthetic-{role}-session"), Id(index + 2),
            TokenService.Hash($"synthetic-{role}-csrf"), $"Synthetic {role}", Now, Expiry, invite, Now, null], token);
        Assert.AreEqual(1, redeemed.Rows.Count);
    }

    private static async Task<string> Evidence(CosmosGateway gateway, CancellationToken token = default)
    {
        var evidence = new Dictionary<string, object>();
        var roles = new[] { (Owner, "owner"), (Editor, "editor"), (Viewer, "viewer") };
        var members = (await gateway.Query(Sql.Members, [Trip], token)).Rows;
        Assert.AreEqual(3, members.Count);
        foreach (var (user, role) in roles)
        {
            var member = (await gateway.Query(Sql.Member, [Trip, user], token)).First!.Value;
            Assert.AreEqual(role, member.Text("role"));
            var listed = members.Single(row => row.Text("user_id") == user);
            Assert.AreEqual(role, listed.Text("role"));
            var trip = (await gateway.Query(Sql.Trip, [user, Trip], token)).First!.Value;
            Assert.AreEqual(TripSlug, trip.Text("slug"));
            Assert.AreEqual("Synthetic recovery trip", trip.Text("title"));
            Assert.AreEqual(1L, trip.Number("revision"));
            Assert.AreEqual(role, trip.Text("role"));
            var access = (await gateway.Query(Sql.Trips, [user], token)).Rows;
            Assert.AreEqual(1, access.Count);
            Assert.AreEqual(Trip, access[0].Text("id"));
            var memberships = (await gateway.Query(Sql.Memberships, [user], token)).Rows;
            Assert.AreEqual(1, memberships.Count);
            Assert.AreEqual(Trip, memberships[0].Text("id"));
            Assert.AreEqual(role, memberships[0].Text("role"));
            var session = (await gateway.Query(Sql.Session, [TokenService.Hash($"synthetic-{role}-session"), Now], token)).First!.Value;
            Assert.AreEqual(user, session.Text("user_id"));
            Assert.AreEqual(role == "owner", session.Boolean("is_owner"));
            Assert.AreEqual(TokenService.Hash($"synthetic-{role}-csrf"), session.Text("csrf_hash"));
            if (role != "owner")
                Assert.AreEqual(0, (await gateway.Query(Sql.InviteTarget, [TokenService.Hash($"synthetic-{role}-invite"), Now], token)).Rows.Count);
            evidence[role] = new { member = listed.Text("display_name"), trip = trip.Text("slug"), session = session.Text("id") };
        }
        Assert.AreEqual(0, (await gateway.Query(Sql.Trip, [Id(99), Trip], token)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(Sql.Member, [Trip, Id(99)], token)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(Sql.Trip, [Viewer, Id(99)], token)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(Sql.Memberships, [Id(99)], token)).Rows.Count);
        var document = (await gateway.Query(Sql.Document, [Trip, DocumentKey], token)).First!.Value;
        Assert.AreEqual(ObjectKey, document.Text("object_key"));
        Assert.IsTrue(await gateway.DocumentExists(ObjectKey, token));
        Assert.IsFalse(await gateway.DocumentExists(Document, token));
        CollectionAssert.AreEqual(Payload, await gateway.GetDocument(ObjectKey, token));
        Assert.IsNull(await gateway.GetDocument(Document, token));
        evidence["document"] = document.Text("object_key");
        return JsonSerializer.Serialize(evidence);
    }

    private static void AssertSnapshot(CosmosItem[] items)
    {
        Assert.IsTrue(items.Length is > 0 and <= 100);
        Assert.AreEqual(items.Length, items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(items.All(item => item.ETag is null));
        CollectionAssert.AreEqual(new[] { "editor", "owner", "viewer" },
            items.Where(item => item.Type == "member").Select(item => item.Data.Text("role")).Order(StringComparer.Ordinal).ToArray());
        Assert.AreEqual(3, items.Count(item => item.Type == "session"));
        Assert.IsTrue(items.Any(item => item.Type == "trip" && item.TripId == Trip));
        Assert.IsTrue(items.Any(item => item.Type == "document" && item.TripId == Trip));
        Assert.IsTrue(items.Any(item => item.Type == "blob" && item.Data.Text("content") == Convert.ToBase64String(Payload)));
    }

    private static async Task<CosmosItem[]> Export(Container container, CancellationToken token)
    {
        var query = new QueryDefinition("SELECT c.id,c.type,c.tripId,c.data FROM c WHERE c.partitionKey = @partition")
            .WithParameter("@partition", CosmosStore.Partition);
        using var iterator = container.GetItemQueryIterator<Dictionary<string, string>>(query,
            requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(CosmosStore.Partition) });
        var items = new List<CosmosItem>();
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(token);
            foreach (var value in page)
            {
                using var data = JsonDocument.Parse(value["data"]);
                items.Add(new CosmosItem(value["id"], value["type"], value.GetValueOrDefault("tripId"), data.RootElement.Clone()));
            }
        }
        return items.ToArray();
    }

    private static string Serialize(CosmosItem[] items) => JsonSerializer.Serialize(items.Select(item =>
        new CosmosItem(item.Id, item.Type, item.TripId, item.Data)).OrderBy(item => item.Id).ToArray());

    private static CosmosItem[] Deserialize(string artifact) => JsonSerializer.Deserialize<CosmosItem[]>(artifact) ??
        throw new InvalidOperationException("The synthetic recovery artifact is invalid.");

    private static string Canonical(CosmosItem[] items) => Serialize(items);

    private static void AssertPrivateArtifact(string artifact)
    {
        foreach (var role in new[] { "owner", "editor", "viewer" })
        {
            Assert.IsFalse(artifact.Contains($"synthetic-{role}-session", StringComparison.Ordinal));
            Assert.IsFalse(artifact.Contains($"synthetic-{role}-csrf", StringComparison.Ordinal));
            Assert.IsFalse(artifact.Contains($"synthetic-{role}-invite", StringComparison.Ordinal));
        }
        Assert.IsFalse(artifact.Contains("synthetic-owner-recovery", StringComparison.Ordinal));
    }

    private static string Id(int value) => $"00000000-0000-0000-0000-{value:D12}";
}
