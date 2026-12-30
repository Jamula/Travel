using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Travel.Api;

public sealed class TravelOptions
{
    public const string SectionName = "Travel";
    public const string DefaultGateway = "http://travel-data.internal";
    public const string StandaloneSchedulingHost = "standalone";
    public const string AzureFunctionsSchedulingHost = "azure-functions";

    [Required, MinLength(32)] public string BootstrapSecret { get; set; } = "";
    public string DataProvider { get; set; } = "cosmos";
    public string GatewayUrl { get; set; } = DefaultGateway;
    public string? CosmosEndpoint { get; set; }
    public string? CosmosConnectionString { get; set; }
    public string? CosmosClientCertificate { get; set; }
    public string CosmosDatabase { get; set; } = "travel";
    public string CosmosContainer { get; set; } = "data";
    public string[] AllowedOrigins { get; set; } = ["https://travel.jamula.net"];
    [Range(1, 1440)] public int InviteMinutes { get; set; } = 60;
    [Range(1, 365)] public int SessionDays { get; set; } = 14;
    [Range(1, 3650)] public int RecoveryDays { get; set; } = 365;
    [Range(0, 3600)] public int ReminderSchedulingSeconds { get; set; } = 30;
    public bool? UnattendedRemindersEnabled { get; set; }
    public string? ReminderSchedulingHost { get; set; }
    public string? OtelEndpoint { get; set; }
    public string? FeedbackTurnstileSiteKey { get; set; }
    public string? FeedbackTurnstileSecret { get; set; }
    public string? FeedbackGitHubToken { get; set; }
    public string? FeedbackGatewayUrl { get; set; }
    public bool FeedbackConfigured { get; set; }
    public bool FeedbackGitHubConfigured { get; set; }
    public string? FeedbackOrigin { get; set; }
    public OidcOptions Oidc { get; set; } = new();
    public string? McpPublicOrigin { get; set; }
    public string[] McpAuthorizationServers { get; set; } = [];
    public string[] McpOAuthScopes { get; set; } = [];
    public string? McpOAuthAudience { get; set; }
    public McpOAuthIssuerOptions[] McpOAuthIssuers { get; set; } = [];
    public string? McpOAuthGatewayUrl { get; set; }
    public PdfImportOptions PdfImport { get; set; } = new();
    public TripItOptions TripIt { get; set; } = new();
}

public sealed class PdfImportOptions
{
    public bool AzureEnabled { get; set; }
    public bool AllowOwnerApprovedRealDocuments { get; set; }
    public string? AzureEndpoint { get; set; }
}

public sealed class McpOAuthIssuerOptions
{
    public string Issuer { get; set; } = "";
    public string? JwksUri { get; set; }
    public string? TokenAudience { get; set; }
    public Dictionary<string, string> ScopeGrants { get; set; } = new(StringComparer.Ordinal);
    public McpOAuthScopeMapping[] ScopeMappings { get; set; } = [];
    public string[] Algorithms { get; set; } = [];

    public IReadOnlyDictionary<string, string> EffectiveScopeGrants()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ScopeGrants is not null)
            foreach (var mapping in ScopeGrants)
                if (mapping.Key is not null) result[mapping.Key] = mapping.Value;
        if (ScopeMappings is not null)
            foreach (var mapping in ScopeMappings)
            {
                if (mapping is null || mapping.Scope is null || mapping.Grant is null) return new Dictionary<string, string>(StringComparer.Ordinal);
                if (result.TryGetValue(mapping.Scope, out var existing) && existing != mapping.Grant)
                    return new Dictionary<string, string>(StringComparer.Ordinal);
                result[mapping.Scope] = mapping.Grant;
            }
        return result;
    }
}

public sealed class McpOAuthScopeMapping
{
    public string Scope { get; set; } = "";
    public string Grant { get; set; } = "";
}

public sealed class OidcOptions
{
    public bool Enabled { get; set; }
    public Dictionary<string, OidcProviderOptions> Providers { get; set; } = new(StringComparer.Ordinal);
    public string? UiOrigin { get; set; }
    // Legacy single-provider shape remains supported; named providers take precedence when present.
    public string Provider { get; set; } = "oidc";
    public string? Authority { get; set; }
    public string? Issuer { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RedirectUri { get; set; }
    public string ClientAuthenticationMethod { get; set; } = "client_secret_post";
    public string? DisplayName { get; set; }
    public string[]? Scopes { get; set; }

    public IReadOnlyDictionary<string, OidcProviderOptions> ConfiguredProviders()
    {
        if (Providers.Count != 0) return Providers;
        return new Dictionary<string, OidcProviderOptions>(StringComparer.Ordinal)
        {
            [Provider] = new() { Authority = Authority, Issuer = Issuer, ClientId = ClientId, ClientSecret = ClientSecret,
                RedirectUri = RedirectUri, ClientAuthenticationMethod = ClientAuthenticationMethod, DisplayName = DisplayName, Scopes = Scopes }
        };
    }
}

public sealed class OidcProviderOptions
{
    public bool Enabled { get; set; } = true;
    public string? DisplayName { get; set; }
    public string? Authority { get; set; }
    public string? Issuer { get; set; }
    public string? AuthorizationEndpoint { get; set; }
    public string? TokenEndpoint { get; set; }
    public string? JwksUri { get; set; }
    public string? ResponseMode { get; set; }
    public string? TokenEndpointMethod { get; set; }
    public bool SendClientSecret { get; set; } = true;
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? RedirectUri { get; set; }
    public string ClientAuthenticationMethod { get; set; } = "client_secret_post";
    public string[]? Scopes { get; set; }
}

public sealed class TravelOptionsValidator(IHostEnvironment environment, IConfiguration configuration) : IValidateOptions<TravelOptions>
{
    private static readonly Dictionary<string, string> McpBuiltInScopes = new(StringComparer.Ordinal)
    {
        ["travel:read"] = "read", ["travel:write"] = "write", ["read"] = "read", ["write"] = "write"
    };

    public ValidateOptionsResult Validate(string? name, TravelOptions options)
    {
        var errors = new List<string>();
        if (options.TripIt.Enabled)
        {
            if (string.IsNullOrWhiteSpace(options.TripIt.ConsumerKey) || string.IsNullOrWhiteSpace(options.TripIt.ConsumerSecret) ||
                options.TripIt.ConsumerKey.Length > 256 || options.TripIt.ConsumerSecret.Length > 4096)
                errors.Add("Travel:TripIt:ConsumerKey and ConsumerSecret must be configured when enabled.");
            if (!Uri.TryCreate(options.TripIt.CallbackUrl, UriKind.Absolute, out var callback) || callback.Scheme != "https" ||
                callback.UserInfo.Length != 0 || callback.Query.Length != 0 || callback.Fragment.Length != 0 ||
                callback.AbsolutePath != "/api/v1/integrations/tripit/callback")
                errors.Add("Travel:TripIt:CallbackUrl must be HTTPS and end in /api/v1/integrations/tripit/callback.");
            if (!TripItProtection.ValidKey(options.TripIt.TokenProtectionKey))
                errors.Add("Travel:TripIt:TokenProtectionKey must be a protected base64-encoded 32-byte key.");
            if (options.TripIt.RevocationUrl is not null && (!Uri.TryCreate(options.TripIt.RevocationUrl, UriKind.Absolute, out var revoke) ||
                revoke.Scheme != "https" || revoke.Host != "api.tripit.com" || revoke.UserInfo.Length != 0 || revoke.Query.Length != 0 ||
                revoke.Fragment.Length != 0 || !revoke.AbsolutePath.StartsWith("/oauth/", StringComparison.Ordinal)))
                errors.Add("Travel:TripIt:RevocationUrl must be an explicit HTTPS api.tripit.com OAuth endpoint without query or fragment.");
        }
        if (string.IsNullOrWhiteSpace(options.BootstrapSecret) || options.BootstrapSecret.Length < 32)
            errors.Add("Travel:BootstrapSecret must contain at least 32 characters.");
        if (options.DataProvider is not ("cosmos" or "worker"))
            errors.Add("Travel:DataProvider must be cosmos or worker.");
        if (options.ReminderSchedulingHost is not null && options.ReminderSchedulingHost is not
            (TravelOptions.StandaloneSchedulingHost or TravelOptions.AzureFunctionsSchedulingHost))
            errors.Add("Travel:ReminderSchedulingHost must be standalone or azure-functions when set.");
        if (options.DataProvider == "worker" && (!Uri.TryCreate(options.GatewayUrl, UriKind.Absolute, out var gateway) ||
            (gateway.Scheme != "http" && gateway.Scheme != "https") || gateway.Host.Length == 0 ||
            (environment.IsProduction() && !string.Equals(options.GatewayUrl, TravelOptions.DefaultGateway, StringComparison.Ordinal)) ||
            (!environment.IsProduction() && !string.Equals(options.GatewayUrl, TravelOptions.DefaultGateway, StringComparison.Ordinal) && !gateway.IsLoopback)))
            errors.Add("Travel:GatewayUrl must be the private virtual host in production.");
        if (string.IsNullOrWhiteSpace(options.CosmosDatabase) || options.CosmosDatabase.Length > 255 ||
            string.IsNullOrWhiteSpace(options.CosmosContainer) || options.CosmosContainer.Length > 255)
            errors.Add("Travel:CosmosDatabase and Travel:CosmosContainer must be nonempty names.");
        if (options.CosmosEndpoint is not null && (!Uri.TryCreate(options.CosmosEndpoint, UriKind.Absolute, out var cosmos) ||
            cosmos.UserInfo.Length != 0 || (cosmos.Scheme != "https" && !(environment.IsDevelopment() && cosmos.Scheme == "http" && cosmos.IsLoopback))))
            errors.Add("Travel:CosmosEndpoint must be HTTPS, except an explicit development localhost endpoint.");
        var cosmosConnection = Travel.Api.Data.CosmosRegistration.ResolveConnectionString(configuration, options);
        if (cosmosConnection is not null && (!environment.IsDevelopment() || !Travel.Api.Data.CosmosRegistration.IsEmulatorConnection(cosmosConnection)))
            errors.Add("Travel:CosmosConnectionString is allowed only for a development localhost emulator; production uses Microsoft Entra identity. This also applies to ConnectionStrings:cosmos.");
        if (options.AllowedOrigins.Length == 0 || options.AllowedOrigins.Any(origin =>
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.UserInfo.Length != 0 ||
            (uri.Scheme != "https" && !(environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback))))
            errors.Add("Travel:AllowedOrigins must contain explicit origins (HTTPS, except development localhost).");
        if (options.OtelEndpoint is not null && !Observability.ValidEndpoint(options.OtelEndpoint))
            errors.Add("Travel:OtelEndpoint must be HTTPS, a loopback HTTP endpoint, or the fixed Worker collector without credentials, query or fragment.");
        if (options.FeedbackGatewayUrl is not null && (!Uri.TryCreate(options.FeedbackGatewayUrl, UriKind.Absolute, out var feedback) ||
            feedback.Scheme != "http" || feedback.Host.Length == 0 || feedback.UserInfo.Length != 0 ||
            (environment.IsProduction() ? options.FeedbackGatewayUrl != "http://travel-feedback.internal" : !feedback.IsLoopback && feedback.Host != "travel-feedback.internal")))
            errors.Add("Travel:FeedbackGatewayUrl must be the private feedback gateway.");
        if (options.FeedbackOrigin is not null && (!Uri.TryCreate(options.FeedbackOrigin, UriKind.Absolute, out var origin) ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0 ||
            (origin.Scheme != "https" && !(environment.IsDevelopment() && origin.Scheme == "http" && origin.IsLoopback))))
            errors.Add("Travel:FeedbackOrigin must be an explicit HTTPS origin, except development localhost.");
        if (options.Oidc.Enabled)
        {
            if (!Uri.TryCreate(options.Oidc.UiOrigin, UriKind.Absolute, out var ui) || ui.AbsolutePath != "/" || ui.Query.Length != 0 ||
                ui.Fragment.Length != 0 || ui.UserInfo.Length != 0 || !options.AllowedOrigins.Contains(options.Oidc.UiOrigin, StringComparer.Ordinal))
                errors.Add("Travel:Oidc:UiOrigin must be an exact allowlisted browser origin.");
            var providers = options.Oidc.ConfiguredProviders();
            if (providers.Count == 0 || providers.Count > 32 || !providers.Any(provider => provider.Value.Enabled))
                errors.Add("Travel:Oidc:Providers must contain between 1 and 32 entries and at least one enabled provider.");
            var redirects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, provider) in providers)
            {
                if (!OidcService.ValidProvider(key)) errors.Add("Travel:Oidc:Providers keys must be stable lowercase identifiers (1-64 characters).");
                if (!provider.Enabled) continue;
                if (provider.DisplayName is not null && (string.IsNullOrWhiteSpace(provider.DisplayName) || provider.DisplayName.Length > 64 || provider.DisplayName.Any(char.IsControl)))
                    errors.Add("Travel:Oidc:Providers display names must contain 1-64 printable characters.");
                if (!Https(provider.Authority, environment) || provider.Issuer is not null && !Https(provider.Issuer, environment))
                    errors.Add("Travel:Oidc:Providers Authority and optional Issuer must be absolute HTTPS URLs without credentials, query or fragment (development localhost may use HTTP).");
                if (key == "microsoft" && MicrosoftAuthority(provider.Authority) is { } microsoftAuthority)
                {
                    if (microsoftAuthority == "consumers" && provider.Issuer != MicrosoftPersonalIssuer)
                        errors.Add("Travel:Oidc:Providers:microsoft:Issuer must be the exact Microsoft personal-account issuer for the consumers authority: " + MicrosoftPersonalIssuer + ".");
                    if (provider.Issuer?.Contains("{tenantid}", StringComparison.OrdinalIgnoreCase) == true)
                        errors.Add("Travel:Oidc:Providers:microsoft:Issuer must be a concrete Microsoft tenant issuer; the {tenantid} template is not accepted.");
                }
                if (provider.AuthorizationEndpoint is not null && !Https(provider.AuthorizationEndpoint, environment) ||
                    provider.TokenEndpoint is not null && !Https(provider.TokenEndpoint, environment) || provider.JwksUri is not null && !Https(provider.JwksUri, environment))
                    errors.Add("Travel:Oidc:Providers explicit endpoints must be absolute HTTPS URLs without credentials, query or fragment.");
                if (provider.ResponseMode is not null && provider.ResponseMode is not ("form_post" or "query"))
                    errors.Add("Travel:Oidc:Providers ResponseMode must be form_post or query.");
                if (provider.TokenEndpointMethod is not null && provider.TokenEndpointMethod is not ("post" or "get"))
                    errors.Add("Travel:Oidc:Providers TokenEndpointMethod must be post or get.");
                if (provider.TokenEndpointMethod == "get" && provider.TokenEndpoint is null)
                    errors.Add("Travel:Oidc:Providers GET token exchange requires an explicit TokenEndpoint.");
                if (provider.TokenEndpointMethod == "get" && provider.SendClientSecret && provider.ClientAuthenticationMethod != "query")
                    errors.Add("Travel:Oidc:Providers get token exchange must use query client authentication or disable SendClientSecret.");
                if (provider.ClientAuthenticationMethod == "query" && provider.TokenEndpointMethod != "get")
                    errors.Add("Travel:Oidc:Providers query client authentication is only valid with GET token exchange.");
                if (provider.Scopes is not null && (provider.Scopes.Length is 0 or > 32 || provider.Scopes[0] != "openid" ||
                    provider.Scopes.Any(scope => scope is not { Length: > 0 and <= 256 } ||
                        !System.Text.RegularExpressions.Regex.IsMatch(scope, @"\A[\x21\x23-\x5B\x5D-\x7E]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) ||
                    provider.Scopes.Distinct(StringComparer.Ordinal).Count() != provider.Scopes.Length))
                    errors.Add("Travel:Oidc:Providers Scopes must contain 1-32 distinct OAuth scope tokens, start with openid, and be at most 256 characters each.");
                if ((IsGoogle(provider.Authority) || IsGoogle(provider.Issuer)) &&
                    (provider.Scopes is null || provider.Scopes.Length > 0 && provider.Scopes[0] == "openid" &&
                        !provider.Scopes.Contains("email", StringComparer.Ordinal) && !provider.Scopes.Contains("profile", StringComparer.Ordinal)))
                    errors.Add("Travel:Oidc:Providers Google requires explicit Scopes: openid plus email or profile (use openid and email for identity only).");
                if (provider.AuthorizationEndpoint is not null || provider.TokenEndpoint is not null || provider.JwksUri is not null)
                {
                    if (provider.AuthorizationEndpoint is null || provider.TokenEndpoint is null || provider.JwksUri is null)
                        errors.Add("Travel:Oidc:Providers explicit protocol requires AuthorizationEndpoint, TokenEndpoint and JwksUri together.");
                }
                if (string.IsNullOrWhiteSpace(provider.ClientId) || provider.ClientId.Length > 256)
                    errors.Add("Travel:Oidc:Providers ClientId must be configured (1-256 characters).");
                var pkceOnly = provider.TokenEndpointMethod == "get" && !provider.SendClientSecret;
                if (pkceOnly ? provider.ClientSecret is not null && (provider.ClientSecret.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(provider.ClientSecret)) :
                    provider.ClientSecret is not { Length: >= 1 and <= 4096 } || string.IsNullOrWhiteSpace(provider.ClientSecret))
                    errors.Add("Travel:Oidc:Providers ClientSecret must contain 1-4096 characters; it is required unless explicit GET token exchange opts out with SendClientSecret=false.");
                if (!Https(provider.RedirectUri, environment) || !Uri.TryCreate(provider.RedirectUri, UriKind.Absolute, out var redirect) ||
                    redirect.AbsolutePath != OidcService.ProviderCallback(key) && (key != "oidc" || redirect.AbsolutePath != OidcService.CallbackPath))
                    errors.Add("Travel:Oidc:Providers RedirectUri must end in that provider's exact /api/v1/auth/oidc/callback/{provider} path (legacy oidc may use /callback).");
                if (environment.IsProduction() && Uri.TryCreate(options.Oidc.UiOrigin, UriKind.Absolute, out var browser) &&
                    Uri.TryCreate(provider.RedirectUri, UriKind.Absolute, out var callback) &&
                    (browser.Scheme != callback.Scheme || !string.Equals(browser.IdnHost, callback.IdnHost, StringComparison.OrdinalIgnoreCase) || browser.Port != callback.Port))
                    errors.Add("Travel:Oidc:Providers RedirectUri must use the same public origin as UiOrigin in production; credentialed cross-origin CORS is development-only.");
                if (provider.RedirectUri is not null && !redirects.Add(provider.RedirectUri)) errors.Add("Travel:Oidc:Providers RedirectUri must be unique per provider.");
                if (provider.ClientAuthenticationMethod is not ("client_secret_post" or "client_secret_basic" or "query"))
                    errors.Add("Travel:Oidc:Providers ClientAuthenticationMethod must be client_secret_post, client_secret_basic or query.");
            }
        }
        if (options.McpPublicOrigin is not null && (!Uri.TryCreate(options.McpPublicOrigin, UriKind.Absolute, out var mcpOrigin) ||
            mcpOrigin.AbsolutePath != "/" || options.McpPublicOrigin.Contains('?') || options.McpPublicOrigin.Contains('#') ||
            mcpOrigin.UserInfo.Length != 0 || (mcpOrigin.Scheme != "https" && !(environment.IsDevelopment() && mcpOrigin.Scheme == "http" && mcpOrigin.IsLoopback))))
            errors.Add("Travel:McpPublicOrigin must be an explicit HTTPS origin, except development localhost.");
        if (options.McpAuthorizationServers.Any(issuer => !Uri.TryCreate(issuer, UriKind.Absolute, out var uri) ||
            issuer.Contains('?') || issuer.Contains('#') || uri.UserInfo.Length != 0 ||
            (uri.Scheme != "https" && !(environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback))) ||
            options.McpAuthorizationServers.Distinct(StringComparer.Ordinal).Count() != options.McpAuthorizationServers.Length)
            errors.Add("Travel:McpAuthorizationServers must contain distinct HTTPS issuer URLs without credentials, queries or fragments, except development localhost.");
        if (options.McpAuthorizationServers.Length > 0 && options.McpPublicOrigin is null)
            errors.Add("Travel:McpPublicOrigin is required when MCP authorization servers are configured.");
        if (options.McpOAuthScopes.Any(scope => string.IsNullOrEmpty(scope) ||
            !System.Text.RegularExpressions.Regex.IsMatch(scope, @"\A[\x21\x23-\x5B\x5D-\x7E]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)) ||
            options.McpOAuthScopes.Distinct(StringComparer.Ordinal).Count() != options.McpOAuthScopes.Length ||
            options.McpOAuthScopes.Length > 0 && options.McpAuthorizationServers.Length == 0)
            errors.Add("Travel:McpOAuthScopes must contain distinct OAuth scope tokens and requires MCP authorization servers.");
        if (options.McpOAuthScopes.Any(scope => scope is not null && !McpBuiltInScopes.ContainsKey(scope) &&
            !options.McpOAuthIssuers.Any(issuer => issuer.EffectiveScopeGrants().ContainsKey(scope))))
            errors.Add("Travel:McpOAuthScopes must use built-in MCP scopes or names explicitly mapped by an issuer.");
        if (options.McpOAuthAudience is not null && (options.McpPublicOrigin is null ||
            !McpOAuthConfiguration.Audience(options.McpPublicOrigin, options.McpOAuthAudience) ||
            options.McpAuthorizationServers.Length == 0))
            errors.Add("Travel:McpOAuthAudience must be the explicit canonical MCP resource (public origin or /mcp or /api/mcp) and requires authorization servers.");
        if (options.McpOAuthIssuers.Any(issuer => string.IsNullOrWhiteSpace(issuer.Issuer) ||
            !options.McpAuthorizationServers.Contains(issuer.Issuer, StringComparer.Ordinal) ||
            issuer.JwksUri is not null && !McpOAuthConfiguration.Https(issuer.JwksUri, environment.IsDevelopment()) ||
            issuer.TokenAudience is not null && !McpOAuthConfiguration.TokenAudience(issuer.TokenAudience) ||
            !ValidMcpScopeMappings(issuer) ||
            issuer.Algorithms.Any(algorithm => !McpOAuthConfiguration.AllowedAlgorithms.Contains(algorithm, StringComparer.Ordinal)) ||
            issuer.Algorithms.Distinct(StringComparer.Ordinal).Count() != issuer.Algorithms.Length) ||
            options.McpOAuthIssuers.Select(issuer => issuer.Issuer).Distinct(StringComparer.Ordinal).Count() != options.McpOAuthIssuers.Length ||
            options.McpOAuthIssuers.Length > 0 && options.McpOAuthAudience is null)
            errors.Add("Travel:McpOAuthIssuers must be distinct advertised issuers with safe HTTPS JWKS URLs, optional exact token audiences (URI or GUID), explicit scope grants (read/write), and approved algorithms, and requires a canonical audience.");
        if (options.McpOAuthGatewayUrl is not null && (options.DataProvider != "worker" ||
            !string.Equals(options.McpOAuthGatewayUrl, "http://travel-mcp-oauth.internal", StringComparison.Ordinal) &&
            !(environment.IsDevelopment() && Uri.TryCreate(options.McpOAuthGatewayUrl, UriKind.Absolute, out var oauth) &&
                oauth.Scheme == "http" && oauth.IsLoopback && oauth.UserInfo.Length == 0 && oauth.AbsolutePath == "/" &&
                oauth.Query.Length == 0 && oauth.Fragment.Length == 0)))
            errors.Add("Travel:McpOAuthGatewayUrl must be the private OAuth gateway in production or an explicit development localhost.");
        if (options.PdfImport.AzureEnabled && (!Uri.TryCreate(options.PdfImport.AzureEndpoint, UriKind.Absolute, out var pdf) ||
            pdf.Scheme != "https" || pdf.Host.Length == 0 || pdf.UserInfo.Length != 0 || pdf.AbsolutePath != "/" ||
            pdf.Query.Length != 0 || pdf.Fragment.Length != 0))
            errors.Add("Travel:PdfImport:AzureEndpoint must be an explicit HTTPS origin without credentials, query or fragment.");
        if (options.PdfImport.AllowOwnerApprovedRealDocuments && !options.PdfImport.AzureEnabled)
            errors.Add("Travel:PdfImport:AllowOwnerApprovedRealDocuments requires Azure to be explicitly enabled.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private const string MicrosoftPersonalIssuer = "https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0";

    private static string? MicrosoftAuthority(string? authority)
    {
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.IdnHost != "login.microsoftonline.com" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/v2.0", StringComparison.Ordinal) ? path[..^5].TrimStart('/') : null;
    }

    private static bool McpScope(string? scope) => scope is { Length: > 0 and <= 256 } &&
        System.Text.RegularExpressions.Regex.IsMatch(scope, @"\A[\x21\x23-\x5B\x5D-\x7E]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool ValidMcpScopeMappings(McpOAuthIssuerOptions issuer)
    {
        if (issuer.ScopeGrants is null || issuer.ScopeMappings is null || issuer.ScopeGrants.Count + issuer.ScopeMappings.Length > 64) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in issuer.ScopeGrants)
        {
            if (!McpScope(mapping.Key) || mapping.Value is not ("read" or "write") ||
                McpBuiltInScopes.TryGetValue(mapping.Key, out var builtIn) && builtIn != mapping.Value || !names.Add(mapping.Key)) return false;
        }
        foreach (var mapping in issuer.ScopeMappings)
        {
            if (mapping is null || !McpScope(mapping.Scope) || mapping.Grant is not ("read" or "write") ||
                McpBuiltInScopes.TryGetValue(mapping.Scope, out var builtIn) && builtIn != mapping.Grant || !names.Add(mapping.Scope)) return false;
        }
        return true;
    }

    private static bool IsGoogle(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        string.Equals(uri.Host, "accounts.google.com", StringComparison.OrdinalIgnoreCase);

    private static bool Https(string? value, IHostEnvironment environment) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length != 0 && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        (uri.Scheme == "https" || environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback);
}
