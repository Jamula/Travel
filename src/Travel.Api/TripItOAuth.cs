using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Travel.Api;

public sealed class TripItOptions
{
    public bool Enabled { get; set; }
    public string? ConsumerKey { get; set; }
    public string? ConsumerSecret { get; set; }
    public string? CallbackUrl { get; set; }
    public string? TokenProtectionKey { get; set; }
    public string? RevocationUrl { get; set; }
}

public sealed record TripItToken(string Token, string Secret);

public sealed class TripItException(HttpStatusCode status, string code, string message, int? retryAfter = null) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public int? RetryAfter { get; } = retryAfter;
}

public sealed class TripItClient(HttpClient client, IOptions<TravelOptions> options, TimeProvider clock)
{
    public const string ApiOrigin = "https://api.tripit.com";
    public const string AuthorizeUrl = "https://www.tripit.com/oauth/authorize";
    private static readonly HashSet<string> ObjectTypes = ["air", "activity", "car", "parking", "cruise", "directions", "lodging",
        "map", "note", "rail", "restaurant", "transport", "trip", "weather"];
    private static readonly HashSet<string> ListTypes = ["trip", "object"];
    private static readonly HashSet<string> Filters = ["traveler", "past", "include_objects", "trip_id", "type", "page_num", "page_size"];

    public async Task<TripItToken> RequestToken(CancellationToken token)
    {
        return await Send(HttpMethod.Post, "/oauth/request_token", null, null, ParseToken, token);
    }

    public string AuthorizationUrl(string token, string callback) =>
        $"{AuthorizeUrl}?oauth_token={TripItOAuth.Encode(token)}&oauth_callback={TripItOAuth.Encode(callback)}";

    public async Task<TripItToken> AccessToken(TripItToken request, CancellationToken token)
    {
        return await Send(HttpMethod.Post, "/oauth/access_token", null, request, ParseToken, token);
    }

    public async Task Revoke(TripItToken credential, CancellationToken token)
    {
        if (options.Value.TripIt.RevocationUrl is not { } url) return;
        await Send(HttpMethod.Post, new Uri(url), null, credential, RevocationResponse, token);
    }

    public Task<JsonElement> ListTrips(TripItToken credential, int page, bool past, CancellationToken token) =>
        List("trip", new Dictionary<string, string> { ["page_num"] = page.ToString(CultureInfo.InvariantCulture),
            ["page_size"] = "50", ["past"] = past ? "true" : "false", ["traveler"] = "all" }, credential, token);

    public Task<JsonElement> GetTrip(string id, TripItToken credential, CancellationToken token)
    {
        ValidateId(id);
        return Get("trip", id, false, credential, token);
    }

    public Task<JsonElement> ListObjects(string tripId, int page, TripItToken credential, CancellationToken token)
    {
        ValidateId(tripId);
        return List("object", new Dictionary<string, string> { ["trip_id"] = tripId, ["page_num"] = page.ToString(CultureInfo.InvariantCulture),
            ["page_size"] = "25" }, credential, token);
    }

    public Task<JsonElement> GetObject(string type, string id, TripItToken credential, CancellationToken token)
    {
        if (!ObjectTypes.Contains(type) || type == "trip") throw new TripItException(HttpStatusCode.BadRequest, "invalid_object_type", "The TripIt object type is not supported.");
        ValidateId(id);
        return Get(type, id, false, credential, token);
    }

    private async Task<JsonElement> Get(string type, string id, bool include, TripItToken credential, CancellationToken token)
    {
        var path = $"/v1/get/{type}/id/{id}/format/json" + (include ? "/include_objects/true" : "");
        return await Send(HttpMethod.Get, path, null, credential, Json, token);
    }

    private async Task<JsonElement> List(string type, Dictionary<string, string> filters, TripItToken credential, CancellationToken token)
    {
        if (!ListTypes.Contains(type) || filters.Any(pair => !Filters.Contains(pair.Key)) ||
            filters.TryGetValue("page_num", out var page) && (!int.TryParse(page, out var number) || number < 1) ||
            filters.TryGetValue("type", out var objectType) && !ObjectTypes.Contains(objectType) ||
            filters.TryGetValue("past", out var past) && past is not ("true" or "false") ||
            filters.TryGetValue("traveler", out var traveler) && traveler is not ("true" or "false" or "all"))
            throw new TripItException(HttpStatusCode.BadRequest, "invalid_request", "The TripIt list filters are invalid.");
        var path = $"/v1/list/{type}/" + string.Join('/', filters.Select(pair => $"{pair.Key}/{TripItOAuth.Encode(pair.Value)}")) + "/format/json";
        return await Send(HttpMethod.Get, path, null, credential, Json, token);
    }

    private Task<T> Send<T>(HttpMethod method, string path, IReadOnlyDictionary<string, string>? form, TripItToken? credential,
        Func<string, T> parse, CancellationToken token) => Send(method, new Uri(ApiOrigin + path), form, credential, parse, token);

    private async Task<T> Send<T>(HttpMethod method, Uri uri, IReadOnlyDictionary<string, string>? form, TripItToken? credential,
        Func<string, T> parse, CancellationToken token)
    {
        var configuration = options.Value.TripIt;
        if (!configuration.Enabled || string.IsNullOrWhiteSpace(configuration.ConsumerKey) || string.IsNullOrWhiteSpace(configuration.ConsumerSecret))
            throw new TripItException(HttpStatusCode.ServiceUnavailable, "tripit_unconfigured", "TripIt is not configured for owner authorization.");
        using var activity = Observability.Activities.StartActivity("tripit.request");
        var operation = uri.AbsolutePath.StartsWith("/oauth/", StringComparison.Ordinal) ? "oauth" : "read";
        activity?.SetTag("operation", "tripit." + operation);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var outcome = "failure";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(client.Timeout);
        try
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.UserAgent.ParseAdd("Travel/1.0");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Authorization = new("OAuth", TripItOAuth.Header(method, uri, configuration.ConsumerKey, configuration.ConsumerSecret,
                credential, clock.GetUtcNow(), TokenService.NewToken(), form));
            if (form is not null) request.Content = new FormUrlEncodedContent(form);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var delay = response.Headers.RetryAfter?.Delta is { } delta ? (int)Math.Clamp(Math.Ceiling(delta.TotalSeconds), 1, 86400) :
                        response.Headers.RetryAfter?.Date is { } date ? (int)Math.Clamp(Math.Ceiling((date - clock.GetUtcNow()).TotalSeconds), 1, 86400) : (int?)null;
                    throw new TripItException(response.StatusCode, "tripit_throttled", "TripIt is throttling requests. Retry later.", delay);
                }
                throw response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new TripItException(HttpStatusCode.Forbidden, "tripit_authorization_denied", "TripIt authorization was denied or expired."),
                    HttpStatusCode.Forbidden => new TripItException(response.StatusCode, "tripit_access_denied", "TripIt denied access to this resource."),
                    HttpStatusCode.NotFound => new TripItException(response.StatusCode, "tripit_not_found", "TripIt did not find this resource or denied access."),
                    HttpStatusCode.BadRequest => new TripItException(response.StatusCode, "tripit_invalid_response", "TripIt rejected the operation."),
                    HttpStatusCode.ServiceUnavailable => new TripItException(response.StatusCode, "tripit_unavailable", "TripIt is unavailable. Retry later."),
                    _ => new TripItException(HttpStatusCode.BadGateway, "tripit_unavailable", "TripIt is unavailable. Retry later.")
                };
            }
            var content = await ReadBody(response.Content, deadline.Token);
            var result = parse(content);
            outcome = "ok";
            return result;
        }
        catch (TripItException exception)
        {
            outcome = exception.Status == HttpStatusCode.TooManyRequests ? "throttled" : exception.Status == HttpStatusCode.Forbidden ? "denied" : "failure";
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        { throw new TripItException(HttpStatusCode.BadGateway, "tripit_unavailable", "TripIt could not be reached."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TripItException(HttpStatusCode.GatewayTimeout, "tripit_timeout", "TripIt did not respond in time."); }
        finally
        {
            activity?.SetTag("outcome", outcome);
            TripItTelemetry.Record(operation, outcome, timer.Elapsed);
        }
    }

    private static async Task<string> ReadBody(HttpContent content, CancellationToken token)
    {
        const int maximum = 2_000_000;
        if (content.Headers.ContentLength > maximum) throw InvalidResponse();
        await using var stream = await content.ReadAsStreamAsync(token);
        using var memory = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum + 1 - (int)memory.Length)), token);
            if (read == 0) break;
            memory.Write(buffer, 0, read);
            if (memory.Length > maximum) throw InvalidResponse();
        }
        memory.Position = 0;
        using var reader = new StreamReader(memory, Encoding.UTF8, true, 1024, true);
        return await reader.ReadToEndAsync(token);
    }

    private static TripItToken ParseToken(string value)
    {
        var fields = value.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2).GroupBy(pair => TripItOAuth.Decode(pair[0]), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last()[1], StringComparer.Ordinal);
        if (!fields.TryGetValue("oauth_token", out var id) || !fields.TryGetValue("oauth_token_secret", out var secret) ||
            string.IsNullOrWhiteSpace(TripItOAuth.Decode(id)) || string.IsNullOrWhiteSpace(TripItOAuth.Decode(secret)))
            throw InvalidResponse();
        return new(TripItOAuth.Decode(id), TripItOAuth.Decode(secret));
    }

    private static JsonElement Json(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            if (root.TryGetProperty("Error", out var errors) && errors.ValueKind != JsonValueKind.Null &&
                (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0))
                throw new TripItException(HttpStatusCode.BadGateway, "tripit_provider_error", "TripIt reported an error for this operation.");
            return root.Clone();
        }
        catch (JsonException) { throw InvalidResponse(); }
    }

    private static string RevocationResponse(string content)
    {
        var value = content.TrimStart();
        if (value.Length == 0) return content;
        if (value[0] is '{' or '[' or '"') return Json(content).GetRawText();
        if (value == "null" || value == "true" || value == "false") return Json(content).GetRawText();
        if (value.Split('&').Any(pair => pair.Split('=', 2) is not [var key, _] || key.Length == 0)) throw InvalidResponse();
        return content;
    }

    private static void ValidateId(string id)
    {
        if (id.Length is < 1 or > 64 || !id.All(character => character is >= '0' and <= '9'))
            throw new TripItException(HttpStatusCode.BadRequest, "invalid_tripit_id", "A numeric TripIt ID is required.");
    }

    private static TripItException InvalidResponse() =>
        new(HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned an invalid response.");
}

public static class TripItOAuth
{
    public static string Encode(string value)
    {
        var text = new StringBuilder();
        foreach (var character in Encoding.UTF8.GetBytes(value))
            if (character is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
                text.Append((char)character);
            else text.Append('%').Append(character.ToString("X2", CultureInfo.InvariantCulture));
        return text.ToString();
    }
    public static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    public static string Header(HttpMethod method, Uri uri, string consumer, string secret, TripItToken? credential,
        DateTimeOffset now, string nonce, IReadOnlyDictionary<string, string>? form = null)
    {
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("oauth_consumer_key", consumer), new("oauth_nonce", nonce), new("oauth_signature_method", "HMAC-SHA1"),
            new("oauth_timestamp", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)), new("oauth_version", "1.0")
        };
        if (credential is not null) parameters.Add(new("oauth_token", credential.Token));
        var signatureParameters = parameters.ToList();
        foreach (var pair in (uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] != "oauth_signature") signatureParameters.Add(new(Decode(parts[0]), Decode(parts[1])));
        }
        if (form is not null) signatureParameters.AddRange(form);
        var normalized = string.Join('&', signatureParameters.Select(pair => (Key: Encode(pair.Key), Value: Encode(pair.Value)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ThenBy(pair => pair.Value, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        var host = uri.Host.ToLowerInvariant();
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        var basis = $"{method.Method.ToUpperInvariant()}&{Encode(uri.Scheme.ToLowerInvariant() + "://" + host + port + uri.AbsolutePath)}&{Encode(normalized)}";
        var key = Encode(secret) + "&" + (credential is null ? "" : Encode(credential.Secret));
        var signature = Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(basis)));
        parameters.Add(new("oauth_signature", signature));
        return "realm=\"" + TripItClient.ApiOrigin + "/\"," +
            string.Join(',', parameters.Select(pair => $"{Encode(pair.Key)}=\"{Encode(pair.Value)}\""));
    }
}

internal static class TripItTelemetry
{
    private static readonly System.Diagnostics.Metrics.Counter<long> Calls = Observability.Meter.CreateCounter<long>("travel.tripit.count");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration = Observability.Meter.CreateHistogram<double>("travel.tripit.duration", "ms");

    public static void Record(string operation, string outcome, TimeSpan elapsed)
    {
        Calls.Add(1, new("operation", operation), new("outcome", outcome));
        Duration.Record(elapsed.TotalMilliseconds, new("operation", operation), new("outcome", outcome));
    }
}
