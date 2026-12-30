using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ReminderDeliveryTests
{
    private const string Due = "2026-12-21T12:00:00Z";

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Failed_handoff_is_visible_owner_only_and_replay_uses_the_stable_key(string provider)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var initial = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Unavailable) };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, initial);
        var owner = await host.Bootstrap();
        var viewer = await host.Invite(owner, "viewer");
        var scheduled = await host.Schedule(owner);
        var id = scheduled.Text("id");
        var key = "travel-reminder:" + id;
        Assert.AreEqual(key, scheduled.Text("idempotencyKey"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", viewer)).StatusCode);
        var failed = (await host.Dispatch(owner)).Single();
        Assert.AreEqual("failed", failed.Text("state"));
        Assert.AreEqual("unavailable", failed.Text("failure"));
        Assert.IsTrue(failed.GetProperty("retryable").GetBoolean());
        var visible = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", viewer));
        Assert.AreEqual("unavailable", visible.Text("failure"));
        Assert.AreEqual("unavailable", (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders", owner))).GetProperty("reminders")[0].Text("failure"));
        Assert.HasCount(0, await host.Dispatch(owner));
        Assert.HasCount(0, contract.Effects);
        Assert.HasCount(1, contract.Calls);

        await host.DisposeAsync();
        await using var restarted = await Host.Start(fixture.Gateway, fixture.Clock, new Delivery(contract));
        var retried = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", retried.Text("state"));
        Assert.AreEqual(2L, retried.Number("attempts"));
        Assert.IsFalse(retried.GetProperty("retryable").GetBoolean());
        var duplicate = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", duplicate.Text("state"));
        var replay = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "fixture", kind = "deadline", message = "Synthetic fixture", dueAt = Due }));
        Assert.AreEqual(id, replay.Text("id"));
        Assert.AreEqual(key, replay.Text("idempotencyKey"));
        Assert.HasCount(0, await restarted.Dispatch(owner));
        Assert.HasCount(2, contract.Calls);
        Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key && call.ReminderId == id && call.TripId == owner.Trip &&
            call.Kind == "deadline" && call.Message == "Synthetic fixture" && call.DueAt == DateTimeOffset.Parse(Due)));
        CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        await AssertAttempts(fixture, id, key, ("failed", "unavailable"), ("accepted", null));
    }

    [TestMethod]
    [DataRow("sqlite", false)]
    [DataRow("sqlite", true)]
    [DataRow("cosmos", false)]
    [DataRow("cosmos", true)]
    public async Task Concurrent_owner_retries_of_a_failed_attempt_claim_only_once(string provider, bool explicitAttempt)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected) };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        Assert.AreEqual("rejected", (await host.Dispatch(owner)).Single().Text("failure"));
        delivery.Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        };
        var first = host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var duplicate = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner,
                explicitAttempt ? new { attempt = 1 } : null);
            Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
            var submitting = await host.Body(duplicate);
            Assert.AreEqual("submitting", submitting.Text("state"));
            Assert.AreEqual(2L, submitting.Number("attempts"));
            Assert.IsFalse(submitting.GetProperty("retryable").GetBoolean());
            Assert.HasCount(2, contract.Calls);
            Assert.HasCount(0, contract.Effects);
            await AssertAttempts(fixture, id, key, ("failed", "rejected"), ("submitting", null));

            release.SetResult();
            var response = await first.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var accepted = await host.Body(response);
            Assert.AreEqual("accepted", accepted.Text("state"));
            Assert.AreEqual(2L, accepted.Number("attempts"));
            Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
            await AssertAttempts(fixture, id, key, ("failed", "rejected"), ("accepted", null));
        }
        finally { release.TrySetResult(); await first; }
    }

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Ambiguous_external_acceptance_is_replayed_once_after_a_restart(string provider)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var initial = new Delivery(contract) { Plan = request => { contract.Effect(request); return Task.FromResult(TravelNotificationStatus.Timeout); } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, initial);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        var failed = (await host.Dispatch(owner)).Single();
        Assert.AreEqual("timeout", failed.Text("failure"));
        Assert.IsTrue(failed.GetProperty("retryable").GetBoolean());
        CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        Assert.HasCount(0, await host.Dispatch(owner));

        await host.DisposeAsync();
        await using var restarted = await Host.Start(fixture.Gateway, fixture.Clock, new Delivery(contract));
        var retried = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", retried.Text("state"));
        Assert.AreEqual(2L, retried.Number("attempts"));
        var duplicate = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual(2L, duplicate.Number("attempts"));
        Assert.HasCount(0, await restarted.Dispatch(owner));
        CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        Assert.HasCount(2, contract.Calls);
        Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
        await AssertAttempts(fixture, id, key, ("failed", "timeout"), ("accepted", null));
    }

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Interrupted_claims_recover_at_lease_and_late_completion_cannot_overwrite_retry(string provider)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = new Delivery(contract) { Plan = async request =>
        {
            contract.Effect(request);
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Rejected;
        } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, initial);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        var oldDispatch = new ReliabilityService(fixture.Gateway, fixture.Clock, initial).DispatchDueAsync(owner.Trip, 1, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var active = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
            Assert.AreEqual("submitting", active.Text("state"));
            var busyRetry = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner));
            Assert.AreEqual("submitting", busyRetry.Text("state"));
            Assert.AreEqual(1L, busyRetry.Number("attempts"));
            Assert.HasCount(1, contract.Calls);
            fixture.Clock.Advance(TimeSpan.FromMinutes(5));
            await host.DisposeAsync();
            await using var restarted = await Host.Start(fixture.Gateway, fixture.Clock, new Delivery(contract));
            Assert.HasCount(0, await restarted.Dispatch(owner));
            var interrupted = await restarted.Body(await restarted.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
            Assert.AreEqual("failed", interrupted.Text("state"));
            Assert.AreEqual("interrupted", interrupted.Text("failure"));
            Assert.IsTrue(interrupted.GetProperty("retryable").GetBoolean());
            Assert.HasCount(1, contract.Calls);
            var retried = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
            Assert.AreEqual("accepted", retried.Text("state"));
            Assert.AreEqual(2L, retried.Number("attempts"));
            release.SetResult();
            var stale = (await oldDispatch.WaitAsync(TimeSpan.FromSeconds(10))).Single();
            Assert.AreEqual("accepted", stale.Text("state"));
            Assert.AreEqual(2L, stale.Number("attempts"));
            var final = await restarted.Body(await restarted.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
            Assert.AreEqual("accepted", final.Text("state"));
            Assert.IsFalse(final.TryGetProperty("failure", out var failure) && failure.ValueKind != JsonValueKind.Null);
            Assert.HasCount(2, contract.Calls);
            Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
            await AssertAttempts(fixture, id, key, ("failed", "interrupted"), ("accepted", null));
        }
        finally { release.TrySetResult(); await oldDispatch; }
    }

    [TestMethod]
    [DataRow("sqlite", false)]
    [DataRow("sqlite", true)]
    [DataRow("cosmos", false)]
    [DataRow("cosmos", true)]
    public async Task Canceled_handoff_keeps_claim_until_expiry_and_replays_across_restart(string provider, bool externalEffect)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = async request =>
        {
            if (externalEffect) contract.Effect(request);
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        using var cancellation = new CancellationTokenSource();
        var dispatch = new ReliabilityService(fixture.Gateway, fixture.Clock, delivery).DispatchDueAsync(owner.Trip, 1, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => dispatch);
        var submitting = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        Assert.AreEqual("submitting", submitting.Text("state"));
        Assert.AreEqual(1L, submitting.Number("attempts"));
        Assert.HasCount(externalEffect ? 1 : 0, contract.Effects);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromTicks(1)));

        await host.DisposeAsync();
        await using var restarted = await Host.Start(fixture.Gateway, fixture.Clock, new Delivery(contract));
        var retried = await restarted.Body(await restarted.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", retried.Text("state"));
        Assert.AreEqual(2L, retried.Number("attempts"));
        Assert.HasCount(2, contract.Calls);
        Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
        CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        release.TrySetResult();
        await AssertAttempts(fixture, id, key, ("failed", "interrupted"), ("accepted", null));
    }

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Late_handoff_after_recovery_without_retry_preserves_interrupted_state(string provider)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        var dispatch = new ReliabilityService(fixture.Gateway, fixture.Clock, delivery).DispatchDueAsync(owner.Trip, 1, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            fixture.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.HasCount(0, await host.Dispatch(owner));
            release.SetResult();
            var stale = (await dispatch.WaitAsync(TimeSpan.FromSeconds(10))).Single();
            Assert.AreEqual("failed", stale.Text("state"));
            Assert.AreEqual("interrupted", stale.Text("last_failure"));
            Assert.AreEqual(1L, stale.Number("attempts"));
            var failed = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
            Assert.AreEqual("interrupted", failed.Text("failure"));
            Assert.HasCount(0, await host.Dispatch(owner));
            Assert.HasCount(1, contract.Calls);
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
            await AssertAttempts(fixture, id, key, ("failed", "interrupted"));
        }
        finally { release.TrySetResult(); await dispatch; }
    }

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Delivery_failures_are_sanitized_and_stale_retry_cannot_start_another_attempt(string provider)
    {
        using var fixture = new Fixture(provider);
        var contract = new Contract();
        var delivery = new Delivery(contract);
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var cases = new (string Key, Func<TravelNotificationRequest, Task<TravelNotificationStatus>> Plan, string Failure)[]
        {
            ("unavailable", _ => Task.FromResult(TravelNotificationStatus.Unavailable), "unavailable"),
            ("rejected", _ => Task.FromResult(TravelNotificationStatus.Rejected), "rejected"),
            ("timeout", _ => Task.FromResult(TravelNotificationStatus.Timeout), "timeout"),
            ("failed", _ => Task.FromResult(TravelNotificationStatus.Failed), "provider_failure"),
            ("http", _ => throw new HttpRequestException("private-provider-sentinel"), "unavailable"),
            ("deadline", _ => throw new TimeoutException("private-provider-sentinel"), "timeout"),
            ("typed", _ => throw new TravelNotificationException(), "provider_failure"),
            ("cancelled", _ => throw new OperationCanceledException("private-provider-sentinel"), "timeout")
        };
        foreach (var scenario in cases)
        {
            delivery.Plan = scenario.Plan;
            var id = (await host.Schedule(owner, scenario.Key)).Text("id");
            var failed = (await host.Dispatch(owner)).Single();
            Assert.AreEqual("failed", failed.Text("state"));
            Assert.AreEqual(scenario.Failure, failed.Text("failure"));
            Assert.IsFalse(failed.GetRawText().Contains("private-provider-sentinel", StringComparison.Ordinal));
            Assert.IsTrue(failed.GetProperty("retryable").GetBoolean());
            Assert.HasCount(0, await host.Dispatch(owner));
        }
        Assert.HasCount(cases.Length, contract.Calls);
        Assert.HasCount(0, contract.Effects);
        var stale = (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders", owner))).GetProperty("reminders")[0];
        var staleId = stale.Text("id");
        delivery.Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected);
        var retry = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{staleId}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("failed", retry.Text("state"));
        Assert.AreEqual(2L, retry.Number("attempts"));
        var duplicate = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{staleId}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("failed", duplicate.Text("state"));
        Assert.AreEqual(2L, duplicate.Number("attempts"));
        Assert.HasCount(cases.Length + 1, contract.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cosmos_backfills_legacy_attempt_keys_when_finishing_or_recovering(bool interrupted)
    {
        using var fixture = new Fixture("cosmos");
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        var dispatch = new ReliabilityService(fixture.Gateway, fixture.Clock, delivery).DispatchDueAsync(owner.Trip, 1, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var item = fixture.Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            Assert.IsTrue(data["attempt_history"]!["1"]!.AsObject().Remove("idempotency_key"));
            Assert.IsTrue(await fixture.Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
            if (interrupted)
            {
                fixture.Clock.Advance(TimeSpan.FromMinutes(5));
                Assert.HasCount(0, await host.Dispatch(owner));
            }
            release.SetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(10));
            await AssertAttempts(fixture, id, key, interrupted ? ("failed", "interrupted") : ("accepted", null));
        }
        finally { release.TrySetResult(); await dispatch; }
    }

    [TestMethod]
    public async Task Cosmos_retry_backfills_all_legacy_attempt_keys()
    {
        using var fixture = new Fixture("cosmos");
        var contract = new Contract();
        var delivery = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected) };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        Assert.AreEqual("rejected", (await host.Dispatch(owner)).Single().Text("failure"));
        var retry = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("rejected", retry.Text("failure"));
        Assert.AreEqual(2L, retry.Number("attempts"));
        var item = fixture.Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
        var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
        var history = data["attempt_history"]!.AsObject();
        Assert.IsTrue(history["1"]!.AsObject().Remove("idempotency_key"));
        history["2"]!["idempotency_key"] = "legacy-key";
        Assert.IsTrue(await fixture.Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        delivery.Plan = _ => Task.FromResult(TravelNotificationStatus.Accepted);
        var repaired = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 2 }));
        Assert.AreEqual("accepted", repaired.Text("state"));
        Assert.AreEqual(3L, repaired.Number("attempts"));
        await AssertAttempts(fixture, id, key, ("failed", "rejected"), ("failed", "rejected"), ("accepted", null));
    }

    [TestMethod]
    [DataRow("finish", false)]
    [DataRow("finish", true)]
    [DataRow("recover", false)]
    [DataRow("recover", true)]
    [DataRow("retry", false)]
    [DataRow("retry", true)]
    public async Task Cosmos_reconstructs_missing_current_attempt_history_with_the_stable_key(string operation, bool missingHistory)
    {
        using var fixture = new Fixture("cosmos");
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected) };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        if (operation == "retry") Assert.AreEqual("rejected", (await host.Dispatch(owner)).Single().Text("failure"));
        delivery.Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        };
        Task<IReadOnlyList<JsonElement>>? dispatch = operation == "retry" ? null :
            new ReliabilityService(fixture.Gateway, fixture.Clock, delivery).DispatchDueAsync(owner.Trip, 1, default);
        try
        {
            if (dispatch is not null) await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var item = fixture.Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            if (missingHistory) Assert.IsTrue(data.Remove("attempt_history"));
            else Assert.IsTrue(data["attempt_history"]!.AsObject().Remove("1"));
            Assert.IsTrue(await fixture.Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));

            if (operation == "recover")
            {
                fixture.Clock.Advance(TimeSpan.FromMinutes(5));
                Assert.HasCount(0, await host.Dispatch(owner));
            }
            if (operation == "retry")
            {
                var retry = host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                release.SetResult();
                var response = await retry.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("accepted", (await host.Body(response)).Text("state"));
                await AssertAttempts(fixture, id, key, ("failed", "rejected"), ("accepted", null));
            }
            else
            {
                release.SetResult();
                var result = (await dispatch!.WaitAsync(TimeSpan.FromSeconds(10))).Single();
                if (operation == "recover")
                {
                    Assert.AreEqual("failed", result.Text("state"));
                    Assert.AreEqual("interrupted", result.Text("last_failure"));
                    await AssertAttempts(fixture, id, key, ("failed", "interrupted"));
                }
                else
                {
                    Assert.AreEqual("accepted", result.Text("state"));
                    await AssertAttempts(fixture, id, key, ("accepted", null));
                }
            }
            var history = fixture.Cosmos.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id).Data
                .GetProperty("attempt_history").GetProperty("1");
            Assert.AreEqual(data["last_attempt_at"]!.GetValue<string>(), history.Text("started_at"));
            if (operation == "retry") Assert.AreEqual(item.Data.Text("updated_at"), history.Text("finished_at"));
            Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        }
        finally { release.TrySetResult(); if (dispatch is not null) await dispatch; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cosmos_reconstructs_a_missing_inflight_retry_without_copying_the_prior_failure(bool interrupted)
    {
        using var fixture = new Fixture("cosmos");
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected) };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        Assert.AreEqual("rejected", (await host.Dispatch(owner)).Single().Text("failure"));
        delivery.Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        };
        var retry = host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var item = fixture.Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
            Assert.AreEqual("rejected", item.Data.Text("last_failure"));
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            Assert.IsTrue(data["attempt_history"]!.AsObject().Remove("2"));
            Assert.IsTrue(await fixture.Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
            if (interrupted)
            {
                fixture.Clock.Advance(TimeSpan.FromMinutes(5));
                Assert.HasCount(0, await host.Dispatch(owner));
                await AssertAttempts(fixture, id, key, ("failed", "rejected"), ("failed", "interrupted"));
            }
            release.SetResult();
            var response = await retry.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var result = await host.Body(response);
            Assert.AreEqual(interrupted ? "failed" : "accepted", result.Text("state"));
            Assert.AreEqual(interrupted ? "interrupted" : null, result.OptionalText("failure"));
            await AssertAttempts(fixture, id, key, ("failed", "rejected"), interrupted ? ("failed", "interrupted") : ("accepted", null));
            Assert.IsTrue(contract.Calls.All(call => call.IdempotencyKey == key));
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        }
        finally { release.TrySetResult(); await retry; }
    }

    [TestMethod]
    [DataRow("sqlite")]
    [DataRow("cosmos")]
    public async Task Late_handoff_returns_a_newer_retry_still_submitting_and_only_then_records_superseded(string provider)
    {
        using var fixture = new Fixture(provider);
        using var metrics = new DeliveryMetrics();
        var contract = new Contract();
        var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var delivery = new Delivery(contract) { Plan = async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                oldEntered.TrySetResult();
                await oldRelease.Task;
                return TravelNotificationStatus.Rejected;
            }
            retryEntered.TrySetResult();
            await retryRelease.Task;
            return TravelNotificationStatus.Accepted;
        } };
        await using var host = await Host.Start(fixture.Gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var key = "travel-reminder:" + id;
        var old = new ReliabilityService(fixture.Gateway, fixture.Clock, delivery).DispatchDueAsync(owner.Trip, 1, default);
        Task<HttpResponseMessage>? retry = null;
        try
        {
            await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.HasCount(0, await host.Dispatch(owner));
            retry = host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 });
            await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(0, metrics.Count("superseded"));
            oldRelease.SetResult();
            var stale = (await old.WaitAsync(TimeSpan.FromSeconds(10))).Single();
            Assert.AreEqual("submitting", stale.Text("state"));
            Assert.AreEqual(2L, stale.Number("attempts"));
            Assert.AreEqual("interrupted", stale.OptionalText("last_failure"));
            Assert.AreEqual(1, metrics.Count("superseded"));
            var current = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
            Assert.AreEqual("submitting", current.Text("state"));
            Assert.AreEqual(2L, current.Number("attempts"));
            Assert.AreEqual("interrupted", current.Text("failure"));
            await AssertAttempts(fixture, id, key, ("failed", "interrupted"), ("submitting", null));
            retryRelease.SetResult();
            var response = await retry.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("accepted", (await host.Body(response)).Text("state"));
            Assert.AreEqual(1, metrics.Count("superseded"));
            Assert.AreEqual(1, metrics.Count("accepted"));
            Assert.AreEqual(0, metrics.Count("rejected"));
            await AssertAttempts(fixture, id, key, ("failed", "interrupted"), ("accepted", null));
            CollectionAssert.AreEqual(new[] { key }, contract.Effects);
        }
        finally
        {
            oldRelease.TrySetResult(); retryRelease.TrySetResult();
            await old;
            if (retry is not null) await retry;
        }
    }

    [TestMethod]
    public async Task Fault_gateway_forwards_document_availability_when_finish_is_suppressed()
    {
        using var inner = new TestGateway();
        var gateway = new FaultGateway(inner) { SuppressFinish = true };
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        inner.Availability = (key, token) =>
        {
            calls++;
            Assert.AreEqual("synthetic-document", key);
            Assert.AreEqual(cancellation.Token, token);
            return Task.FromResult(calls == 1);
        };

        Assert.IsTrue(await gateway.DocumentExists("synthetic-document", cancellation.Token));
        Assert.IsFalse(await gateway.DocumentExists("synthetic-document", cancellation.Token));
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    [DataRow("sqlite", "missing")]
    [DataRow("cosmos", "missing")]
    [DataRow("sqlite", "lower")]
    [DataRow("cosmos", "lower")]
    [DataRow("sqlite", "same")]
    [DataRow("cosmos", "same")]
    [DataRow("sqlite", "pending")]
    [DataRow("cosmos", "pending")]
    public async Task Late_handoff_gateway_faults_fail_closed_without_superseded_metric(string provider, string fault)
    {
        using var fixture = new Fixture(provider);
        var gateway = new FaultGateway(fixture.Gateway);
        using var metrics = new DeliveryMetrics();
        var contract = new Contract();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new Delivery(contract) { Plan = _ => Task.FromResult(TravelNotificationStatus.Rejected) };
        await using var host = await Host.Start(gateway, fixture.Clock, delivery);
        var owner = await host.Bootstrap();
        var id = (await host.Schedule(owner)).Text("id");
        var attempt = fault == "lower" ? 2L : 1L;
        if (fault == "lower") Assert.AreEqual("rejected", (await host.Dispatch(owner)).Single().Text("failure"));
        delivery.Plan = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return TravelNotificationStatus.Accepted;
        };
        var service = new ReliabilityService(gateway, fixture.Clock, delivery);
        var old = fault == "lower" ? service.Retry(owner.Trip, id, new(attempt - 1), Principal(owner), default) :
            Dispatch(service, owner.Trip);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (fault == "missing") await fixture.RemoveReminder(id);
            if (fault == "lower") await fixture.SetReminder(id, 1, "submitting");
            if (fault == "pending") await fixture.SetReminder(id, 2, "pending");
            gateway.SuppressFinish = true;
            release.SetResult();
            await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => old.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(0, metrics.Count("superseded"));
            Assert.AreEqual(0, metrics.Count("accepted"));
            Assert.AreEqual(fault == "lower" ? 1 : 0, metrics.Count("rejected"));
        }
        finally { release.TrySetResult(); try { await old; } catch (DataUnavailableException) { } }
    }

    [TestMethod]
    public async Task Fault_gateway_forwards_document_availability_failures_and_cancellation()
    {
        using var inner = new TestGateway();
        var gateway = new FaultGateway(inner) { SuppressFinish = true };
        using var cancellation = new CancellationTokenSource();
        var failure = new DataUnavailableException();
        var calls = new List<(string Key, CancellationToken Token)>();
        inner.Availability = (key, token) =>
        {
            calls.Add((key, token));
            if (key == "synthetic-missing") return Task.FromResult(false);
            if (key == "synthetic-failure") return Task.FromException<bool>(failure);
            return token.IsCancellationRequested ? Task.FromCanceled<bool>(token) : Task.FromResult(true);
        };

        Assert.IsFalse(await gateway.DocumentExists("synthetic-missing", default));
        var forwarded = await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.DocumentExists("synthetic-failure", default));
        Assert.AreSame(failure, forwarded);
        cancellation.Cancel();
        var canceled = await Assert.ThrowsAsync<OperationCanceledException>(() => gateway.DocumentExists("synthetic-canceled", cancellation.Token));
        Assert.AreEqual(cancellation.Token, canceled.CancellationToken);
        CollectionAssert.AreEqual(new[] { ("synthetic-missing", default), ("synthetic-failure", default), ("synthetic-canceled", cancellation.Token) }, calls);
    }

    private static async Task<IResult> Dispatch(ReliabilityService service, string trip) =>
        Http.Json(await service.DispatchDueAsync(trip, 1, default));

    private static DefaultHttpContext Principal(Session owner)
    {
        var context = new DefaultHttpContext();
        context.Items[typeof(Principal)] = new Principal(owner.UserId, "", "", true);
        return context;
    }

    private sealed class DeliveryMetrics : IDisposable
    {
        private readonly ConcurrentDictionary<string, int> counts = new(StringComparer.Ordinal);
        private readonly MeterListener listener = new();
        public DeliveryMetrics()
        {
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == Observability.Source && instrument.Name == "travel.reminder.count")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var labels = tags.ToArray();
                if (instrument.Name == "travel.reminder.count" && labels.SingleOrDefault(tag => tag.Key == "operation").Value as string == "delivery")
                {
                    Assert.IsTrue(labels.All(tag => tag.Key is "operation" or "outcome"));
                    if (labels.SingleOrDefault(tag => tag.Key == "outcome").Value is string outcome)
                        counts.AddOrUpdate(outcome, (int)value, (_, count) => count + (int)value);
                }
            });
            listener.Start();
        }
        public int Count(string outcome) => counts.GetValueOrDefault(outcome);
        public void Dispose() => listener.Dispose();
    }

    private static async Task AssertAttempts(Fixture fixture, string id, string key, params (string State, string? Failure)[] expected)
    {
        if (fixture.Sqlite is { } sqlite)
        {
            var rows = (await sqlite.Query("SELECT attempt,idempotency_key,state,failure FROM m07_reminder_attempts WHERE reminder_id=? ORDER BY attempt", [id], default)).Rows;
            Assert.HasCount(expected.Length, rows);
            for (var index = 0; index < expected.Length; index++)
            {
                Assert.AreEqual(index + 1L, rows[index].Number("attempt"));
                Assert.AreEqual(key, rows[index].Text("idempotency_key"));
                Assert.AreEqual(expected[index].State, rows[index].Text("state"));
                Assert.AreEqual(expected[index].Failure, rows[index].OptionalText("failure"));
            }
        }
        else
        {
            var history = fixture.Cosmos!.Snapshot().Single(item => item.Type == "reminder" && item.Data.Text("id") == id).Data.GetProperty("attempt_history");
            Assert.HasCount(expected.Length, history.EnumerateObject().ToArray());
            for (var index = 0; index < expected.Length; index++)
            {
                var attempt = history.GetProperty((index + 1).ToString());
                Assert.AreEqual(key, attempt.Text("idempotency_key"));
                Assert.AreEqual(expected[index].State, attempt.Text("state"));
                Assert.AreEqual(expected[index].Failure, attempt.OptionalText("failure"));
            }
        }
    }

    private sealed class Contract
    {
        private readonly object gate = new();
        private readonly HashSet<string> effects = new(StringComparer.Ordinal);
        public ConcurrentQueue<TravelNotificationRequest> Calls { get; } = new();
        public string[] Effects { get { lock (gate) return effects.ToArray(); } }
        public bool HasEffect(TravelNotificationRequest request) { lock (gate) return effects.Contains(request.IdempotencyKey); }
        public void Effect(TravelNotificationRequest request) { lock (gate) effects.Add(request.IdempotencyKey); }
    }

    private sealed class Delivery(Contract contract) : ITravelNotificationDelivery
    {
        public Func<TravelNotificationRequest, Task<TravelNotificationStatus>>? Plan { get; set; }
        public async Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token)
        {
            contract.Calls.Enqueue(request);
            if (contract.HasEffect(request)) return new(TravelNotificationStatus.Accepted);
            var status = Plan is null ? TravelNotificationStatus.Accepted : await Plan(request).WaitAsync(token);
            if (status == TravelNotificationStatus.Accepted) contract.Effect(request);
            return new(status);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestGateway? Sqlite { get; }
        public CosmosGatewayTests.FakeCosmosStore? Cosmos { get; }
        public IWorkerGateway Gateway { get; }
        public TestClock Clock { get; } = new();
        public Fixture(string provider)
        {
            if (provider == "sqlite") { Sqlite = new(); Gateway = Sqlite; }
            else { Cosmos = new(); Gateway = new CosmosGateway(Cosmos); }
        }
        public async Task RemoveReminder(string id)
        {
            if (Sqlite is { } sqlite)
            {
                await sqlite.Query("DELETE FROM m07_reminder_attempts WHERE reminder_id=?", [id], default);
                await sqlite.Query("DELETE FROM m07_reminders WHERE id=?", [id], default);
            }
            else
            {
                var item = Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
                Assert.IsTrue(await Cosmos.Commit([new(item, true)], default));
            }
        }
        public async Task SetReminder(string id, long attempt, string state)
        {
            if (Sqlite is { } sqlite)
                await sqlite.Query("UPDATE m07_reminders SET attempts=?,state=? WHERE id=?", [attempt, state, id], default);
            else
            {
                var item = Cosmos!.Snapshot().Single(row => row.Type == "reminder" && row.Data.Text("id") == id);
                var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
                data["attempts"] = attempt; data["state"] = state;
                Assert.IsTrue(await Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
            }
        }
        public void Dispose() => Sqlite?.Dispose();
    }

    private sealed class FaultGateway(IWorkerGateway gateway) : IWorkerGateway
    {
        private static readonly string Finish = (string)typeof(Reliability).Assembly.GetType("Travel.Api.M07Sql")!
            .GetField("Finish", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        private volatile bool suppressFinish;
        public bool SuppressFinish { get => suppressFinish; set => suppressFinish = value; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token) =>
            sql == Finish && suppressFinish ? Task.FromResult(new QueryResult([])) : gateway.Query(sql, parameters, token);
        public Task<bool> Health(CancellationToken token) => gateway.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => gateway.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => gateway.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => gateway.PutDocument(key, content, token);
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        private bool disposed;
        public static async Task<Host> Start(IWorkerGateway gateway, TimeProvider clock, Delivery delivery)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton(clock);
            builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, app.GetTestClient());
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task<Session> Invite(Session owner, string role)
        {
            var invitation = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invitation.Text("token"), displayName = "Synthetic viewer" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task<JsonElement> Schedule(Session owner, string key = "fixture")
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
                new { key, kind = "deadline", message = "Synthetic fixture", dueAt = Due });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }
        public async Task<JsonElement[]> Dispatch(Session owner)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("reminders").EnumerateArray().ToArray();
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }
        public async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Text("userId"), body.Text("csrfToken"), cookie.Split(';')[0].Split('=', 2)[1],
                body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }
        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
