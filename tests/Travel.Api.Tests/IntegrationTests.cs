using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class IntegrationTests
{
    private const string Trip = "11111111-1111-4111-8111-111111111111";
    private const string OtherTrip = "22222222-2222-4222-8222-222222222222";
    private const string Owner = "33333333-3333-4333-8333-333333333333";
    private const string Editor = "44444444-4444-4444-8444-444444444444";
    private const string Viewer = "55555555-5555-4555-8555-555555555555";
    private const string OtherOwner = "66666666-6666-4666-8666-666666666666";
    private const string Secret = "SYNTHETIC-PROVIDER-TOKEN-DO-NOT-LOG";
    private const string PayloadSentinel = "SYNTHETIC-PAYLOAD-DO-NOT-LOG";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task Email_adapter_success_and_invalid_signature_are_isolated()
    {
        await AdapterContract(IntegrationKind.Email, "email", new EmailIntegrationAdapter("email"));
    }

    [TestMethod]
    public async Task Calendar_adapter_success_and_invalid_signature_are_isolated()
    {
        await AdapterContract(IntegrationKind.Calendar, "calendar", new CalendarIntegrationAdapter("calendar"));
    }

    [TestMethod]
    public async Task Travel_adapter_success_and_invalid_signature_are_isolated()
    {
        await AdapterContract(IntegrationKind.Travel, "travel", new TravelIntegrationAdapter("travel"));
    }

    [TestMethod]
    public async Task Loyalty_adapter_success_and_invalid_signature_are_isolated()
    {
        await AdapterContract(IntegrationKind.Loyalty, "loyalty", new LoyaltyIntegrationAdapter("loyalty"));
    }

    [TestMethod]
    public async Task Credit_card_adapter_success_and_invalid_signature_are_isolated()
    {
        await AdapterContract(IntegrationKind.CreditCard, "creditcard", new CreditCardIntegrationAdapter("creditcard"));
    }

    [TestMethod]
    public async Task Hmac_signatures_pin_each_event_field_and_public_event_payloads_are_redacted()
    {
        var credential = new IntegrationCredential("credential", "travel", Secret);
        var evt = Event(IntegrationKind.Travel, "travel", "signed-fields", 7, Now);
        var signature = IntegrationSignature.Sign(credential, evt);
        Assert.IsTrue(IntegrationSignature.Valid(credential, evt, signature));
        Assert.AreEqual(76, signature.Length);
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { Provider = "different" }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { Kind = IntegrationKind.Calendar }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { EventId = "other" }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { Sequence = 8 }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { OccurredAt = Now.AddSeconds(1) }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { SubjectId = "different" }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { Status = IntegrationEventStatus.Cancelled }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt with { Payload = "changed" }, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt, "hmac-sha256:" + new string('G', 64)));
        Assert.IsFalse(IntegrationSignature.Valid(credential, evt, null));
        var wrongProvider = new IntegrationCredential("credential", "different", Secret);
        Assert.IsFalse(IntegrationSignature.Valid(wrongProvider, evt, signature));
        Assert.ThrowsExactly<ArgumentException>(() => IntegrationSignature.Sign(wrongProvider, evt));
        Assert.IsFalse(JsonSerializer.Serialize(evt).Contains(PayloadSentinel, StringComparison.Ordinal));
        Assert.IsFalse(JsonSerializer.Serialize(credential).Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(signature.Contains(Secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Duplicate_and_out_of_order_events_never_regress_the_latest_valid_state()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        var newest = Event(IntegrationKind.Travel, "travel", "newest", 20, Now);
        var accepted = await fixture.Service.IngestAsync(Trip, Delivery(credential, newest));
        Assert.AreEqual(IntegrationEventOutcome.Accepted, accepted.Value!.Outcome);
        Assert.AreEqual("newest", accepted.Value.State.EventId);
        Assert.AreEqual(20L, accepted.Value.State.Sequence);
        Assert.AreEqual(Now, accepted.Value.State.OccurredAt);
        Assert.AreEqual(IntegrationEventStatus.Confirmed, accepted.Value.State.Status);
        Assert.IsFalse(accepted.BookingConfirmed);

        var duplicate = await fixture.Service.IngestAsync(Trip, Delivery(credential, newest));
        Assert.AreEqual(IntegrationEventOutcome.Duplicate, duplicate.Value!.Outcome);
        Assert.AreEqual("newest", duplicate.Value.State.EventId);
        var older = Event(IntegrationKind.Travel, "travel", "older", 19, Now.AddMinutes(-1), IntegrationEventStatus.Cancelled);
        var outOfOrder = await fixture.Service.IngestAsync(Trip, Delivery(credential, older));
        Assert.AreEqual(IntegrationEventOutcome.OutOfOrder, outOfOrder.Value!.Outcome);
        Assert.AreEqual("newest", outOfOrder.Value.State.EventId);
        Assert.AreEqual(IntegrationEventStatus.Confirmed, outOfOrder.Value.State.Status);
        var equalSequence = Event(IntegrationKind.Travel, "travel", "equal", 20, Now.AddMinutes(1), IntegrationEventStatus.Cancelled);
        var sameSequence = await fixture.Service.IngestAsync(Trip, Delivery(credential, equalSequence));
        Assert.AreEqual(IntegrationEventOutcome.OutOfOrder, sameSequence.Value!.Outcome);
        Assert.AreEqual("newest", sameSequence.Value.State.EventId);
        var future = Event(IntegrationKind.Travel, "travel", "future", 21, Now.AddMinutes(2), IntegrationEventStatus.Cancelled);
        var next = await fixture.Service.IngestAsync(Trip, Delivery(credential, future));
        Assert.AreEqual(IntegrationEventOutcome.Accepted, next.Value!.Outcome);
        Assert.AreEqual("future", next.Value.State.EventId);
        Assert.AreEqual(21L, next.Value.State.Sequence);
        Assert.AreEqual(IntegrationEventStatus.Cancelled, next.Value.State.Status);
        Assert.IsFalse(next.BookingConfirmed);
        var duplicateOfFuture = await fixture.Service.IngestAsync(Trip, Delivery(credential, future));
        Assert.AreEqual(IntegrationEventOutcome.Duplicate, duplicateOfFuture.Value!.Outcome);
        var duplicateOfOlder = await fixture.Service.IngestAsync(Trip, Delivery(credential, newest));
        Assert.AreEqual(IntegrationEventOutcome.Duplicate, duplicateOfOlder.Value!.Outcome);
        Assert.AreEqual("future", duplicateOfOlder.Value.State.EventId);
        Assert.AreEqual(IntegrationEventStatus.Cancelled, duplicateOfOlder.Value.State.Status);
        var state = await fixture.Gateway.Query("SELECT event_id,sequence,status FROM integration_state WHERE trip_id=? AND provider=? AND subject_id=?", [Trip, "travel", "booking-A"], default);
        Assert.AreEqual("future", state.Rows.Single().GetProperty("event_id").GetString());
        Assert.AreEqual(21, state.Rows[0].GetProperty("sequence").GetInt32());
        Assert.AreEqual("cancelled", state.Rows[0].GetProperty("status").GetString());
        var read = await fixture.Service.StateAsync(Trip, Owner, IntegrationKind.Travel, "travel", "booking-A");
        Assert.IsTrue(read.Succeeded);
        Assert.AreEqual("future", read.Value!.EventId);
        Assert.AreEqual(IntegrationEventStatus.Cancelled, read.Value.Status);
        var attempts = await fixture.Gateway.Query("SELECT attempts FROM integration_events WHERE trip_id=? AND event_id=?", [Trip, "newest"], default);
        Assert.AreEqual(3, attempts.Rows.Single().GetProperty("attempts").GetInt32());
    }

    [TestMethod]
    public async Task Duplicate_event_id_with_changed_payload_is_conflicted_without_replacing_the_original()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        var original = Event(IntegrationKind.Travel, "travel", "same-id", 1, Now);
        Assert.IsTrue((await fixture.Service.IngestAsync(Trip, Delivery(credential, original))).Succeeded);
        var changed = await fixture.Service.IngestAsync(Trip, Delivery(credential, original with { Payload = "DIFFERENT" }));
        Assert.AreEqual(IntegrationFailure.Conflict, changed.Failure);
        Assert.IsFalse(changed.Succeeded);
        var state = await fixture.Gateway.Query("SELECT event_id,sequence,status FROM integration_state WHERE trip_id=?", [Trip], default);
        Assert.AreEqual("same-id", state.Rows.Single().GetProperty("event_id").GetString());
        Assert.AreEqual(1, state.Rows[0].GetProperty("sequence").GetInt32());
        var events = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM integration_events WHERE trip_id=?", [Trip], default);
        Assert.AreEqual(1, events.First!.Value.GetProperty("n").GetInt32());
    }

    [TestMethod]
    public async Task Invalid_signature_and_revoked_credentials_stop_access_without_leaking_tokens()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        var evt = Event(IntegrationKind.Travel, "travel", "signed", 1, Now);
        var invalid = Delivery(credential, evt) with { Signature = "invalid-signature" };
        var rejected = await fixture.Service.IngestAsync(Trip, invalid);
        Assert.AreEqual(IntegrationFailure.InvalidSignature, rejected.Failure);
        Assert.IsFalse(rejected.Succeeded);
        Assert.IsFalse(rejected.Retryable);
        Assert.IsFalse(rejected.BookingConfirmed);
        var wrongCredential = new IntegrationCredential(credential.Id, "travel", "DIFFERENT-SYNTHETIC-SECRET");
        var wrong = Delivery(credential, evt) with { Signature = IntegrationSignature.Sign(wrongCredential, evt) };
        Assert.AreEqual(IntegrationFailure.InvalidSignature, (await fixture.Service.IngestAsync(Trip, wrong)).Failure);
        var missing = Delivery(credential, evt) with { Signature = null };
        Assert.AreEqual(IntegrationFailure.InvalidSignature, (await fixture.Service.IngestAsync(Trip, missing)).Failure);
        var valid = await fixture.Service.IngestAsync(Trip, Delivery(credential, evt));
        Assert.IsTrue(valid.Succeeded);
        var revoked = await fixture.Service.RevokeAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id);
        Assert.IsTrue(revoked.Succeeded);
        Assert.AreEqual(credential.Id, revoked.Value!.CredentialId);
        Assert.AreEqual("travel", revoked.Value.Provider);
        Assert.AreEqual(IntegrationKind.Travel, revoked.Value.Kind);
        Assert.AreEqual(Now, revoked.Value.RevokedAt);
        var retry = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.Revoked, retry.Failure);
        Assert.IsFalse(retry.Succeeded);
        Assert.IsFalse(retry.Retryable);
        Assert.IsFalse(retry.BookingConfirmed);
        var later = Event(IntegrationKind.Travel, "travel", "after-revoke", 2, Now.AddMinutes(1));
        var postRevocation = await fixture.Service.IngestAsync(Trip, Delivery(credential, later));
        Assert.AreEqual(IntegrationFailure.Revoked, postRevocation.Failure);
        Assert.IsFalse(postRevocation.Succeeded);
        Assert.AreEqual(0, fixture.Transport.Calls);
        var publicData = JsonSerializer.Serialize(new { credential, rejected, revoked, retry, postRevocation });
        Assert.IsFalse(publicData.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(publicData.Contains(PayloadSentinel, StringComparison.Ordinal));
        Assert.AreEqual("[redacted]", credential.ToString());
        var stored = await fixture.Gateway.Query("SELECT event_hash,status FROM integration_events WHERE trip_id=?", [Trip], default);
        Assert.AreEqual(1, stored.Rows.Count);
        Assert.AreEqual("confirmed", stored.Rows[0].GetProperty("status").GetString());
        Assert.AreEqual(64, stored.Rows[0].GetProperty("event_hash").GetString()!.Length);
        Assert.IsFalse(stored.Rows[0].GetRawText().Contains(Secret, StringComparison.Ordinal));
        var columns = await fixture.Gateway.Query("PRAGMA table_info(integration_events)", [], default);
        Assert.IsFalse(columns.Rows.Any(row => row.GetProperty("name").GetString() is "payload" or "secret" or "token"));
    }

    [TestMethod]
    public async Task Shared_provider_credential_revocation_applies_across_kinds_but_not_other_credentials()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("shared");
        var service = new IntegrationService(fixture.Gateway, fixture.Credentials,
            [new EmailIntegrationAdapter("shared"), new CalendarIntegrationAdapter("shared")], new FixedClock(),
            new IntegrationRetryPolicy(MaxAttempts: 3, InitialDelay: TimeSpan.Zero, MaxDelay: TimeSpan.Zero), fixture.Transport);
        var email = Event(IntegrationKind.Email, "shared", "email-before", 1, Now);
        var calendar = Event(IntegrationKind.Calendar, "shared", "calendar-before", 1, Now);
        Assert.IsTrue((await service.IngestAsync(Trip, Delivery(credential, email))).Succeeded);
        Assert.IsTrue((await service.IngestAsync(Trip, Delivery(credential, calendar))).Succeeded);
        Assert.IsTrue((await service.RevokeAsync(Trip, Owner, IntegrationKind.Email, "shared", credential.Id)).Succeeded);
        Assert.AreEqual(IntegrationFailure.Revoked, (await service.FetchAsync(Trip, Owner, IntegrationKind.Email, "shared", credential.Id)).Failure);
        Assert.AreEqual(IntegrationFailure.Revoked, (await service.FetchAsync(Trip, Owner, IntegrationKind.Calendar, "shared", credential.Id)).Failure);
        var after = Event(IntegrationKind.Calendar, "shared", "calendar-after", 2, Now.AddMinutes(1));
        Assert.AreEqual(IntegrationFailure.Revoked, (await service.IngestAsync(Trip, Delivery(credential, after))).Failure);
        var other = fixture.Credentials.Add("other");
        var separate = Event(IntegrationKind.Calendar, "other", "separate", 1, Now);
        Assert.IsTrue((await service.IngestAsync(Trip, Delivery(other, separate))).Succeeded);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Provider_rate_limits_timeouts_and_server_errors_retry_with_explicit_bounded_failures()
    {
        foreach (var failure in new[] { IntegrationFailure.RateLimited, IntegrationFailure.Timeout, IntegrationFailure.ServerError })
        {
            await using var fixture = await Fixture.Start();
            var credential = fixture.Credentials.Add("travel");
            fixture.Transport.Enqueue(failure, failure, failure);
            var result = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
            Assert.AreEqual(failure, result.Failure, failure.ToString());
            Assert.IsFalse(result.Succeeded);
            Assert.IsTrue(result.Retryable);
            Assert.AreEqual(3, result.Attempts);
            Assert.IsFalse(result.BookingConfirmed);
            Assert.AreEqual(3, fixture.Transport.Calls);
            var rows = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM integration_events WHERE trip_id=?", [Trip], default);
            Assert.AreEqual(0, rows.First!.Value.GetProperty("n").GetInt32());
        }
    }

    [TestMethod]
    public async Task Provider_retry_recovery_is_bounded_and_does_not_duplicate_effects()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        var evt = Event(IntegrationKind.Travel, "travel", "recovered", 4, Now);
        fixture.Transport.Enqueue(IntegrationFailure.RateLimited, IntegrationFailure.Timeout, evt);
        var result = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.IsTrue(result.Succeeded);
        Assert.IsNull(result.Failure);
        Assert.AreEqual(3, result.Attempts);
        Assert.IsFalse(result.BookingConfirmed);
        Assert.AreEqual(3, fixture.Transport.Calls);
        Assert.AreEqual("recovered", result.Value!.Events.Single().EventId);
        Assert.AreEqual(IntegrationEventStatus.Confirmed, result.Value.Events[0].Status);
        var initial = await fixture.Service.IngestAsync(Trip, Delivery(credential, result.Value.Events[0]));
        Assert.AreEqual(IntegrationEventOutcome.Accepted, initial.Value!.Outcome);
        fixture.Transport.Enqueue(evt);
        var duplicate = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.IsTrue(duplicate.Succeeded);
        Assert.AreEqual("recovered", duplicate.Value!.Events.Single().EventId);
        var duplicateIngest = await fixture.Service.IngestAsync(Trip, Delivery(credential, duplicate.Value.Events[0]));
        Assert.AreEqual(IntegrationEventOutcome.Duplicate, duplicateIngest.Value!.Outcome);
        var rows = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM integration_events WHERE trip_id=? AND event_id=?", [Trip, "recovered"], default);
        Assert.AreEqual(1, rows.First!.Value.GetProperty("n").GetInt32());
    }

    [TestMethod]
    public async Task Native_timeout_exception_is_bounded_and_a_cancellation_is_not_retried()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        fixture.Transport.Enqueue(new TimeoutException(), new TimeoutException(), new TimeoutException());
        var timeout = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.Timeout, timeout.Failure);
        Assert.AreEqual(3, timeout.Attempts);
        Assert.IsTrue(timeout.Retryable);
        Assert.IsFalse(timeout.BookingConfirmed);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A", cancellation.Token));
        Assert.AreEqual(3, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Default_provider_transport_is_unavailable_and_adapter_selection_is_isolated()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        var service = new IntegrationService(fixture.Gateway, fixture.Credentials, [new TravelIntegrationAdapter("travel")],
            new FixedClock(), new IntegrationRetryPolicy(MaxAttempts: 3, InitialDelay: TimeSpan.Zero, MaxDelay: TimeSpan.Zero));
        var unavailable = await service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.ProviderUnavailable, unavailable.Failure);
        Assert.IsFalse(unavailable.Succeeded);
        Assert.IsFalse(unavailable.Retryable);
        Assert.AreEqual(1, unavailable.Attempts);
        Assert.IsFalse(unavailable.BookingConfirmed);
        var wrongProvider = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "wrong", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.ProviderUnavailable, wrongProvider.Failure);
        var wrongKind = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Calendar, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.ProviderUnavailable, wrongKind.Failure);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Retry_policy_rejects_invalid_bounds_and_honors_single_attempt()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(MaxAttempts: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(MaxAttempts: 6));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(InitialDelay: TimeSpan.FromSeconds(-1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(InitialDelay: TimeSpan.FromSeconds(2), MaxDelay: TimeSpan.FromSeconds(1)));
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        fixture.Transport.Enqueue(IntegrationFailure.ServerError, IntegrationFailure.ServerError);
        var service = new IntegrationService(fixture.Gateway, fixture.Credentials, [new TravelIntegrationAdapter("travel")],
            new FixedClock(), new IntegrationRetryPolicy(MaxAttempts: 1, InitialDelay: TimeSpan.Zero, MaxDelay: TimeSpan.Zero), fixture.Transport);
        var failure = await service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.ServerError, failure.Failure);
        Assert.AreEqual(1, failure.Attempts);
        Assert.IsTrue(failure.Retryable);
        Assert.AreEqual(1, fixture.Transport.Calls);
        Assert.IsFalse(failure.BookingConfirmed);
    }

    [TestMethod]
    public async Task Provider_invalid_response_and_unavailable_credential_are_explicit_and_not_retried()
    {
        await using var fixture = await Fixture.Start();
        var missing = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", "missing", "booking-A");
        Assert.AreEqual(IntegrationFailure.CredentialUnavailable, missing.Failure);
        Assert.IsFalse(missing.Retryable);
        Assert.AreEqual(0, fixture.Transport.Calls);
        var credential = fixture.Credentials.Add("travel");
        fixture.Transport.Enqueue(IntegrationFailure.InvalidResponse);
        var invalid = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.InvalidResponse, invalid.Failure);
        Assert.IsFalse(invalid.Retryable);
        Assert.AreEqual(1, fixture.Transport.Calls);
        Assert.IsFalse(invalid.BookingConfirmed);
    }

    [TestMethod]
    public async Task Sourced_benefit_credit_and_spending_are_distinct_from_unsourced_unverified_suggestions()
    {
        await using var fixture = await Fixture.Start();
        foreach (var type in new[] { IntegrationSuggestionType.Benefit, IntegrationSuggestionType.Credit, IntegrationSuggestionType.Spending })
        {
            var kind = type == IntegrationSuggestionType.Benefit ? IntegrationKind.Loyalty : IntegrationKind.CreditCard;
            var provider = kind == IntegrationKind.CreditCard ? "creditcard" : "loyalty";
            var source = new IntegrationSuggestionSource(provider, kind, type, "fixture-reference", Now.AddMinutes(-10));
            var request = new IntegrationSuggestionRequest(kind, provider, type, source);
            var sourced = await fixture.Service.SuggestAsync(Trip, Owner, request);
            Assert.IsTrue(sourced.Succeeded);
            Assert.AreEqual(IntegrationSuggestionStatus.Sourced, sourced.Value!.Status);
            Assert.AreEqual("fixture-reference", sourced.Value.SourceReference);
            Assert.AreEqual(Now.AddMinutes(-10), sourced.Value.CheckedAt);
            Assert.IsFalse(sourced.Value.Guaranteed);
            Assert.IsFalse(sourced.Value.SpendingExecuted);
            Assert.IsFalse(sourced.BookingConfirmed);
            var noSource = await fixture.Service.SuggestAsync(Trip, Owner, new IntegrationSuggestionRequest(kind, provider, type));
            Assert.IsTrue(noSource.Succeeded);
            Assert.AreEqual(IntegrationSuggestionStatus.Unverified, noSource.Value!.Status);
            Assert.IsNull(noSource.Value.SourceReference);
            Assert.IsNull(noSource.Value.CheckedAt);
            Assert.IsFalse(noSource.Value.Guaranteed);
            Assert.IsFalse(noSource.Value.SpendingExecuted);
            var mismatched = await fixture.Service.SuggestAsync(Trip, Owner, request with { Source = source with { Provider = "unrelated" } });
            Assert.AreEqual(IntegrationSuggestionStatus.Unverified, mismatched.Value!.Status);
            Assert.IsFalse(mismatched.Value.Guaranteed);
            Assert.IsFalse(mismatched.Value.SpendingExecuted);
        }
        var travelBenefit = await fixture.Service.SuggestAsync(Trip, Owner, new IntegrationSuggestionRequest(IntegrationKind.Travel, "travel", IntegrationSuggestionType.Benefit));
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, travelBenefit.Value!.Status);
        var travelSource = new IntegrationSuggestionSource("travel", IntegrationKind.Travel, IntegrationSuggestionType.Benefit, "fixture:travel", Now);
        var sourcedTravel = await fixture.Service.SuggestAsync(Trip, Owner, new(IntegrationKind.Travel, "travel", IntegrationSuggestionType.Benefit, travelSource));
        Assert.AreEqual(IntegrationSuggestionStatus.Sourced, sourcedTravel.Value!.Status);
        Assert.AreEqual("fixture:travel", sourcedTravel.Value.SourceReference);
        var invalidSources = new[]
        {
            travelSource with { Kind = IntegrationKind.Loyalty }, travelSource with { Type = IntegrationSuggestionType.Credit },
            travelSource with { Reference = "invalid reference" }, travelSource with { CheckedAt = Now.AddSeconds(1) },
            travelSource with { CheckedAt = default }
        };
        foreach (var invalid in invalidSources)
        {
            var suggestion = await fixture.Service.SuggestAsync(Trip, Owner, new(IntegrationKind.Travel, "travel", IntegrationSuggestionType.Benefit, invalid));
            Assert.AreEqual(IntegrationSuggestionStatus.Unverified, suggestion.Value!.Status);
            Assert.IsNull(suggestion.Value.SourceReference);
            Assert.IsNull(suggestion.Value.CheckedAt);
            Assert.IsFalse(suggestion.Value.Guaranteed);
            Assert.IsFalse(suggestion.Value.SpendingExecuted);
        }
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.SuggestAsync(Trip, Owner,
            new IntegrationSuggestionRequest(IntegrationKind.Loyalty, "loyalty", IntegrationSuggestionType.Credit))).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.SuggestAsync(Trip, Editor,
            new IntegrationSuggestionRequest(IntegrationKind.Loyalty, "loyalty", IntegrationSuggestionType.Benefit))).Failure);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Default_provider_registration_denies_every_kind_without_a_live_transport()
    {
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("unregistered");
        var service = new IntegrationService(fixture.Gateway, fixture.Credentials, [], new FixedClock(), transport: fixture.Transport);
        foreach (var kind in Enum.GetValues<IntegrationKind>())
        {
            var result = await service.FetchAsync(Trip, Owner, kind, "unregistered", credential.Id);
            Assert.AreEqual(IntegrationFailure.ProviderUnavailable, result.Failure, kind.ToString());
            Assert.IsFalse(result.Succeeded);
            Assert.IsFalse(result.BookingConfirmed);
            Assert.IsFalse(result.Retryable);
        }
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Owner_import_only_fallback_is_isolated_for_every_kind_and_trip()
    {
        await using var fixture = await Fixture.Start();
        foreach (var kind in Enum.GetValues<IntegrationKind>())
        {
            var key = IntegrationContracts.Kind(kind);
            var source = "fixture:" + key;
            var selected = await fixture.Service.SelectFallbackAsync(Trip, Owner, kind, new("shared", source, Now.AddMinutes(-1)));
            Assert.IsTrue(selected.Succeeded, key);
            Assert.AreEqual(source, selected.Value!.Source);
            Assert.IsFalse(selected.Value.AutomaticSync);
            var read = await fixture.Service.FallbackAsync(Trip, Owner, kind, "shared");
            Assert.AreEqual(source, read.Value!.Source);
            Assert.AreEqual(Now.AddMinutes(-1), read.Value.CheckedAt);
            Assert.AreEqual(IntegrationFailure.NotFound, (await fixture.Service.FallbackAsync(OtherTrip, OtherOwner, kind, "shared")).Failure);
            Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.SelectFallbackAsync(Trip, Editor, kind, new("shared", source, Now))).Failure);
            Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.SelectFallbackAsync(Trip, Owner, kind,
                new("shared", source, Now, true))).Failure);
            Assert.AreEqual(source, (await fixture.Service.FallbackAsync(Trip, Owner, kind, "shared")).Value!.Source);
        }
        var other = await fixture.Service.SelectFallbackAsync(OtherTrip, OtherOwner, IntegrationKind.Loyalty, new("shared", "fixture:other", Now));
        Assert.IsTrue(other.Succeeded);
        Assert.AreEqual("fixture:other", (await fixture.Service.FallbackAsync(OtherTrip, OtherOwner, IntegrationKind.Loyalty, "shared")).Value!.Source);
        Assert.AreEqual("fixture:loyalty", (await fixture.Service.FallbackAsync(Trip, Owner, IntegrationKind.Loyalty, "shared")).Value!.Source);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Loyalty_planning_separates_balances_status_expiry_and_unverified_itinerary_estimates()
    {
        await using var fixture = await Fixture.Start();
        await Itinerary(fixture.Gateway, Trip, "arrival", "fixture:arrival", Now.AddHours(-1));
        await Itinerary(fixture.Gateway, Trip, "optional", "fixture:optional", null);
        var current = new IntegrationLoyaltySource("fixture:account", Now.AddSeconds(-59), 60);
        var stale = new IntegrationLoyaltySource("fixture:old", Now.AddSeconds(-60), 60);
        var unknown = new IntegrationLoyaltySource("fixture:unknown-age", Now.AddHours(-2));
        var request = new IntegrationLoyaltyPlanRequest(
            [new("loyalty", "Air Miles & More", IntegrationLoyaltyUnit.Miles, 1250.5m, "Gold", new(2026, 12, 20), new(2026, 12, 21), current),
             new("loyalty", "Hotel Points", IntegrationLoyaltyUnit.Points, 0, null, new(2026, 12, 20), null, stale),
             new("other", "Hotel Points", IntegrationLoyaltyUnit.Points, 20, "Silver", null, null, unknown),
             new("other", "Unverified", IntegrationLoyaltyUnit.Miles)],
            [new("arrival", "loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles, 125.25m, current),
             new("arrival", "loyalty", "Hotel Points", IntegrationLoyaltyUnit.Points, 0),
             new("optional", "other", "Hotel Points", IntegrationLoyaltyUnit.Points, 400, stale)]);
        fixture.Gateway.Statements.Clear();
        var result = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, request);
        Assert.IsTrue(result.Succeeded);
        Assert.IsFalse(result.BookingConfirmed);
        var plan = result.Value!;
        Assert.IsFalse(plan.Persisted);
        Assert.IsFalse(plan.SpendingExecuted);
        Assert.IsFalse(plan.RedemptionExecuted);
        Assert.IsFalse(plan.TransferExecuted);
        Assert.IsFalse(plan.ProviderVerified);
        Assert.AreEqual(4, plan.Accounts.Count);
        var miles = plan.Accounts[0];
        Assert.AreEqual(1250.5m, miles.Balance);
        Assert.AreEqual("Air Miles & More", miles.Program);
        Assert.AreEqual(IntegrationLoyaltyUnit.Miles, miles.Unit);
        Assert.AreEqual("Gold", miles.Status);
        Assert.AreEqual(IntegrationSuggestionStatus.Sourced, miles.Verification);
        Assert.AreEqual(IntegrationLoyaltyExpiryState.Expired, miles.StatusExpiry.State);
        Assert.AreEqual(IntegrationLoyaltyExpiryState.ExpiresToday, miles.BalanceExpiry.State);
        Assert.AreEqual(IntegrationLoyaltyFreshness.Current, miles.Source!.Freshness);
        Assert.AreEqual(59L, miles.Source.AgeSeconds);
        var points = plan.Accounts[1];
        Assert.AreEqual(0m, points.Balance);
        Assert.AreEqual(IntegrationLoyaltyUnit.Points, points.Unit);
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, points.Verification);
        Assert.AreEqual(IntegrationLoyaltyFreshness.Stale, points.Source!.Freshness);
        Assert.AreEqual("fixture:old", points.Source.Reference);
        Assert.AreEqual(60L, points.Source.AgeSeconds);
        Assert.AreEqual(IntegrationLoyaltyExpiryState.Unknown, points.BalanceExpiry.State);
        Assert.AreEqual(IntegrationSuggestionStatus.Sourced, plan.Accounts[2].Verification);
        Assert.AreEqual(IntegrationLoyaltyFreshness.Unknown, plan.Accounts[2].Source!.Freshness);
        Assert.IsNull(plan.Accounts[2].Source!.MaxAgeSeconds);
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, plan.Accounts[3].Verification);
        Assert.IsNull(plan.Accounts[3].Source);
        Assert.IsNull(plan.Accounts[3].Balance);
        Assert.AreEqual("arrival", plan.Itinerary[0].Key);
        Assert.AreEqual("fixture:arrival", plan.Itinerary[0].SourceReference);
        Assert.AreEqual(Now.AddHours(-1), plan.Itinerary[0].SourceCheckedAt);
        Assert.AreEqual("confirmed", plan.Itinerary[0].SourceStatus);
        Assert.IsNull(plan.Itinerary[1].SourceCheckedAt);
        Assert.AreEqual("unverified", plan.Itinerary[1].SourceStatus);
        Assert.AreEqual(2, plan.Itinerary[0].Rewards.Count);
        var reward = plan.Itinerary[0].Rewards[0];
        Assert.AreEqual("arrival", reward.ItineraryKey);
        Assert.AreEqual(125.25m, reward.Amount);
        Assert.AreEqual(IntegrationLoyaltyUnit.Miles, reward.Unit);
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, reward.Verification);
        Assert.IsTrue(reward.Estimated);
        Assert.IsFalse(reward.Guaranteed);
        Assert.AreEqual("fixture:account", reward.Source!.Reference);
        Assert.AreEqual(0m, plan.Itinerary[0].Rewards[1].Amount);
        Assert.IsNull(plan.Itinerary[0].Rewards[1].Source);
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, plan.Itinerary[1].Rewards.Single().Verification);
        Assert.AreEqual(IntegrationLoyaltyFreshness.Stale, plan.Itinerary[1].Rewards.Single().Source!.Freshness);
        Assert.AreEqual(2, fixture.Gateway.Statements.Count);
        Assert.IsTrue(fixture.Gateway.Statements.All(statement => statement.StartsWith("SELECT", StringComparison.Ordinal)));
        Assert.AreEqual(0, fixture.Transport.Calls);
        var repeat = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new());
        Assert.IsTrue(repeat.Succeeded);
        Assert.AreEqual(0, repeat.Value!.Accounts.Count);
        Assert.AreEqual(2, repeat.Value.Itinerary.Count);
        Assert.IsTrue(repeat.Value.Itinerary.All(entry => entry.Rewards.Count == 0));
    }

    [TestMethod]
    public async Task Loyalty_planning_rejects_invalid_targets_and_data_without_disclosing_other_trips()
    {
        await using var fixture = await Fixture.Start();
        await Itinerary(fixture.Gateway, Trip, "arrival", "fixture:mine", null);
        await Itinerary(fixture.Gateway, OtherTrip, "private", "fixture:other", null);
        var valid = new IntegrationLoyaltyRewardRequest("arrival", "loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles, 1);
        var account = new IntegrationLoyaltyAccountRequest("loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles);
        var forbidden = await fixture.Service.PlanLoyaltyAsync(Trip, Editor, new());
        Assert.AreEqual(IntegrationFailure.Forbidden, forbidden.Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.PlanLoyaltyAsync(Trip, OtherOwner, new())).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.PlanLoyaltyAsync(Trip, Viewer, new())).Failure);
        var crossTrip = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Rewards: [valid with { ItineraryKey = "private" }]));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, crossTrip.Failure);
        Assert.IsNull(crossTrip.Value);
        var mine = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Rewards: [valid]));
        Assert.AreEqual("arrival", mine.Value!.Itinerary.Single().Key);
        Assert.AreEqual("fixture:mine", mine.Value.Itinerary[0].SourceReference);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account, account]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account, account with { Program = "AIR MILES" }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account], Rewards: [valid with { Program = "AIR MILES", Unit = IntegrationLoyaltyUnit.Points }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: [valid, valid]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: [valid, valid with { Program = "AIR MILES", Unit = IntegrationLoyaltyUnit.Points }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Balance = -1 }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Provider = "bad provider" }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Unit = null }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Unit = (IntegrationLoyaltyUnit)9 }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Status = "bad:status" }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Source = new("fixture:age", Now, 0) }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: [account with { Source = new("fixture:age", Now, 31536001) }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: [valid with { Amount = null }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: [valid with { Amount = -1 }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: [valid with { ItineraryKey = "bad key" }]))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Accounts: Enumerable.Range(0, 101).Select(index => account with { Program = "Program-" + index }).ToArray()))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.PlanLoyaltyAsync(Trip, Owner,
            new(Rewards: Enumerable.Repeat(valid, 201).ToArray()))).Failure);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Loyalty_planning_rejects_control_characters_in_programs_and_statuses()
    {
        await using var fixture = await Fixture.Start();
        await Itinerary(fixture.Gateway, Trip, "arrival", "fixture:arrival", null);
        var account = new IntegrationLoyaltyAccountRequest("loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles);
        var reward = new IntegrationLoyaltyRewardRequest("arrival", "loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles, 1);
        foreach (var suffix in new[] { "\n", "\r\n", "\r", "\t" })
        {
            var invalidProgram = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts: [account with { Program = "Air Miles" + suffix }]));
            Assert.AreEqual(IntegrationFailure.InvalidRequest, invalidProgram.Failure);
            Assert.IsNull(invalidProgram.Value);
            var invalidStatus = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts: [account with { Status = "Gold" + suffix }]));
            Assert.AreEqual(IntegrationFailure.InvalidRequest, invalidStatus.Failure);
            Assert.IsNull(invalidStatus.Value);
            var invalidReward = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Rewards: [reward with { Program = "Air Miles" + suffix }]));
            Assert.AreEqual(IntegrationFailure.InvalidRequest, invalidReward.Failure);
            Assert.IsNull(invalidReward.Value);
        }
        var valid = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts: [account with { Status = "Gold" }], Rewards: [reward]));
        Assert.IsTrue(valid.Succeeded);
        Assert.AreEqual("Air Miles", valid.Value!.Accounts.Single().Program);
        Assert.AreEqual("Gold", valid.Value.Accounts.Single().Status);
        Assert.AreEqual("Air Miles", valid.Value.Itinerary.Single().Rewards.Single().Program);
    }

    [TestMethod]
    public async Task Loyalty_planning_marks_absent_invalid_and_future_sources_unverified_and_dates_active()
    {
        await using var fixture = await Fixture.Start();
        var active = new DateOnly(2026, 12, 23);
        var sources = new IntegrationLoyaltySource?[]
        {
            null, new("bad reference", Now), new("fixture:future", Now.AddSeconds(1)), new("fixture:default", default),
            new("fixture:now", Now, 1)
        };
        var requests = sources.Select((source, index) => new IntegrationLoyaltyAccountRequest("loyalty", "Program-" + index,
            IntegrationLoyaltyUnit.Points, 100, "Silver", active, active, source)).ToArray();
        var plan = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts: requests));
        Assert.IsTrue(plan.Succeeded);
        Assert.AreEqual(0, plan.Value!.Itinerary.Count);
        for (var index = 0; index < 4; index++)
        {
            Assert.AreEqual(IntegrationSuggestionStatus.Unverified, plan.Value.Accounts[index].Verification);
            Assert.IsNull(plan.Value.Accounts[index].Source);
            Assert.AreEqual(IntegrationLoyaltyExpiryState.Active, plan.Value.Accounts[index].StatusExpiry.State);
            Assert.AreEqual(active, plan.Value.Accounts[index].BalanceExpiry.Date);
        }
        Assert.AreEqual(IntegrationSuggestionStatus.Sourced, plan.Value.Accounts[4].Verification);
        Assert.AreEqual(IntegrationLoyaltyFreshness.Current, plan.Value.Accounts[4].Source!.Freshness);
        Assert.AreEqual(0L, plan.Value.Accounts[4].Source!.AgeSeconds);
        var sourceOnly = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts:
            [new("loyalty", "Source Only", IntegrationLoyaltyUnit.Miles, Source: new("fixture:source-only", Now))]));
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, sourceOnly.Value!.Accounts.Single().Verification);
        Assert.AreEqual("fixture:source-only", sourceOnly.Value.Accounts.Single().Source!.Reference);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Loyalty_planning_uses_trip_itinerary_dates_and_source_freshness_including_template_entries()
    {
        await using var fixture = await Fixture.Start();
        await Itinerary(fixture.Gateway, Trip, "template", "template", null);
        await fixture.Gateway.Query("UPDATE sources SET type='template',status='suggested' WHERE trip_id=? AND key='template'", [Trip], default);
        var source = "timed-source";
        await fixture.Gateway.Query("INSERT INTO sources(id,trip_id,key,reference,type,status,checked_at) VALUES(?,?,?,?,?,?,?)",
            [source, Trip, "timed", "fixture:timed", "fixture", "confirmed", Http.Stamp(Now.AddDays(-2))], default);
        await fixture.Gateway.Query("INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,starts_at_utc,ends_at_utc,time_zone,date_only,position) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
            ["timed-entry", Trip, "timed", "Timed entry", "arrival", "confirmed", source, "fixture:timed", "2026-12-21T01:30:00Z",
                "2026-12-21T02:30:00Z", "America/New_York", 0, 1], default);
        var reward = new IntegrationLoyaltyRewardRequest("timed", "loyalty", "Air Miles", IntegrationLoyaltyUnit.Miles, 25);
        var result = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Rewards:
            [reward, reward with { ItineraryKey = "template", Amount = 0 }]));
        Assert.IsTrue(result.Succeeded);
        var template = result.Value!.Itinerary.Single(entry => entry.Key == "template");
        Assert.AreEqual("2026-12-21", template.LocalDate);
        Assert.AreEqual("template", template.SourceReference);
        Assert.AreEqual("suggested", template.SourceStatus);
        Assert.IsNull(template.StartsAtUtc);
        Assert.AreEqual(0m, template.Rewards.Single().Amount);
        var timed = result.Value.Itinerary.Single(entry => entry.Key == "timed");
        Assert.AreEqual("2026-12-20", timed.LocalDate);
        Assert.AreEqual("2026-12-21T01:30:00Z", timed.StartsAtUtc);
        Assert.AreEqual("2026-12-21T02:30:00Z", timed.EndsAtUtc);
        Assert.AreEqual("America/New_York", timed.TimeZone);
        Assert.AreEqual("confirmed", timed.SourceStatus);
        Assert.AreEqual(Now.AddDays(-2), timed.SourceCheckedAt);
        await fixture.Gateway.Query("INSERT INTO m07_source_freshness(trip_id,source_id,stale,max_age_seconds,updated_at) VALUES(?,?,?,?,?)",
            [Trip, source, 1, 86400, Http.Stamp(Now)], default);
        var stale = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new());
        Assert.AreEqual("stale", stale.Value!.Itinerary.Single(entry => entry.Key == "timed").SourceStatus);
        Assert.AreEqual(Now.AddDays(-2), stale.Value.Itinerary.Single(entry => entry.Key == "timed").SourceCheckedAt);
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Owner_import_only_fallback_preserves_provenance_freshness_and_rejects_auto_sync()
    {
        await using var fixture = await Fixture.Start();
        var request = new IntegrationFallbackRequest("email", "owner-import-source", Now.AddHours(-2));
        var owner = await fixture.Service.SelectFallbackAsync(Trip, Owner, IntegrationKind.Email, request);
        Assert.IsTrue(owner.Succeeded);
        Assert.AreEqual("email", owner.Value!.Provider);
        Assert.AreEqual("owner-import-source", owner.Value.Source);
        Assert.AreEqual(Now.AddHours(-2), owner.Value.CheckedAt);
        Assert.IsFalse(owner.Value.AutomaticSync);
        var duplicate = await fixture.Service.SelectFallbackAsync(Trip, Owner, IntegrationKind.Email, request);
        Assert.IsTrue(duplicate.Succeeded);
        Assert.AreEqual("owner-import-source", duplicate.Value!.Source);
        Assert.AreEqual(Now.AddHours(-2), duplicate.Value.CheckedAt);
        Assert.IsFalse(duplicate.Value.AutomaticSync);
        var saved = await fixture.Service.FallbackAsync(Trip, Owner, IntegrationKind.Email, "email");
        Assert.IsTrue(saved.Succeeded);
        Assert.AreEqual("owner-import-source", saved.Value!.Source);
        Assert.AreEqual(Now.AddHours(-2), saved.Value.CheckedAt);
        Assert.IsFalse(saved.Value.AutomaticSync);
        Assert.AreEqual(IntegrationFailure.NotFound, (await fixture.Service.FallbackAsync(Trip, Owner, IntegrationKind.Calendar, "calendar")).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.FallbackAsync(Trip, Viewer, IntegrationKind.Email, "email")).Failure);
        var auto = await fixture.Service.SelectFallbackAsync(Trip, Owner, IntegrationKind.Email, request with { AutomaticSync = true });
        Assert.IsFalse(auto.Succeeded);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, auto.Failure);
        Assert.IsNull(auto.Value);
        Assert.IsFalse(auto.BookingConfirmed);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.SelectFallbackAsync(Trip, Owner, IntegrationKind.Email,
            request with { CheckedAt = Now.AddMinutes(1) })).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await fixture.Service.SelectFallbackAsync(Trip, Owner, IntegrationKind.Email,
            request with { Source = "" })).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.SelectFallbackAsync(Trip, Editor, IntegrationKind.Email, request)).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.SelectFallbackAsync(Trip, Viewer, IntegrationKind.Email, request)).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await fixture.Service.SelectFallbackAsync(Trip, OtherOwner, IntegrationKind.Email, request)).Failure);
        var credential = fixture.Credentials.Add("email");
        var evt = Event(IntegrationKind.Email, "email", "manual", 1, Now);
        Assert.IsTrue((await fixture.Service.IngestAsync(Trip, Delivery(credential, evt))).Succeeded);
        var rows = await fixture.Gateway.Query("SELECT source, checked_at, automatic_sync FROM integration_fallbacks WHERE trip_id=? AND provider=?", [Trip, "email"], default);
        Assert.AreEqual("owner-import-source", rows.First!.Value.GetProperty("source").GetString());
        Assert.AreEqual(0, rows.First.Value.GetProperty("automatic_sync").GetInt32());
        Assert.AreEqual(0, fixture.Transport.Calls);
    }

    [TestMethod]
    public async Task Migration_is_repeatable_and_keeps_trip_kind_provider_and_subject_isolation()
    {
        await using var fixture = await Fixture.Start();
        await fixture.Gateway.Query(IntegrationMigrationFixture.Migration("0006_m06.sql"), [], default);
        var credential = fixture.Credentials.Add("travel");
        var evt = Event(IntegrationKind.Travel, "travel", "isolation", 1, Now);
        Assert.IsTrue((await fixture.Service.IngestAsync(Trip, Delivery(credential, evt))).Succeeded);
        Assert.IsTrue((await fixture.Service.IngestAsync(OtherTrip, Delivery(credential, evt))).Succeeded);
        var otherSubject = Event(IntegrationKind.Travel, "travel", "other-subject", 1, Now) with { SubjectId = "another" };
        Assert.IsTrue((await fixture.Service.IngestAsync(Trip, Delivery(credential, otherSubject))).Succeeded);
        var counts = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM integration_events WHERE event_id=?", ["isolation"], default);
        Assert.AreEqual(2, counts.First!.Value.GetProperty("n").GetInt32());
        var state = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM integration_state WHERE trip_id=?", [Trip], default);
        Assert.AreEqual(2, state.First!.Value.GetProperty("n").GetInt32());
        var version = await fixture.Gateway.Query("SELECT COUNT(*) AS n FROM schema_migrations WHERE version=6", [], default);
        Assert.AreEqual(1, version.First!.Value.GetProperty("n").GetInt32());
    }

    [TestMethod]
    public async Task OTel_dependency_latency_retries_and_failures_do_not_expose_tokens_or_payloads()
    {
        var metrics = new ConcurrentBag<(string Name, double Value, string Tags)>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.integration.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, state) => metrics.Add((instrument.Name, value, Tags(tags))));
        meter.SetMeasurementEventCallback<double>((instrument, value, tags, state) => metrics.Add((instrument.Name, value, Tags(tags))));
        meter.Start();
        var activities = new ConcurrentBag<(string Name, string Tags)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName.StartsWith("integration.", StringComparison.Ordinal))
                    activities.Add((activity.OperationName, string.Join("|", activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"))));
            }
        };
        ActivitySource.AddActivityListener(listener);
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add("travel");
        fixture.Transport.Enqueue(IntegrationFailure.RateLimited, IntegrationFailure.Timeout, Event(IntegrationKind.Travel, "travel", "telemetry", 1, Now));
        var success = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.IsTrue(success.Succeeded);
        Assert.AreEqual(3, success.Attempts);
        fixture.Transport.Enqueue(IntegrationFailure.ServerError, IntegrationFailure.ServerError, IntegrationFailure.ServerError);
        var failure = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.ServerError, failure.Failure);
        await fixture.Service.RevokeAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id);
        var revoked = await fixture.Service.FetchAsync(Trip, Owner, IntegrationKind.Travel, "travel", credential.Id, "booking-A");
        Assert.AreEqual(IntegrationFailure.Revoked, revoked.Failure);
        var planning = await fixture.Service.PlanLoyaltyAsync(Trip, Owner, new(Accounts:
            [new("private-provider", "private-program", IntegrationLoyaltyUnit.Miles, 123, "private-status",
                Source: new("private-reference", Now))]));
        Assert.IsTrue(planning.Succeeded);
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.integration.retries"));
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.integration.duration" && item.Value >= 0));
        Assert.IsTrue(metrics.Any(item => item.Tags.Contains("server_error", StringComparison.OrdinalIgnoreCase) || item.Tags.Contains("ServerError", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(metrics.Any(item => item.Tags.Contains("revoked", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(activities.Any(item => item.Tags.Contains("travel", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(metrics.Any(item => item.Tags.Contains("integration.loyalty.plan", StringComparison.Ordinal) &&
            item.Tags.Contains("sourced", StringComparison.Ordinal)));
        var captured = string.Join("\n", metrics.Select(item => $"{item.Name}|{item.Tags}").Concat(activities.Select(item => $"{item.Name}|{item.Tags}")));
        Assert.IsFalse(captured.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(captured.Contains(PayloadSentinel, StringComparison.Ordinal));
        Assert.IsFalse(captured.Contains(Trip, StringComparison.Ordinal));
        Assert.IsFalse(captured.Contains(credential.Id, StringComparison.Ordinal));
        foreach (var privateValue in new[] { "private-provider", "private-program", "private-status", "private-reference" })
            Assert.IsFalse(captured.Contains(privateValue, StringComparison.Ordinal));
    }

    [TestMethod]
    public void Public_client_serialization_and_safe_logs_never_expose_provider_credentials_or_payloads()
    {
        var credential = new IntegrationCredential("credential", "travel", Secret);
        var evt = Event(IntegrationKind.Travel, "travel", "public", 1, Now);
        var snapshot = new IntegrationSnapshot(IntegrationKind.Travel, "travel", "booking-A", Now, [evt]);
        var serialized = JsonSerializer.Serialize(new { credential, snapshot });
        Assert.IsFalse(serialized.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains(PayloadSentinel, StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("Secret", StringComparison.Ordinal));
        Assert.IsFalse(serialized.Contains("Payload", StringComparison.Ordinal));
        Assert.AreEqual("[redacted]", credential.ToString());
        var logs = new ConcurrentQueue<string>();
        using (var factory = LoggerFactory.Create(builder => builder.AddOpenTelemetry(options =>
        {
            options.AddProcessor(new SafeLogProcessor());
            options.AddProcessor(new CaptureLogs(logs));
        })))
        {
            var logger = factory.CreateLogger("Travel.Api.Integrations");
            logger.LogInformation("provider event {Operation} {Outcome} {Token} {Payload}", "integration.fetch", "timeout", Secret, PayloadSentinel);
        }
        Assert.IsTrue(logs.Any(log => log.StartsWith("request|", StringComparison.Ordinal)));
        Assert.IsTrue(logs.Any(log => log.Contains("Operation=integration.fetch", StringComparison.Ordinal) &&
            log.Contains("Outcome=timeout", StringComparison.Ordinal)));
        Assert.IsFalse(logs.Any(log => log.Contains(Secret, StringComparison.Ordinal) || log.Contains(PayloadSentinel, StringComparison.Ordinal)));
    }

    private static async Task AdapterContract(IntegrationKind kind, string provider, IIntegrationAdapter adapter)
    {
        Assert.AreEqual(kind, adapter.Kind);
        Assert.AreEqual(provider, adapter.Provider);
        await using var fixture = await Fixture.Start();
        var credential = fixture.Credentials.Add(provider);
        var evt = Event(kind, provider, provider + "-success", 1, Now) with { SubjectId = "subject-A" };
        fixture.Transport.Enqueue(evt);
        var request = new IntegrationProviderRequest(provider, kind, "subject-A");
        var fetched = await adapter.FetchAsync(request, credential, fixture.Transport, default);
        Assert.AreEqual(provider, fetched.Single().Provider);
        Assert.AreEqual(kind, fetched[0].Kind);
        Assert.AreEqual("subject-A", fetched[0].SubjectId);
        Assert.AreEqual(provider + "-success", fetched[0].EventId);
        Assert.AreEqual(1L, fetched[0].Sequence);
        Assert.AreEqual(Now, fetched[0].OccurredAt);
        Assert.AreEqual(IntegrationEventStatus.Confirmed, fetched[0].Status);
        Assert.AreEqual(request, fixture.Transport.Requests.Single());
        Assert.AreSame(credential, fixture.Transport.Credentials.Single());
        var accepted = await fixture.Service.IngestAsync(Trip, Delivery(credential, fetched[0]));
        Assert.IsTrue(accepted.Succeeded);
        Assert.AreEqual(IntegrationEventOutcome.Accepted, accepted.Value!.Outcome);
        var invalid = await fixture.Service.IngestAsync(Trip, Delivery(credential, fetched[0] with { EventId = provider + "-invalid", Sequence = 2 }) with { Signature = "not-valid" });
        Assert.AreEqual(IntegrationFailure.InvalidSignature, invalid.Failure);
        Assert.IsFalse(invalid.Succeeded);
        Assert.IsFalse(invalid.BookingConfirmed);
        var rows = await fixture.Gateway.Query("SELECT event_id FROM integration_events WHERE trip_id=? AND provider=?", [Trip, provider], default);
        Assert.AreEqual(provider + "-success", rows.Rows.Single().GetProperty("event_id").GetString());
    }

    private static IntegrationEvent Event(IntegrationKind kind, string provider, string id, long sequence, DateTimeOffset occurredAt,
        IntegrationEventStatus status = IntegrationEventStatus.Confirmed) =>
        new(id, sequence, occurredAt, kind, provider, kind == IntegrationKind.Travel ? "booking-A" : "subject-A", status,
            JsonSerializer.Serialize(new { marker = id, privateValue = PayloadSentinel }));

    private static IntegrationDelivery Delivery(IntegrationCredential credential, IntegrationEvent evt) =>
        new(evt.Provider, evt.Kind, credential.Id, evt.EventId, evt.Sequence, evt.OccurredAt, IntegrationSignature.Sign(credential, evt),
            evt.Payload, evt.SubjectId, evt.Status);

    private static async Task Itinerary(TestGateway gateway, string trip, string key, string reference, DateTimeOffset? checkedAt)
    {
        var source = trip + "-" + key;
        await gateway.Query("INSERT INTO sources(id,trip_id,key,reference,type,status,checked_at) VALUES(?,?,?,?,?,?,?)",
            [source, trip, key, reference, "fixture", "confirmed", checkedAt is { } time ? Http.Stamp(time) : null], default);
        await gateway.Query("INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,local_date,date_only,position) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            [source, trip, key, key, "activity", "confirmed", source, reference, "2026-12-21", 1, 0], default);
    }

    private static string Tags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var values = new List<string>();
        foreach (var tag in tags) values.Add($"{tag.Key}={tag.Value}");
        return string.Join("|", values);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TestGateway Gateway { get; }
        public Credentials Credentials { get; } = new();
        public ScriptedTransport Transport { get; } = new();
        public IntegrationService Service { get; }

        private Fixture(TestGateway gateway)
        {
            Gateway = gateway;
            IIntegrationAdapter[] adapters =
            [
                new EmailIntegrationAdapter("email"),
                new CalendarIntegrationAdapter("calendar"),
                new TravelIntegrationAdapter("travel"),
                new LoyaltyIntegrationAdapter("loyalty"),
                new CreditCardIntegrationAdapter("creditcard")
            ];
            Service = new IntegrationService(gateway, Credentials, adapters, new FixedClock(),
                new IntegrationRetryPolicy(MaxAttempts: 3, InitialDelay: TimeSpan.Zero, MaxDelay: TimeSpan.Zero), Transport);
        }

        public static async Task<Fixture> Start()
        {
            var gateway = await IntegrationMigrationFixture.Start();
            var now = Now.ToString("O");
            await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", [Owner, "Owner", 1, now], default);
            await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", [Editor, "Editor", 0, now], default);
            await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", [Viewer, "Viewer", 0, now], default);
            await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", [OtherOwner, "Other owner", 0, now], default);
            await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "integration-trip", "Integration trip", now, now], default);
            await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [OtherTrip, "integration-other", "Other trip", now, now], default);
            await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", [Trip, Owner, "owner", now], default);
            await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", [Trip, Editor, "editor", now], default);
            await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", [Trip, Viewer, "viewer", now], default);
            await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", [OtherTrip, OtherOwner, "owner", now], default);
            return new Fixture(gateway);
        }

        public ValueTask DisposeAsync() { Gateway.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CaptureLogs(ConcurrentQueue<string> logs) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data) =>
            logs.Enqueue(data.Body + "|" + string.Join("|", data.Attributes?.Select(item => $"{item.Key}={item.Value}") ?? []));
    }

    private sealed class Credentials : IIntegrationCredentialStore
    {
        private readonly Dictionary<string, IntegrationCredential> credentials = [];
        public IntegrationCredential Add(string provider)
        {
            var credential = new IntegrationCredential("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", provider, Secret);
            credentials[provider] = credential;
            return credential;
        }
        public Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token) =>
            Task.FromResult(credentials.TryGetValue(provider, out var credential) && credential.Id == credentialId ? credential : null);
    }

    private sealed class ScriptedTransport : IIntegrationProviderTransport
    {
        private readonly Queue<object> steps = new();
        private readonly List<IntegrationProviderRequest> requests = [];
        private readonly List<IntegrationCredential> credentials = [];
        public IReadOnlyList<IntegrationProviderRequest> Requests => requests;
        public IReadOnlyList<IntegrationCredential> Credentials => credentials;
        public int Calls => requests.Count;
        public void Enqueue(params object[] values) { foreach (var value in values) steps.Enqueue(value); }
        public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, CancellationToken token)
        {
            requests.Add(request);
            credentials.Add(credential);
            if (steps.Count == 0) return Task.FromResult<IReadOnlyList<IntegrationEvent>>([]);
            var step = steps.Dequeue();
            if (step is IntegrationFailure failure) throw new IntegrationProviderException(failure, failure == IntegrationFailure.RateLimited ? TimeSpan.Zero : null);
            if (step is IntegrationEvent evt) return Task.FromResult<IReadOnlyList<IntegrationEvent>>([evt]);
            if (step is Exception exception) throw exception;
            throw new InvalidOperationException("Unknown fixture step");
        }
    }
}
