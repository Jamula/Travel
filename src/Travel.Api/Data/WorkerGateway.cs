using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Travel.Api.Data;

public sealed record QueryResult(IReadOnlyList<JsonElement> Rows)
{
    public JsonElement? First => Rows.Count == 0 ? null : Rows[0];
}

public interface IWorkerGateway
{
    Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken);
    Task<bool> Health(CancellationToken cancellationToken);
    Task<bool> DocumentExists(string key, CancellationToken cancellationToken);
    Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken);
    Task PutDocument(string key, byte[] content, CancellationToken cancellationToken);
}

public sealed class WorkerGateway(HttpClient client) : IWorkerGateway
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("query");
        try
        {
            using var response = await client.PostAsJsonAsync("/query", new { sql, @params = parameters }, JsonOptions, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new DataUnavailableException();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) ||
                !root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                throw new DataUnavailableException();
            var rows = results.EnumerateArray().Select(row => row.Clone()).ToArray();
            Observability.DataResult(activity, "query", "ok");
            return new QueryResult(rows);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Observability.DataResult(activity, "query", "failure");
            throw new DataUnavailableException();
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
        try
        {
            using var response = await client.GetAsync("/health", cancellationToken);
            var available = response.IsSuccessStatusCode;
            Observability.DataResult(activity, "health", available ? "ok" : "failure");
            return available;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            Observability.DataResult(activity, "health", "failure");
            return false;
        }
    }

    public async Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_get");
        try
        {
            using var response = await client.GetAsync($"/documents/{Uri.EscapeDataString(key)}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Observability.DataResult(activity, "document_get", "not_found");
                return null;
            }
            if (!response.IsSuccessStatusCode) throw new DataUnavailableException();
            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            Observability.DataResult(activity, "document_get", "ok");
            return content;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            Observability.DataResult(activity, "document_get", "failure");
            throw new DataUnavailableException();
        }
    }

    public async Task<bool> DocumentExists(string key, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_exists");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"/documents/{Uri.EscapeDataString(key)}");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound) { Observability.DataResult(activity, "document_exists", "not_found"); return false; }
            if (!response.IsSuccessStatusCode)
            {
                Observability.DataResult(activity, "document_exists", "failure");
                throw new DataUnavailableException();
            }
            Observability.DataResult(activity, "document_exists", "ok");
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            Observability.DataResult(activity, "document_exists", "failure");
            throw new DataUnavailableException();
        }
    }

    public async Task PutDocument(string key, byte[] content, CancellationToken cancellationToken)
    {
        using var activity = Observability.Data("document_put");
        try
        {
            using var body = new ByteArrayContent(content);
            body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var response = await client.PutAsync($"/documents/{Uri.EscapeDataString(key)}", body, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new DataUnavailableException();
            Observability.DataResult(activity, "document_put", "ok");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            Observability.DataResult(activity, "document_put", "failure");
            throw new DataUnavailableException();
        }
    }
}

public class DataUnavailableException : Exception;
public sealed class CollaborationScanPendingException : DataUnavailableException;

public sealed class UnavailableGateway : IWorkerGateway
{
    public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken) => throw new DataUnavailableException();
    public Task<bool> Health(CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => throw new DataUnavailableException();
    public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => throw new DataUnavailableException();
    public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => throw new DataUnavailableException();
}

public static class GatewayRegistration
{
    public static IServiceCollection AddWorkerGateway(this IServiceCollection services)
    {
        services.AddHttpClient<IWorkerGateway, WorkerGateway>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<TravelOptions>>().Value.GatewayUrl);
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        return services;
    }
}
