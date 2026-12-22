using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Travel.Api;

public sealed class TravelOptions
{
    public const string SectionName = "Travel";
    public const string DefaultGateway = "http://travel-data.internal";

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
    public string? OtelEndpoint { get; set; }
    public string? FeedbackTurnstileSiteKey { get; set; }
    public string? FeedbackTurnstileSecret { get; set; }
    public string? FeedbackGitHubToken { get; set; }
    public string? FeedbackGatewayUrl { get; set; }
    public bool FeedbackConfigured { get; set; }
    public bool FeedbackGitHubConfigured { get; set; }
    public string? FeedbackOrigin { get; set; }
    public string? McpPublicOrigin { get; set; }
    public string[] McpAuthorizationServers { get; set; } = [];
    public string[] McpOAuthScopes { get; set; } = [];
}

public sealed class TravelOptionsValidator(IHostEnvironment environment, IConfiguration configuration) : IValidateOptions<TravelOptions>
{
    public ValidateOptionsResult Validate(string? name, TravelOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.BootstrapSecret) || options.BootstrapSecret.Length < 32)
            errors.Add("Travel:BootstrapSecret must contain at least 32 characters.");
        if (options.DataProvider is not ("cosmos" or "worker"))
            errors.Add("Travel:DataProvider must be cosmos or worker.");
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
        if (options.OtelEndpoint is not null && (!Uri.TryCreate(options.OtelEndpoint, UriKind.Absolute, out var otel) ||
            (otel.Scheme != "http" && otel.Scheme != "https") || otel.UserInfo.Length != 0))
            errors.Add("Travel:OtelEndpoint must be an HTTP(S) endpoint without embedded credentials.");
        if (options.FeedbackGatewayUrl is not null && (!Uri.TryCreate(options.FeedbackGatewayUrl, UriKind.Absolute, out var feedback) ||
            feedback.Scheme != "http" || feedback.Host.Length == 0 || feedback.UserInfo.Length != 0 ||
            (environment.IsProduction() ? options.FeedbackGatewayUrl != "http://travel-feedback.internal" : !feedback.IsLoopback && feedback.Host != "travel-feedback.internal")))
            errors.Add("Travel:FeedbackGatewayUrl must be the private feedback gateway.");
        if (options.FeedbackOrigin is not null && (!Uri.TryCreate(options.FeedbackOrigin, UriKind.Absolute, out var origin) ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0 ||
            (origin.Scheme != "https" && !(environment.IsDevelopment() && origin.Scheme == "http" && origin.IsLoopback))))
            errors.Add("Travel:FeedbackOrigin must be an explicit HTTPS origin, except development localhost.");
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
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
