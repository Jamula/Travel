using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CollaborationScanBoundaryTests
{
    [TestMethod]
    public async Task Pending_scan_returns_retryable_sanitized_503_without_cookies()
    {
        var context = new DefaultHttpContext();
        using var services = new ServiceCollection().AddLogging().ConfigureHttpJsonOptions(_ => { }).BuildServiceProvider();
        context.RequestServices = services;
        context.Request.Path = "/api/v1/auth/accept-invite";
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Http.Middleware(context, () =>
        {
            context.Response.Headers["Set-Cookie"] = "private";
            throw new CollaborationScanPendingException();
        }, new UnavailableGateway(), TimeProvider.System, Options.Create(new TravelOptions()), NullLoggerFactory.Instance);
        Assert.AreEqual(503, context.Response.StatusCode);
        Assert.AreEqual("1", context.Response.Headers.RetryAfter.ToString());
        Assert.IsFalse(context.Response.Headers.ContainsKey("Set-Cookie"));
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        StringAssert.Contains(body, "unavailable");
        Assert.IsFalse(body.Contains("private", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Invitation_pending_scan_returns_retryable_503_and_is_not_a_request_failure()
    {
        var outcomes = new ConcurrentQueue<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == Observability.Meter && instrument.Name == "travel.request.count") observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var attributes = tags.ToArray();
            if (attributes.Any(tag => tag.Key == "operation" && tag.Value as string == "unmatched"))
                outcomes.Enqueue(attributes.SingleOrDefault(tag => tag.Key == "outcome").Value as string);
        });
        listener.Start();
        var context = new DefaultHttpContext();
        using var services = new ServiceCollection().AddLogging().ConfigureHttpJsonOptions(_ => { }).BuildServiceProvider();
        context.RequestServices = services;
        context.Request.Path = "/api/v1/auth/accept-invite";
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Http.Middleware(context, () => throw new InvitationScanPendingException(), new UnavailableGateway(), TimeProvider.System,
            Options.Create(new TravelOptions()), NullLoggerFactory.Instance);
        Assert.AreEqual(503, context.Response.StatusCode);
        Assert.AreEqual("1", context.Response.Headers.RetryAfter.ToString());
        Assert.IsTrue(outcomes.Contains("pending"));
        Assert.IsFalse(outcomes.Contains("failure"));
    }
}
