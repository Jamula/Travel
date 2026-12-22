namespace Travel.Api.Tests;

internal static class IntegrationMigrationFixture
{
    internal static async Task<TestGateway> Start()
    {
        var gateway = new TestGateway();
        try
        {
            await gateway.Query(Migration("0004_m04.sql"), [], default);
            await gateway.Query(Migration("0005_m05.sql"), [], default);
            await gateway.Query(Migration("0006_m06.sql"), [], default);
            return gateway;
        }
        catch
        {
            gateway.Dispose();
            throw;
        }
    }

    internal static string Migration(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", name));
}
