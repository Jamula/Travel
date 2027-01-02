using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class PdfLogoutCleanupTests
{
    [TestMethod]
    public async Task Second_logout_versions_an_in_progress_retry_without_losing_its_new_draft()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var old = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("owner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        var retry = store.RetryCleanup(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("owner");
        release.SetResult();
        await retry;
        Assert.IsNull(store.Get("trip", old.Id));
        Assert.IsNotNull(store.Get("trip", newer.Id));
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", newer.Id));
    }

    [TestMethod]
    public async Task Deferred_owner_cleanup_preserves_new_drafts_and_pins_even_at_the_same_timestamp()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var old = store.Create("trip", [], [], clock.GetUtcNow())!;
        var oldPin = store.Pin("trip", "owner");
        var cutoff = store.BeginLogout("owner");
        store.QueueLogoutCleanup("owner", cutoff);
        var newPin = store.Pin("trip", "co-owner");
        var newer = store.Admit("trip", [], [], clock.GetUtcNow(), newPin).Draft!;
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", old.Id));
        Assert.IsNotNull(store.Get("trip", newer.Id));
        Assert.IsTrue(store.Admit("trip", [], [], clock.GetUtcNow(), oldPin).Superseded);
        Assert.IsNotNull(store.Admit("trip", [], [], clock.GetUtcNow(), newPin).Draft);
        store.Unpin("trip", "owner", oldPin);
        store.Unpin("trip", "co-owner", newPin);
    }

    [TestMethod]
    public async Task Current_role_changes_cannot_erase_logout_time_ownership()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var old = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "owner");
        var scope = store.BeginLogout("owner");
        store.QueueLogoutCleanup("owner", scope);
        store.SetLogoutOwnership(scope, "trip", "owner");
        var newer = store.Create("trip", [], [], clock.GetUtcNow())!;
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", old.Id));
        Assert.IsNotNull(store.Get("trip", newer.Id));
        Assert.AreEqual(0, gateway.MemberCalls);
    }

    [TestMethod]
    public async Task Failed_foreground_read_marks_cached_role_unresolved_for_retry()
    {
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "editor");
        var scope = store.BeginLogout("owner");
        store.SetLogoutOwnership(scope, "trip", "editor");
        store.NoteLogoutReadFailed(scope, "trip");
        store.QueueLogoutCleanup("owner", scope);
        gateway.Roles["trip:owner"] = "owner";
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", draft.Id));
        Assert.AreEqual(1, gateway.MemberCalls);
    }

    [TestMethod]
    public async Task Failed_foreground_reads_do_not_apply_cached_owner_fallback()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "owner");
        var scope = store.StartLogout();
        store.MarkLogout(scope, "owner");
        store.ExtendLogout(scope, "owner");
        store.NoteLogoutReadFailed(scope, "trip");
        store.CompleteLogout(scope, "owner");
        Assert.IsNull(scope.Trips["trip"]);
        await store.RetryCleanup(default);
        Assert.IsNotNull(store.Get("trip", draft.Id));
        Assert.AreEqual(1, gateway.MemberCalls);
    }

    [TestMethod]
    public void Cutoff_ownership_is_captured_at_mark_and_not_overwritten_by_extension()
    {
        var store = new PdfDraftStore(new TestClock());
        store.RecordAccess("trip", "owner", "owner");
        var scope = store.StartLogout();
        store.MarkLogout(scope, "owner");
        store.RecordAccess("trip", "owner", "editor");
        store.Create("trip", [], [], TimeProvider.System.GetUtcNow());
        store.ExtendLogout(scope, "owner");
        store.CompleteLogout(scope, "owner");
        Assert.IsTrue(scope.CutoffOwners["trip"]);
        Assert.IsTrue(scope.Trips["trip"]);
    }

    [TestMethod]
    public async Task Skipped_foreground_trips_use_cutoff_owner_fallback_without_overriding_strong_editor()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "owner");
        var scope = store.StartLogout();
        store.MarkLogout(scope, "owner");
        store.ExtendLogout(scope, "owner");
        store.CompleteLogout(scope, "owner");
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Logout_queues_failed_point_reads_without_deleting_unowned_trips()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        gateway.Roles["other:owner"] = "editor";
        gateway.FailMember = true;
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var owned = store.Create("trip", [], [], clock.GetUtcNow())!;
        var unowned = store.Create("other", [], [], clock.GetUtcNow())!;
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.IsTrue(gateway.Revoked);
        Assert.IsNotNull(store.Get("trip", owned.Id));
        gateway.FailMember = false;
        gateway.Roles["trip:owner"] = "owner";
        var newer = store.Create("trip", [], [], clock.GetUtcNow())!;
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", owned.Id));
        Assert.IsNotNull(store.Get("trip", newer.Id));
        Assert.IsNotNull(store.Get("other", unowned.Id));
    }

    [TestMethod]
    public async Task Cancelled_logout_read_does_not_apply_cached_owner_evidence()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "owner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        using var cancellation = new CancellationTokenSource();
        var logout = service.Logout(context, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try { await logout; Assert.Fail(); }
        catch (OperationCanceledException) { }
        await store.RetryCleanup(default);
        Assert.IsNotNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Cancelled_logout_marks_unvisited_trips_unresolved()
    {
        var gateway = new Gateway();
        gateway.Roles["first:owner"] = "editor";
        gateway.Roles["later:owner"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var first = store.Create("first", [], [], clock.GetUtcNow())!;
        var later = store.Create("later", [], [], clock.GetUtcNow())!;
        store.RecordAccess("first", "owner", "owner");
        store.RecordAccess("later", "owner", "owner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        using var cancellation = new CancellationTokenSource();
        var logout = service.Logout(context, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try { await logout; Assert.Fail(); }
        catch (OperationCanceledException) { }
        await store.RetryCleanup(default);
        Assert.IsNotNull(store.Get("first", first.Id));
        Assert.IsNotNull(store.Get("later", later.Id));
        Assert.IsTrue(gateway.CallsFor("owner", "later") >= 1);
    }

    [TestMethod]
    public async Task Cancelled_logout_marks_trips_beyond_the_foreground_limit_unresolved()
    {
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        for (var index = 0; index < PdfDraftStore.LogoutCheckLimit + 1; index++)
        {
            var trip = $"trip-{index}";
            store.Create(trip, [], [], clock.GetUtcNow());
            store.RecordAccess(trip, "owner", "owner");
            gateway.Roles[$"{trip}:owner"] = "editor";
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        using var cancellation = new CancellationTokenSource();
        var logout = new AccessService(gateway, Options.Create(new TravelOptions()), clock).Logout(context, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try { await logout; Assert.Fail(); }
        catch (OperationCanceledException) { }
        await store.RetryCleanup(default);
        await store.RetryCleanup(default);
        Assert.IsTrue(gateway.CallsFor("owner", $"trip-{PdfDraftStore.LogoutCheckLimit}") >= 1);
        Assert.AreEqual(PdfDraftStore.LogoutCheckLimit + 1, store.Count);
    }

    [TestMethod]
    public async Task Failing_old_scope_does_not_starve_a_new_scope()
    {
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        for (var index = 0; index < PdfDraftStore.RetryCheckLimit; index++)
        {
            var trip = $"old-{index}";
            store.Create(trip, [], [], clock.GetUtcNow());
            gateway.FailTrips.Add(trip);
        }
        var old = store.BeginLogout("owner");
        store.QueueLogoutCleanup("owner", old);
        var healthy = store.Create("healthy", [], [], clock.GetUtcNow())!;
        gateway.Roles["healthy:owner"] = "editor";
        var fresh = store.StartLogout();
        store.MarkLogout(fresh, "owner");
        fresh.Trips.Add("healthy", null);
        fresh.TripOrder.Add("healthy");
        store.QueueLogoutCleanup("owner", fresh);
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.RetryCleanup(default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.RetryCleanup(default));
        Assert.IsTrue(gateway.CallsFor("owner", "healthy") >= 1);
        Assert.IsNotNull(store.Get("healthy", healthy.Id));
    }

    [TestMethod]
    public async Task Repeated_logout_scopes_coalesce_unresolved_trip_work()
    {
        var gateway = new Gateway { FailMember = true };
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        var first = store.BeginLogout("owner");
        store.QueueLogoutCleanup("owner", first);
        var second = store.BeginLogout("owner");
        store.QueueLogoutCleanup("owner", second);
        Assert.IsEmpty(first.Trips);
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.RetryCleanup(default));
        Assert.AreEqual(1, gateway.CallsFor("owner", "trip"));
        Assert.IsNotNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Unknown_logout_revocation_is_verified_before_cleanup()
    {
        var gateway = new Gateway { FailRevoke = true };
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => service.Logout(context, default));
        gateway.Roles["trip:owner"] = "owner";
        await store.RetryCleanup(default);
        Assert.IsNotNull(store.Get("trip", draft.Id));
        gateway.Revoked = true;
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Wrapped_cleanup_caller_cancellation_is_not_recorded_as_failure()
    {
        var samples = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "travel.pdf_import.access.count") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            samples.Add(string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))));
        listener.Start();
        var gateway = new Gateway { WrapCancellation = true };
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        store.Create("trip", [], [], clock.GetUtcNow());
        store.QueueLogoutCleanup("owner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        using var cancellation = new CancellationTokenSource();
        var retry = store.RetryCleanup(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => retry);
        Assert.IsTrue(samples.Any(sample => sample.Contains("operation=pdf_import.sweep", StringComparison.Ordinal) && sample.Contains("outcome=cancelled", StringComparison.Ordinal)));
        Assert.IsFalse(samples.Any(sample => sample.Contains("outcome=failed", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Failed_cutoff_read_rechecks_current_role_instead_of_purging_cached_owner()
    {
        var samples = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "travel.pdf_import.access.count") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => samples.Add(string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))));
        listener.Start();
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        gateway.FailMember = true;
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var owned = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "owner", "owner");
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.IsTrue(samples.Any(sample => sample.Contains("operation=pdf_import.sweep", StringComparison.Ordinal) && sample.Contains("outcome=failed", StringComparison.Ordinal)));
        Assert.IsNotNull(store.Get("trip", owned.Id));
        gateway.FailMember = false;
        gateway.Roles["trip:owner"] = "editor";
        await store.RetryCleanup(default);
        Assert.IsNotNull(store.Get("trip", owned.Id));
        Assert.AreEqual(2, gateway.MemberCalls);
    }

    [TestMethod]
    public async Task Retry_failure_is_per_user_and_hosted_backoff_is_capped()
    {
        var gateway = new Gateway();
        gateway.Roles["healthy:healthy"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var failing = store.Create("failing", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("failing");
        var healthy = store.Create("healthy", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("healthy");
        gateway.FailUsers.Add("failing");
        var sweep = (IPdfDraftSweep)store;
        using var cancellation = new CancellationTokenSource();
        await sweep.RetryCleanup(cancellation.Token);
        Assert.IsNotNull(store.Get("failing", failing.Id));
        Assert.IsNull(store.Get("healthy", healthy.Id));
        Assert.AreEqual(1, gateway.CallsFor("failing"));
        await sweep.RetryCleanup(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        await sweep.RetryCleanup(cancellation.Token);
        Assert.AreEqual(1, gateway.CallsFor("failing"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => sweep.RetryCleanup(cancellation.Token));
        Assert.AreEqual(2, gateway.CallsFor("failing"));
        foreach (var seconds in new[] { 4, 8, 16, 30, 30 })
        {
            clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            await sweep.RetryCleanup(cancellation.Token);
            var calls = gateway.CallsFor("failing");
            clock.Advance(TimeSpan.FromSeconds(1));
            await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => sweep.RetryCleanup(cancellation.Token));
            Assert.AreEqual(calls + 1, gateway.CallsFor("failing"));
        }
        gateway.FailUsers.Clear();
        gateway.Roles["failing:failing"] = "owner";
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("failing", failing.Id));
    }

    [TestMethod]
    public void Logout_invalidates_only_pins_at_or_before_the_cutoff_and_unpins_exact_tokens()
    {
        var store = new PdfDraftStore(new TestClock());
        var old = store.Pin("trip", "owner");
        var cutoff = store.BeginLogout("owner");
        var newer = store.Pin("trip", "owner");
        store.InvalidatePending("owner", cutoff.Cutoff);
        Assert.IsTrue(store.Admit("trip", [], [], TimeProvider.System.GetUtcNow(), old).Superseded);
        store.Unpin("trip", "owner", newer);
        Assert.IsTrue(store.Admit("trip", [], [], TimeProvider.System.GetUtcNow(), newer).Superseded);
        var fresh = store.Pin("trip", "owner");
        Assert.IsNotNull(store.Admit("trip", [], [], TimeProvider.System.GetUtcNow(), fresh).Draft);
        store.Unpin("trip", "owner", fresh);
        store.Unpin("trip", "owner", old);
    }

    [TestMethod]
    public async Task Revocation_captures_a_draft_admitted_after_the_initial_empty_snapshot()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        PdfDraft? admitted = null;
        gateway.OnRevoke = () => admitted = store.Create("trip", [], [], clock.GetUtcNow());
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.IsNotNull(admitted);
        Assert.IsNull(store.Get("trip", admitted.Id));
    }

    [TestMethod]
    public async Task Demoted_pinned_caller_cannot_purge_another_owners_drafts_or_pins()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:demoted"] = "editor";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var existing = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.RecordAccess("trip", "demoted", "owner");
        var caller = store.Pin("trip", "demoted");
        var coowner = store.Pin("trip", "co-owner");
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("demoted", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.IsNotNull(store.Get("trip", existing.Id));
        Assert.IsTrue(store.Admit("trip", [], [], clock.GetUtcNow(), caller).Superseded);
        Assert.IsNotNull(store.Admit("trip", [], [], clock.GetUtcNow(), coowner).Draft);
    }

    [TestMethod]
    public async Task Logout_revokes_before_bounded_ownership_checks_and_queues_remaining_trips()
    {
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        for (var index = 0; index < PdfDraftStore.Capacity; index++)
            Assert.IsNotNull(store.Create($"trip-{index}", [], [], clock.GetUtcNow()));
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.IsTrue(gateway.Revoked);
        Assert.IsTrue(gateway.MembersAfterRevocation);
        Assert.AreEqual(PdfDraftStore.LogoutCheckLimit, gateway.MemberCalls);
        await store.RetryCleanup(default);
        Assert.AreEqual(PdfDraftStore.LogoutCheckLimit + PdfDraftStore.RetryCheckLimit, gateway.MemberCalls);
        for (var attempt = 0; attempt < PdfDraftStore.Capacity && gateway.MemberCalls < PdfDraftStore.Capacity; attempt++)
            await store.RetryCleanup(default);
        Assert.AreEqual(PdfDraftStore.Capacity, gateway.MemberCalls);
    }

    [TestMethod]
    public async Task Logout_trip_histogram_records_the_captured_scope_once()
    {
        var samples = new List<(string Tags, double Count)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "travel.pdf_import.logout_cleanup.trips") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            samples.Add((string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")), value)));
        listener.Start();
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        store.Create("first", [], [], clock.GetUtcNow());
        store.Create("later", [], [], clock.GetUtcNow());
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(Principal)] = new Principal("owner", "session", "", true);
        var service = new AccessService(gateway, Options.Create(new TravelOptions()), clock);
        Assert.AreEqual(200, ((IStatusCodeHttpResult)await service.Logout(context, default)).StatusCode);
        Assert.HasCount(1, samples);
        Assert.AreEqual("operation=pdf_import.logout_cleanup", samples[0].Tags);
        Assert.AreEqual(2, samples[0].Count);
    }

    [TestMethod]
    public void A_failed_current_upload_fences_same_user_pins_but_not_coowners()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        var current = store.Pin("trip", "owner", "session");
        var other = store.Pin("trip", "owner", "other-session");
        var coowner = store.Pin("trip", "coowner", "coowner-session");
        var draft = store.Create("trip", [], [], clock.GetUtcNow())!;
        store.PurgeIfCurrent("trip", "owner", current);
        Assert.IsTrue(store.Admit("trip", [], [], clock.GetUtcNow(), other).Superseded);
        Assert.IsFalse(store.Admit("trip", [], [], clock.GetUtcNow(), coowner).Superseded);
        Assert.IsNotNull(store.Get("trip", draft.Id));
    }

    [TestMethod]
    public async Task Cosmos_member_cleanup_uses_the_registered_strong_ownership_point_read()
    {
        var strong = new StrongStore();
        var gateway = new CosmosGateway(strong);
        var membership = await gateway.Query(Sql.PdfMember, ["trip", "owner"], default);
        Assert.AreEqual("owner", membership.First?.Text("role"));
        Assert.AreEqual(CosmosRow.Id("member", "trip", "owner"), strong.StrongId);
        Assert.AreEqual(0, strong.OrdinaryReads);
        Assert.AreEqual("owner", (await gateway.Query(Sql.Member, ["trip", "owner"], default)).First?.Text("role"));
        Assert.AreEqual(1, strong.OrdinaryReads);
    }

    [TestMethod]
    public async Task A_coowner_pin_keeps_its_order_when_the_deferred_logout_retries()
    {
        var gateway = new Gateway();
        gateway.Roles["trip:owner"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var old = store.Create("trip", [], [], clock.GetUtcNow())!;
        var pin = store.Pin("trip", "coowner", "coowner-session");
        var scope = store.StartLogout();
        store.MarkLogout(scope, "owner");
        store.ExtendLogout(scope, "owner");
        store.QueueLogoutCleanup("owner", scope);
        var newer = store.Admit("trip", [], [], clock.GetUtcNow(), pin).Draft!;
        store.Unpin("trip", "coowner", pin);
        await store.RetryCleanup(default);
        Assert.IsNull(store.Get("trip", old.Id));
        Assert.IsNull(store.Get("trip", newer.Id));
        var freshPin = store.Pin("trip", "coowner", "coowner-session");
        var fresh = store.Admit("trip", [], [], clock.GetUtcNow(), freshPin).Draft!;
        Assert.IsNotNull(store.Get("trip", fresh.Id));
    }

    [TestMethod]
    public void A_targeted_session_revocation_invalidates_its_pins_across_trips()
    {
        var store = new PdfDraftStore(new TestClock());
        var first = store.Pin("first", "owner", "session");
        var second = store.Pin("second", "owner", "session");
        var separate = store.Pin("second", "owner", "other-session");
        store.InvalidateSession("session");
        Assert.IsTrue(store.Admit("first", [], [], TimeProvider.System.GetUtcNow(), first).Superseded);
        Assert.IsTrue(store.Admit("second", [], [], TimeProvider.System.GetUtcNow(), second).Superseded);
        Assert.IsNotNull(store.Admit("second", [], [], TimeProvider.System.GetUtcNow(), separate).Draft);
    }

    [TestMethod]
    public async Task Expiration_sweeps_continue_while_cleanup_io_is_blocked()
    {
        var sweep = new BlockingSweep();
        var sweeper = new PdfDraftSweeper(sweep);
        await sweeper.StartAsync(default);
        try
        {
            await sweep.Retrying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await sweep.SweptAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(sweep.RetryTask.Task.IsCompleted);
        }
        finally { await sweeper.StopAsync(default); }
    }

    [TestMethod]
    public async Task Timed_out_ownership_reads_back_off_and_rotate_to_the_next_user()
    {
        var samples = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Name == "travel.pdf_import.access.count") meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => samples.Add(string.Join(" ", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"))));
        listener.Start();
        var gateway = new Gateway();
        gateway.Roles["healthy:healthy"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var slow = store.Create("slow", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("slow");
        var healthy = store.Create("healthy", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("healthy");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (entered, release);
        using var cancellation = new CancellationTokenSource();
        var sweep = (IPdfDraftSweep)store;
        var retry = sweep.RetryCleanup(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => retry);
        Assert.IsTrue(samples.Any(sample => sample.Contains("operation=pdf_import.sweep", StringComparison.Ordinal) && sample.Contains("outcome=cancelled", StringComparison.Ordinal)));
        await sweep.RetryCleanup(default);
        Assert.IsNull(store.Get("healthy", healthy.Id));
        Assert.IsNotNull(store.Get("slow", slow.Id));
        Assert.AreEqual(1, gateway.CallsFor("slow"));
        Assert.IsTrue(gateway.CallsFor("healthy") >= 1);
        clock.Advance(TimeSpan.FromSeconds(2));
        gateway.Roles["slow:slow"] = "owner";
        await sweep.RetryCleanup(default);
        Assert.IsNull(store.Get("slow", slow.Id));
        Assert.AreEqual(2, gateway.CallsFor("slow"));
    }

    [TestMethod]
    public async Task Internal_retry_deadline_backs_off_a_slow_user_and_leaves_other_users_queued()
    {
        var gateway = new Gateway();
        gateway.Roles["healthy:healthy"] = "owner";
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        var slow = store.Create("slow", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("slow");
        var healthy = store.Create("healthy", [], [], clock.GetUtcNow())!;
        store.QueueLogoutCleanup("healthy");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Block = (new(TaskCreationOptions.RunContinuationsAsynchronously), release);
        var sweep = (IPdfDraftSweep)store;
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => sweep.RetryCleanup(default));
        Assert.IsNotNull(store.Get("slow", slow.Id));
        Assert.IsNotNull(store.Get("healthy", healthy.Id));
        Assert.AreEqual(0, gateway.CallsFor("healthy"));
        await sweep.RetryCleanup(default);
        Assert.IsNull(store.Get("healthy", healthy.Id));
        Assert.AreEqual(1, gateway.CallsFor("slow"));
        Assert.IsTrue(gateway.CallsFor("healthy") >= 1);
    }

    [TestMethod]
    public void Conditional_purge_preserves_newer_drafts_and_pins()
    {
        var clock = new TestClock();
        var store = new PdfDraftStore(clock);
        var old = store.Pin("trip", "owner");
        store.DeleteTrip("trip");
        var newer = store.Create("trip", [], [], clock.GetUtcNow())!;
        var newerPin = store.Pin("trip", "coowner");
        store.PurgeIfCurrent("trip", "owner", old);
        Assert.IsNotNull(store.Get("trip", newer.Id));
        Assert.IsNotNull(store.Admit("trip", [], [], clock.GetUtcNow(), newerPin).Draft);
        store.PurgeIfCurrent("trip", "coowner", newerPin);
        Assert.IsNotNull(store.Get("trip", newer.Id));
        Assert.IsTrue(store.Admit("trip", [], [], clock.GetUtcNow(), newerPin).Superseded);
    }

    [TestMethod]
    public async Task Failed_trips_rotate_so_later_healthy_trips_are_checked()
    {
        var gateway = new Gateway();
        var clock = new TestClock();
        var store = new PdfDraftStore(clock, gateway);
        for (var index = 0; index < PdfDraftStore.RetryCheckLimit; index++)
        {
            var trip = $"failure-{index}";
            store.Create(trip, [], [], clock.GetUtcNow());
            gateway.FailTrips.Add(trip);
        }
        var healthy = store.Create("healthy", [], [], clock.GetUtcNow())!;
        gateway.Roles["healthy:owner"] = "owner";
        store.QueueLogoutCleanup("owner");
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.RetryCleanup(default));
        Assert.IsNotNull(store.Get("healthy", healthy.Id));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => store.RetryCleanup(default));
        Assert.IsNull(store.Get("healthy", healthy.Id));
        Assert.AreEqual(1, gateway.CallsFor("owner", "healthy"));
    }

    private sealed class BlockingSweep : IPdfDraftSweep
    {
        private int sweeps;
        public TaskCompletionSource Retrying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SweptAgain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryTask { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sweep()
        {
            if (Interlocked.Increment(ref sweeps) >= 2) SweptAgain.TrySetResult();
            return 0;
        }
        public async Task RetryCleanup(CancellationToken token)
        {
            Retrying.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { RetryTask.TrySetResult(); }
        }
    }

    private sealed class Gateway : IWorkerGateway
    {
        private readonly Dictionary<string, int> calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> tripCalls = new(StringComparer.Ordinal);
        public Dictionary<string, string> Roles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailUsers { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailTrips { get; } = new(StringComparer.Ordinal);
        public bool FailMember { get; set; }
        public bool FailRevoke { get; set; }
        public bool WrapCancellation { get; set; }
        public bool Revoked { get; set; }
        public int MemberCalls { get; private set; }
        public bool MembersAfterRevocation { get; private set; } = true;
        public Action? OnRevoke { get; set; }
        public (TaskCompletionSource Entered, TaskCompletionSource Release)? Block { get; set; }

        public int CallsFor(string user) => calls.GetValueOrDefault(user);
        public int CallsFor(string user, string trip) => tripCalls.GetValueOrDefault($"{trip}:{user}");

        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (sql == Sql.PdfMember)
            {
                MemberCalls++;
                MembersAfterRevocation &= Revoked;
                var trip = (string)parameters[0]!;
                var user = (string)parameters[1]!;
                calls[user] = calls.GetValueOrDefault(user) + 1;
                var key = $"{trip}:{user}";
                tripCalls[key] = tripCalls.GetValueOrDefault(key) + 1;
                if (Block is { } block)
                {
                    Block = null;
                    block.Entered.SetResult();
                    try { await block.Release.Task.WaitAsync(token); }
                    catch (OperationCanceledException) when (WrapCancellation && token.IsCancellationRequested) { throw new DataUnavailableException(); }
                }
                if (FailMember || FailUsers.Contains(user) || FailTrips.Contains(trip)) throw new DataUnavailableException();
                return Roles.TryGetValue($"{trip}:{user}", out var role) ? new([JsonSerializer.SerializeToElement(new { role })]) : new([]);
            }
            if (sql == Sql.Memberships)
            {
                throw new InvalidOperationException("Logout must never scan memberships.");
            }
            if (sql == Sql.RevokeSession)
            {
                OnRevoke?.Invoke();
                if (FailRevoke) throw new DataUnavailableException();
                Revoked = true;
                return new([JsonSerializer.SerializeToElement(new { id = parameters[2] })]);
            }
            if (sql == Sql.PdfLogoutSession)
                return Revoked ? new([JsonSerializer.SerializeToElement(new { revoked_at = "synthetic" })]) : new([]);
            return new([]);
        }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class StrongStore : ICosmosStore
    {
        public string? StrongId { get; private set; }
        public int OrdinaryReads { get; private set; }
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token)
        {
            OrdinaryReads++;
            return Task.FromResult<CosmosItem?>(new(id, "member", "trip", JsonSerializer.SerializeToElement(new { role = "owner" }), "synthetic-etag"));
        }
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token)
        {
            StrongId = id;
            return Task.FromResult<CosmosItem?>(new(id, "member", "trip", JsonSerializer.SerializeToElement(new { role = "owner" }), "synthetic-etag"));
        }
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => Task.FromResult<IReadOnlyList<CosmosItem>>([]);
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token) => Task.FromResult(true);
    }
}
