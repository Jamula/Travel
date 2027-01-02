using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

public sealed class TestGateway : IWorkerGateway, IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte[]> documents = new();
    public bool Available { get; set; } = true;
    public int FailNextQueries { get; set; }
    public string? FailSql { get; set; }
    public ConcurrentDictionary<string, byte> FailSqls { get; } = new();
    public Func<string, CancellationToken, Task<bool>>? Availability { get; set; }
    public List<string> Statements { get; } = [];

    public TestGateway()
    {
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON";
        pragma.ExecuteNonQuery();
        Migrate();
    }

    public void Migrate()
    {
        using var command = connection.CreateCommand();
        foreach (var migration in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql").Order())
        {
            command.CommandText = File.ReadAllText(migration);
            command.ExecuteNonQuery();
        }
    }

    public void BackupTo(TestGateway target) => connection.BackupDatabase(target.connection);

    public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        if (FailNextQueries > 0) { FailNextQueries--; throw new DataUnavailableException(); }
        if (FailSql is not null && sql == FailSql || FailSqls.ContainsKey(sql)) throw new DataUnavailableException();
        if (!Available) throw new DataUnavailableException();
        await gate.WaitAsync(cancellationToken);
        try
        {
            Statements.Add(sql);
            using var command = connection.CreateCommand();
            var parameterIndex = 0;
            command.CommandText = Regex.Replace(sql, @"\?", _ => $"@p{parameterIndex++}");
            for (var position = 0; position < parameters.Length; position++)
                command.Parameters.AddWithValue($"@p{position}", parameters[position] ?? DBNull.Value);
            var rows = new List<JsonElement>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new Dictionary<string, object?>();
                for (var index = 0; index < reader.FieldCount; index++)
                    values[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                rows.Add(JsonSerializer.SerializeToElement(values));
            }
            return new QueryResult(rows);
        }
        finally { gate.Release(); }
    }

    public Task<bool> Health(CancellationToken cancellationToken) => Task.FromResult(Available);
    public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Availability is not null ? Availability(key, cancellationToken) : Task.FromResult(documents.ContainsKey(key));
    public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) =>
        Task.FromResult(documents.TryGetValue(key, out var result) ? result : null);
    public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken)
    {
        documents[key] = content;
        return Task.CompletedTask;
    }

    public void Dispose() => connection.Dispose();
}

public sealed class TestClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan duration) => now += duration;
}
