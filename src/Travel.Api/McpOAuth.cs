using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Travel.Api;

internal static class McpOAuthConfiguration
{
    internal static readonly string[] AllowedAlgorithms = ["RS256", "ES256", "PS256"];

    internal static bool Https(string value, bool development = false) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 &&
        !value.Contains('?') && !value.Contains('#') && (uri.Scheme == "https" ||
        development && uri.Scheme == "http" && uri.IsLoopback);

    internal static bool Audience(string origin, string audience)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        var canonical = uri.GetLeftPart(UriPartial.Authority);
        return audience == canonical || audience == canonical + "/mcp" || audience == canonical + "/api/mcp";
    }

    internal static bool TokenAudience(string value)
    {
        if (Guid.TryParseExact(value, "D", out _)) return true;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '*') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || value.Contains('?') || value.Contains('#') || uri.UserInfo.Length != 0)
            return false;
        return uri.Scheme == "https" && uri.Host.Length > 0 ||
            uri.Scheme == "api" && uri.Host.Length > 0 ||
            uri.Scheme == "urn" && value.Length > 4 && value[4..].Length > 0;
    }

    internal static bool MatchesResource(string audience, string origin, string? path)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        var canonical = uri.GetLeftPart(UriPartial.Authority);
        if (audience == canonical) return true;
        if (path is null) return false;
        path = path.TrimEnd('/');
        return (string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase) && audience == canonical + "/mcp") ||
            (string.Equals(path, "/api/mcp", StringComparison.OrdinalIgnoreCase) && audience == canonical + "/api/mcp");
    }

    internal static bool Issuer(string issuer, TravelOptions options) =>
        options.McpAuthorizationServers.Contains(issuer, StringComparer.Ordinal);
}

internal sealed record McpOAuthToken(string Issuer, string Subject, string Scope);

public sealed class McpJwtValidator(IOptions<TravelOptions> options, IHttpClientFactory clients, TimeProvider clock, IHostEnvironment environment)
{
    private const int MaxToken = 16_384;
    private const int MaxDocument = 262_144;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Cached> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Uri> discovered = new(StringComparer.Ordinal);

    internal async Task<McpOAuthToken?> Validate(string token, string? path, CancellationToken cancellation)
    {
        var configuration = options.Value;
        if (configuration.McpOAuthAudience is null || token.Length > MaxToken) return null;
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(part => part.Length == 0)) return null;
        try
        {
            var headerBytes = Decode(parts[0]); var claimsBytes = Decode(parts[1]); var signature = Decode(parts[2]);
            if (headerBytes is null || claimsBytes is null || signature is null) return null;
            using var headerJson = JsonDocument.Parse(headerBytes);
            using var claimsJson = JsonDocument.Parse(claimsBytes);
            var header = headerJson.RootElement; var claims = claimsJson.RootElement;
            var issuer = "";
            if (claims.ValueKind == JsonValueKind.Object && Unique(claims)) Text(claims, "iss", out issuer);
            var policy = configuration.McpOAuthIssuers.FirstOrDefault(item => item.Issuer == issuer);
            if (header.ValueKind != JsonValueKind.Object || claims.ValueKind != JsonValueKind.Object || !Unique(header) || !Unique(claims) ||
                !Text(header, "alg", out var algorithm) || !McpOAuthConfiguration.AllowedAlgorithms.Contains(algorithm, StringComparer.Ordinal) ||
                !Text(header, "kid", out var kid) || kid.Length is < 1 or > 256 || kid.Any(char.IsControl) ||
                header.TryGetProperty("crit", out var critical) && (critical.ValueKind != JsonValueKind.Array || critical.GetArrayLength() != 0) ||
                header.TryGetProperty("b64", out var b64) && (b64.ValueKind is not JsonValueKind.True) ||
                header.TryGetProperty("jku", out _) || header.TryGetProperty("jwk", out _) || header.TryGetProperty("x5u", out _) ||
                header.TryGetProperty("x5c", out _) ||
                !Text(claims, "iss", out issuer) || !McpOAuthConfiguration.Issuer(issuer, configuration) ||
                !McpOAuthConfiguration.MatchesResource(configuration.McpOAuthAudience, configuration.McpPublicOrigin!, path) ||
                !Text(claims, "sub", out var subject) || subject.Length is < 1 or > 256 || string.IsNullOrWhiteSpace(subject) || subject.Any(char.IsControl) ||
                !Audience(claims, policy?.TokenAudience ?? configuration.McpOAuthAudience) || !Scope(claims, out var scope))
                return null;
            if (policy?.Algorithms.Length > 0 && !policy.Algorithms.Contains(algorithm, StringComparer.Ordinal)) return null;
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (!Number(claims, "exp", out var expiry) || expiry <= now ||
                claims.TryGetProperty("nbf", out _) && (!Number(claims, "nbf", out var nbf) || nbf > now || nbf > expiry) ||
                claims.TryGetProperty("iat", out _) && (!Number(claims, "iat", out var iat) || iat > now + 60 || iat > expiry))
                return null;
            if (claims.TryGetProperty("azp", out var authorizedParty) &&
                (authorizedParty.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(authorizedParty.GetString())))
                return null;
            var uri = policy?.JwksUri is { } explicitJwks ? new Uri(explicitJwks) : await Discover(issuer, configuration, cancellation);
            if (uri is null || !McpOAuthConfiguration.Https(uri.AbsoluteUri, environment.IsDevelopment())) return null;
            var keys = await Keys(uri, configuration, cancellation);
            if (keys is null) return null;
            var matching = keys.Where(key => key.Kid == kid && key.Algorithm == algorithm && key.Use != "enc").ToArray();
            if (matching.Length != 1) return null;
            if (!Verify(matching[0], algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature)) return null;
            return new(issuer, subject, scope);
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentException or
            CryptographicException or HttpRequestException or OperationCanceledException && !cancellation.IsCancellationRequested)
        { return null; }
    }

    private static bool Audience(JsonElement claims, string audience)
    {
        if (!claims.TryGetProperty("aud", out var value)) return false;
        if (value.ValueKind == JsonValueKind.String) return value.GetString() == audience;
        return value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1 && value[0].ValueKind == JsonValueKind.String &&
            value[0].GetString() == audience;
    }

    private static bool Scope(JsonElement claims, out string scope)
    {
        scope = "";
        var found = false;
        var value = "";
        foreach (var name in new[] { "scope", "scp" })
        {
            if (!claims.TryGetProperty(name, out var field)) continue;
            if (field.ValueKind == JsonValueKind.String && field.GetString() is { } text && text.Length <= 4096)
            {
                var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0 || tokens.Any(item => item.Any(c => c is < '!' or > '~'))) return false;
                var parsed = tokens.Contains("travel:write", StringComparer.Ordinal) || tokens.Contains("write", StringComparer.Ordinal) ? "write" :
                    tokens.Contains("travel:read", StringComparer.Ordinal) || tokens.Contains("read", StringComparer.Ordinal) ? "read" : "";
                if (found && value != parsed || parsed.Length == 0) return false;
                value = parsed; found = true;
            }
            else if (name == "scp" && field.ValueKind == JsonValueKind.Array && field.GetArrayLength() is > 0 and <= 100)
            {
                var tokens = field.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray();
                if (tokens.Any(item => item is null || item.Length == 0 || item.Any(c => c is < '!' or > '~'))) return false;
                var parsed = tokens.Contains("travel:write", StringComparer.Ordinal) || tokens.Contains("write", StringComparer.Ordinal) ? "write" :
                    tokens.Contains("travel:read", StringComparer.Ordinal) || tokens.Contains("read", StringComparer.Ordinal) ? "read" : "";
                if (found && value != parsed || parsed.Length == 0) return false;
                value = parsed; found = true;
            }
            else return false;
        }
        scope = value;
        return found;
    }

    private async Task<Uri?> Discover(string issuer, TravelOptions configuration, CancellationToken cancellation)
    {
        if (discovered.TryGetValue(issuer, out var known)) return known;
        var configured = new Uri(issuer);
        if (configured.Scheme != "https" && !(configured.Scheme == "http" && configured.IsLoopback && environment.IsDevelopment())) return null;
        var metadata = new Uri(configured.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server" +
            (configured.AbsolutePath == "/" ? "" : configured.AbsolutePath));
        var oidc = new Uri(issuer.TrimEnd('/') + "/.well-known/openid-configuration");
        foreach (var endpoint in new[] { metadata, oidc })
        {
            var document = await Document(endpoint, configuration, cancellation);
            if (document is null) continue;
            using (document)
            {
                if (!Unique(document.RootElement) || !Text(document.RootElement, "issuer", out var issuerClaim) || issuerClaim != issuer ||
                    !Text(document.RootElement, "jwks_uri", out var jwks) || !McpOAuthConfiguration.Https(jwks, environment.IsDevelopment()) ||
                    !Uri.TryCreate(jwks, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) != configured.GetLeftPart(UriPartial.Authority))
                    continue;
                if (discovered.Count >= 32) discovered.Clear();
                discovered[issuer] = uri;
                return uri;
            }
        }
        return null;
    }

    private async Task<Jwk[]?> Keys(Uri uri, TravelOptions configuration, CancellationToken cancellation)
    {
        var id = uri.AbsoluteUri;
        if (cache.TryGetValue(id, out var cached) && cached.Expires > clock.GetUtcNow()) return cached.Keys;
        await gate.WaitAsync(cancellation);
        try
        {
            if (cache.TryGetValue(id, out cached) && cached.Expires > clock.GetUtcNow()) return cached.Keys;
            using var document = await Document(uri, configuration, cancellation);
            if (document is null || !Unique(document.RootElement) || !document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
                keys.GetArrayLength() > 100) return null;
            var result = new List<Jwk>();
            foreach (var key in keys.EnumerateArray())
            {
                if (key.ValueKind != JsonValueKind.Object || !Unique(key) || !Text(key, "kty", out var type) || type is not ("RSA" or "EC") ||
                    !Text(key, "kid", out var kid) || kid.Length is < 1 or > 256 || kid.Any(char.IsControl)) continue;
                var algorithm = key.TryGetProperty("alg", out _) ? Text(key, "alg", out var alg) ? alg : null : null;
                var use = key.TryGetProperty("use", out _) ? Text(key, "use", out var usage) ? usage : null : null;
                if (key.TryGetProperty("alg", out _) && algorithm is null || key.TryGetProperty("use", out _) && use is not "sig") continue;
                if (key.TryGetProperty("key_ops", out var operations) && (operations.ValueKind != JsonValueKind.Array ||
                    operations.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
                    !operations.EnumerateArray().Any(item => item.GetString() == "verify"))) continue;
                if (type == "RSA" && Text(key, "n", out var modulus) && Text(key, "e", out var exponent))
                {
                    var n = Decode(modulus); var e = Decode(exponent);
                    if (n is { Length: >= 256 and <= 1024 } && e is { Length: >= 3 and <= 8 } && (e[^1] & 1) == 1)
                    {
                        if (algorithm is null) foreach (var candidate in new[] { "RS256", "PS256" }) result.Add(new(kid, type, candidate, use, n, e, null, null));
                        else if (algorithm is "RS256" or "PS256") result.Add(new(kid, type, algorithm, use, n, e, null, null));
                    }
                }
                if (type == "EC" && Text(key, "crv", out var curve) && curve == "P-256" &&
                    Text(key, "x", out var x) && Text(key, "y", out var y))
                {
                    var xBytes = Decode(x); var yBytes = Decode(y);
                    if (xBytes is { Length: 32 } && yBytes is { Length: 32 } && (algorithm is null or "ES256"))
                        result.Add(new(kid, type, "ES256", use, null, null, xBytes, yBytes));
                }
            }
            if (cache.Count >= 32) cache.Clear();
            cache[id] = new(result.ToArray(), clock.GetUtcNow().Add(Lifetime));
            return cache[id].Keys;
        }
        finally { gate.Release(); }
    }

    private async Task<JsonDocument?> Document(Uri uri, TravelOptions configuration, CancellationToken cancellation)
    {
        var client = clients.CreateClient("mcp-jwks");
        using var request = new HttpRequestMessage(HttpMethod.Get, configuration.McpOAuthGatewayUrl is { } gateway ?
            new Uri(new Uri(gateway), "/fetch?url=" + Uri.EscapeDataString(uri.AbsoluteUri)) : uri);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (response.StatusCode != HttpStatusCode.OK) return null;
        if (response.Content.Headers.ContentLength is > MaxDocument) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096]; int count;
        while ((count = await stream.ReadAsync(buffer, cancellation)) > 0)
        {
            if (bytes.Length + count > MaxDocument) return null;
            await bytes.WriteAsync(buffer.AsMemory(0, count), cancellation);
        }
        return JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
    }

    private static bool Verify(Jwk key, string algorithm, byte[] data, byte[] signature)
    {
        if (key.Type == "RSA")
        {
            using var rsa = RSA.Create(new RSAParameters { Modulus = key.Modulus, Exponent = key.Exponent });
            return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, algorithm == "PS256" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        }
        if (signature.Length != 64) return false;
        using var ec = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key.X, Y = key.Y } });
        return ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool Text(JsonElement element, string field, out string value)
    {
        value = "";
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(field, out var item) || item.ValueKind != JsonValueKind.String) return false;
        value = item.GetString() ?? ""; return value.Length > 0;
    }

    private static bool Number(JsonElement claims, string field, out long value)
    {
        value = 0;
        return claims.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value);
    }

    private static bool Unique(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() == value.EnumerateObject().Count();

    private static byte[]? Decode(string value)
    {
        if (value.Length == 0 || value.Length % 4 == 1 || value.Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))) return null;
        var normalized = value.Replace('-', '+').Replace('_', '/');
        var decoded = Convert.FromBase64String(normalized.PadRight((normalized.Length + 3) / 4 * 4, '='));
        return Convert.ToBase64String(decoded).TrimEnd('=').Replace('+', '-').Replace('/', '_') == value ? decoded : null;
    }

    private sealed record Jwk(string Kid, string Type, string Algorithm, string? Use, byte[]? Modulus, byte[]? Exponent, byte[]? X, byte[]? Y);
    private sealed record Cached(Jwk[] Keys, DateTimeOffset Expires);
}
