using System.Net;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItDraftReviewTests
{
    [TestMethod]
    public void Flight_segment_identity_and_start_and_end_zones_are_visible()
    {
        var root = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","display_name":"Your flight","Segment":{"id":"111","marketing_airline_code":"UA","marketing_flight_number":"24","StartDateTime":{"date":"2027-04-02","time":"09:30","timezone":"America/Los_Angeles"},"EndDateTime":{"date":"2027-04-02","time":"12:30","timezone":"America/Chicago"}}}}""");
        var item = TripItDrafts.Map("100", root, DateTimeOffset.UnixEpoch).Items.Single(value => value.Kind == "Flight");
        Assert.AreEqual("Your flight (UA 24)", item.Title.Value);
        Assert.AreEqual("America/Los_Angeles", item.Time!.StartTimeZone);
        Assert.AreEqual("America/Chicago", item.Time.EndTimeZone);
        Assert.AreEqual("America/Los_Angeles", item.Time.TimeZone);
    }

    [TestMethod]
    public void Max_page_is_null_only_when_absent()
    {
        Assert.IsNull(TripItDrafts.MaxPage(Json("{}")));
        Assert.IsNull(TripItDrafts.MaxPage(Json("""{"page_num":1}""")));
        Assert.AreEqual(1, TripItDrafts.MaxPage(Json("""{"max_page":1}""")));
        Assert.AreEqual(10000, TripItDrafts.MaxPage(Json("""{"max_page":"10000"}""")));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("\"\"")]
    [DataRow("\" \"")]
    [DataRow("\"invalid\"")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("10001")]
    [DataRow("1.5")]
    [DataRow("true")]
    [DataRow("[]")]
    [DataRow("{}")]
    public void Present_invalid_max_page_rejects_the_provider_response(string value)
    {
        var exception = Assert.ThrowsExactly<TripItException>(() =>
            TripItDrafts.MaxPage(Json("{\"max_page\":" + value + "}")));

        Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
        Assert.AreEqual("tripit_invalid_response", exception.Code);
    }

    [TestMethod]
    public void Unknown_segments_with_different_cancellation_are_preserved_independent_of_order_and_count()
    {
        var first = Map("""[{},{"is_cancelled":true}]""");
        var reversed = Map("""[{"is_cancelled":true},{}]""");
        var expanded = Map("""[{"is_canceled":true},{},{"is_cancelled":false}]""");
        var single = Map("""{"is_cancelled":true}""");

        var flights = first.Items.Where(item => item.Kind == "Flight").ToArray();
        Assert.AreEqual(2, flights.Length);
        Assert.AreEqual(2, flights.Select(item => item.Key).Distinct().Count());
        Assert.AreEqual(2, flights.Select(item => item.ProviderSegmentId).Distinct().Count());
        Assert.IsTrue(flights.All(item => item.Reference.Value == "101" && item.ProviderObjectId == "101"));
        Assert.IsFalse(flights.Single(item => !item.Cancelled).Status.Status == "Cancelled");
        Assert.AreEqual("cancelled", flights.Single(item => item.Cancelled).Status.Value);
        Assert.IsTrue(first.Warnings.Contains("ambiguous_segment_identity:air"));
        Assert.IsFalse(first.Warnings.Contains("duplicate_object_reference"));
        CollectionAssert.AreEquivalent(flights.Select(item => item.Key).ToArray(),
            reversed.Items.Where(item => item.Kind == "Flight").Select(item => item.Key).ToArray());
        CollectionAssert.AreEquivalent(flights.Select(item => item.Key).ToArray(),
            expanded.Items.Where(item => item.Kind == "Flight").Select(item => item.Key).ToArray());
        Assert.AreEqual(flights.Single(item => item.Cancelled).Key, single.Items.Single(item => item.Kind == "Flight").Key);
    }

    [TestMethod]
    public void Identical_unknown_segments_warn_and_deduplicate_without_conflicting_data()
    {
        var draft = Map("""[{},{},{"is_cancelled":false}]""");

        Assert.AreEqual(1, draft.Items.Count(item => item.Kind == "Flight"));
        Assert.IsFalse(draft.Items.Single(item => item.Kind == "Flight").Cancelled);
        Assert.IsTrue(draft.Warnings.Contains("ambiguous_segment_identity:air"));
        Assert.IsTrue(draft.Warnings.Contains("duplicate_object_reference"));
    }

    [TestMethod]
    public void Conflicting_duplicate_keys_reject_the_provider_response()
    {
        var identified = Assert.ThrowsExactly<TripItException>(() =>
            Map("""[{"id":"111"},{"id":"111","is_cancelled":true}]"""));
        var knownIdentity = Assert.ThrowsExactly<TripItException>(() =>
            Map("""[{"start_airport_code":"A"},{"start_airport_code":"A","is_cancelled":true}]"""));

        Assert.AreEqual(HttpStatusCode.BadGateway, identified.Status);
        Assert.AreEqual("tripit_invalid_response", identified.Code);
        Assert.AreEqual(HttpStatusCode.BadGateway, knownIdentity.Status);
        Assert.AreEqual("tripit_invalid_response", knownIdentity.Code);
    }

    [TestMethod]
    public void Segment_cancellation_aliases_and_parent_cancellation_keep_keys_stable()
    {
        var aliases = new[] { """{"is_cancelled":true}""", """{"is_canceled":true}""", """{"Status":{"flight_status":"400"}}""" };
        var keys = aliases.Select(alias => Map(alias).Items.Single(item => item.Kind == "Flight").Key).ToArray();

        Assert.AreEqual(1, keys.Distinct().Count());
        var parent = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","is_cancelled":true,"Segment":[{},{"is_cancelled":true}]}}""");
        var flights = TripItDrafts.Map("100", parent, DateTimeOffset.UnixEpoch).Items.Where(item => item.Kind == "Flight").ToArray();
        Assert.AreEqual(2, flights.Length);
        Assert.IsTrue(flights.All(item => item.Cancelled && item.Status.Status == "Cancelled"));
        Assert.AreEqual(keys[0], flights.Single(item => item.ProviderSegmentId == "unknown:cancelled").Key);
    }

    [TestMethod]
    public void Merging_repeated_parent_objects_keeps_distinct_segments_and_rejects_conflicting_keys()
    {
        var first = Root("""{}""");
        var second = Root("""{"is_cancelled":true}""");
        var merged = TripItDrafts.Merge(first, [second]);
        var reversed = TripItDrafts.Merge(second, [first]);
        var flights = TripItDrafts.Map("100", merged, DateTimeOffset.UnixEpoch).Items.Where(item => item.Kind == "Flight").ToArray();
        var reversedFlights = TripItDrafts.Map("100", reversed, DateTimeOffset.UnixEpoch).Items.Where(item => item.Kind == "Flight").ToArray();

        Assert.AreEqual(2, flights.Length);
        CollectionAssert.AreEquivalent(flights.Select(item => item.Key).ToArray(), reversedFlights.Select(item => item.Key).ToArray());
        var repeated = TripItDrafts.Merge(first, [first]);
        var duplicate = TripItDrafts.Map("100", repeated, DateTimeOffset.UnixEpoch);
        Assert.AreEqual(1, duplicate.Items.Count(item => item.Kind == "Flight"));
        Assert.IsFalse(duplicate.Warnings.Contains("duplicate_object_reference"));

        var identified = Root("""{"id":"111"}""");
        var conflicting = Root("""{"id":"111","is_cancelled":true}""");
        var exception = Assert.ThrowsExactly<TripItException>(() =>
            TripItDrafts.Map("100", TripItDrafts.Merge(identified, [conflicting]), DateTimeOffset.UnixEpoch));
        Assert.AreEqual("tripit_invalid_response", exception.Code);
    }

    private static TripItDraft Map(string segments) => TripItDrafts.Map("100", Root(segments), DateTimeOffset.UnixEpoch);

    private static JsonElement Root(string segments) =>
        Json("{\"Trip\":{\"id\":\"100\"},\"AirObject\":{\"id\":\"101\",\"Segment\":" + segments + "}}");

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
