using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapDraftTests
{
    [TestMethod]
    public void Merge_fills_empty_segment_text_and_rejects_conflicts()
    {
        string[] fields =
        [
            "start_airport_code", "end_airport_code", "start_city_name", "end_city_name",
            "start_station_name", "end_station_name", "start_location", "end_location",
            "marketing_airline_code", "marketing_airline", "marketing_flight_number", "carrier", "number", "unmapped"
        ];
        foreach (var field in fields)
        {
            var merged = TripItDrafts.Merge(Root(Parent("\"Segment\":{\"id\":\"111\",\"" + field + "\":null}")),
                [Root(Parent("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"SYN\"}"))]);
            Assert.IsTrue(merged.GetRawText().Contains("SYN", StringComparison.Ordinal));
            if (field == "unmapped")
                TripItDrafts.Merge(Root(Parent("\"Segment\":{\"id\":\"111\",\"unmapped\":\"AA\"}")), [Root(Parent("\"Segment\":{\"id\":\"111\",\"unmapped\":\"ZZ\"}"))]);
            else
                Assert.ThrowsExactly<TripItException>(() => TripItDrafts.Merge(
                    Root(Parent("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"AA\"}")),
                    [Root(Parent("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"ZZ\"}"))]));
        }
    }

    [TestMethod]
    public void Merge_fills_complementary_dates_flags_and_address_fields()
    {
        var left = Parent("\"is_cancelled\":null,\"StartDateTime\":{\"date\":\"2027-04-02\"},\"Address\":{\"city\":null},\"description\":null");
        var right = Parent("\"is_cancelled\":false,\"StartDateTime\":{\"time\":\"09:30\",\"timezone\":\"UTC\",\"utc_offset\":\"Z\"},\"EndDateTime\":\"2027-04-03\",\"Address\":{\"address\":\"1 Synthetic Way\"},\"description\":\"Synthetic stay\"");
        var merged = TripItDrafts.Merge(Root("LodgingObject", left), [Root("LodgingObject", right)]);
        var item = TripItDrafts.Map("100", merged, DateTimeOffset.UnixEpoch).Items.Single(value => value.Kind == "Lodging");
        Assert.AreEqual("2027-04-03", item.Time!.LocalEnd);
        Assert.AreEqual("Synthetic stay", item.Description.Value);
        Assert.IsFalse(item.Cancelled);
    }

    private static string Parent(string fields) => "{\"id\":\"101\",\"trip_id\":\"100\"," + fields + "}";

    private static JsonElement Root(string parent) => Root("AirObject", parent);

    private static JsonElement Root(string type, string parent) =>
        JsonSerializer.Deserialize<JsonElement>("{\"Trip\":{\"id\":\"100\"},\"" + type + "\":" + parent + "}");
}
