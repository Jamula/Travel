namespace Travel.Web;

public sealed partial class TravelApi
{
    public async Task<ApiResult<ManualReservationList>> ReservationsAsync(string trip)
    {
        var result = await GetAsync<ManualReservationList>($"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations");
        await ClearDeniedAsync(trip, result.Status);
        return result;
    }
    public Task<ApiResult<ManualReservation>> AddReservationAsync(string trip, ManualReservationEdit value) =>
        SendAsync<ManualReservation>(HttpMethod.Post, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations", value);
    public Task<ApiResult<ManualReservation>> EditReservationAsync(string trip, string key, ManualReservationEdit value) =>
        SendAsync<ManualReservation>(HttpMethod.Patch, $"api/v1/trips/{Uri.EscapeDataString(trip)}/reservations/{Uri.EscapeDataString(key)}", value);
}

public sealed record ManualReservationList(ManualReservation[] Reservations, ManualReservationConflict[] Conflicts);
public sealed record ManualReservation(string Id, string Key, string Title, string Category, string Status, string SourceId,
    string SourceReference, string SourceStatus, string? SourceCheckedAt, bool SourceStale, string? SourceUrl,
    string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, long Revision, bool EditableStatus, bool Confirmed,
    ManualReservationOriginal? Original = null);
public sealed record ManualReservationOriginal(string? Title, string? Category, string? Status, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone);
public sealed record ManualReservationConflict(string Id, string TargetType, string TargetId, string SourceId, string OtherSourceId, string Detail);
public sealed record ManualReservationEdit(string Title, string Category, string? Key = null, string? Status = null,
    string? StartsAtUtc = null, string? EndsAtUtc = null, string? TimeZone = null, long? Revision = null);
