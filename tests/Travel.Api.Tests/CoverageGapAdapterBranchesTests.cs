using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapAdapterBranchesTests
{
    private static readonly DateTimeOffset At = new(2027, 4, 2, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Adapter_constructor_rejects_invalid_provider_and_kind()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new Probe("bad id", IntegrationKind.Email));
        Assert.ThrowsExactly<ArgumentException>(() => new Probe("email", (IntegrationKind)99));
    }

    [TestMethod]
    public async Task Fetch_rejects_each_invalid_request_credential_and_response_branch()
    {
        var adapter = new EmailIntegrationAdapter("email");
        var credential = new IntegrationCredential("credential", "email", "synthetic-secret");
        var request = new IntegrationProviderRequest("email", IntegrationKind.Email, "subject-a");

        await Rejects(IntegrationFailure.InvalidRequest, adapter, new IntegrationProviderRequest("other", IntegrationKind.Email, "subject-a"), credential, [Event()]);
        await Rejects(IntegrationFailure.InvalidRequest, adapter, new IntegrationProviderRequest("email", IntegrationKind.Calendar, "subject-a"), credential, [Event()]);
        await Rejects(IntegrationFailure.InvalidRequest, adapter, request, new IntegrationCredential("credential", "other", "synthetic-secret"), [Event()]);
        await Rejects(IntegrationFailure.InvalidRequest, adapter, new IntegrationProviderRequest("email", IntegrationKind.Email, "bad subject"), credential, [Event()]);
        await Rejects(IntegrationFailure.CredentialUnavailable, adapter, request, new IntegrationCredential(" ", "email", "synthetic-secret"), [Event()]);
        await Rejects(IntegrationFailure.CredentialUnavailable, adapter, request, new IntegrationCredential("credential", "email", " "), [Event()]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, null);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, Enumerable.Range(0, 1001).Select(i => Event($"event-{i}")).ToArray());
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { Sequence = 0 }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { Provider = "other" }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { Kind = IntegrationKind.Calendar }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { SubjectId = "other-subject" }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event(), Event()]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, new IntegrationProviderRequest("email", IntegrationKind.Email), credential, [Event() with { Payload = null! }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { OccurredAt = default }]);
        await Rejects(IntegrationFailure.InvalidResponse, adapter, request, credential, [Event() with { Status = (IntegrationEventStatus)99 }]);

        var accepted = await adapter.FetchAsync(new IntegrationProviderRequest("email", IntegrationKind.Email), credential,
            new Transport([Event() with { SubjectId = null }]), default);
        Assert.AreEqual("event-1", accepted.Single().EventId);
    }

    private static async Task Rejects(IntegrationFailure expected, EmailIntegrationAdapter adapter, IntegrationProviderRequest request,
        IntegrationCredential credential, IntegrationEvent[]? events)
    {
        var error = await Assert.ThrowsExactlyAsync<IntegrationProviderException>(() =>
            adapter.FetchAsync(request, credential, new Transport(events), default));
        Assert.AreEqual(expected, error.Failure);
    }

    private static IntegrationEvent Event(string id = "event-1") =>
        new(id, 1, At, IntegrationKind.Email, "email", "subject-a", IntegrationEventStatus.Unverified, """{"synthetic":true}""");

    private sealed class Probe(string provider, IntegrationKind kind) : IntegrationAdapter(provider, kind);

    private sealed class Transport(IntegrationEvent[]? events) : IIntegrationProviderTransport
    {
        public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<IntegrationEvent>>(events!);
    }
}
