using Microsoft.Data.Sqlite;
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
    public void Legacy_TripIt_reapplies_without_rewriting_versions_or_existing_data(bool freshnessFirst)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "PRAGMA foreign_keys=ON");
        foreach (var migration in new[]
        {
            "0001_m01.sql", "0002_m02.sql", "0003_m03.sql", "0004_m04.sql", "0005_m05.sql",
            "0006_m06.sql", "0007_m07.sql", "0008_m05_oauth.sql", "0009_m05_grant_binding.sql", "0010_m04_oidc_continuation.sql"
        })
            Apply(connection, migration);
        if (freshnessFirst) Apply(connection, Freshness);

        var tripit = IntegrationMigrationFixture.Migration(TripIt);
        var legacy = tripit.Replace(Marker + "14,", Marker + "11,", StringComparison.Ordinal);
        Assert.AreNotEqual(tripit, legacy);
        Execute(connection, legacy);
        Apply(connection, Itinerary);
        if (!freshnessFirst) Apply(connection, Freshness);
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version=11"));
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version=12"));
        Assert.AreEqual(0L, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version=14"));
        Execute(connection, "UPDATE schema_migrations SET applied_at='2026-01-01T00:00:00.000Z' WHERE version IN (11,12)");
        Execute(connection, """
            INSERT INTO users(id,display_name,created_at) VALUES('owner','Synthetic owner','2026-01-01');
            INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES('trip','synthetic','Synthetic trip','2026-01-01','2026-01-01');
            INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation)
              VALUES('access','trip','owner','access','synthetic-token','synthetic-secret','2027-01-01','2026-01-01',3);
            INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation)
              VALUES('draft','trip','owner','synthetic-provider','{"id":"synthetic"}','2026-01-01','2026-01-01',3);
            INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES('trip','owner',3);
            """);

        Apply(connection, TripIt);
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version=14"));
        Execute(connection, "UPDATE schema_migrations SET applied_at='2026-01-01T00:00:00.000Z' WHERE version=14");
        Apply(connection, TripIt);
        Apply(connection, Freshness);
        Apply(connection, Itinerary);

        Assert.AreEqual(3L, Scalar(connection, "SELECT COUNT(*) FROM schema_migrations WHERE version IN (11,12,14)"));
        foreach (var version in new[] { 11, 12, 14 })
            Assert.AreEqual(LegacyTimestamp, Scalar(connection, $"SELECT applied_at FROM schema_migrations WHERE version={version}"));
        Assert.AreEqual("synthetic-token", Scalar(connection, "SELECT token FROM tripit_state WHERE id='access'"));
        Assert.AreEqual("synthetic-secret", Scalar(connection, "SELECT secret FROM tripit_state WHERE id='access'"));
        Assert.AreEqual(3L, Scalar(connection, "SELECT generation FROM tripit_state WHERE id='access'"));
        Assert.AreEqual("{\"id\":\"synthetic\"}", Scalar(connection, "SELECT payload FROM tripit_drafts WHERE id='draft'"));
        Assert.AreEqual(3L, Scalar(connection, "SELECT generation FROM tripit_generation WHERE trip_id='trip'"));
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='m07_reminder_sources'"));
        Assert.AreEqual(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='m02_itinerary_revisions'"));
    }

    private static void Apply(SqliteConnection connection, string migration) =>
        Execute(connection, IntegrationMigrationFixture.Migration(migration));

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
