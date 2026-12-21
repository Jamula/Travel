using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Travel.Api;

public sealed class TravelOptions
{
    public const string SectionName = "Travel";
    public const string DefaultGateway = "http://travel-data.internal";

    [Required, MinLength(32)] public string BootstrapSecret { get; set; } = "";
    public string GatewayUrl { get; set; } = DefaultGateway;
    public string[] AllowedOrigins { get; set; } = ["https://travel.jamula.net"];
    [Range(1, 1440)] public int InviteMinutes { get; set; } = 60;
    [Range(1, 365)] public int SessionDays { get; set; } = 14;
    [Range(1, 3650)] public int RecoveryDays { get; set; } = 365;
    public string? OtelEndpoint { get; set; }
}

public sealed class TravelOptionsValidator(IHostEnvironment environment) : IValidateOptions<TravelOptions>
{
    public ValidateOptionsResult Validate(string? name, TravelOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.BootstrapSecret) || options.BootstrapSecret.Length < 32)
            errors.Add("Travel:BootstrapSecret must contain at least 32 characters.");
        if (!Uri.TryCreate(options.GatewayUrl, UriKind.Absolute, out var gateway) ||
            (gateway.Scheme != "http" && gateway.Scheme != "https") || gateway.Host.Length == 0 ||
            (environment.IsProduction() && !string.Equals(options.GatewayUrl, TravelOptions.DefaultGateway, StringComparison.Ordinal)) ||
            (!environment.IsProduction() && !string.Equals(options.GatewayUrl, TravelOptions.DefaultGateway, StringComparison.Ordinal) && !gateway.IsLoopback))
            errors.Add("Travel:GatewayUrl must be the private virtual host in production.");
        if (options.AllowedOrigins.Length == 0 || options.AllowedOrigins.Any(origin =>
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.UserInfo.Length != 0 ||
            (uri.Scheme != "https" && !(environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback))))
            errors.Add("Travel:AllowedOrigins must contain explicit origins (HTTPS, except development localhost).");
        if (options.OtelEndpoint is not null && (!Uri.TryCreate(options.OtelEndpoint, UriKind.Absolute, out var otel) ||
            (otel.Scheme != "http" && otel.Scheme != "https") || otel.UserInfo.Length != 0))
            errors.Add("Travel:OtelEndpoint must be an HTTP(S) endpoint without embedded credentials.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
