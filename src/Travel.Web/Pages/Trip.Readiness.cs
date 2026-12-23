namespace Travel.Web.Pages;

public partial class Trip
{
    private async Task ReadinessAccessDenied(int denied)
    {
        if (denied == 403) await Api.ForgetTripAsync(Id);
        status = denied;
        trip = null;
        itinerary = null;
        messages = null;
        history = null;
        conflicts = null;
        notice = null;
        message = denied == 403 ? "You do not have permission to view this trip." : null;
        loading = false;
        StateHasChanged();
    }
}
