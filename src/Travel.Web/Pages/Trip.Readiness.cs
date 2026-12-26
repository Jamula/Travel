namespace Travel.Web.Pages;

public partial class Trip
{
    private async Task ReadinessAccessDenied(int denied)
    {
        await ReadinessAccessDenied(Id, denied);
    }
}
