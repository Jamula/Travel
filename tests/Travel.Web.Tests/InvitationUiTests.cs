using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web.Pages;

namespace Travel.Web.Tests;

[TestClass]
public sealed class InvitationUiTests
{
    [TestMethod]
    [DataRow("dashboard")]
    [DataRow("trip")]
    [DataRow("members")]
    public async Task Invitation_stays_shareable_when_a_follow_up_refresh_is_transiently_unavailable(string failing)
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        var page = Page(client);
        await Call(page, "Load", true);
        await Call(page, "Select", "trip");
        Set(page, "memberId", "synthetic-target");
        if (failing == "dashboard") handler.DashboardStatus = 503;
        if (failing == "trip") handler.TripStatus = 503;
        if (failing == "members") handler.MembersStatus = 503;
        await Call(page, "Add");

        Assert.AreEqual("synthetic-invitation", Field<string>(page, "memberInvite"));
        Assert.AreEqual("trip", Field<ManagedTrip>(page, "selected").Id);
        Assert.AreEqual("", Field<string>(page, "memberId"));
        Assert.AreEqual(1, handler.Invitations);
        Assert.AreEqual(200, Field<int>(page, "status"));
        Assert.AreEqual("synthetic-target", handler.Target);
        Assert.AreEqual("editor", handler.Role);
        handler.DashboardStatus = handler.TripStatus = handler.MembersStatus = 200;
        await Call(page, "Select", "trip");
        Assert.AreEqual("synthetic-invitation", Field<string>(page, "memberInvite"));
        await Call(page, "Select", "other");
        Assert.IsNull(Field<string>(page, "memberInvite"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    public async Task Invitation_is_cleared_after_confirmed_trip_access_loss(int status)
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        var page = Page(client);
        await Call(page, "Load", true);
        await Call(page, "Select", "trip");
        Set(page, "memberId", "synthetic-target");
        await Call(page, "Add");
        Assert.AreEqual("synthetic-invitation", Field<string>(page, "memberInvite"));
        handler.TripStatus = status;
        await Call(page, "Select", "trip");
        Assert.IsNull(Field<string>(page, "memberInvite"));
        Assert.IsNull(Field<ManagedTrip>(page, "selected"));
    }

    [TestMethod]
    public async Task Failed_retry_does_not_leave_the_previous_travelers_invitation_on_screen()
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        var page = Page(client);
        await Call(page, "Load", true);
        await Call(page, "Select", "trip");
        Set(page, "memberId", "synthetic-target");
        await Call(page, "Add");
        handler.InviteStatus = 503;
        Set(page, "memberId", "synthetic-other");
        await Call(page, "Add");
        Assert.IsNull(Field<string>(page, "memberInvite"));
    }

    [TestMethod]
    public async Task Stale_dashboard_warning_survives_reselecting_the_trip()
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        var page = Page(client);
        await Call(page, "Load", true);
        await Call(page, "Select", "trip");
        handler.DashboardStatus = 503;
        await Call(page, "Load", true);
        Assert.IsNull(Field<string>(page, "message"));
        Assert.AreEqual("Synthetic refresh unavailable", Field<string>(page, "dashboardWarning"));
        handler.DashboardStatus = 200;
        await Call(page, "Load", true);
        Assert.IsNull(Field<string>(page, "dashboardWarning"));
    }

    [TestMethod]
    public async Task Confirmed_access_loss_discards_the_dashboard_even_when_revalidation_fails()
    {
        var handler = new Fixture();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") };
        var page = Page(client);
        await Call(page, "Load", true);
        await Call(page, "Select", "trip");
        handler.TripStatus = 404;
        handler.DashboardStatus = 503;
        await Call(page, "Select", "trip");
        Assert.IsNull(Field<DashboardResult>(page, "dashboard"));
        Assert.AreEqual(503, Field<int>(page, "status"));
    }

    private static Trips Page(HttpClient client)
    {
        var page = new Trips();
        typeof(Trips).GetProperty("Http", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, client);
        Set(page, "memberRole", "editor");
        return page;
    }

    private static async Task Call(Trips page, string name, params object?[] args) =>
        await (Task)typeof(Trips).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args)!;

    private static void Set(Trips page, string name, object? value) =>
        typeof(Trips).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static T Field<T>(Trips page, string name) =>
        (T)typeof(Trips).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private sealed class Fixture : HttpMessageHandler
    {
        public int DashboardStatus { get; set; } = 200;
        public int TripStatus { get; set; } = 200;
        public int MembersStatus { get; set; } = 200;
        public int InviteStatus { get; set; } = 202;
        public int Invitations { get; private set; }
        public string? Target { get; private set; }
        public string? Role { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Json(200, """{"userId":"synthetic-owner","csrfToken":"synthetic-csrf"}""");
            if (path == "/api/v1/trips/dashboard")
                return Json(DashboardStatus, """{"trips":[],"upcoming":[],"active":[],"archived":[],"unscheduled":[],"past":[]}""");
            if (path.EndsWith("/members", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    Invitations++;
                    using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    Target = body.RootElement.GetProperty("userId").GetString();
                    Role = body.RootElement.GetProperty("role").GetString();
                    return Json(InviteStatus, """{"token":"synthetic-invitation","tripId":"trip","role":"editor"}""");
                }
                return Json(MembersStatus, """{"members":[]}""");
            }
            var id = path.Split('/')[^1];
            return Json(id == "trip" ? TripStatus : 200, $$"""{"id":"{{id}}","slug":"{{id}}","title":"{{id}}","revision":1,"role":"owner","state":"active"}""");
        }

        private static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status)
        {
            Content = new StringContent(status >= 400 ? """{"error":{"message":"Synthetic refresh unavailable"}}""" : body, Encoding.UTF8, "application/json")
        };
    }
}
