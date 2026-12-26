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
        if (path is null) return audience == canonical;
        path = path.TrimEnd('/');
        if (audience == canonical) return string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, "/api/mcp", StringComparison.OrdinalIgnoreCase);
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
    private static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private readonly object gateLock = new();
    private readonly Dictionary<string, Gate> gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Cached> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Discovery> discovered = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> documentFailures = new(StringComparer.Ordinal);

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
                !Audience(claims, policy?.TokenAudience ?? configuration.McpOAuthAudience) || !Scope(claims, policy, out var scope))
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
            if (uri is null || !McpOAuthConfiguration.Https(uri.AbsoluteUri, environment.IsDevelopment()) ||
                expiry <= clock.GetUtcNow().ToUnixTimeSeconds()) return null;
            var keys = await Keys(uri, kid, configuration, cancellation);
            if (expiry <= clock.GetUtcNow().ToUnixTimeSeconds()) return null;
            if (keys is null && policy?.JwksUri is null &&
                await Discover(issuer, configuration, cancellation, uri) is { } replacement && replacement != uri)
                keys = await Keys(replacement, kid, configuration, cancellation);
            if (expiry <= clock.GetUtcNow().ToUnixTimeSeconds()) return null;
            if (keys is null) return null;
            var matching = keys.Where(key => key.Kid == kid && key.Algorithm == algorithm && key.Use != "enc").ToArray();
            if (matching.Length != 1) return null;
            if (!Verify(matching[0], algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature)) return null;
            if (expiry <= clock.GetUtcNow().ToUnixTimeSeconds()) return null;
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

    private static bool Scope(JsonElement claims, McpOAuthIssuerOptions? policy, out string scope)
    {
        scope = "";
        var found = false;
        var value = "";
        var mappings = policy?.EffectiveScopeGrants();
        string Grant(string token) => token switch
        {
            "travel:read" or "read" => "read",
            "travel:write" or "write" => "write",
            _ => mappings?.TryGetValue(token, out var grant) == true && grant is "read" or "write" ? grant : ""
        };
        string Grants(IEnumerable<string> tokens)
        {
            var grants = tokens.Select(Grant).Where(grant => grant.Length > 0).ToArray();
            return grants.Contains("write", StringComparer.Ordinal) ? "write" : grants.Contains("read", StringComparer.Ordinal) ? "read" : "";
        }
        foreach (var name in new[] { "scope", "scp" })
        {
            if (!claims.TryGetProperty(name, out var field)) continue;
            if (field.ValueKind == JsonValueKind.String && field.GetString() is { } text && text.Length <= 4096)
            {
                var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0 || tokens.Any(item => item.Any(c => c is < '!' or > '~'))) return false;
                var parsed = Grants(tokens);
                if (found && value != parsed || parsed.Length == 0) return false;
                value = parsed; found = true;
            }
            else if (name == "scp" && field.ValueKind == JsonValueKind.Array && field.GetArrayLength() is > 0 and <= 100)
            {
                var tokens = field.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray();
                if (tokens.Any(item => item is null || item.Length == 0 || item.Any(c => c is < '!' or > '~'))) return false;
                var parsed = Grants(tokens!);
                if (found && value != parsed || parsed.Length == 0) return false;
                value = parsed; found = true;
            }
            else return false;
        }
        scope = value;
        return found;
    }

    private async Task<Uri?> Discover(string issuer, TravelOptions configuration, CancellationToken cancellation, Uri? failed = null)
    {
        if (discovered.TryGetValue(issuer, out var known) && known.Expires > clock.GetUtcNow())
        {
            if (failed is null) return known.Uri;
            if (known.Uri != failed) return known.Uri;
            if (known.RediscoverAfter > clock.GetUtcNow()) return null;
        }
        var configured = new Uri(issuer);
        if (configured.Scheme != "https" && !(configured.Scheme == "http" && configured.IsLoopback && environment.IsDevelopment())) return null;
        var metadata = new Uri(configured.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server" +
            (configured.AbsolutePath == "/" ? "" : configured.AbsolutePath));
        var oidc = new Uri(issuer.TrimEnd('/') + "/.well-known/openid-configuration");
        using var lease = await Lock("discovery:" + issuer, cancellation);
        var now = clock.GetUtcNow();
        if (discovered.TryGetValue(issuer, out known) && known.Expires > now)
        {
            if (failed is null) return known.Uri;
            if (known.Uri != failed) return known.Uri;
            if (known.RediscoverAfter > now) return null;
        }
        var current = known is { Uri: not null } && known.Expires > now ? known.Uri : null;
        foreach (var endpoint in new[] { metadata, oidc }.Distinct())
        {
            var document = await Document(endpoint, configuration, cancellation);
            if (document is null) continue;
            using (document)
            {
                if (!Unique(document.RootElement) || !Text(document.RootElement, "issuer", out var issuerClaim) || issuerClaim != issuer ||
                    !Text(document.RootElement, "jwks_uri", out var jwks) || !McpOAuthConfiguration.Https(jwks, environment.IsDevelopment()) ||
                    !Uri.TryCreate(jwks, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Authority) != configured.GetLeftPart(UriPartial.Authority))
                {
                    Failed(endpoint);
                    continue;
                }
                Store(discovered, issuer, new(uri, clock.GetUtcNow().Add(Lifetime), failed is null ? DateTimeOffset.MinValue : clock.GetUtcNow().Add(FailureLifetime)),
                    item => item.Expires);
                return failed == uri ? null : uri;
            }
        }
        Store(discovered, issuer, new(current, current is null ? clock.GetUtcNow().Add(FailureLifetime) : known!.Expires,
            clock.GetUtcNow().Add(FailureLifetime)), item => item.Expires);
        return null;
    }

    private async Task<Jwk[]?> Keys(Uri uri, string kid, TravelOptions configuration, CancellationToken cancellation)
    {
        var id = uri.AbsoluteUri;
        if (cache.TryGetValue(id, out var cached) && cached.Expires > clock.GetUtcNow() &&
            (cached.Keys is null || cached.Keys.Any(key => key.Kid == kid) || cached.RefreshAfter > clock.GetUtcNow()))
            return cached.Keys;
        using var lease = await Lock("keys:" + id, cancellation);
        cache.TryGetValue(id, out cached);
        var now = clock.GetUtcNow();
        if (cached is not null && cached.Expires > now &&
            (cached.Keys is null || cached.Keys.Any(key => key.Kid == kid) || cached.RefreshAfter > now))
            return cached.Keys;
        var refresh = cached is { Keys: not null } && cached.Expires > now;
        if (refresh) cached = cached! with { RefreshAfter = now.Add(FailureLifetime) };
        var document = await Document(uri, configuration, cancellation);
        if (document is null)
        {
            if (refresh) Store(cache, id, cached!, item => item.Expires);
            else Store(cache, id, new(null, clock.GetUtcNow().Add(FailureLifetime), cached?.RefreshAfter ?? DateTimeOffset.MinValue), item => item.Expires);
            return null;
        }
        using (document)
        {
            if (!Unique(document.RootElement) || !document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
                keys.GetArrayLength() > 100)
            {
                if (refresh) Store(cache, id, cached!, item => item.Expires);
                else Store(cache, id, new(null, clock.GetUtcNow().Add(FailureLifetime), cached?.RefreshAfter ?? DateTimeOffset.MinValue), item => item.Expires);
                return null;
            }
            var result = new List<Jwk>();
            foreach (var key in keys.EnumerateArray())
            {
                if (key.ValueKind != JsonValueKind.Object || !Unique(key) || !Text(key, "kty", out var type) || type is not ("RSA" or "EC") ||
                    !Text(key, "kid", out var keyId) || keyId.Length is < 1 or > 256 || keyId.Any(char.IsControl)) continue;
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
                        if (algorithm is null) foreach (var candidate in new[] { "RS256", "PS256" }) result.Add(new(keyId, type, candidate, use, n, e, null, null));
                        else if (algorithm is "RS256" or "PS256") result.Add(new(keyId, type, algorithm, use, n, e, null, null));
                    }
                }
                if (type == "EC" && Text(key, "crv", out var curve) && curve == "P-256" &&
                    Text(key, "x", out var x) && Text(key, "y", out var y))
                {
                    var xBytes = Decode(x); var yBytes = Decode(y);
                    if (xBytes is { Length: 32 } && yBytes is { Length: 32 } && (algorithm is null or "ES256"))
                        result.Add(new(keyId, type, "ES256", use, null, null, xBytes, yBytes));
                }
            }
            if (result.Count == 0)
            {
                if (refresh) Store(cache, id, cached!, item => item.Expires);
                else Store(cache, id, new(null, clock.GetUtcNow().Add(FailureLifetime), cached?.RefreshAfter ?? DateTimeOffset.MinValue), item => item.Expires);
                return null;
            }
            var fetched = clock.GetUtcNow();
            var refreshAfter = cached?.RefreshAfter ?? DateTimeOffset.MinValue;
            if (result.All(key => key.Kid != kid) && refreshAfter < fetched.Add(FailureLifetime)) refreshAfter = fetched.Add(FailureLifetime);
            var updated = new Cached(result.ToArray(), fetched.Add(Lifetime), refreshAfter);
            Store(cache, id, updated, item => item.Expires);
            return updated.Keys;
        }
    }

    private async Task<JsonDocument?> Document(Uri uri, TravelOptions configuration, CancellationToken cancellation)
    {
        if (documentFailures.TryGetValue(uri.AbsoluteUri, out var expires) && expires > clock.GetUtcNow()) return null;
        using var lease = await Lock("document:" + uri.AbsoluteUri, cancellation);
        if (documentFailures.TryGetValue(uri.AbsoluteUri, out expires) && expires > clock.GetUtcNow()) return null;
        try
        {
            using var deadline = new CancellationTokenSource(RequestTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
            var client = clients.CreateClient("mcp-jwks");
            using var request = new HttpRequestMessage(HttpMethod.Get, configuration.McpOAuthGatewayUrl is { } gateway ?
                new Uri(new Uri(gateway), "/fetch?url=" + Uri.EscapeDataString(uri.AbsoluteUri)) : uri);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > MaxDocument)
            {
                Failed(uri);
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[4096]; int count;
            while ((count = await stream.ReadAsync(buffer, linked.Token)) > 0)
            {
                if (bytes.Length + count > MaxDocument)
                {
                    Failed(uri);
                    return null;
                }
                await bytes.WriteAsync(buffer.AsMemory(0, count), linked.Token);
            }
            return JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException or
            OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            Failed(uri);
            return null;
        }
    }

    private void Failed(Uri uri) => Store(documentFailures, uri.AbsoluteUri, clock.GetUtcNow().Add(FailureLifetime), value => value);

    private async Task<IDisposable> Lock(string id, CancellationToken cancellation)
    {
        Gate gate;
        lock (gateLock)
        {
            if (!gates.TryGetValue(id, out gate!)) gates[id] = gate = new();
            gate.Users++;
        }
        try { await gate.Semaphore.WaitAsync(cancellation); }
        catch
        {
            Release(id, gate, false);
            throw;
        }
        return new Lease(() => Release(id, gate, true));
    }

    private void Release(string id, Gate gate, bool acquired)
    {
        if (acquired) gate.Semaphore.Release();
        lock (gateLock)
        {
            if (--gate.Users == 0)
            {
                gates.Remove(id);
                gate.Semaphore.Dispose();
            }
        }
    }

    private void Store<T>(ConcurrentDictionary<string, T> values, string id, T value, Func<T, DateTimeOffset> expires)
    {
        if (values.Count >= 32 && !values.ContainsKey(id))
        {
            var now = clock.GetUtcNow();
            foreach (var pair in values.ToArray().Where(pair => expires(pair.Value) <= now)) values.TryRemove(pair.Key, out _);
            if (values.Count >= 32)
                foreach (var pair in values.ToArray().OrderBy(pair => expires(pair.Value)).Take(1)) values.TryRemove(pair.Key, out _);
        }
        values[id] = value;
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
    private sealed record Cached(Jwk[]? Keys, DateTimeOffset Expires, DateTimeOffset RefreshAfter);
    private sealed record Discovery(Uri? Uri, DateTimeOffset Expires, DateTimeOffset RediscoverAfter);
    private sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users;
    }
    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
