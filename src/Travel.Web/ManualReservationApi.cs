using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Travel.Web;

public sealed partial class TravelApi
{
    public async Task<ApiResult<ManualReservationList>> ReservationsAsync(string trip, bool clearDenied = true)
    {
        var authorization = AuthorizationGeneration;
        var result = await GetAsync<ManualReservationList>($"api/v1/trips/{Uri.EscapeDataString(trip)}/reservation-editor");
        if (result.IsSuccess && (result.Value?.Reservations is null || result.Value.Conflicts is null ||
            result.Value.Reservations.Any(item => item is null || !Readable(item)) ||
            result.Value.Conflicts.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.TargetType) ||
                string.IsNullOrWhiteSpace(item.TargetId) || string.IsNullOrWhiteSpace(item.SourceId) ||
                string.IsNullOrWhiteSpace(item.OtherSourceId) || string.IsNullOrWhiteSpace(item.Detail))))
            return new(result.Status, null, "The service returned an unreadable response.");
        if (authorization != AuthorizationGeneration) return result;
        if (result.Status == 401)
        {
            if (clearDenied) await ClearPrivateAsync(authorization);
            return result with { AccessStatus = 401 };
        }
        if (result.Status == 403) return result with { AccessStatus = 403 };
        if (result.Status != 404) return result;
        var access = await TripAsync(trip, false);
        if (authorization != AuthorizationGeneration) return result;
        if (access.Status is not (401 or 403 or 404)) return result with { AccessVerified = access.IsSuccess };
        if (clearDenied)
        {
            if (access.Status == 401) await ClearPrivateAsync(authorization);
            else if (access.Status is 403 or 404) await ForgetTripAsync(trip, authorization);
        }
        return result with { AccessStatus = access.Status };
    }
    public async Task<ApiResult<ManualReservation>> AddReservationAsync(string trip, ManualReservationEdit value) =>
        Readable(await SendAsync<ManualReservation>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations", value));
    public async Task<ApiResult<ManualReservation>> EditReservationAsync(string trip, string key, ManualReservationEdit value) =>
        Readable(await SendAsync<ManualReservation>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations/{Uri.EscapeDataString(key)}", value));

    private static ApiResult<ManualReservation> Readable(ApiResult<ManualReservation> result) =>
        result.IsSuccess && (result.Value is not { } value || !Readable(value))
            ? new(result.Status, null, "The service returned an unreadable response.")
            : result;

    private static bool Readable(ManualReservation value) =>
        !string.IsNullOrWhiteSpace(value.Id) && !string.IsNullOrWhiteSpace(value.Key) &&
        !string.IsNullOrWhiteSpace(value.Title) && !string.IsNullOrWhiteSpace(value.Category) &&
        !string.IsNullOrWhiteSpace(value.Status) && !string.IsNullOrWhiteSpace(value.SourceId) &&
        !string.IsNullOrWhiteSpace(value.SourceReference) && !string.IsNullOrWhiteSpace(value.SourceStatus) && value.Revision >= 1;
}

public sealed record ManualReservationList(ManualReservation[] Reservations, ManualReservationConflict[] Conflicts);
public sealed record ManualReservation(string Id, string Key, string Title, string Category, string Status, string SourceId,
    string SourceReference, string SourceStatus, string? SourceCheckedAt, bool SourceStale, string? SourceUrl,
    string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, long Revision, bool EditableStatus, bool Confirmed,
    ManualReservationOriginal? Original = null)
{
    private static readonly Regex PrivateSourcePath = new(@"\b(?:passport|booking[_ -]*(?:reference|number|code)|confirmation[_ -]*(?:number|code)|record[_ -]*locator|private[_ -]*document)\b|\b(?:confirmation|pnr|(?:booking|reservation|ticket)[_ -]*(?:ref(?:erence)?|number|code))\s*[:=]\s*\S+|\b(?:passenger|traveler|traveller)[_ -]+(?:name|data|information|details|first[_ -]+name|last[_ -]+name|full[_ -]+name|dob|date[_ -]+of[_ -]+birth|passport)\b|\b(?:password|secret|api[_ -]?key|access[_ -]?token|refresh[_ -]?token|session[_ -]?token|private[_ -]?token|bearer|authorization|booking[_ -]?(?:reference|number|code)|private[_ -]?document)\s*[:=]\s*\S+|\bBearer\s+\S+|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}|\b\d{3}[-. ]\d{3}[-. ]\d{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ReferenceSourcePath = new(@"\b(?:booking|reservation|confirmation|ticket)[ _-]*(?:ref(?:erence)?|number|code|no\b\.?)\s*[:#=]?\s*[A-Za-z0-9-]{3,}\b|\b(?:booking|reservation|confirmation|ticket)(?:\s*[:#=]\s*[A-Za-z0-9-]{3,}|(?:\s*[-_.]\s*|\s+)(?=[A-Za-z0-9-]*[0-9]|(?-i:[A-Z]{4,})\b)[A-Za-z0-9-]{3,})\b|\b(?:PNR|record[\s_-]+locator)(?:[\s_-]*[:#=][\s_-]*|[\s_-]+)[A-Za-z0-9-]{3,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static string? SafeSourceUrl(string? value) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && Uri.CheckHostName(uri.Host) == UriHostNameType.Dns &&
        !PrivatePath(Uri.UnescapeDataString(uri.AbsolutePath))
            ? uri.AbsoluteUri : null;

    // A percent escape that survives one decode could hide an identifier from the patterns.
    private static bool PrivatePath(string path) => Regex.IsMatch(path, "%[0-9A-Fa-f]{2}") ||
        PrivateIdentifier(path) || PrivateIdentifier(path.Replace('/', ' '));
    private static bool PrivateIdentifier(string value) => PrivateSourcePath.IsMatch(value) || ReferenceSourcePath.IsMatch(value) ||
        ReferenceSourcePath.IsMatch(value.Replace('-', ' ').Replace('_', ' '));
}
public sealed record ManualReservationOriginal(string? Title, string? Category, string? Status, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone);
public sealed record ManualReservationConflict(string Id, string TargetType, string TargetId, string SourceId, string OtherSourceId, string Detail);
public sealed record ManualReservationEdit(string Title, string Category, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null, string? Status = null,
    string? StartsAtUtc = null, string? EndsAtUtc = null, string? TimeZone = null, long? Revision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IdempotencyKey = null);
