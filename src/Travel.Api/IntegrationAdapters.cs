namespace Travel.Api;

public sealed class EmailIntegrationAdapter(string provider) : IntegrationAdapter(provider, IntegrationKind.Email);
public sealed class CalendarIntegrationAdapter(string provider) : IntegrationAdapter(provider, IntegrationKind.Calendar);
public sealed class TravelIntegrationAdapter(string provider) : IntegrationAdapter(provider, IntegrationKind.Travel);
public sealed class LoyaltyIntegrationAdapter(string provider) : IntegrationAdapter(provider, IntegrationKind.Loyalty);
public sealed class CreditCardIntegrationAdapter(string provider) : IntegrationAdapter(provider, IntegrationKind.CreditCard);

public abstract class IntegrationAdapter : IIntegrationAdapter
{
    protected IntegrationAdapter(string provider, IntegrationKind kind)
    {
        if (!IntegrationContracts.ValidIdentifier(provider) || !IntegrationContracts.ValidKind(kind))
            throw new ArgumentException("A valid provider and integration kind are required.");
        Provider = provider;
        Kind = kind;
    }

    public string Provider { get; }
    public IntegrationKind Kind { get; }

    public async Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential,
        IIntegrationProviderTransport transport, CancellationToken token)
    {
        if (request.Provider != Provider || request.Kind != Kind || credential.Provider != Provider ||
            request.SubjectId is not null && !IntegrationContracts.ValidIdentifier(request.SubjectId))
            throw new IntegrationProviderException(IntegrationFailure.InvalidRequest);
        if (string.IsNullOrWhiteSpace(credential.Id) || string.IsNullOrWhiteSpace(credential.Secret))
            throw new IntegrationProviderException(IntegrationFailure.CredentialUnavailable);
        var events = await transport.FetchAsync(request, credential, token);
        if (events is null || events.Count > 1000 || events.Any(evt => !IntegrationContracts.ValidEvent(evt) ||
            evt.Provider != Provider || evt.Kind != Kind || request.SubjectId is not null && evt.SubjectId != request.SubjectId) ||
            events.Select(evt => evt.EventId).Distinct(StringComparer.Ordinal).Count() != events.Count)
            throw new IntegrationProviderException(IntegrationFailure.InvalidResponse);
        return events;
    }
}
