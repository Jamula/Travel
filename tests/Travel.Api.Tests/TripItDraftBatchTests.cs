using System.Net;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItDraftBatchTests
{
    [TestMethod]
    public void Repeated_parents_reject_conflicting_mapped_fields_in_either_order()
    {
        (string Type, string Left, string Right)[] conflicts =
        [
            ("LodgingObject", "\"is_cancelled\":true", "\"is_cancelled\":false"),
            ("LodgingObject", "\"is_cancelled\":true", "\"is_canceled\":false"),
            ("LodgingObject", "\"is_canceled\":false", "\"is_cancelled\":\"true\""),
            ("LodgingObject", "\"display_name\":\"First\"", "\"display_name\":\"Second\""),
            ("LodgingObject", "\"name\":\"First\"", "\"display_name\":\"Second\""),
            ("LodgingObject", "\"primary_location\":\"First\"", "\"Address\":{\"address\":\"Second\"}"),
            ("LodgingObject", "\"Address\":{\"address\":\"First\"}", "\"Address\":{\"address\":\"Second\"}"),
            ("LodgingObject", "\"description\":\"First\"", "\"text\":\"Second\""),
            ("LodgingObject", "\"trip_id\":\"100\"", "\"trip_id\":\"200\""),
            ("LodgingObject", "\"StartDateTime\":{\"date\":\"2027-04-02\"}", "\"StartDateTime\":{\"date\":\"2027-04-03\"}"),
            ("LodgingObject", "\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\"}", "\"StartDateTime\":{\"time\":\"11:00\"}"),
            ("LodgingObject", "\"StartDateTime\":{\"timezone\":\"UTC\"}", "\"StartDateTime\":{\"timezone\":\"Europe/London\"}"),
            ("LodgingObject", "\"StartDateTime\":{\"utc_offset\":\"+01:00\"}", "\"StartDateTime\":{\"utc_offset\":\"+02:00\"}"),
            ("LodgingObject", "\"StartDateTime\":\"2027-04-02\"", "\"CheckInDateTime\":\"2027-04-03\""),
            ("LodgingObject", "\"StartDateTime\":{\"date\":\"2027-04-02\"}", "\"CheckInDateTime\":\"2027-04-03\""),
            ("LodgingObject", "\"EndDateTime\":\"2027-04-02\"", "\"CheckOutDateTime\":{\"date\":\"2027-04-03\"}"),
            ("LodgingObject", "\"date\":\"2027-04-02\"", "\"start_date\":\"2027-04-03\"")
        ];

        foreach (var (type, left, right) in conflicts)
        {
            Reject(Root(type, Parent(left), Parent(right)));
            Reject(Root(type, Parent(right), Parent(left)));
            RejectMerge(type, Parent(left), Parent(right));
            RejectMerge(type, Parent(right), Parent(left));
        }
        Reject(Root("LodgingObject", Parent("\"is_cancelled\":true,\"is_canceled\":false")));
    }

    [TestMethod]
    public void Repeated_parents_merge_complementary_fields_and_ignore_unmapped_conflicts()
    {
        var first = Parent("\"is_cancelled\":true,\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\"},\"Address\":{\"city\":\"First\"},\"description\":\"Known\",\"provider_private\":\"first\"");
        var second = Parent("\"is_canceled\":true,\"StartDateTime\":{\"timezone\":\"UTC\",\"utc_offset\":\"Z\"},\"EndDateTime\":\"2027-04-03\",\"Address\":{\"address\":\"First\"},\"provider_private\":\"second\"");

        foreach (var values in new[] { new[] { first, second }, new[] { second, first } })
        {
            var merged = TripItDrafts.Merge(Root("LodgingObject", values[0]), [Root("LodgingObject", values[1])]);
            var draft = Map(merged);
            var item = draft.Items.Single(item => item.Kind == "Lodging");

            Assert.AreEqual("2027-04-02T10:00:00Z", item.Time!.StartsAtUtc);
            Assert.AreEqual("2027-04-03", item.Time.LocalEnd);
            Assert.IsTrue(item.Cancelled);
            Assert.AreEqual("Known", item.Description.Value);
            Assert.IsFalse(draft.Warnings.Contains("duplicate_object_reference"));
        }

        var invalid = Parent("\"StartDateTime\":\"not-a-date\",\"display_name\":\"\",\"is_cancelled\":\"invalid\"");
        var valid = Parent("\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\"},\"display_name\":\"Known\",\"is_cancelled\":false");
        var recovered = Map(TripItDrafts.Merge(Root("LodgingObject", invalid), [Root("LodgingObject", valid)]))
            .Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-04-02", recovered.Time!.LocalDate);
        Assert.AreEqual("Known", recovered.Title.Value);
        Assert.IsFalse(recovered.Cancelled);
    }

    [TestMethod]
    public void Invalid_nested_and_string_dates_are_unknown_and_trigger_existing_warnings()
    {
        (string Type, string Fields)[] cases =
        [
            ("LodgingObject", "\"StartDateTime\":\"not-a-date\""),
            ("LodgingObject", "\"StartDateTime\":{\"date\":\"not-a-date\",\"time\":\"10:00\",\"timezone\":\"UTC\"}"),
            ("LodgingObject", "\"StartDateTime\":{\"date\":\"2027-02-30\"}"),
            ("LodgingObject", "\"StartDateTime\":{\"date\":true}"),
            ("LodgingObject", "\"StartDateTime\":\"2027-4-02\""),
            ("LodgingObject", "\"date\":\"not-a-date\",\"start_date\":\"also-invalid\""),
            ("RestaurantObject", "\"DateTime\":\"not-a-date\""),
            ("AirObject", "\"Segment\":{\"id\":\"111\",\"StartDateTime\":{\"date\":\"not-a-date\",\"time\":\"10:00\",\"timezone\":\"UTC\"}}")
        ];

        foreach (var (type, fields) in cases)
        {
            var draft = Map(Root(type, Parent(fields)));
            var item = draft.Items.Single(item => item.Kind != "Trip");
            var warning = type == "AirObject" ? "missing_segment_time:air" : "missing_object_time:" + type[..^"Object".Length].ToLowerInvariant();

            Assert.IsNull(item.Time);
            CollectionAssert.Contains(draft.Warnings.ToArray(), warning);
            Assert.IsFalse(draft.Warnings.Any(value => value.Contains("not-a-date", StringComparison.Ordinal)));
        }

        var checkout = Map(Root("LodgingObject", Parent("\"StartDateTime\":\"2027-04-02\",\"EndDateTime\":\"not-a-date\"")))
            .Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-04-02", checkout.Time!.LocalDate);
        Assert.IsNull(checkout.Time.LocalEnd);

        var dates = Map(Root("LodgingObject", Parent("\"StartDateTime\":\"2027-04-02\",\"EndDateTime\":{\"date\":\"2027-04-03\"}")))
            .Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-04-02", dates.Time!.LocalStart);
        Assert.AreEqual("2027-04-03", dates.Time.LocalEnd);
    }

    [TestMethod]
    [DataRow("2027-03-14", "02:30")]
    [DataRow("2027-11-07", "01:30")]
    public void Zoned_dst_gaps_and_overlaps_are_not_floating_and_emit_a_sanitized_warning(string date, string clock)
    {
        var time = $$"""{"date":"{{date}}","time":"{{clock}}","timezone":"America/New_York"}""";
        var objectDraft = Map(Root("LodgingObject", Parent("\"StartDateTime\":" + time)));
        var segmentDraft = Map(Root("AirObject", Parent("\"Segment\":{\"id\":\"111\",\"StartDateTime\":" + time + "}")));

        foreach (var (draft, type) in new[] { (objectDraft, "lodging"), (segmentDraft, "air") })
        {
            var item = draft.Items.Single(item => item.Kind != "Trip");
            Assert.AreEqual(date, item.Time!.LocalDate);
            Assert.AreEqual(date + "T" + clock, item.Time.LocalStart);
            Assert.IsNull(item.Time.StartsAtUtc);
            Assert.IsFalse(item.Time.Floating);
            Assert.IsFalse(item.Time.AllDay);
            Assert.AreEqual("America/New_York", item.Time.TimeZone);
            CollectionAssert.Contains(draft.Warnings.ToArray(), "unresolved_zoned_time:" + type);
            Assert.IsFalse(draft.Warnings.Any(warning => warning.Contains("America/New_York", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    public void Zoned_end_times_offsets_and_unzoned_times_keep_their_distinct_semantics()
    {
        var endDraft = Map(Root("LodgingObject", Parent("\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\",\"timezone\":\"UTC\"},\"EndDateTime\":{\"date\":\"2027-11-07\",\"time\":\"01:30\",\"timezone\":\"America/New_York\"}")));
        var end = endDraft
            .Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-04-02T10:00:00Z", end.Time!.StartsAtUtc);
        Assert.IsNull(end.Time.EndsAtUtc);
        Assert.IsFalse(end.Time.Floating);
        CollectionAssert.Contains(endDraft.Warnings.ToArray(), "unresolved_zoned_time:lodging");

        var explicitOffset = Map(Root("LodgingObject", Parent("\"StartDateTime\":{\"date\":\"2027-03-14\",\"time\":\"02:30\",\"timezone\":\"America/New_York\",\"utc_offset\":\"-05:00\"}")));
        var offsetItem = explicitOffset.Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-03-14T07:30:00Z", offsetItem.Time!.StartsAtUtc);
        Assert.IsFalse(offsetItem.Time.Floating);
        Assert.IsFalse(explicitOffset.Warnings.Any(warning => warning.StartsWith("unresolved_zoned_time:", StringComparison.Ordinal)));

        var floating = Map(Root("LodgingObject", Parent("\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\"}")));
        Assert.IsTrue(floating.Items.Single(item => item.Kind == "Lodging").Time!.Floating);
        Assert.IsFalse(floating.Warnings.Any(warning => warning.StartsWith("unresolved_zoned_time:", StringComparison.Ordinal)));

        var invalidZone = Map(Root("LodgingObject", Parent("\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\",\"timezone\":\"private-sentinel\"}")));
        var invalidOffset = Map(Root("LodgingObject", Parent("\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\",\"utc_offset\":\"private-sentinel\"}")));
        foreach (var draft in new[] { invalidZone, invalidOffset })
        {
            Assert.IsFalse(draft.Items.Single(item => item.Kind == "Lodging").Time!.Floating);
            CollectionAssert.Contains(draft.Warnings.ToArray(), "unresolved_zoned_time:lodging");
            Assert.IsFalse(draft.Warnings.Any(warning => warning.Contains("private-sentinel", StringComparison.Ordinal)));
        }
    }

    private static void Reject(JsonElement root)
    {
        var exception = Assert.ThrowsExactly<TripItException>(() => Map(root));
        Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
        Assert.AreEqual("tripit_invalid_response", exception.Code);
    }

    private static void RejectMerge(string type, params string[] parents)
    {
        var exception = Assert.ThrowsExactly<TripItException>(() => TripItDrafts.Merge(Root(type, parents[0]), [Root(type, parents[1])]));
        Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
        Assert.AreEqual("tripit_invalid_response", exception.Code);
    }

    private static TripItDraft Map(JsonElement root) => TripItDrafts.Map("100", root, DateTimeOffset.UnixEpoch);

    private static string Parent(string fields) => "{\"id\":\"101\",\"trip_id\":\"100\"," + fields + "}";

    private static JsonElement Root(string type, params string[] parents) =>
        JsonSerializer.Deserialize<JsonElement>("{\"Trip\":{\"id\":\"100\"},\"" + type + "\":" + (parents.Length == 1 ? parents[0] : "[" + string.Join(",", parents) + "]") + "}");
}
