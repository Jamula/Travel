using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CosmosCommandCoverageTests
{
    private const string Now = "2026-12-21T00:00:00Z";
    private const string Later = "2026-12-21T01:00:00Z";
    private const string Future = "2027-01-01T00:00:00Z";

    [TestMethod]
    public async Task WriteM01_invitation_and_membership_guards_preserve_idempotency_and_ownership()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var session = TokenService.NewId();
        await Bootstrap(gateway, owner, trip, session);
        var member = TokenService.NewId();
        var memberSession = TokenService.NewId();
        var invitation = TokenService.Hash("synthetic-invite");
        var inviteId = TokenService.NewId();
        Assert.IsNotNull((await gateway.Query(Sql.Invite, Invite(inviteId, trip, owner, null, "editor", invitation), default)).First);
        Assert.IsNotNull((await gateway.Query(Sql.Redeem, [TokenService.NewId(), member, TokenService.Hash("member-session"), memberSession,
            TokenService.Hash("member-csrf"), "Synthetic member", Now, Future, invitation, Now, null], default)).First);
        Assert.IsEmpty((await gateway.Query(Sql.Invite, Invite(TokenService.NewId(), trip, owner, "missing-user", "viewer", TokenService.Hash("missing")), default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.InviteNonmember, Invite(TokenService.NewId(), trip, owner, member, "viewer", TokenService.Hash("existing")).Concat([trip, member]).ToArray(), default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.Invite, Invite(TokenService.NewId(), trip, member, null, "viewer", TokenService.Hash("denied")), default)).Rows);
        var targetHash = TokenService.Hash("targeted");
        var targeted = TokenService.NewId();
        Assert.IsNotNull((await gateway.Query(Sql.Invite, Invite(targeted, trip, owner, member, "viewer", targetHash), default)).First);
        Assert.IsEmpty((await gateway.Query(Sql.RedeemTargeted, [TokenService.NewId(), memberSession, Now, targetHash, Now, owner, TokenService.NewId(), Now], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.RedeemTargeted, [TokenService.NewId(), TokenService.NewId(), Now, targetHash, Now, member, TokenService.NewId(), Now], default)).Rows);
        var targetedResult = await gateway.Query(Sql.RedeemTargeted, [TokenService.NewId(), memberSession, Now, targetHash, Now, member, memberSession, Now], default);
        Assert.AreEqual(member, targetedResult.First!.Value.Text("user_id"));
        Assert.AreEqual("viewer", (await gateway.Query(Sql.Member, [trip, member], default)).First!.Value.Text("role"));
        Assert.IsEmpty((await gateway.Query(Sql.RevokeMemberSession, [Later, owner, memberSession, trip, owner, TokenService.NewId()], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.RevokeSession, [Later, owner, session, member], default)).Rows);
        Assert.IsNotNull((await gateway.Query(Sql.RevokeMemberSession, [Later, owner, memberSession, trip, owner, trip], default)).First);
        Assert.IsEmpty((await gateway.Query(Sql.Session, [TokenService.Hash("member-session"), Later], default)).Rows);
    }

    [TestMethod]
    public async Task WriteM01_recovery_and_trip_document_commands_preserve_guarded_revisions()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        var session = TokenService.NewId();
        var recovery = TokenService.Hash("rotated");
        await Bootstrap(gateway, owner, trip, session);
        Assert.IsEmpty((await gateway.Query(Sql.Recovery, [TokenService.NewId(), TokenService.Hash("session"), TokenService.NewId(),
            TokenService.Hash("csrf"), TokenService.Hash("new"), Later, Future, Future, TokenService.Hash("invalid"), Later], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.RotateRecovery, [TokenService.NewId(), TokenService.NewId(), recovery, Later, Future, owner], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.RotateRecovery, [TokenService.NewId(), owner, TokenService.Hash("initial"), Later, Future, owner], default)).Rows);
        Assert.IsNotNull((await gateway.Query(Sql.RotateRecovery, [TokenService.NewId(), owner, recovery, Later, Future, owner], default)).First);
        Assert.IsEmpty((await gateway.Query(Sql.EditTrip, ["changed", Later, owner, trip, 2, trip, owner], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Sql.EditTrip, ["changed", Later, owner, trip, 1, trip, TokenService.NewId()], default)).Rows);
        var edit = (await gateway.Query(Sql.EditTrip, ["changed", Later, owner, trip, 1, trip, owner], default)).First!.Value;
        Assert.AreEqual("changed", edit.Text("title"));
        Assert.AreEqual(2, edit.Number("revision"));
        var same = (await gateway.Query(Sql.EditTrip, ["changed", Later, owner, trip, 2, trip, owner], default)).First!.Value;
        Assert.AreEqual(3, same.Number("revision"));
        Assert.IsNotNull((await gateway.Query(Sql.SaveDocument, [trip, "key", "object", owner, Now], default)).First);
        Assert.IsNotNull((await gateway.Query(Sql.SaveDocument, [trip, "key", "object", owner, Later], default)).First);
        Assert.IsEmpty((await gateway.Query(Sql.SaveDocument, [trip, "other", "object", owner, Later], default)).Rows);
        Assert.AreEqual("object", (await gateway.Query(Sql.Document, [trip, "key"], default)).First!.Value.Text("object_key"));
        Assert.IsEmpty((await gateway.Query(Sql.Document, [trip, "missing"], default)).Rows);
    }

    [TestMethod]
    public async Task Cosmos_collaboration_conflicts_but_replays_applied_commands()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        await Bootstrap(gateway, owner, trip, TokenService.NewId());
        var create = Statement("M04Sql", "Create");
        var edit = Statement("M04Sql", "EditMessage");
        var message = TokenService.NewId();
        var key = TokenService.NewId();
        var id = TokenService.NewId();
        object?[] Create(string command, string idempotency, long? revision) => [command, trip, owner, "message.create", idempotency, "fingerprint",
            message, revision, Now, "note", "synthetic", revision, trip, revision, trip, owner, TokenService.Hash(string.Join('\0', trip, owner, idempotency))];
        Assert.AreEqual("conflicted", (await gateway.Query(create, Create(TokenService.NewId(), TokenService.NewId(), 2), default)).First!.Value.Text("status"));
        var applied = (await gateway.Query(create, Create(id, key, 1), default)).First!.Value;
        Assert.AreEqual("applied", applied.Text("status"));
        Assert.AreEqual("applied", (await gateway.Query(Statement("M04Sql", "Command"), [trip, owner, key, "marker"], default)).First!.Value.Text("status"));
        var stale = TokenService.NewId();
        Assert.AreEqual("conflicted", (await gateway.Query(edit, [stale, trip, owner, "message.edit", stale, "fingerprint", message, 2, Later, "note", "changed",
            trip, message, 2, trip, owner, trip, message, TokenService.Hash(string.Join('\0', trip, owner, stale))], default)).First!.Value.Text("status"));
        Assert.IsNotNull((await gateway.Query(Statement("M04Sql", "Conflict"), [stale], default)).First);
        var editKey = TokenService.NewId();
        Assert.IsNotNull((await gateway.Query(edit, [TokenService.NewId(), trip, owner, "message.edit", editKey, "fingerprint", message, 1,
            Later, "note", "changed", trip, message, 1, trip, owner, trip, message, TokenService.Hash(string.Join('\0', trip, owner, editKey))], default)).First);
        Assert.AreEqual("changed", (await gateway.Query(Statement("M04Sql", "Message"), [trip, message], default)).First!.Value.Text("body"));
        Assert.IsEmpty((await gateway.Query(Statement("M04Sql", "Message"), [trip, TokenService.NewId()], default)).Rows);
        Assert.IsEmpty((await gateway.Query(Statement("M04Sql", "Command"), [trip, owner, TokenService.NewId(), "marker"], default)).Rows);
    }

    [TestMethod]
    public async Task Cosmos_import_reads_project_freshness_documents_and_transportation_without_cross_trip_data()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId();
        var trip = TokenService.NewId();
        await Bootstrap(gateway, owner, trip, TokenService.NewId());
        var source = TokenService.NewId();
        var reservation = TokenService.NewId();
        var entry = TokenService.NewId();
        var document = TokenService.NewId();
        var conflict = TokenService.NewId();
        var other = TokenService.NewId();
        var leg = TokenService.NewId();
        var import = ImportStatement("Import");
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "source", reference = "synthetic-reference", type = "synthetic", status = "confirmed", checkedAt = Now,
                url = "https://source.test" } },
            reservations = new[] { new { id = reservation, key = "reservation", title = "Synthetic reservation", status = "conflicted", sourceId = source, sourceReference = "synthetic-reference" } },
            itinerary = new[] { new { id = entry, key = "entry", title = "Synthetic entry", status = "confirmed", sourceId = source, sourceReference = "synthetic-reference",
                localDate = "2027-04-02", dateOnly = true, position = 1 } },
            documents = new[] { new { id = document, key = "document", title = "Synthetic document", status = "unverified", sourceId = source, sourceReference = "synthetic-reference" } },
            conflicts = new[] { new { id = conflict, targetId = reservation, sourceId = source, otherSourceId = other } },
            transportation = new[] { new { id = leg, key = "leg", title = "Synthetic leg", status = "optional", sourceId = source, sourceReference = "synthetic-reference",
                reservationId = reservation, origin = "A", destination = "B", bufferMinutes = 20, requiredBufferMinutes = 30 } },
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "synthetic", suitableOptions = new[] { "synthetic" }, entryRequirement = "synthetic",
                entryStatus = "unverified", sourceId = source, sourceReference = "synthetic-reference" }
        });
        var invalid = payload.Replace("\"title\":\"Synthetic entry\"", "\"title\":\"\"");
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, Now, invalid], default));
        var result = (await gateway.Query(import, [TokenService.NewId(), trip, "SG-TEST", owner, Now, payload], default)).First!.Value;
        Assert.AreEqual(1, result.Number("runs"));
        await gateway.Query(Statement("M07Sql", "Freshness"), [TokenService.NewId(), 1, 60, null, Now, trip, "source", owner], default);
        var readiness = (await gateway.Query(ImportStatement("Readiness"), [trip], default)).First!.Value;
        Assert.AreEqual("source", readiness.Text("source_key"));
        Assert.AreEqual(1, readiness.Number("source_stale"));
        Assert.AreEqual(60, readiness.Number("source_max_age_seconds"));
        var documentRow = (await gateway.Query(ImportStatement("Document"), [trip, "document"], default)).First!.Value;
        Assert.AreEqual(trip + ".document", documentRow.Text("object_key"));
        Assert.AreEqual("https://source.test", documentRow.Text("source_url"));
        var legRow = (await gateway.Query(ImportStatement("Transportation"), [trip], default)).First!.Value;
        Assert.AreEqual("A", legRow.Text("origin"));
        Assert.AreEqual("B", legRow.Text("destination"));
        Assert.AreEqual(1, legRow.Number("reservation_conflict"));
        Assert.AreEqual("conflicted", legRow.Text("reservation_status"));
        Assert.AreEqual("synthetic-reference", legRow.Text("source_matched_reference"));
        Assert.IsEmpty((await gateway.Query(ImportStatement("Document"), [TokenService.NewId(), "document"], default)).Rows);
        Assert.IsEmpty((await gateway.Query(ImportStatement("Readiness"), [TokenService.NewId()], default)).Rows);
        Assert.IsEmpty((await gateway.Query(ImportStatement("Source"), [trip, "missing"], default)).Rows);
    }

    private static object?[] Invite(string id, string trip, string owner, string? target, string role, string hash) =>
        [id, trip, owner, target, role, hash, Future, Now, trip, owner, target, target, target, role, trip, target, trip, target, trip, target, Now];

    private static async Task Bootstrap(CosmosGateway gateway, string owner, string trip, string session)
    {
        var row = (await gateway.Query(Sql.Bootstrap, [TokenService.NewId(), owner, trip, TokenService.Hash("initial"), TokenService.Hash("session"), session,
            TokenService.Hash("csrf"), "Synthetic owner", Future, Future, "Synthetic trip", "synthetic-" + trip, TokenService.Hash("initial"), Now], default)).First;
        Assert.IsNotNull(row);
    }

    private static string Statement(string type, string field) =>
        (string)typeof(TripItClient).Assembly.GetType("Travel.Api." + type)!.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetRawConstantValue()!;

    private static string ImportStatement(string field) =>
        (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.ImportSql")!.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetRawConstantValue()!;
}
