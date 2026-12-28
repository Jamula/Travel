using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItMigrationTests
{
    private const string TripIt = "0014_m08_tripit.sql";
    private const string Freshness = "0011_m07_freshness.sql";
    private const string Itinerary = "0012_m02_itinerary_editor.sql";
    private const string Marker = "INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(";
    private const string LegacyTimestamp = "2026-01-01T00:00:00.000Z";

    [TestMethod]
    public void TripIt_owns_version_14_without_moving_freshness_or_itinerary()
    {
        var migrations = Path.Combine(AppContext.BaseDirectory, "migrations");
        Assert.IsFalse(File.Exists(Path.Combine(migrations, "0011_m08_tripit.sql")));
        Assert.IsTrue(File.Exists(Path.Combine(migrations, TripIt)));
        Assert.IsTrue(File.Exists(Path.Combine(migrations, Freshness)));
        Assert.IsTrue(File.Exists(Path.Combine(migrations, Itinerary)));
        StringAssert.Contains(IntegrationMigrationFixture.Migration(TripIt), Marker + "14,");
        StringAssert.Contains(IntegrationMigrationFixture.Migration(Freshness), Marker + "11,");
        StringAssert.Contains(IntegrationMigrationFixture.Migration(Itinerary), Marker + "12,");
        Assert.IsFalse(IntegrationMigrationFixture.Migration(TripIt).Contains(Marker + "11,", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Legacy_TripIt_reapplies_without_rewriting_versions_or_existing_data(bool freshnessFirst)
    {
        using var gateway = new TestGateway();
        await gateway.Query("DELETE FROM schema_migrations WHERE version=14", [], default);
        if (!freshnessFirst)
        {
            await gateway.Query("DROP TRIGGER m07_reminder_source_schedule", [], default);
            await gateway.Query("DROP TABLE m07_reminder_source_commands", [], default);
            await gateway.Query("DROP TABLE m07_reminder_sources", [], default);
            await gateway.Query("DELETE FROM schema_migrations WHERE version=11", [], default);
        }
        // The legacy TripIt script differed only in registering 11; its schema and data are retained.
        await gateway.Query("INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,?)", [LegacyTimestamp], default);
        await gateway.Query("UPDATE schema_migrations SET applied_at=? WHERE version IN (11,12)", [LegacyTimestamp], default);
        Assert.AreEqual(1L, await Number(gateway, "SELECT COUNT(*) AS n FROM schema_migrations WHERE version=11"));
        Assert.AreEqual(1L, await Number(gateway, "SELECT COUNT(*) AS n FROM schema_migrations WHERE version=12"));
        Assert.AreEqual(0L, await Number(gateway, "SELECT COUNT(*) AS n FROM schema_migrations WHERE version=14"));
        await gateway.Query("INSERT INTO users(id,display_name,created_at) VALUES('owner','Synthetic owner','2026-01-01')", [], default);
        await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES('trip','synthetic','Synthetic trip','2026-01-01','2026-01-01')", [], default);
        await gateway.Query("""
            INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation)
              VALUES('access','trip','owner','access','synthetic-token','synthetic-secret','2027-01-01','2026-01-01',3)
            """, [], default);
        await gateway.Query("""
            INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation)
              VALUES('draft','trip','owner','synthetic-provider','{"id":"synthetic"}','2026-01-01','2026-01-01',3)
            """, [], default);
        await gateway.Query("INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES('trip','owner',3)", [], default);

        gateway.Migrate();
        Assert.AreEqual(1L, await Number(gateway, "SELECT COUNT(*) AS n FROM schema_migrations WHERE version=14"));
        await gateway.Query("UPDATE schema_migrations SET applied_at=? WHERE version=14", [LegacyTimestamp], default);
        gateway.Migrate();

        Assert.AreEqual(3L, await Number(gateway, "SELECT COUNT(*) AS n FROM schema_migrations WHERE version IN (11,12,14)"));
        foreach (var version in new[] { 11, 12, 14 })
            Assert.AreEqual(LegacyTimestamp, await Text(gateway, "SELECT applied_at AS value FROM schema_migrations WHERE version=?", [version]));
        Assert.AreEqual("synthetic-token", await Text(gateway, "SELECT token AS value FROM tripit_state WHERE id='access'"));
        Assert.AreEqual("synthetic-secret", await Text(gateway, "SELECT secret AS value FROM tripit_state WHERE id='access'"));
        Assert.AreEqual(3L, await Number(gateway, "SELECT generation AS n FROM tripit_state WHERE id='access'"));
        Assert.AreEqual("{\"id\":\"synthetic\"}", await Text(gateway, "SELECT payload AS value FROM tripit_drafts WHERE id='draft'"));
        Assert.AreEqual(3L, await Number(gateway, "SELECT generation AS n FROM tripit_generation WHERE trip_id='trip'"));
        Assert.AreEqual(1L, await Number(gateway, "SELECT COUNT(*) AS n FROM sqlite_master WHERE type='table' AND name='m07_reminder_sources'"));
        Assert.AreEqual(1L, await Number(gateway, "SELECT COUNT(*) AS n FROM sqlite_master WHERE type='table' AND name='m02_itinerary_revisions'"));
    }

    private static async Task<long> Number(TestGateway gateway, string sql) =>
        (await gateway.Query(sql, [], default)).First!.Value.GetProperty("n").GetInt64();

    private static async Task<string?> Text(TestGateway gateway, string sql, object?[]? parameters = null) =>
        (await gateway.Query(sql, parameters ?? [], default)).First!.Value.GetProperty("value").GetString();
}
