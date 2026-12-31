using System.Net;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItDraftCoverageTests
{
    private static readonly DateTimeOffset Checked = DateTimeOffset.UnixEpoch;

    [TestMethod]
    public void Map_Provider_shapes_unknown_fields_and_fallbacks_are_explicit()
    {
        var root = Json("""
            {"Trip":{"id":"100","primary_location":"Synthetic location"},"LodgingObject":[
              {"id":"101","name":"Hotel","Address":{"city":"Synthetic city"},"text":"description","StartDateTime":{"date":"2027-04-02","time":"10:00","utc_offset":"+05:30"}},
              {"id":"102","trip_id":"200"},{"id":"invalid"},{"id":"103","is_cancelled":"true","StartDateTime":{"date":"2027-04-03","time":"11:00","utc_offset":"+15:00"}},
              {"id":104,"display_name":true}],"WeatherObject":{"id":"105","description":"private","name":"Weather"},
              "PrivateObject":{"id":"106"},"Invalid-Object":{"id":"107"}}
            """);
        var draft = TripItDrafts.Map("100", root, Checked);
        var hotel = draft.Items.Single(item => item.ProviderObjectId == "101");
        Assert.AreEqual("Hotel", hotel.Title.Value);
        Assert.AreEqual("Synthetic city", hotel.Location.Value);
        Assert.AreEqual("description", hotel.Description.Value);
        Assert.AreEqual("2027-04-02T04:30:00Z", hotel.Time!.StartsAtUtc);
        var unresolved = draft.Items.Single(item => item.ProviderObjectId == "103");
        Assert.IsTrue(unresolved.Cancelled);
        Assert.IsNull(unresolved.Time!.StartsAtUtc);
        Assert.IsFalse(unresolved.Time.Floating);
        var weather = draft.Items.Single(item => item.ProviderObjectId == "105");
        Assert.AreEqual("Unknown", weather.Kind);
        Assert.IsNull(weather.Description.Value);
        Assert.Contains("provider_type:weather", weather.UnknownFields);
        foreach (var warning in new[] { "trip_mismatch:lodging", "missing_object_id:lodging", "missing_object_title:lodging",
            "missing_object_time:lodging", "unresolved_zoned_time:lodging", "unsupported_object_type:PrivateObject",
            "unsupported_object_type:unknown", "missing_trip_start_date", "missing_trip_end_date" })
            Assert.Contains(warning, draft.Warnings);
        Assert.AreEqual("Synthetic location", draft.Items[0].Location.Value);
    }

    [TestMethod]
    public void Map_Segment_aliases_and_location_precedence_preserve_identity_and_cancellation()
    {
        var root = Json("""
            {"Trip":{"id":"100"},"RailObject":{"id":"101","primary_location":"Fallback","Segment":[
              {"id":"111","start_station_name":"Origin","end_station_name":"Destination","start_location":"ignored","end_location":"ignored"},
              {"id":"112","start_location":"Only","is_canceled":"false"},
              {"id":"113","end_location":"End","is_canceled":"true"},
              {"id":"114","number":"14","carrier":"Synthetic","DateTime":{"date":"2027-04-02","time":"09:30","utc_offset":"-05:00"}}
            ]}}
            """);
        var draft = TripItDrafts.Map("100", root, Checked);
        var items = draft.Items.Where(item => item.Kind == "GroundTransport").ToDictionary(item => item.ProviderSegmentId!);
        Assert.AreEqual("Origin -> Destination", items["111"].Location.Value);
        Assert.AreEqual("Only", items["112"].Location.Value);
        Assert.AreEqual("End", items["113"].Location.Value);
        Assert.IsTrue(items["113"].Cancelled);
        Assert.IsFalse(items["112"].Cancelled);
        Assert.AreEqual("Fallback", items["114"].Location.Value);
        Assert.AreEqual("2027-04-02T14:30:00Z", items["114"].Time!.StartsAtUtc);
        Assert.IsFalse(draft.Warnings.Contains("duplicate_object_reference"));
    }

    [TestMethod]
    public void Merge_Complementary_dates_and_arrays_recover_from_invalid_or_empty_shapes()
    {
        var left = Json("""{"Trip":{"id":"100"},"LodgingObject":{"id":"101","display_name":[],"Address":[],"StartDateTime":{"date":"2027-04-02","time":null},"is_cancelled":false}}""");
        var right = Json("""{"Trip":{"id":"100"},"LodgingObject":{"id":"101","display_name":"Hotel","Address":{"address":"Street"},"StartDateTime":{"time":"10:00","timezone":"UTC"},"EndDateTime":{"date":"2027-04-03"}}}""");
        var merged = TripItDrafts.Merge(left, [right]);
        var item = TripItDrafts.Map("100", merged, Checked).Items.Single(value => value.Kind == "Lodging");
        Assert.AreEqual("Hotel", item.Title.Value);
        Assert.AreEqual("Street", item.Location.Value);
        Assert.AreEqual("2027-04-02T10:00:00Z", item.Time!.StartsAtUtc);
        Assert.AreEqual("2027-04-03", item.Time.LocalEnd);
        Assert.IsFalse(item.Cancelled);
        var invalid = Json("""{"Trip":{"id":"100"},"AirObject":{"id":"101","Segment":{"id":"111","StartDateTime":{"date":"2027-04-02","time":"bad"}}}}""");
        var error = Assert.ThrowsExactly<TripItException>(() => TripItDrafts.Merge(invalid, []));
        Assert.AreEqual(HttpStatusCode.BadGateway, error.Status);
        Assert.AreEqual("tripit_invalid_response", error.Code);
    }

    [TestMethod]
    public void Trips_and_warnings_ignore_invalid_ids_and_distinguish_absent_metadata()
    {
        var root = Json("""
            {"Trip":[{"id":"100","display_name":"Synthetic","start_date":"2027-04-02","end_date":"2027-04-03"},
            {"id":"101","start_date":"invalid","end_date":null},{"id":"x"},{"id":true},{}]}
            """);
        var trips = TripItDrafts.Trips(root);
        Assert.HasCount(2, trips);
        Assert.AreEqual("100", trips[0].Id);
        Assert.AreEqual("Synthetic", trips[0].Title);
        Assert.AreEqual("101", trips[1].Id);
        Assert.AreEqual("invalid", trips[1].StartDate);
        var warnings = TripItDrafts.TripWarnings(root);
        foreach (var warning in new[] { "missing_trip_id", "missing_trip_title", "missing_trip_start_date", "missing_trip_end_date" })
            Assert.Contains(warning, warnings);
        var error = Assert.ThrowsExactly<TripItException>(() => TripItDrafts.Map("missing", root, Checked));
        Assert.AreEqual(HttpStatusCode.NotFound, error.Status);
        Assert.AreEqual("tripit_not_found", error.Code);
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
}
