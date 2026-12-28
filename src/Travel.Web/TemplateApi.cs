using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace Travel.Web;

public sealed class TemplateApi(HttpClient http)
{
    public Task<ApiResult<DashboardResult>> DashboardAsync() => Get<DashboardResult>("api/v1/trips/dashboard");
    public Task<ApiResult<ManagedTrip>> TripAsync(string id) => Get<ManagedTrip>($"api/v1/trips/{Uri.EscapeDataString(id)}");
    public Task<ApiResult<ManagedTrip>> CreateTripAsync(object body) => Send<ManagedTrip>(HttpMethod.Post, "api/v1/trips", body);
    public Task<ApiResult<ManagedTrip>> SettingsAsync(string id, object body) => Send<ManagedTrip>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(id)}/settings", body);
    public Task<ApiResult<ManagedTrip>> LifecycleAsync(string id, bool archive, long revision) => Send<ManagedTrip>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(id)}/{(archive ? "archive" : "restore")}", new { revision });
    public Task<ApiResult<MembersResult>> MembersAsync(string id) => Get<MembersResult>($"api/v1/trips/{Uri.EscapeDataString(id)}/members");
    public Task<ApiResult<JsonElement>> AddMemberAsync(string id, string userId, string role) => Send<JsonElement>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(id)}/members", new { userId, role });
    public Task<ApiResult<JsonElement>> MemberAsync(string id, string userId, string role) => Send<JsonElement>(HttpMethod.Put, $"api/v1/trips/{Uri.EscapeDataString(id)}/members/{Uri.EscapeDataString(userId)}", new { role });
    public Task<ApiResult<JsonElement>> RemoveMemberAsync(string id, string userId) => Send<JsonElement>(HttpMethod.Delete, $"api/v1/trips/{Uri.EscapeDataString(id)}/members/{Uri.EscapeDataString(userId)}");
    public Task<ApiResult<TemplatesResult>> TemplatesAsync() => Get<TemplatesResult>("api/v1/templates");
    public Task<ApiResult<TemplateDetail>> TemplateAsync(string id) => Get<TemplateDetail>($"api/v1/templates/{Uri.EscapeDataString(id)}");
    public Task<ApiResult<TemplateDetail>> CreateTemplateAsync(object body) => Send<TemplateDetail>(HttpMethod.Post, "api/v1/templates", body);
    public Task<ApiResult<TemplateDetail>> UpdateTemplateAsync(string id, object body) => Send<TemplateDetail>(HttpMethod.Patch, $"api/v1/templates/{Uri.EscapeDataString(id)}", body);
    public Task<ApiResult<JsonElement>> DeleteTemplateAsync(string id) => Send<JsonElement>(HttpMethod.Delete, $"api/v1/templates/{Uri.EscapeDataString(id)}");
    public Task<ApiResult<TemplateDetail>> SnapshotAsync(string id, string name) => Send<TemplateDetail>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(id)}/template", new { name });
    public Task<ApiResult<ManagedTrip>> CloneAsync(string id, object body) => Send<ManagedTrip>(HttpMethod.Post, $"api/v1/templates/{Uri.EscapeDataString(id)}/trips", body);

    private Task<ApiResult<T>> Get<T>(string path) => Send<T>(HttpMethod.Get, path);

    private async Task<ApiResult<T>> Send<T>(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (OperatingSystem.IsBrowser()) request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
            if (method != HttpMethod.Get)
            {
                var session = await Get<SessionInfo>("api/v1/auth/session");
                if (!session.IsSuccess) return new(session.Status, default, session.Error);
                if (session.Value?.CsrfToken is not null) request.Headers.Add("X-Travel-CSRF", session.Value.CsrfToken);
                request.Headers.Add("X-Travel-Client", "pwa");
                request.Headers.Add("X-Requested-With", "TravelPwa");
            }
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
                return new((int)response.StatusCode, await response.Content.ReadFromJsonAsync<T>(), null);
            ErrorEnvelope? error = null;
            try { error = await response.Content.ReadFromJsonAsync<ErrorEnvelope>(); } catch (JsonException) { }
            return new((int)response.StatusCode, default, error?.Error?.Message ?? error?.Message ?? "The request could not be completed.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new(0, default, "Travel is unavailable. Please try again.");
        }
    }
}

public sealed record DashboardResult(ManagedTrip[] Trips, ManagedTrip[] Upcoming, ManagedTrip[] Active,
    ManagedTrip[] Archived, ManagedTrip[] Unscheduled, ManagedTrip[] Past);
public sealed record ManagedTrip(string Id, string Slug, string Title, long Revision, string Role, DateOnly? StartDate,
    DateOnly? EndDate, string? ArchivedAt, string State, decimal? Budget, string? Currency, string? TimeZone, JsonElement? Preferences);
public sealed record MembersResult(ManagedMember[] Members);
public sealed record ManagedMember(string UserId, string DisplayName, string Role);
public sealed record TemplatesResult(TemplateDetail[] Templates);
public sealed record TemplateDetail(string Id, string Name, string? CreatedAt, string? UpdatedAt, TemplateItem[]? Entries);
public sealed record TemplateItem(string Id, string Title, int DayOffset, int SortOrder);
