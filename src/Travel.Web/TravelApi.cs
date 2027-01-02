using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Microsoft.JSInterop;

namespace Travel.Web;

public sealed partial class TravelApi(HttpClient http, IJSRuntime? js = null)
{
    private string? csrfToken;
    private string? readinessTrip;
    private Task<ApiResult<TripReadiness>>? readinessRequest;
    private CancellationTokenSource? readinessCancellation;
    private CancellationTokenSource readinessInvalidation = new();
    private int readinessGeneration;
    private string? activeUser;
    private string? observedUser;
    private int authorizationGeneration;
    // A revalidation may block writes before the page confirms that private data should be cleared.
    private bool sessionDenied;
    private readonly SemaphoreSlim authorizationGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> tripWrites = new(StringComparer.Ordinal);
    private readonly object reconnectGate = new();
    private (string Trip, long Sequence, TaskCompletionSource Ready)? reconnect;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> reconnectReplays = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource> reconnectOperations = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> reconnectTrips = new(StringComparer.Ordinal);
    private long reconnectSequence;
    private long sessionRequestSequence;
    private long latestSessionRequest;
    public int AuthorizationGeneration => Volatile.Read(ref authorizationGeneration);
    private bool CurrentSession(long sequence) => sequence == Interlocked.Read(ref latestSessionRequest);
    private long NewSessionRequest()
    {
        var sequence = Interlocked.Increment(ref sessionRequestSequence);
        long current;
        do { current = Interlocked.Read(ref latestSessionRequest); }
        while (sequence > current && Interlocked.CompareExchange(ref latestSessionRequest, sequence, current) != current);
        return sequence;
    }
    public event Action? SessionRevoked;
    public event Action<string>? SessionUserChanged;
    public event Action<string, int>? TripAccessDenied;
    public event Action<string>? TripAccessRestored;
    internal event Action<string>? ReconnectWaitEntered;
    public void NotifySessionRevoked() => SessionRevoked?.Invoke();
    private void NotifyTripAccessDenied(string trip, int status, int? authorization = null)
    {
        if ((authorization is null || authorization == AuthorizationGeneration) && ReconnectWait(trip) is not null) TripAccessDenied?.Invoke(trip, status);
    }
    public string McpEndpoint
    {
        get
        {
            var origin = http.BaseAddress ?? new Uri("https://travel.jamula.net");
            var azure = origin.Host.EndsWith(".azurestaticapps.net", StringComparison.OrdinalIgnoreCase) ||
                origin.Host.Equals("travel.jamula.net", StringComparison.OrdinalIgnoreCase);
            return new UriBuilder(origin) { Path = azure ? "/api/mcp" : "/mcp", Query = "", Fragment = "" }.Uri.AbsoluteUri;
        }
    }
    public Task<ApiResult<TripSummary>> RecheckedTripAccess(string trip) => RecheckTripAccess(trip);
    public string FeedbackEndpoint => new Uri(http.BaseAddress ?? new Uri("https://travel.jamula.net"), "api/v1/feedback").AbsoluteUri;
    public string OidcSignInEndpoint => new Uri(http.BaseAddress ?? new Uri("https://travel.jamula.net"), "api/v1/auth/oidc/signin").AbsoluteUri;
    public string OidcSignInEndpointFor(string provider) => OidcSignInEndpoint + "/" + Uri.EscapeDataString(provider);

    public async Task<ApiResult<SessionInfo>> SessionAsync(bool clearDenied = true)
    {
        var sequence = NewSessionRequest();
        var result = await SendAsync<SessionInfo>(HttpMethod.Get, "api/v1/auth/session", sessionSequence: sequence);
        if (!CurrentSession(sequence)) return result.Status == 401 ? new(401, null, result.Error, Code: "stale") : new(0, null, null);
        if (result.Value?.UserId is { } user && activeUser != user) { activeUser = user; InvalidateReadiness(); }
        if (result.Status == 401)
        {
            if (clearDenied) await ClearPrivateCore(null, sequence);
            else
            {
                await authorizationGate.WaitAsync();
                try { if (CurrentSession(sequence)) sessionDenied = true; }
                finally { authorizationGate.Release(); }
            }
            if (!CurrentSession(sequence)) return new(401, null, result.Error, Code: "stale");
        }
        return result;
    }
    private async Task<bool> SetUser(string user, string? csrf, long? sequence = null)
    {
        bool changed = false;
        bool current = false;
        await authorizationGate.WaitAsync();
        try
        {
            if (sequence is not null && !CurrentSession(sequence.Value)) return false;
            changed = observedUser is not null && observedUser != user;
            if (changed || sessionDenied && observedUser is not null) Interlocked.Increment(ref authorizationGeneration);
            if (changed)
            {
                observedUser = user;
                csrfToken = null;
                sessionDenied = true;
            }
            await PrivateAsync<object?>("setUser", user);
            if (sequence is not null && !CurrentSession(sequence.Value)) return false;
            observedUser = user;
            csrfToken = csrf;
            sessionDenied = false;
            current = true;
        }
        finally
        {
            authorizationGate.Release();
            if (changed) SessionUserChanged?.Invoke(user);
        }
        return current;
    }
    private bool Authorized(string user, int generation) =>
        generation == AuthorizationGeneration && !sessionDenied && (observedUser is null || observedUser == user);
    public Task<ApiResult<AccessResult>> BootstrapAsync(string displayName, string secret) => SendAsync<AccessResult>(HttpMethod.Post, "api/v1/auth/bootstrap", new { displayName }, secret);
    public Task<ApiResult<InviteResult>> InviteAsync(string tripId, string role) => SendAsync<InviteResult>(HttpMethod.Post, "api/v1/auth/invites", new { tripId, role });
    public Task<ApiResult<AccessResult>> AcceptInviteAsync(string token, string? displayName) => SendAsync<AccessResult>(HttpMethod.Post, "api/v1/auth/accept-invite", new { token, displayName, consent = true });
    public Task<string?> InvitationTokenAsync() => PrivateAsync<string?>("invitationToken");
    public Task RememberInvitationAsync(string token) => PrivateAsync<object?>("rememberInvitation", token);
    public Task ForgetInvitationAsync() => PrivateAsync<object?>("forgetInvitation");
    public Task<ApiResult<AccessResult>> RecoverAsync(string token) => SendAsync<AccessResult>(HttpMethod.Post, "api/v1/auth/recovery", new { token });
    public async Task<ApiResult<AccessResult>> LogoutAsync()
    {
        await PrivateAsync<object?>("clearPrivate");
        var result = await SendAsync<AccessResult>(HttpMethod.Post, "api/v1/auth/logout");
        await ClearPrivateAsync();
        return result;
    }
    public async Task<ApiResult<TripSummary[]>> TripsAsync()
    {
        var result = await GetAsync<TripsResult>("api/v1/trips");
        return new(result.Status, result.Value?.Trips, result.Error);
    }
    public async Task<ApiResult<TripSummary>> TripAsync(string id, bool clearDenied = true)
    {
        var result = await GetAsync<TripSummary>($"api/v1/trips/{Uri.EscapeDataString(id)}");
        if (clearDenied) await ClearDeniedAsync(id, result.Status);
        return result;
    }
    public async Task<ApiResult<TravelDocument[]>> DocumentsAsync(string trip)
    {
        await WaitForReconnect(trip);
        var generation = AuthorizationGeneration;
        var sessionSequence = Interlocked.Read(ref latestSessionRequest);
        var result = await GetAsync<TravelDocuments>($"api/v1/trips/{Uri.EscapeDataString(trip)}/documents");
        if (await SessionReplaced(generation, false)) return SuppressedDocuments();
        if (result.Status is 403 or 404 && !CurrentSession(sessionSequence))
            return await RevalidatedDocuments(trip, result, generation, result.Status);
        if (result.Status == 403) NotifyTripAccessDenied(trip, 403, generation);
        if (result.Status == 403 && ReconnectWaitAsync(trip) is null)
            return await DocumentDenial(result, trip, generation, 403, sessionSequence);
        if (result.Status is 403 or 404 && await DelayedDenial(trip, result.Status, authorization: generation) is { } direct)
        {
            if (direct.Status is 401 or 403 or 404) return await DocumentDenial(result, trip, generation, direct.Status, Interlocked.Read(ref latestSessionRequest));
            if (direct.IsSuccess) return result.Status == 403 ? SuppressedDocuments() : new(result.Status, null, result.Error, AccessVerified: true);
            return new(direct.Status, null, direct.Error);
        }
        if (result.Status == 401) return await DocumentDenial(result, trip, generation, result.Status, sessionSequence);
        if (result.Status is not (403 or 404)) return new(result.Status, result.Value?.Documents, result.Error);
        sessionSequence = Interlocked.Read(ref latestSessionRequest);
        var access = await TripAsync(trip, false);
        if (await SessionReplaced(generation, false)) return SuppressedDocuments();
        if (access.Status is 403 or 404 && !CurrentSession(sessionSequence))
            return await RevalidatedDocuments(trip, result, generation, access.Status);
        if (access.Status is 403 or 404) NotifyTripAccessDenied(trip, access.Status, generation);
        if (access.Status is 403 or 404 && await DelayedDenial(trip, access.Status, authorization: generation) is { } refreshed)
        {
            if (refreshed.IsSuccess) { TripAccessRestored?.Invoke(trip); return result.Status == 403 ? SuppressedDocuments() : new(result.Status, null, result.Error, AccessVerified: true); }
            if (refreshed.Status is not (401 or 403 or 404)) return new(refreshed.Status, null, refreshed.Error);
            access = refreshed;
            sessionSequence = Interlocked.Read(ref latestSessionRequest);
        }
        if (access.Status is 401 or 403 or 404) return await DocumentDenial(result, trip, generation, access.Status, sessionSequence);
        if (result.Status == 403) return await DocumentDenial(result, trip, generation, 403, sessionSequence);
        if (access.IsSuccess) TripAccessRestored?.Invoke(trip);
        return new(result.Status, result.Value?.Documents, result.Error, AccessVerified: access.IsSuccess);
    }

    private async Task<ApiResult<TravelDocument[]>> RevalidatedDocuments(string trip, ApiResult<TravelDocuments> result, int generation, int status)
    {
        NotifyTripAccessDenied(trip, status, generation);
        var sessionSequence = Interlocked.Read(ref latestSessionRequest);
        if (await DelayedDenial(trip, 404, authorization: generation, sessionSequence: sessionSequence) is { } direct)
        {
            if (direct.Status is 401 or 403 or 404) return await DocumentDenial(result, trip, generation, direct.Status, sessionSequence);
            if (direct.IsSuccess) { TripAccessRestored?.Invoke(trip); return result.Status == 403 ? SuppressedDocuments() : new(result.Status, null, result.Error, AccessVerified: true); }
            return new(direct.Status, null, direct.Error);
        }
        var parent = await TripAsync(trip, false);
        if (parent.Status is 401 or 403 or 404) return await DocumentDenial(result, trip, generation, parent.Status, sessionSequence);
        if (parent.IsSuccess) TripAccessRestored?.Invoke(trip);
        return parent.IsSuccess ? result.Status == 403 ? SuppressedDocuments() : new(result.Status, null, result.Error, AccessVerified: true) : new(parent.Status, null, parent.Error);
    }

    private async Task<ApiResult<TravelDocument[]>> DocumentDenial(ApiResult<TravelDocuments> result, string trip, int generation, int access, long sessionSequence)
    {
        if (await SessionReplaced(generation, false, sessionSequence))
        {
            if (access != 401) return SuppressedDocuments();
            await WaitForReconnect(trip);
            var session = await SessionAsync(false);
            if (session.Status != 401)
            {
                if (!session.IsSuccess) { TripAccessDenied?.Invoke(trip, 401); return new(401, null, result.Error, 401); }
                return SuppressedDocuments();
            }
            sessionSequence = Interlocked.Read(ref latestSessionRequest);
        }
        var clearedPrivate = false;
        if (access == 401)
        {
            if (!await ClearPrivateCore(generation, sessionSequence)) return SuppressedDocuments();
            clearedPrivate = true;
        }
        else if (access is 403 or 404) await ForgetTripAsync(trip, generation);
        if (await SessionReplaced(generation, clearedPrivate, clearedPrivate ? null : sessionSequence)) return SuppressedDocuments();
        return new(result.Status, result.Value?.Documents, result.Error, access, clearedPrivate ? "revoked" : null);
    }

    private static ApiResult<TravelDocument[]> SuppressedDocuments() => new(0, null, null);

    private async Task<bool> SessionReplaced(int generation, bool clearedPrivate, long? sessionSequence = null)
    {
        await authorizationGate.WaitAsync();
        try
        {
            if (clearedPrivate && observedUser is not null) return true;
            if (sessionSequence is not null && !CurrentSession(sessionSequence.Value)) return true;
            var current = AuthorizationGeneration;
            return clearedPrivate ? current != generation + 1 : current != generation;
        }
        finally { authorizationGate.Release(); }
    }
    private async Task<bool> ConfirmedSessionDenial(int authorization)
    {
        var sequence = NewSessionRequest();
        var session = await SendAsync<SessionInfo>(HttpMethod.Get, "api/v1/auth/session", sessionSequence: sequence);
        if (authorization != AuthorizationGeneration || session.Code == "stale") return false;
        if (session.Status != 401 && !(session.IsSuccess && session.Value?.UserId is null)) return false;
        var cleared = await ClearPrivateCore(authorization, sequence);
        if (cleared && authorization + 1 == AuthorizationGeneration) NotifySessionRevoked();
        return cleared;
    }
    public string DocumentUrl(string trip, string key) =>
        new Uri(http.BaseAddress ?? new Uri("https://travel.jamula.net"), $"api/v1/trips/{Uri.EscapeDataString(trip)}/documents/{Uri.EscapeDataString(key)}").AbsoluteUri;
    public Task<ApiResult<ArchiveEntries>> ArchiveMemoriesAsync(string trip, bool archived) =>
        ArchiveEntriesAsync(trip, (archived ? "archive/" : "") + "memories");
    public Task<ApiResult<ArchiveEntries>> ArchiveLessonsAsync(string trip, bool archived) =>
        ArchiveEntriesAsync(trip, (archived ? "archive/" : "") + "lessons");
    private Task<ApiResult<ArchiveEntries>> ArchiveEntriesAsync(string trip, string path) =>
        GetAsync<ArchiveEntries>($"api/v1/trips/{Uri.EscapeDataString(trip)}/{path}");
    public async Task<ApiResult<CollaborationMessages>> MessagesAsync(string trip, bool clearDenied = true)
    {
        var result = await GetAsync<CollaborationMessages>($"api/v1/trips/{Uri.EscapeDataString(trip)}/messages");
        if (clearDenied) await ClearDeniedAsync(trip, result.Status);
        return result;
    }
    public Task<ApiResult<TripReadiness>> ReadinessAsync(string trip) =>
        ReconnectWait(trip) is { } gate ? ReadinessAfterReconnect(trip, gate, readinessGeneration, readinessInvalidation.Token) : ReadinessRequest(trip);
    private async Task<ApiResult<TripReadiness>> ReadinessAfterReconnect(string trip, Task gate, int generation, CancellationToken token)
    {
        try { await gate.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(0, null, null); }
        await WaitForReconnect(trip, token);
        if (token.IsCancellationRequested || generation != readinessGeneration) return new(0, null, null);
        return await ReadinessRequest(trip);
    }
    private Task<ApiResult<TripReadiness>> ReadinessRequest(string trip)
    {
        if (readinessRequest is { IsCompleted: false } && readinessTrip == trip) return readinessRequest;
        readinessTrip = trip;
        readinessCancellation?.Cancel();
        readinessCancellation?.Dispose();
        readinessCancellation = new();
        var pending = ReadinessCore(trip, readinessCancellation.Token, readinessGeneration);
        readinessRequest = pending;
        return pending;
    }

    public void InvalidateReadiness()
    {
        readinessGeneration++;
        readinessInvalidation.Cancel();
        readinessInvalidation.Dispose();
        readinessInvalidation = new();
        readinessCancellation?.Cancel();
        readinessCancellation?.Dispose();
        readinessCancellation = null;
        readinessRequest = null;
    }

    private async Task<ApiResult<TripReadiness>> ReadinessCore(string trip, CancellationToken token, int generation)
    {
        var authorization = AuthorizationGeneration;
        var sessionSequence = Interlocked.Read(ref latestSessionRequest);
        var result = await SendAsync<TripReadiness>(HttpMethod.Get, $"api/v1/trips/{Uri.EscapeDataString(trip)}/readiness", token: token);
        if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
        if (!CurrentSession(sessionSequence))
        {
            if (result.Status == 401)
            {
                TripAccessDenied?.Invoke(trip, 401);
                var reconnect = ReconnectSequence(trip);
                await WaitForReconnect(trip, token);
                if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
                var session = await SessionAsync(false);
                if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
                if (session.Status == 401) return await ReadinessRevoked(result, authorization, Interlocked.Read(ref latestSessionRequest));
                if (session.IsSuccess && reconnect == ReconnectSequence(trip)) TripAccessRestored?.Invoke(trip);
                return session.IsSuccess ? new(0, null, null) : new(401, null, result.Error, 401);
            }
            if (result.Status is 403 or 404)
            {
                NotifyTripAccessDenied(trip, result.Status, authorization);
                sessionSequence = Interlocked.Read(ref latestSessionRequest);
                if (await DelayedDenial(trip, result.Status, token, authorization, sessionSequence) is { } stale)
                {
                    if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
                    if (stale.Status == 401) return await ReadinessRevoked(result, authorization, sessionSequence);
                    if (stale.Status is 403 or 404)
                    {
                        if (!CurrentSession(sessionSequence)) return new(0, null, null);
                        await ForgetTripAsync(trip, authorization, current: () => ReadinessCurrent(token, generation, authorization));
                        return new(result.Status, null, result.Error, stale.Status);
                    }
                    return stale.IsSuccess ? await FreshReadiness(trip) : new(stale.Status, null, stale.Error);
                }
                if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
                sessionSequence = Interlocked.Read(ref latestSessionRequest);
                var parent = await RecheckTripAccess(trip, token);
                if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
                if (parent.Code == "stale") return new(0, null, null);
                if (parent.Status == 401) return await ReadinessRevoked(result, authorization, sessionSequence);
                if (parent.Status is 403 or 404)
                {
                    await ForgetTripAsync(trip, authorization, current: () => ReadinessCurrent(token, generation, authorization));
                    return new(result.Status, null, result.Error, parent.Status);
                }
                return parent.IsSuccess ? await FreshReadiness(trip) : new(parent.Status, null, parent.Error);
            }
            if (result.IsSuccess) return await FreshReadiness(trip);
            return new(0, null, null);
        }
        if (result.Status == 403) NotifyTripAccessDenied(trip, 403, authorization);
        if (result.Status is 403 or 404 && await DelayedDenial(trip, result.Status, token, authorization, sessionSequence) is { } direct)
        {
            if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
            if (direct.Status == 401) return await ReadinessRevoked(result, authorization, sessionSequence);
            if (direct.Status is 403 or 404)
            {
                NotifyTripAccessDenied(trip, direct.Status, authorization);
                await ForgetTripAsync(trip, authorization, current: () => ReadinessCurrent(token, generation, authorization));
                return new(result.Status, null, result.Error, direct.Status);
            }
            if (direct.IsSuccess) return result.Status == 403 ? new(0, null, null) : result with { AccessVerified = true };
            if (direct.Status == 0) return new(0, null, null);
            return new(direct.Status, null, direct.Error);
        }
        if (!ReadinessCurrent(token, generation, authorization) || !CurrentSession(sessionSequence)) return new(0, null, null);
        if (result.Status == 401)
        {
            return await ReadinessRevoked(result, authorization, sessionSequence);
        }
        if (result.Status == 403) return new(result.Status, result.Value, result.Error, 403);
        if (result.Status == 404)
        {
            sessionSequence = Interlocked.Read(ref latestSessionRequest);
            var access = await RecheckTripAccess(trip, token);
            if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
            if (access.Code == "stale") return new(0, null, null);
            var parentSessionChanged = false;
            if (access.Status is 403 or 404 && !CurrentSession(sessionSequence))
            {
                parentSessionChanged = true;
                NotifyTripAccessDenied(trip, access.Status, authorization);
                sessionSequence = Interlocked.Read(ref latestSessionRequest);
                if (await DelayedDenial(trip, access.Status, token, authorization, sessionSequence) is { } stale) access = stale;
                else access = await RecheckTripAccess(trip, token);
            }
            if (access.Code == "stale") return new(0, null, null);
            if (access.Status is 403 or 404) NotifyTripAccessDenied(trip, access.Status, authorization);
            if (access.Status is 403 or 404 && await DelayedDenial(trip, access.Status, token, authorization, sessionSequence) is { } refreshed)
            {
                access = refreshed;
            }
            if (!ReadinessCurrent(token, generation, authorization)) return new(0, null, null);
            if (access.Status == 401) return await ReadinessRevoked(result, authorization, sessionSequence);
            if (access.Status == 403 && result.Status == 404 && !parentSessionChanged) return result with { AccessStatus = null, AccessVerified = false };
            if (access.Status is 403 or 404)
            {
                await ForgetTripAsync(trip, authorization, current: () => ReadinessCurrent(token, generation, authorization));
                return new(result.Status, result.Value, result.Error, access.Status);
            }
            return result with { AccessVerified = access.IsSuccess };
        }
        return result;
    }
    private bool ReadinessCurrent(CancellationToken token, int generation, int authorization) =>
        !token.IsCancellationRequested && generation == readinessGeneration && authorization == AuthorizationGeneration;
    private Task<ApiResult<TripReadiness>> FreshReadiness(string trip)
    {
        if (readinessRequest is { IsCompleted: false }) readinessRequest = null;
        return ReadinessAsync(trip);
    }
    private async Task<ApiResult<TripReadiness>> ReadinessRevoked(ApiResult<TripReadiness> result, int authorization, long sessionSequence)
    {
        if (!await ClearPrivateCore(authorization, sessionSequence)) return new(0, null, null);
        return new(result.Status, result.Value, result.Error, 401, "revoked");
    }
    public Task<ApiResult<CollaborationMessageView>> MessageAsync(string trip, string kind, string body, string key) => MessageAsync(trip, kind, body, key, null);
    private Task<ApiResult<CollaborationMessageView>> MessageAsync(string trip, string kind, string body, string key, Action? dispatched) =>
        SendAsync<CollaborationMessageView>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/messages", new { kind, body, idempotencyKey = key }, dispatched: dispatched);
    public Task<ApiResult<CollaborationMessageView>> EditMessageAsync(string trip, string message, string body, long revision, string key) => EditMessageAsync(trip, message, body, revision, key, null);
    private Task<ApiResult<CollaborationMessageView>> EditMessageAsync(string trip, string message, string body, long revision, string key, Action? dispatched) =>
        SendAsync<CollaborationMessageView>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/messages/{Uri.EscapeDataString(message)}", new { body, revision, idempotencyKey = key }, dispatched: dispatched);
    public Task<ApiResult<TripSummary>> EditTripAsync(string trip, string title, long revision, string key) => EditTripAsync(trip, title, revision, key, null);
    private Task<ApiResult<TripSummary>> EditTripAsync(string trip, string title, long revision, string key, Action? dispatched) =>
        SendAsync<TripSummary>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/collaboration", new { title, revision, idempotencyKey = key }, dispatched: dispatched);
    public async Task<ApiResult<CollaborationHistory>> HistoryAsync(string trip, bool clearDenied = true)
    {
        var result = await GetAsync<CollaborationHistory>($"api/v1/trips/{Uri.EscapeDataString(trip)}/history");
        if (clearDenied) await ClearDeniedAsync(trip, result.Status);
        return result;
    }
    public async Task<ApiResult<CollaborationConflicts>> ConflictsAsync(string trip, bool clearDenied = true)
    {
        var result = await GetAsync<CollaborationConflicts>($"api/v1/trips/{Uri.EscapeDataString(trip)}/conflicts");
        if (clearDenied) await ClearDeniedAsync(trip, result.Status);
        return result;
    }
    public Task<ApiResult<ImportCapability>> ImportCapabilityAsync(string trip) =>
        GetAsync<ImportCapability>($"api/v1/trips/{Uri.EscapeDataString(trip)}/imports/capability");
    public Task<ApiResult<ImportDraft>> PreviewImportAsync(string trip) =>
        SendAsync<ImportDraft>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/imports/preview", new { fixture = "SG-TEST" });
    public Task<ApiResult<ImportDraft>> PreviewCalendarImportAsync(string trip, string content) =>
        SendAsync<ImportDraft>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/imports/preview", new { source = "icalendar", content });
    public Task<ApiResult<ImportDraft>> ConfirmImportAsync(string trip, string draft, long revision, ImportSelection[] selections) =>
        SendAsync<ImportDraft>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/imports/{Uri.EscapeDataString(draft)}/confirm", new { revision, selections });
    public Task<ApiResult<ImportDraft>> CommitImportAsync(string trip, string draft, long revision) =>
        SendAsync<ImportDraft>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/imports/{Uri.EscapeDataString(draft)}/commit", new { revision });
    public Task<ApiResult<ExternalIdentities>> IdentitiesAsync() => GetAsync<ExternalIdentities>("api/v1/auth/external-identities");
    public Task<ApiResult<ExternalIdentityLinkResult>> LinkIdentityAsync(string provider, string proof) =>
        SendAsync<ExternalIdentityLinkResult>(HttpMethod.Post, "api/v1/auth/external-identities/link", new { provider, proof });
    public Task<ApiResult<ExternalIdentityLinkResult>> UnlinkIdentityAsync(string provider) =>
        SendAsync<ExternalIdentityLinkResult>(HttpMethod.Delete, $"api/v1/auth/external-identities/{Uri.EscapeDataString(provider)}");
    public Task<ApiResult<OidcAvailability>> OidcAsync() => GetAsync<OidcAvailability>("api/v1/auth/oidc");
    public Task<ApiResult<OidcStart>> LinkOidcAsync() => SendAsync<OidcStart>(HttpMethod.Post, "api/v1/auth/oidc/link");
    public Task<ApiResult<OidcStart>> LinkOidcAsync(string provider) => SendAsync<OidcStart>(HttpMethod.Post, "api/v1/auth/oidc/link/" + Uri.EscapeDataString(provider));
    public async Task<ApiResult<OidcCompletion>> CompleteOidcAsync(string provider, string flow)
    {
        var result = await SendAsync<OidcCompletion>(HttpMethod.Post, "api/v1/auth/oidc/complete/" + Uri.EscapeDataString(provider) + "?flow=" + Uri.EscapeDataString(flow));
        return result.Status == 409 ? new(result.Status, new("conflict"), result.Error) : result;
    }
    public Task<ApiResult<McpGrant>> GrantMcpAsync(string trip, string scope) =>
        SendAsync<McpGrant>(HttpMethod.Post, "api/v1/mcp/authorizations", new { tripId = trip, scope, expiresInSeconds = 3600 });
    public Task<ApiResult<McpRevocation>> RevokeMcpAsync(string id) =>
        SendAsync<McpRevocation>(HttpMethod.Delete, $"api/v1/mcp/authorizations/{Uri.EscapeDataString(id)}");

    public async Task<ApiResult<OfflineItinerary>> ItineraryAsync(string trip, bool clearDenied = true)
    {
        var result = await ItineraryDetailsAsync(trip, clearDenied);
        if (result.Status == 0)
        {
            var cached = await PrivateAsync<OfflineItinerary?>("itinerary", trip);
            return cached is null ? new(result.Status, null, result.Error) : new(200, cached, null);
        }
        return new(result.Status, result.Value is null ? null : SafeItinerary(trip, result.Value), result.Error);
    }
    public async Task<ApiResult<ItineraryResult>> ItineraryDetailsAsync(string trip, bool clearDenied = true)
    {
        var result = await GetAsync<ItineraryResult>($"api/v1/trips/{Uri.EscapeDataString(trip)}/itinerary");
        if (clearDenied) await ClearDeniedAsync(trip, result.Status);
        return result;
    }
    public static OfflineItinerary SafeItinerary(string trip, ItineraryResult result) => new(trip, result.Itinerary.Select(item =>
        new OfflineEntry(item.Title, item.Kind, item.Status, item.Day, item.Position)).ToArray());
    public Task<ApiResult<ItineraryEntry>> CreateItineraryAsync(string trip, object body) =>
        SendAsync<ItineraryEntry>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/itinerary", body);
    public Task<ApiResult<ItineraryEntry>> EditItineraryAsync(string trip, string entry, object body) =>
        SendAsync<ItineraryEntry>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/itinerary/{Uri.EscapeDataString(entry)}", body);
    public async Task<ApiResult<bool>> OptInAsync(string user, string trip, bool clearDenied = true, int? generation = null)
    {
        var authorization = generation ?? AuthorizationGeneration;
        var tripGeneration = tripWrites.GetValueOrDefault(trip);
        await authorizationGate.WaitAsync();
        try
        {
            if (!Authorized(user, authorization)) return new(401, false, "A valid session is required.");
        }
        finally { authorizationGate.Release(); }
        var result = await ItineraryAsync(trip, false);
        if (!result.IsSuccess || result.Value is null)
        {
            if (clearDenied) await ClearDeniedAsync(trip, result.Status);
            return new(result.Status, false, result.Error);
        }
        if (js is null) return new(0, false, "Offline storage is unavailable.");
        await authorizationGate.WaitAsync();
        try
        {
            if (!Authorized(user, authorization) || tripGeneration != tripWrites.GetValueOrDefault(trip)) return new(401, false, "A valid session is required.");
            await PrivateAsync<object?>("saveItinerary", user, trip, result.Value.Entries);
            var saved = await PrivateAsync<OfflineItinerary?>("itinerary", trip) is not null;
            return new(200, saved, saved ? null : "Offline storage is unavailable.");
        }
        finally { authorizationGate.Release(); }
    }
    public async Task<bool> ForgetTripAsync(string trip, int? generation = null, string? user = null, bool explicitRemoval = false, Func<bool>? current = null)
    {
        var authorization = generation ?? AuthorizationGeneration;
        var reconnect = ReconnectSequence(trip);
        var active = ReconnectOperationAsync(trip) is not null;
        if (!explicitRemoval && active && ReconnectWaitAsync(trip) is { } ready) await ready;
        await authorizationGate.WaitAsync();
        try
        {
            if (authorization != AuthorizationGeneration || user is not null && observedUser != user || current?.Invoke() == false) return false;
            if (explicitRemoval)
            {
                if (ReconnectOperationAsync(trip) is not null) SupersedeReconnect(trip);
            }
            else if (reconnect != ReconnectSequence(trip) || !active && ReconnectOperationAsync(trip) is not null) return false;
            tripWrites.AddOrUpdate(trip, 1, (_, value) => value + 1);
            return explicitRemoval ? await PrivateAsync<bool>("forgetTrip", trip) : await PrivateAsync<bool>("forgetTrip", trip, reconnect);
        }
        finally { authorizationGate.Release(); }
    }
    private async Task ClearDeniedAsync(string trip, int status)
    {
        if (status == 401) await ClearPrivateAsync();
        else if (status == 404) await ForgetTripAsync(trip);
    }
    public Task<OfflineState?> OfflineStateKnownAsync(string trip) => PrivateAsync<OfflineState>("offlineState", trip);
    public async Task<OfflineState> OfflineStateAsync(string trip) => await OfflineStateKnownAsync(trip) ?? new OfflineState(false, 0, false);
    public Task<bool> ClearPrivateAsync(int? generation = null)
    {
        if (generation is not null && generation != AuthorizationGeneration) return Task.FromResult(false);
        // Page-owned cleanup must not supersede a concurrent session probe.
        var sequence = generation is null ? NewSessionRequest() : Interlocked.Read(ref latestSessionRequest);
        return ClearPrivateCore(generation, sequence);
    }
    private async Task<bool> ClearPrivateCore(int? generation, long? sessionSequence)
    {
        await authorizationGate.WaitAsync();
        try
        {
            if (generation is not null && generation != AuthorizationGeneration ||
                sessionSequence is not null && !CurrentSession(sessionSequence.Value)) return false;
            Interlocked.Increment(ref authorizationGeneration);
            csrfToken = null;
            observedUser = null;
            sessionDenied = true;
            await PrivateAsync<object?>("clearPrivate");
            return true;
        }
        finally { authorizationGate.Release(); }
    }
    private async Task<bool> Enqueue(string user, string trip, string key, string operation, object payload, int? generation)
    {
        if (js is null) return false;
        var authorization = generation ?? AuthorizationGeneration;
        var tripGeneration = tripWrites.GetValueOrDefault(trip);
        await authorizationGate.WaitAsync();
        try
        {
            if (!Authorized(user, authorization) || tripGeneration != tripWrites.GetValueOrDefault(trip)) return false;
            return !await PrivateAsync<bool>("enqueue", user, trip, key, operation, payload);
        }
        finally { authorizationGate.Release(); }
    }
    public Task<bool> QueueMessageAsync(string user, string trip, string kind, string body, string key, int? generation = null) =>
        Enqueue(user, trip, key, "message", new { kind, body }, generation);
    public Task<bool> QueueTripEditAsync(string user, string trip, string title, long revision, string key, int? generation = null) =>
        Enqueue(user, trip, key, "trip.edit", new { title, revision }, generation);
    public Task<bool> QueueMessageEditAsync(string user, string trip, string message, string body, long revision, string key, int? generation = null) =>
        Enqueue(user, trip, key, "message.edit", new { message, body, revision }, generation);
    public async Task DiscardAsync(string user, string trip, string key) => await PrivateAsync<object?>("dequeue", user, trip, key);
    public long BeginReconnect(string trip, long? sequence = null)
    {
        lock (reconnectGate)
        {
            if (reconnect is { } previous) { previous.Ready.TrySetResult(); reconnectReplays.TryRemove(previous.Sequence, out _); if (reconnectOperations.TryRemove(previous.Sequence, out var prior)) prior.TrySetResult(); }
            var id = sequence ?? ++reconnectSequence;
            reconnectSequence = Math.Max(reconnectSequence, id);
            reconnectTrips[trip] = id;
            reconnect = (trip, id, new(TaskCreationOptions.RunContinuationsAsynchronously));
            reconnectOperations[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return id;
        }
    }
    public void EndReconnect(string trip, long sequence)
    {
        lock (reconnectGate)
        {
            if (reconnect is not { } current || current.Trip != trip || current.Sequence != sequence) return;
            current.Ready.TrySetResult();
            reconnect = null;
            reconnectReplays.TryRemove(sequence, out _);
            if (reconnectOperations.TryRemove(sequence, out var operation)) operation.TrySetResult();
        }
    }
    public Task? ReconnectOperationAsync(string trip)
    {
        lock (reconnectGate)
            return reconnect is { } current && current.Trip == trip && reconnectOperations.TryGetValue(current.Sequence, out var operation) ? operation.Task : null;
    }
    public Task? ReconnectReplayAsync(string trip)
    {
        lock (reconnectGate)
            return reconnect is { } current && current.Trip == trip && reconnectReplays.TryGetValue(current.Sequence, out var task) ? task : null;
    }
    public Task? ReconnectWaitAsync(string trip) => ReconnectWait(trip);
    public long ReconnectSequence(string trip) => reconnectTrips.GetValueOrDefault(trip);
    public void TrackReconnectReplay(string trip, long sequence, Task replay) => reconnectReplays[sequence] = replay;
    public void SupersedeReconnect(string trip)
    {
        lock (reconnectGate)
        {
            if (reconnect is not { } current || current.Trip != trip) return;
            current.Ready.TrySetResult();
            reconnect = null;
            reconnectReplays.TryRemove(current.Sequence, out _);
            if (reconnectOperations.TryRemove(current.Sequence, out var operation)) operation.TrySetResult();
        }
    }
    private void ReleaseReconnect(string trip)
    {
        lock (reconnectGate)
        {
            if (reconnect is { } current && current.Trip == trip) current.Ready.TrySetResult();
        }
    }
    private async Task<bool> WaitForReconnect(string trip, CancellationToken token = default)
    {
        var waited = false;
        while (!token.IsCancellationRequested && ReconnectWait(trip) is { } pending)
        {
            waited = true;
            ReconnectWaitEntered?.Invoke(trip);
            try { await pending.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return waited; }
        }
        return waited;
    }
    private async Task<ApiResult<TripSummary>> RecheckTripAccess(string trip, CancellationToken token = default)
    {
        var sessionRetried = false;
        while (true)
        {
            var session = Interlocked.Read(ref latestSessionRequest);
            var reconnect = ReconnectSequence(trip);
            var authorization = AuthorizationGeneration;
            var access = await SendAsync<TripSummary>(HttpMethod.Get, $"api/v1/trips/{Uri.EscapeDataString(trip)}", token: token);
            if (token.IsCancellationRequested) return new(0, null, null, Code: "stale");
            if (access.Status is 401 or 403 or 404)
            {
                if (reconnect != ReconnectSequence(trip) || ReconnectWaitAsync(trip) is not null)
                {
                    if (ReconnectWaitAsync(trip) is { } gate)
                    {
                        try { await gate.WaitAsync(token); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(0, null, null, Code: "stale"); }
                    }
                    continue;
                }
                if (!CurrentSession(session))
                {
                    if (authorization == AuthorizationGeneration && !sessionRetried) { sessionRetried = true; continue; }
                    return new(0, null, null, Code: "stale");
                }
            }
            return access;
        }
    }
    public async Task<ApiResult<TripSummary>?> DelayedDenial(string trip, int status, CancellationToken token = default, int? authorization = null, long? sessionSequence = null)
    {
        if (status is not (403 or 404) || token.IsCancellationRequested) return null;
        var pending = ReconnectWait(trip);
        if (pending is null) return null;
        sessionSequence ??= Interlocked.Read(ref latestSessionRequest);
        if (status == 404)
        {
            var probe = SendAsync<TripSummary>(HttpMethod.Get, $"api/v1/trips/{Uri.EscapeDataString(trip)}", token: token);
            _ = probe.ContinueWith(task =>
            {
                if (!token.IsCancellationRequested && CurrentSession(sessionSequence.Value) && task.IsCompletedSuccessfully && task.Result.Status is 401 or 403 or 404 && ReconnectWait(trip) == pending)
                    NotifyTripAccessDenied(trip, task.Result.Status, authorization);
            }, TaskContinuationOptions.ExecuteSynchronously);
        }
        await WaitForReconnect(trip, token);
        if (token.IsCancellationRequested) return null;
        var access = await SendAsync<TripSummary>(HttpMethod.Get, $"api/v1/trips/{Uri.EscapeDataString(trip)}", token: token);
        while (access.Status is 401 or 403 or 404 && await WaitForReconnect(trip, token))
        {
            if (token.IsCancellationRequested) return null;
            access = await SendAsync<TripSummary>(HttpMethod.Get, $"api/v1/trips/{Uri.EscapeDataString(trip)}", token: token);
        }
        if (!CurrentSession(sessionSequence.Value)) return new(0, null, null);
        if (access.Status is 403 or 404) NotifyTripAccessDenied(trip, access.Status, authorization);
        if (access.IsSuccess && (authorization is null || authorization == AuthorizationGeneration)) TripAccessRestored?.Invoke(trip);
        return access;
    }
    private Task? ReconnectWait(string trip)
    {
        lock (reconnectGate)
            return reconnect is { } current && current.Trip == trip && !current.Ready.Task.IsCompleted ? current.Ready.Task : null;
    }
    private void ReconnectReady(string trip, Func<bool>? current)
    {
        if (current?.Invoke() != true) return;
        long? sequence;
        lock (reconnectGate) sequence = reconnect is { } active && active.Trip == trip ? active.Sequence : null;
        if (sequence is null) return;
        ReleaseReconnect(trip);
        _ = PrivateAsync<object?>("reconnectReadinessReady", trip, sequence);
    }
    public async Task<int> ReplayAsync(string user, string trip, bool clearDenied = true, Func<bool>? current = null)
    {
        bool CurrentReplay() => current?.Invoke() != false && (current is not null || ReconnectOperationAsync(trip) is null);
        if (js is null || !CurrentReplay()) return 0;
        if (current is null && ReconnectOperationAsync(trip) is not null) return 0;
        var start = Stopwatch.GetTimestamp();
        var queue = await PrivateAsync<QueuedMutation[]>("queue", user, trip);
        if (queue is null) return ReplayResult(-1, start);
        if (current is null && !CurrentReplay()) return ReplayResult(0, start);
        if (!queue.Any(mutation => mutation.Operation is "message" or "trip.edit" or "message.edit")) ReconnectReady(trip, current);
        var done = 0;
        foreach (var mutation in queue)
        {
            if (!CurrentReplay()) return ReplayResult(0, start);
            var reconnect = ReconnectSequence(trip);
            if (observedUser is null && !sessionDenied)
            {
                var session = await SessionAsync(false);
                if (session.Status == 401) return ReplayResult(401, start);
                if (session.Value?.UserId != user) return ReplayResult(401, start);
            }
            var authorization = AuthorizationGeneration;
            if (!CurrentReplay()) return ReplayResult(0, start);
            if (!await ReplayAuthorized(user, authorization)) return ReplayResult(401, start);
            if (!CurrentReplay()) return ReplayResult(0, start);
            if (mutation.Conflict) { ReconnectReady(trip, current); return ReplayResult(409, start); }
            var operation = mutation.Operation switch { "message" => "message", "trip.edit" => "trip.edit", "message.edit" => "message.edit", _ => null };
            if (operation is null) { if (!await ReplayPrivate(user, trip, mutation.Key, authorization, "dequeue", reconnect)) return ReplayResult(ReplayPrivateStatus(trip, reconnect), start); continue; }
            Action? dispatched = current is null ? null : () => ReconnectReady(trip, current);
            var result = operation switch
            {
                "message" => Outcome(await MessageAsync(trip, mutation.Payload.GetProperty("kind").GetString()!, mutation.Payload.GetProperty("body").GetString()!, mutation.Key, dispatched)),
                "trip.edit" => Outcome(await EditTripAsync(trip, mutation.Payload.GetProperty("title").GetString()!, mutation.Payload.GetProperty("revision").GetInt64(), mutation.Key, dispatched)),
                _ => Outcome(await EditMessageAsync(trip, mutation.Payload.GetProperty("message").GetString()!, mutation.Payload.GetProperty("body").GetString()!, mutation.Payload.GetProperty("revision").GetInt64(), mutation.Key, dispatched))
            };
            if (!await ReplayAuthorized(user, authorization)) return ReplayResult(401, start);
            if (result.Status is >= 200 and < 300)
            {
                if (!await ReplayPrivate(user, trip, mutation.Key, authorization, "dequeue", reconnect)) return ReplayResult(ReplayPrivateStatus(trip, reconnect), start);
                done++; continue;
            }
            if (result.Status == 409)
            {
                if (!await ReplayPrivate(user, trip, mutation.Key, authorization, "markConflict", reconnect)) return ReplayResult(ReplayPrivateStatus(trip, reconnect), start);
                return ReplayResult(409, start);
            }
            if (result.Status is 401 or 403 or 404)
            {
                if (result.Status == 403)
                {
                    if (!CurrentReplay()) return ReplayResult(0, start);
                    if (!await ReplayPrivate(user, trip, null, authorization, "clearQueue", reconnect))
                        return ReplayResult(ReplayPrivateStatus(trip, reconnect), start);
                }
                else if (result.Status == 404 && operation == "message.edit")
                {
                    var parent = await TripAsync(trip, false);
                    if (!await ReplayAuthorized(user, authorization)) return ReplayResult(401, start);
                    if (parent.IsSuccess)
                    {
                        if (!await ReplayPrivate(user, trip, mutation.Key, authorization, "dequeue", reconnect)) return ReplayResult(ReplayPrivateStatus(trip, reconnect), start);
                        return ReplayResult(410, start);
                    }
                    if (clearDenied) await ReplayDenied(trip, parent.Status, authorization);
                    return ReplayResult(parent.Status, start);
                }
                else if (clearDenied) await ReplayDenied(trip, result.Status, authorization);
                return ReplayResult(result.Status, start);
            }
            return ReplayResult(result.Status, start);
        }
        return done > 0 ? ReplayResult(200, start) : 0;
    }
    private static (int Status, string? Error) Outcome<T>(ApiResult<T> result) => (result.Status, result.Error);
    private int ReplayPrivateStatus(string trip, long reconnect) =>
        reconnect != 0 ? reconnect != ReconnectSequence(trip) ? 0 : 401 : ReconnectOperationAsync(trip) is not null ? 0 : 401;
    private async Task<bool> ReplayAuthorized(string user, int authorization)
    {
        await authorizationGate.WaitAsync();
        try { return observedUser == user && Authorized(user, authorization); }
        finally { authorizationGate.Release(); }
    }
    private async Task<bool> ReplayPrivate(string user, string trip, string? key, int authorization, string operation, long reconnect)
    {
        await authorizationGate.WaitAsync();
        try
        {
            if (!Authorized(user, authorization) || observedUser != user) return false;
            if (reconnect != 0 ? reconnect != ReconnectSequence(trip) : ReconnectOperationAsync(trip) is not null) return false;
            if (key is null) await PrivateAsync<object?>(operation, user, trip, reconnect);
            else await PrivateAsync<object?>(operation, user, trip, key, reconnect);
            return true;
        }
        finally { authorizationGate.Release(); }
    }
    private async Task ReplayDenied(string trip, int status, int authorization)
    {
        if (status == 401) await ClearPrivateAsync(authorization);
        else if (status == 404) await ForgetTripAsync(trip, authorization);
    }
    private int ReplayResult(int status, long start)
    {
        if (js is not null)
            _ = js.InvokeVoidAsync("Travel.measure", "offline_replay", status is >= 200 and < 300 ? "success" : status == 409 ? "conflict" :
                status == 401 ? "unauthorized" : status == 404 ? "not_found" : "failure", Stopwatch.GetElapsedTime(start).TotalMilliseconds)
                .AsTask().ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        return status;
    }
    private async Task<T?> PrivateAsync<T>(string method, params object?[] args)
    {
        if (js is null) return default;
        try { return await js.InvokeAsync<T>($"Travel.{method}", args); }
        catch (JSException) { return default; }
    }

    private Task<ApiResult<T>> GetAsync<T>(string path) => SendAsync<T>(HttpMethod.Get, path);

    private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, object? body = null, string? bootstrapSecret = null, CancellationToken token = default, long? sessionSequence = null, Action? dispatched = null)
    {
        if (method != HttpMethod.Get && csrfToken is null && path != "api/v1/auth/session")
        {
            var session = await SessionAsync(false);
            if (session.Value?.CsrfToken is not null) csrfToken = session.Value.CsrfToken;
        }
        using var request = new HttpRequestMessage(method, path);
        if (OperatingSystem.IsBrowser()) request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        request.Headers.Add("traceparent", $"00-{Guid.NewGuid():N}-{Guid.NewGuid().ToString("N")[..16]}-01");
        if (body is not null) request.Content = JsonContent.Create(body);
        if (method != HttpMethod.Get)
        {
            request.Headers.Add("X-Travel-Client", "pwa");
            request.Headers.Add("X-Requested-With", "TravelPwa");
            if (csrfToken is not null) request.Headers.Add("X-Travel-CSRF", csrfToken);
        }
        if (bootstrapSecret is not null) request.Headers.Add("X-Travel-Bootstrap-Key", bootstrapSecret);
        var start = Stopwatch.GetTimestamp();
        try
        {
            var pending = http.SendAsync(request, token);
            dispatched?.Invoke();
            using var response = await pending;
            if (response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NoContent) return Complete<T>(path, (int)response.StatusCode, default, null, start);
                try
                {
                    var value = await response.Content.ReadFromJsonAsync<T>(token);
                    if (value is SessionInfo session)
                    {
                        if (sessionSequence is not null && !CurrentSession(sessionSequence.Value)) return new(0, default, null);
                        if (session.UserId is { } user && !await SetUser(user, session.CsrfToken, sessionSequence)) return new(0, default, null);
                        else if (session.UserId is null) csrfToken = session.CsrfToken;
                    }
                    if (value is AccessResult access)
                    {
                        if (access.UserId is { } user) await SetUser(user, access.CsrfToken);
                        else csrfToken = access.CsrfToken;
                    }
                    if (path == "api/v1/auth/logout") csrfToken = null;
                    return Complete(path, (int)response.StatusCode, value, null, start);
                }
                catch (JsonException) { return Complete<T>(path, (int)response.StatusCode, default, "The service returned an unreadable response.", start); }
            }
            ErrorEnvelope? error = null;
            try { error = await response.Content.ReadFromJsonAsync<ErrorEnvelope>(new JsonSerializerOptions(JsonSerializerDefaults.Web), token); }
            catch (JsonException) { }
            return Complete<T>(path, (int)response.StatusCode, default, error?.Error?.Message ?? error?.Message ?? "The request could not be completed.", start, error?.Error?.Code);
        }
        catch (HttpRequestException)
        {
            return Complete<T>(path, 0, default, "Travel is unavailable. Please try again.", start);
        }
        catch (TaskCanceledException) when (!token.IsCancellationRequested)
        {
            return Complete<T>(path, 0, default, "Travel took too long to respond. Please try again.", start);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(0, default, null); }
    }

    private ApiResult<T> Complete<T>(string path, int status, T? value, string? error, long start, string? code = null)
    {
        if (js is not null)
        {
            var operation = path == "api/v1/auth/session" ? "session" :
                path.StartsWith("api/v1/auth/", StringComparison.Ordinal) ? "login" :
                path == "api/v1/trips" ? "trips" : path.Contains("/messages") || path.Contains("/collaboration") || path.Contains("/history") || path.Contains("/conflicts") ? "collaboration" : "trip";
            var outcome = status is >= 200 and < 300 ? "success" : status == 401 ? "unauthorized" : status == 404 ? "not_found" : status == 409 ? "conflict" : "failure";
            _ = js.InvokeVoidAsync("Travel.measure", operation, outcome, Stopwatch.GetElapsedTime(start).TotalMilliseconds).AsTask().ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        }
        return new(status, value, error, Code: code);
    }
}

public sealed record ApiResult<T>(int Status, T? Value, string? Error, int? AccessStatus = null, string? Code = null, bool AccessVerified = false)
{
    public bool IsSuccess => Status >= 200 && Status <= 299;
}

public sealed record SessionInfo(string? UserId, string? SessionId, bool IsOwner, string? CsrfToken)
{
    public bool Authenticated => UserId is not null;
}
public sealed record AccessResult(string? UserId, string? SessionId, string? CsrfToken, string? TripId, string? RecoveryToken);
public sealed record InviteResult(string? Token, string? TripId, string? Role);
public sealed record TripsResult(TripSummary[] Trips);
public sealed record TripSummary(string Id, string? Slug, string? Title, long? Revision, string? Role, string? ArchivedAt = null)
{
    public string? Name => Title ?? Slug;
}
public sealed record TripReadiness(string TripId, string? EntryRequirement, string? EntryStatus, string? EntryEligibility,
    string? SourceId, string? SourceReference, string? SourceUrl, string? SourceStatus, string? CheckedAt, string? SourceExpiresAt = null, string? SourceType = null,
    string? DisplayTimeZone = null, string? DietaryRequirement = null, string[]? SuitableOptions = null, string? DietaryStatus = null,
    string? DietaryEvidenceStatus = null, string? DietaryEligibility = null, string? DietarySourceId = null, string? DietarySourceReference = null,
    string? DietarySourceUrl = null, string? DietaryCheckedAt = null, string? TransferStatus = null, TransferBuffer[]? TransferBuffers = null, string? DietaryExpiresAt = null,
    bool DietaryStale = false, string? ServerTime = null, OfficialLink? OfficialLink = null);
public sealed record TravelDocuments(TravelDocument[] Documents);
public sealed record TravelDocument(string Id, string Key, string Title, string? MediaType, string? Status, string? SourceId,
    string? SourceReference, string? SourceStatus, string? SourceUrl, string? SourceCheckedAt = null, string? SourceExpiresAt = null, bool? ContentAvailable = null, string? SourceType = null,
    OfficialLink? OfficialLink = null);
public sealed record OfficialLink(string? Url, string? Status, bool Confirmed, string? Provenance);

public static class ReadinessEvidence
{
    public static string Label(string? status) => status switch
    {
        "confirmed" => "Confirmed", "suggested" => "Suggested", "optional" => "Optional",
        "conflicted" => "Conflicted", "stale" => "Stale", _ => "Unverified"
    };
    public static string DocumentStatus(TravelDocument document) => document.Status switch
    {
        "confirmed" => Freshness(document.SourceStatus, document.SourceExpiresAt) switch
        {
            "confirmed" => "confirmed", "stale" => "stale", "conflicted" => "conflicted", _ => "unverified"
        },
        "optional" => "optional", "conflicted" => "conflicted", _ => "unverified"
    };
    public static string Freshness(string? status, string? expiry) => status == "confirmed" && DateTimeOffset.TryParse(expiry, out var time) && time <= DateTimeOffset.UtcNow ? "stale" : status ?? "unverified";
    public static string EntryEligibility(TripReadiness readiness) => readiness.EntryEligibility == "confirmed" && Freshness(readiness.SourceStatus, readiness.SourceExpiresAt) == "confirmed" ? "confirmed" : "unverified";
    public static TripReadiness Normalize(TripReadiness readiness) => readiness with
    {
        SourceStatus = Freshness(readiness.SourceStatus, readiness.SourceExpiresAt), EntryEligibility = EntryEligibility(readiness)
    };
    public static TravelDocument Normalize(TravelDocument document) => document with { SourceStatus = Freshness(document.SourceStatus, document.SourceExpiresAt) };
    public static bool Official(string? type) => type is "official" or "synthetic-official-link";
    public static bool Official(OfficialLink? link, string? sourceUrl) => link?.Provenance == "official-domain" &&
        link.Url is not null && string.Equals(link.Url, sourceUrl, StringComparison.Ordinal);
    public static string? SafeSourceUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType is UriHostNameType.Dns &&
        string.IsNullOrEmpty(uri.UserInfo) ? uri.AbsoluteUri : null;
}

public sealed record ErrorEnvelope(string? Message, ErrorDetail? Error);
public sealed record ErrorDetail(string? Code, string? Message);
public sealed record ArchiveEntry(string Id, string Kind, string Title, string Body);
public sealed record ArchiveEntries(ArchiveEntry[]? Memories, ArchiveEntry[]? Lessons);
public sealed record CollaborationMessageView(string Id, string TripId, string AuthorId, string Kind, string Body, long Revision, string CreatedAt, string UpdatedAt);
public sealed record CollaborationMessages(CollaborationMessageView[] Messages, CollaborationMessageView[] Suggestions);
public sealed record CollaborationHistory(CollaborationHistoryItem[] History);
public sealed record CollaborationHistoryItem(string Id, string? ActorId, string Action, long? Revision, string CreatedAt);
public sealed record CollaborationConflicts(CollaborationConflict[] Conflicts);
public sealed record CollaborationConflict(string Id, string ResourceId, string Operation, long ExpectedRevision, long CurrentRevision, string CreatedAt);
public sealed record ImportCapability(bool Available);
public sealed record ImportDraft(string DraftId, string TripId, long Revision, string State, string? TargetTripId = null, string? ProposedTargetTripId = null,
    string? ProposedTripId = null, string? ImportId = null, bool? Imported = null, int? Duplicates = null)
{
    public ImportSource[] Sources { get; init; } = [];
    public ImportChange[] Changes { get; init; } = [];
    public ImportConflict[] Conflicts { get; init; } = [];
    public ImportCounts Counts { get; init; } = new();
    public string[] DuplicateKeys { get; init; } = [];
    public JsonElement? Warnings { get; init; }
    public JsonElement? Calendar { get; init; }
    public JsonElement? Source { get; init; }
    public ImportChange[] Candidates { get; init; } = [];
    public JsonElement? Normalized { get; init; }
    public bool CanCommit { get; init; } = true;
    public string? ProposedTarget => TargetTripId ?? ProposedTargetTripId ?? ProposedTripId ?? TripId;
}
public sealed record ImportSource(string Id, string? Key, string? Reference, string? Type, string? Status, string? CheckedAt, JsonElement? Confidence, JsonElement? Unknowns);
public sealed record ImportChange(string? Kind, string? Key, string? Title, string? Status, string? SourceId, string? SourceReference, string? Action)
{
    public string[] DuplicateKeys { get; init; } = [];
    public JsonElement? Unknowns { get; init; }
    public string? LocalDate { get; init; }
    public string? StartsAtUtc { get; init; }
    public string? EndsAtUtc { get; init; }
    public string? TimeZone { get; init; }
    public string? EndLocalDate { get; init; }
    public JsonElement? Recurrence { get; init; }
    public JsonElement? Cancellation { get; init; }
    public JsonElement? Proposed { get; init; }
    public string? CandidateId { get; init; }
    public string? LocalStart { get; init; }
    public string? LocalEnd { get; init; }
    public string? EndTimeZone { get; init; }
    public string? SourceTimeZone { get; init; }
    public bool AllDay { get; init; }
    public bool Floating { get; init; }
    public bool Cancelled { get; init; }
    public string? RecurrenceRule { get; init; }
    public string[] RecurrenceDates { get; init; } = [];
    public string[] ExcludedDates { get; init; } = [];
    public string? Location { get; init; }
    public string? Description { get; init; }
    public string? Reference { get; init; }
    public JsonElement? UnknownValues { get; init; }
    public bool ReviewOnly { get; init; }
    public string[] ReviewReasons { get; init; } = [];
}
public sealed record ImportConflict(string Id, string? TargetType, string? TargetId, string? SourceId, string? OtherSourceId, string? Detail)
{
    public ImportCandidate[] Candidates { get; init; } = [];
    public bool CanKeepExisting { get; init; } = true;
    public bool CanAcceptImport { get; init; } = true;
}
public sealed record ImportCandidate(string Id, string? Title = null, string? LocalDate = null, string? StartsAtUtc = null, string? EndsAtUtc = null, string? TimeZone = null, string? CandidateId = null);
public sealed record ImportCounts(int Sources = 0, int Reservations = 0, int Itinerary = 0, int Documents = 0, int Conflicts = 0, int Duplicates = 0);
public sealed record ImportSelection(string ConflictId, string Choice, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateId = null);
public sealed record ExternalIdentities(ExternalIdentityView[] Identities);
public sealed record ExternalIdentityView(string Id, string Provider, string LinkedAt);
public sealed record ExternalIdentityLinkResult(string Id, string UserId, string Provider, bool Linked);
public sealed record OidcAvailability(bool Enabled, string? Provider, OidcProvider[]? Providers);
public sealed record OidcProvider(string Id, string Name);
public sealed record OidcStart(string Url);
public sealed record OidcCompletion(string Outcome);
public sealed record McpGrant(string? Id, string? Token, string? TripId, string? Scope, string? ExpiresAt);
public sealed record McpRevocation(string? Id, bool Revoked);
public sealed record ItineraryResult(ItineraryEntry[] Itinerary);
public sealed record ItineraryEntry(string Id, string Key, string Title, string Kind, string Status, string? SourceId, string? SourceReference,
    string? ReservationId, string? SourceStatus, bool DateOnly, string? Day, string? LocalDate, string? StartsAtUtc, string? EndsAtUtc,
    string? TimeZone, int Position, long Revision, string? SourceTimeZone = null);
public sealed record OfflineEntry(string Title, string? Kind, string? Status, string? Day, int Position);
public sealed record OfflineItinerary(string Trip, OfflineEntry[] Entries);
public sealed record OfflineState(bool Enabled, int Pending, bool Conflict);
public sealed record QueuedMutation(string Key, string Operation, JsonElement Payload, bool Conflict);
public sealed record TransferBuffer(string Id, string Key, string Title, string? SourceId, string? SourceReference, string? SourceUrl,
    string? ReservationId, string? Origin, string? Destination, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone,
    long? BufferMinutes, long? RequiredBufferMinutes, string? BufferStatus, string? Status, string? EvidenceStatus, string? VerificationStatus,
    bool Stale, string? CheckedAt, bool BookingConfirmed, string? ExpiresAt = null);
