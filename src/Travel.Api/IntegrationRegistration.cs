using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Travel.Api;

public static class IntegrationRegistration
{
    public static IServiceCollection AddIntegrations(this IServiceCollection services, params string[] providers)
    {
        services.TryAddSingleton<IIntegrationCredentialStore>(UnavailableIntegrationCredentialStore.Instance);
        services.TryAddSingleton<IIntegrationProviderTransport>(UnavailableIntegrationTransport.Instance);
        services.TryAddSingleton(new IntegrationRetryPolicy());
        services.TryAddScoped<IntegrationService>();
        foreach (var provider in providers)
        {
            if (!IntegrationContracts.ValidIdentifier(provider)) throw new ArgumentException("A valid provider identifier is required.", nameof(providers));
            services.AddSingleton<IIntegrationAdapter>(new EmailIntegrationAdapter(provider));
            services.AddSingleton<IIntegrationAdapter>(new CalendarIntegrationAdapter(provider));
            services.AddSingleton<IIntegrationAdapter>(new TravelIntegrationAdapter(provider));
            services.AddSingleton<IIntegrationAdapter>(new LoyaltyIntegrationAdapter(provider));
            services.AddSingleton<IIntegrationAdapter>(new CreditCardIntegrationAdapter(provider));
        }
        return services;
    }

    public static RouteGroupBuilder MapIntegrations(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/integrations/{kind}/fallback", (string tripId, string kind, IntegrationFallbackRequest body,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.SelectFallbackAsync(tripId, Http.Principal(context).UserId, value, body, token)))
            .WithMetadata(new OperationName("integration.fallback"));
        api.MapGet("/trips/{tripId}/integrations/{kind}/{provider}/fallback", (string tripId, string kind, string provider,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.FallbackAsync(tripId, Http.Principal(context).UserId, value, provider, token)))
            .WithMetadata(new OperationName("integration.fallback"));
        api.MapPost("/trips/{tripId}/integrations/{kind}/{provider}/credentials/{credentialId}/revoke", (string tripId, string kind,
            string provider, string credentialId, HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.RevokeAsync(tripId, Http.Principal(context).UserId, value, provider, credentialId, token)))
            .WithMetadata(new OperationName("integration.revoke"));
        api.MapGet("/trips/{tripId}/integrations/{kind}/{provider}/state", (string tripId, string kind, string provider, string? subjectId,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.StateAsync(tripId, Http.Principal(context).UserId, value, provider, subjectId, token)))
            .WithMetadata(new OperationName("integration.state"));
        api.MapPost("/trips/{tripId}/integrations/{kind}/{provider}/fetch", (string tripId, string kind, string provider, IntegrationFetchRequest body,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.FetchAsync(tripId, Http.Principal(context).UserId, value, provider, body.CredentialId, body.SubjectId, token)))
            .WithMetadata(new OperationName("integration.fetch"));
        api.MapPost("/trips/{tripId}/integrations/{kind}/suggestions", (string tripId, string kind, IntegrationSuggestionRequest body,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            IntegrationContracts.ParseKind(kind) is not { } value || body.Kind != value ? Task.FromResult(Http.Error(Http.Invalid)) :
            Response(service.SuggestAsync(tripId, Http.Principal(context).UserId, body, token)))
            .WithMetadata(new OperationName("integration.suggest"));
        api.MapPost("/trips/{tripId}/integrations/loyalty/planning", (string tripId, IntegrationLoyaltyPlanRequest body,
            HttpContext context, IntegrationService service, CancellationToken token) =>
            Response(service.PlanLoyaltyAsync(tripId, Http.Principal(context).UserId, body, token)))
            .WithMetadata(new OperationName("integration.loyalty.plan"));
        return api;
    }

    private static async Task<IResult> Response<T>(Task<IntegrationResult<T>> operation) where T : class
    {
        var result = await operation;
        if (result.Succeeded) return Http.Json(result);
        var failure = result.Failure!.Value;
        var status = failure switch
        {
            IntegrationFailure.Forbidden or IntegrationFailure.Revoked or IntegrationFailure.InvalidSignature => 403,
            IntegrationFailure.NotFound => 404, IntegrationFailure.Conflict => 409, IntegrationFailure.RateLimited => 429,
            IntegrationFailure.Timeout or IntegrationFailure.ServerError or IntegrationFailure.Unavailable or
                IntegrationFailure.CredentialUnavailable or IntegrationFailure.ProviderUnavailable => 503, _ => 400
        };
        return Http.Error(new ApiError(status, IntegrationContracts.FailureCode(failure), "The integration operation could not be completed."));
    }
}

internal sealed class UnavailableIntegrationCredentialStore : IIntegrationCredentialStore
{
    public static readonly UnavailableIntegrationCredentialStore Instance = new();
    public Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token) => Task.FromResult<IntegrationCredential?>(null);
}
