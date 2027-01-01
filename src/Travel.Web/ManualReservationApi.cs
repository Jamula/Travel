using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Travel.Web;

public sealed partial class TravelApi
{
    public async Task<ApiResult<ManualReservationList>> ReservationsAsync(string trip, bool clearDenied = true)
    {
        await WaitForReconnect(trip);
        var authorization = AuthorizationGeneration;
        var reconnect = ReconnectSequence(trip);
        var result = await GetAsync<ManualReservationList>($"api/v1/trips/{Uri.EscapeDataString(trip)}/reservation-editor");
        var gate = ReconnectWaitAsync(trip);
        if (result.Status == 401 && (gate is not null || reconnect != ReconnectSequence(trip)))
        {
            if (gate is not null) await gate;
            result = await GetAsync<ManualReservationList>($"api/v1/trips/{Uri.EscapeDataString(trip)}/reservation-editor");
            if (result.Status == 401) return await ReservationDenial(result, trip, authorization, 401, clearDenied, delayed: true);
        }
        if (result.IsSuccess && (result.Value?.Reservations is null || result.Value.Conflicts is null))
            return new(result.Status, null, "The service returned an unreadable response.");
        if (result.Status == 403) NotifyTripAccessDenied(trip, 403, authorization);
        if (result.Status is 403 or 404)
        {
            if (authorization != AuthorizationGeneration) return result;
            var changed = reconnect != ReconnectSequence(trip);
            var access = await DelayedDenial(trip, result.Status, authorization: authorization);
            var delayed = access is not null || changed;
            if (access is null && (changed || result.Status == 404))
            {
                var parentReconnect = ReconnectSequence(trip);
                var parentGate = ReconnectWaitAsync(trip);
                access = await TripAsync(trip, false);
                if (access.Status is 401 or 403 or 404 && (parentReconnect != ReconnectSequence(trip) || parentGate is not null || ReconnectWaitAsync(trip) is not null))
                {
                    delayed = true;
                    if (ReconnectWaitAsync(trip) is { } currentGate) await currentGate;
                    access = await TripAsync(trip, false);
                }
            }
            if (access is not null)
            {
                if (access.Status is 403 or 404) NotifyTripAccessDenied(trip, access.Status, authorization);
                if (access.Status is 401 or 403 or 404) return await ReservationDenial(result, trip, authorization, access.Status, clearDenied, delayed);
                if (access.IsSuccess) return result.Status == 403 ? new(0, null, null) : result with { AccessVerified = true };
                return delayed ? new(access.Status, null, access.Error) : result with { AccessVerified = false };
            }
        }
        if (authorization != AuthorizationGeneration) return result;
        if (result.Status == 401)
        {
            if (clearDenied) await ClearPrivateAsync(authorization);
            return result with { AccessStatus = 401 };
        }
        if (result.Status == 403) return result with { AccessStatus = 403 };
        return result;
    }
    private async Task<ApiResult<ManualReservationList>> ReservationDenial(ApiResult<ManualReservationList> result, string trip, int authorization, int access, bool clearDenied, bool delayed = false)
    {
        if (authorization != AuthorizationGeneration) return result;
        if (access == 401 && (clearDenied || delayed))
        {
            if (delayed && !await ConfirmedSessionDenial(authorization)) return result;
            if (!delayed && !await ClearPrivateAsync(authorization)) return result;
        }
        else if (access is 403 or 404 && (clearDenied || delayed)) await ForgetTripAsync(trip, authorization);
        return result with { AccessStatus = access };
    }
    public async Task<ApiResult<ManualReservation>> AddReservationAsync(string trip, ManualReservationEdit value) =>
        Readable(await SendAsync<ManualReservation>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations", value));
    public async Task<ApiResult<ManualReservation>> EditReservationAsync(string trip, string key, ManualReservationEdit value) =>
        Readable(await SendAsync<ManualReservation>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations/{Uri.EscapeDataString(key)}", value));

    private static ApiResult<ManualReservation> Readable(ApiResult<ManualReservation> result) =>
        result.IsSuccess && (result.Value is not { } value || string.IsNullOrWhiteSpace(value.Id) || string.IsNullOrWhiteSpace(value.Key) ||
            string.IsNullOrWhiteSpace(value.Title) || string.IsNullOrWhiteSpace(value.Category))
            ? new(result.Status, null, "The service returned an unreadable response.")
            : result;
}

public sealed record ManualReservationList(ManualReservation[] Reservations, ManualReservationConflict[] Conflicts);
public sealed record ManualReservation(string Id, string Key, string Title, string Category, string Status, string SourceId,
    string SourceReference, string SourceStatus, string? SourceCheckedAt, bool SourceStale, string? SourceUrl,
    string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, long Revision, bool EditableStatus, bool Confirmed,
    ManualReservationOriginal? Original = null)
{
    public static string? SafeSourceUrl(string? value) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && Uri.CheckHostName(uri.Host) == UriHostNameType.Dns &&
        !Regex.IsMatch(Uri.UnescapeDataString(uri.AbsolutePath), @"\b(?:password|secret|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|session[_ -]?token|private[_ -]?token|bearer|authorization|booking[_ -]?(?:reference|number|code)|private[_ -]?document)\s*[:=]\s*\S+|\bBearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? uri.AbsoluteUri : null;
}
public sealed record ManualReservationOriginal(string? Title, string? Category, string? Status, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone);
public sealed record ManualReservationConflict(string Id, string TargetType, string TargetId, string SourceId, string OtherSourceId, string Detail);
public sealed record ManualReservationEdit(string Title, string Category, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null, string? Status = null,
    string? StartsAtUtc = null, string? EndsAtUtc = null, string? TimeZone = null, long? Revision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IdempotencyKey = null);
