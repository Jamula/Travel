using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var root = Environment.GetEnvironmentVariable("TRAVEL_DEV_DATA") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Travel");
Directory.CreateDirectory(root);
var database = Path.Combine(root, "dev.db");
var documents = Path.Combine(root, "documents");
Directory.CreateDirectory(documents);
var gate = new SemaphoreSlim(1, 1);
using var connection = new SqliteConnection($"Data Source={database}");
connection.Open();
using (var pragma = connection.CreateCommand())
{
    pragma.CommandText = "PRAGMA foreign_keys=ON";
    pragma.ExecuteNonQuery();
}
var directory = new DirectoryInfo(AppContext.BaseDirectory);
while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "infra", "d1", "migrations")))
    directory = directory.Parent;
if (directory is null) throw new DirectoryNotFoundException("Could not locate infra/d1/migrations.");
foreach (var file in Directory.GetFiles(Path.Combine(directory.FullName, "infra", "d1", "migrations"), "*.sql").Order())
{
    using var command = connection.CreateCommand();
    command.CommandText = File.ReadAllText(file);
    command.ExecuteNonQuery();
}

app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapPost("/query", async (HttpContext context) =>
{
    using var body = await JsonDocument.ParseAsync(context.Request.Body);
    if (!body.RootElement.TryGetProperty("sql", out var sql) || sql.ValueKind != JsonValueKind.String)
        return Results.BadRequest();
    await gate.WaitAsync(context.RequestAborted);
    try
    {
        using var command = connection.CreateCommand();
        var index = 0;
        command.CommandText = Regex.Replace(sql.GetString()!, @"\?", _ => $"@p{index++}");
        if (body.RootElement.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Array)
            foreach (var parameter in parameters.EnumerateArray())
                command.Parameters.AddWithValue($"@p{command.Parameters.Count}", parameter.ValueKind switch
                {
                    JsonValueKind.String => parameter.GetString(),
                    JsonValueKind.Number => parameter.TryGetInt64(out var number) ? number : parameter.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => DBNull.Value,
                });
        var rows = new List<Dictionary<string, object?>>();
        using var reader = await command.ExecuteReaderAsync(context.RequestAborted);
        while (await reader.ReadAsync(context.RequestAborted))
        {
            var row = new Dictionary<string, object?>();
            for (var position = 0; position < reader.FieldCount; position++)
                row[reader.GetName(position)] = reader.IsDBNull(position) ? null : reader.GetValue(position);
            rows.Add(row);
        }
        return Results.Json(new { success = true, results = rows });
    }
    finally { gate.Release(); }
});
app.MapGet("/documents/{**key}", (string key) =>
{
    var path = DocumentPath(key);
    return path is null || !File.Exists(path) ? Results.NotFound() : Results.File(path, "application/octet-stream");
});
app.MapMethods("/documents/{**key}", ["HEAD"], (string key) =>
{
    var path = DocumentPath(key);
    return path is null || !File.Exists(path) ? Results.NotFound() : Results.Ok();
});
app.MapPut("/documents/{**key}", async (string key, HttpContext context) =>
{
    var path = DocumentPath(key);
    if (path is null) return Results.BadRequest();
    await using var file = File.Create(path);
    await context.Request.Body.CopyToAsync(file);
    return Results.Ok();
});
app.Run();

string? DocumentPath(string key)
{
    if (!Regex.IsMatch(key, @"^[A-Za-z0-9_-][A-Za-z0-9_./-]{0,511}$") || key.Split('/').Any(part => part is "." or ".." or ""))
        return null;
    return Path.Combine(documents, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
}
