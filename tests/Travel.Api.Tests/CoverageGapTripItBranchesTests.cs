using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapTripItBranchesTests
{
    private const string Protection = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private static readonly DateTimeOffset Checked = DateTimeOffset.UnixEpoch;

    [TestMethod]
    public void TripWarnings_and_Map_cover_missing_present_type_and_date_switches()
    {
        Assert.IsEmpty(TripItDrafts.TripWarnings(Doc("{\"Trip\":{\"id\":\"100\",\"display_name\":\"Synthetic trip\",\"start_date\":\"2027-04-02\",\"end_date\":\"2027-04-09\"}}")));
        CollectionAssert.AreEquivalent(
            new[] { "missing_trip_id", "missing_trip_title", "missing_trip_start_date", "missing_trip_end_date" },
            TripItDrafts.TripWarnings(Doc("{\"Trip\":{}}")).ToArray());
        Assert.Contains("missing_trip_id", TripItDrafts.TripWarnings(Doc("{\"Trip\":{\"id\":\"" + new string('1', 65) + "\",\"display_name\":\"Synthetic\",\"start_date\":\"2027-04-02\",\"end_date\":\"2027-04-09\"}}")));
        Assert.Contains("missing_trip_id", TripItDrafts.TripWarnings(Doc("{\"Trip\":{\"id\":\"12A\",\"display_name\":\"Synthetic\",\"start_date\":\"2027-04-02\",\"end_date\":\"2027-04-09\"}}")));
        Assert.Contains("missing_trip_start_date", TripItDrafts.TripWarnings(Doc("{\"Trip\":{\"id\":\"100\",\"display_name\":\"Synthetic\",\"start_date\":\"2027-13-01\",\"end_date\":\"04/02/2027\"}}")));
        Assert.Contains("missing_trip_end_date", TripItDrafts.TripWarnings(Doc("{\"Trip\":[1,{\"id\":\"100\",\"display_name\":\"Synthetic\",\"start_date\":\"2027-04-02\"},{\"id\":\"101\"}]}")));
        Assert.IsEmpty(TripItDrafts.TripWarnings(Doc("{\"Other\":1}")));
        Assert.IsEmpty(TripItDrafts.TripWarnings(Doc("{\"Trip\":\"100\"}")));

        var exact = new string('A', 58) + "Object";
        var longer = new string('B', 59) + "Object";
        (string Type, string Kind)[] types =
        [
            ("AirObject", "Flight"), ("LodgingObject", "Lodging"), ("CarObject", "GroundTransport"),
            ("ParkingObject", "GroundTransport"), ("RailObject", "GroundTransport"), ("TransportObject", "GroundTransport"),
            ("CruiseObject", "Itinerary"), ("RestaurantObject", "Itinerary"), ("ActivityObject", "Itinerary"),
            ("DirectionsObject", "Unknown"), ("MapObject", "Unknown"), ("NoteObject", "Unknown"), ("WeatherObject", "Unknown")
        ];
        var objects = string.Join(",", types.Select((pair, index) =>
            "\"" + pair.Type + "\":{\"id\":\"" + (300 + index) + "\",\"trip_id\":\"100\",\"display_name\":\"SYN\"}"));
        objects += ",\"FooObject\":{\"id\":\"1\"},\"" + exact + "\":{\"id\":\"1\"},\"" + longer + "\":{\"id\":\"1\"},\"Foo1Object\":{\"id\":\"1\"},\"Foo-Object\":{\"id\":\"1\"}";
        objects += ",\"AirObjectSkipped\":\"text\",\"CarObject\":1,\"NoteObjectNull\":null";
        var mapped = Map("{\"Trip\":{\"id\":\"100\",\"display_name\":\"Synthetic trip\",\"primary_location\":\"SYN City\",\"start_date\":\"2027-04-02\",\"end_date\":\"2027-04-09\"}," + objects + "}");
        foreach (var pair in types)
            Assert.IsTrue(mapped.Items.Any(item => item.Kind == pair.Kind), pair.Type);
        Assert.Contains("unsupported_object_type:FooObject", mapped.Warnings);
        Assert.Contains("unsupported_object_type:" + exact, mapped.Warnings);
        Assert.Contains("unsupported_object_type:unknown", mapped.Warnings);
        Assert.DoesNotContain("unsupported_object_type:Foo1Object", mapped.Warnings);
        var round = TripItDrafts.Deserialize(TripItDrafts.Serialize(mapped));
        Assert.AreEqual(mapped.Items.Count, round.Items.Count);
        Assert.AreEqual(mapped.Source.Reference, round.Source.Reference);
        Assert.AreEqual(TripItDrafts.Key("100"), TripItDrafts.Key("100"));
        Assert.AreNotEqual(TripItDrafts.Key("100"), TripItDrafts.Key("101"));
        Assert.AreEqual(64, TripItDrafts.Key("").Length);

        var titled = Map("""
            {"Trip":{"id":"100","display_name":"Synthetic trip"},"AirObject":{"id":"101","trip_id":"100","display_name":"Hop","Segment":[
              {"id":"1","marketing_airline_code":"SYN","marketing_flight_number":"1"},
              {"id":"2","marketing_airline":"SYN"},
              {"id":"3","marketing_flight_number":"9"},
              {"id":"4"}
            ]},"RailObject":{"id":"102","trip_id":"100","Segment":[{"id":"5","start_station_name":"SYN"},{"id":"6"}]}}
            """);
        var flights = titled.Items.Where(item => item.Kind == "Flight").ToArray();
        Assert.AreEqual("Hop (SYN 1)", flights.Single(item => item.ProviderSegmentId == "1").Title.Value);
        Assert.AreEqual("Hop (SYN)", flights.Single(item => item.ProviderSegmentId == "2").Title.Value);
        Assert.AreEqual("Hop (9)", flights.Single(item => item.ProviderSegmentId == "3").Title.Value);
        Assert.AreEqual("Hop", flights.Single(item => item.ProviderSegmentId == "4").Title.Value);
        Assert.AreEqual("Unverified", titled.Items.Single(item => item.ProviderSegmentId == "6").Title.Status);
        Assert.AreEqual("GroundTransport", titled.Items.Single(item => item.ProviderSegmentId == "5").Kind);

        var bare = Map("""
            {"Trip":{"id":"100"},"AirObject":{"id":"101","Segment":[
              {"id":"1","marketing_airline_code":"SYN","marketing_flight_number":"1"},
              {"id":"2","marketing_airline_code":"SYN"},
              {"id":"3","marketing_flight_number":"9"},
              {"id":"4"}
            ]}}
            """);
        Assert.AreEqual("SYN 1", bare.Items.Single(item => item.ProviderSegmentId == "1").Title.Value);
        Assert.AreEqual("SYN", bare.Items.Single(item => item.ProviderSegmentId == "2").Title.Value);
        Assert.AreEqual("9", bare.Items.Single(item => item.ProviderSegmentId == "3").Title.Value);
        Assert.AreEqual("Unverified", bare.Items.Single(item => item.ProviderSegmentId == "4").Title.Status);

        var times = Map("""
            {"Trip":{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-09"},
             "LodgingObject":{"id":"102","trip_id":"100","CheckInDateTime":{"date":"2027-04-02","time":"10:00"},"CheckOutDateTime":{"date":"2027-04-03","time":"11:00"}},
             "ParkingObject":{"id":"103","trip_id":"100","DateTime":{"date":"2027-04-02","time":"09:00","timezone":"UTC"},"EndDateTime":{"date":"2027-04-02","time":"12:00","utc_offset":"+08:00"}},
             "ActivityObject":{"id":"104","trip_id":"100","StartDateTime":{"time":"10:00"},"EndDateTime":{"date":"2027-04-02","time":"   "}},
             "RestaurantObject":{"id":"105","trip_id":"100","start_date":"2027-04-02"},
             "CarObject":{"id":"106","trip_id":"100","StartDateTime":1,"EndDateTime":true,"date":["2027-04-02"]}}
            """);
        Assert.IsTrue(times.Items.Single(item => item.ProviderObjectId == "102").Time!.Floating);
        Assert.IsFalse(times.Items.Single(item => item.ProviderObjectId == "103").Time!.Floating);
        Assert.AreEqual("2027-04-02T09:00:00Z", times.Items.Single(item => item.ProviderObjectId == "103").Time!.StartsAtUtc);
        Assert.Contains("missing_object_time:activity", times.Warnings);
        Assert.IsTrue(times.Items.Single(item => item.ProviderObjectId == "105").Time!.AllDay);
        Assert.Contains("missing_object_time:car", times.Warnings);

        var offsets = Map("""
            {"Trip":{"id":"100"},"LodgingObject":{"id":"107","trip_id":"100","StartDateTime":{"date":"2027-04-02","time":"10:00","utc_offset":"+15:00"}},
             "RailObject":{"id":"108","trip_id":"100","StartDateTime":{"date":"2027-04-02","time":"10:00","utc_offset":"0800"}},
             "TransportObject":{"id":"109","trip_id":"100","StartDateTime":{"date":"2027-04-02","time":"10:00","utc_offset":"+08-00"}},
             "CruiseObject":{"id":"110","trip_id":"100","StartDate":"2027-04-02","EndDate":"not-a-date"}}
            """);
        Assert.IsFalse(offsets.Items.Single(item => item.ProviderObjectId == "107").Time!.Floating);
        Assert.Contains("unresolved_zoned_time:lodging", offsets.Warnings);
        Assert.IsNotNull(offsets.Items.Single(item => item.ProviderObjectId == "110").Time);

        var oversizedId = new string('2', 65);
        var ids = Map($$"""
            {"Trip":{"id":"100"},"NoteObject":[
              {"id":"110","trip_id":"100"},
              {"trip_id":"100"},
              {"id":"12A","trip_id":"100"},
              {"id":"{{oversizedId}}","trip_id":"100"},
              {"id":"   ","trip_id":"100"},
              {"id":true,"trip_id":"100"},
              {"id":111,"trip_id":"200"},
              {"id":112,"trip_id":"100","display_name":"   "}
            ],"Segment":"text"}
            """);
        Assert.Contains("missing_object_id:note", ids.Warnings);
        Assert.Contains("trip_mismatch:note", ids.Warnings);
        Assert.IsTrue(ids.Items.Any(item => item.ProviderObjectId == "110"));
        Assert.IsTrue(ids.Items.Any(item => item.ProviderObjectId == "112"));

        var duplicate = Map("""
            {"Trip":{"id":"100"},"AirObject":[
              {"id":"101","trip_id":"100","display_name":"SYN"},
              {"id":"101","trip_id":"100","display_name":"SYN"}
            ]}
            """);
        Assert.Contains("duplicate_object_reference", duplicate.Warnings);
        var mergedParents = Map("""
            {"Trip":{"id":"100"},"AirObject":[
              {"id":"101","trip_id":"100","display_name":"SYN"},
              {"id":"101","trip_id":"100","description":"Synthetic hop"}
            ]}
            """);
        Assert.AreEqual("Synthetic hop", mergedParents.Items.Single(item => item.Kind == "Flight").Description.Value);

        var cancelled = Map("""
            {"Trip":{"id":"100"},"AirObject":{"id":"101","trip_id":"100","is_cancelled":true,"Segment":{"id":"111","Status":{"flight_status":"200"}}}}
            """);
        Assert.IsTrue(cancelled.Items.Single(item => item.Kind == "Flight").Cancelled);
        var flightCancelled = Map("""
            {"Trip":{"id":"100"},"AirObject":{"id":"101","trip_id":"100","Segment":{"id":"111","Status":{"flight_status":"400"}}}}
            """);
        Assert.IsTrue(flightCancelled.Items.Single(item => item.Kind == "Flight").Cancelled);
        var notCancelled = Map("""
            {"Trip":{"id":"100"},"AirObject":{"id":"101","trip_id":"100","is_cancelled":false,"Segment":{"id":"111","Status":{"flight_status":"200"}}}}
            """);
        Assert.IsFalse(notCancelled.Items.Single(item => item.Kind == "Flight").Cancelled);

        var equivalent = Map("""
            {"Trip":{"id":"100","display_name":"Synthetic trip"},"AirObject":{"id":"101","trip_id":"100","display_name":"SYN","Segment":[
              {"StartDateTime":{"date":"2027-04-02","time":"10:00"},"start_airport_code":"SYN"},
              {"StartDateTime":{"date":"2027-04-02","time":"10:00:00"},"start_airport_code":"SYN"}
            ]}}
            """);
        Assert.AreEqual(1, equivalent.Items.Count(item => item.Kind == "Flight"));
        Assert.Contains("duplicate_object_reference", equivalent.Warnings);

        var conflict = Assert.ThrowsExactly<TripItException>(() => Map("""
            {"Trip":{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-09"},
             "AirObject":{"id":"100","trip_id":"100","display_name":"SYN","start_date":"2027-04-02","end_date":"2027-04-09"}}
            """));
        Assert.AreEqual("tripit_invalid_response", conflict.Code);
        var flagConflict = Assert.ThrowsExactly<TripItException>(() => Map("""
            {"Trip":{"id":"100"},"AirObject":{"id":"101","Segment":{"id":"111","is_cancelled":false,"Status":{"flight_status":"400"}}}}
            """));
        Assert.AreEqual("tripit_invalid_response", flagConflict.Code);
        var missingTrip = Assert.ThrowsExactly<TripItException>(() => Map("{\"AirObject\":{\"id\":\"101\"}}"));
        Assert.AreEqual("tripit_not_found", missingTrip.Code);
        var badClock = Assert.ThrowsExactly<TripItException>(() => Map("""
            {"Trip":{"id":"100"},"LodgingObject":{"id":"101","StartDateTime":{"date":"2027-04-02","time":"99:99"}}}
            """));
        Assert.AreEqual("tripit_invalid_response", badClock.Code);
        Assert.IsFalse(badClock.Message.Contains("99:99", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Merge_covers_segment_text_dates_flags_empty_lists_and_type_mismatches()
    {
        string[] fields =
        [
            "start_airport_code", "end_airport_code", "start_city_name", "end_city_name",
            "start_station_name", "end_station_name", "start_location", "end_location",
            "marketing_airline_code", "marketing_airline", "marketing_flight_number", "carrier", "number"
        ];
        foreach (var field in fields)
        {
            var filled = MergeAir("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"\"}", "\"Segment\":{\"id\":\"111\",\"" + field + "\":\"SYN\"}");
            Assert.AreEqual("SYN", filled.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty(field).GetString(), field);
            var kept = MergeAir("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"AA\"}", "\"Segment\":{\"id\":\"111\",\"" + field + "\":\"AA\"}");
            Assert.AreEqual("AA", kept.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty(field).GetString(), field);
            var blank = MergeAir("\"Segment\":{\"id\":\"111\",\"" + field + "\":\"\"}", "\"Segment\":{\"id\":\"111\",\"" + field + "\":\"   \"}");
            Assert.AreEqual("", blank.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty(field).GetString(), field);
            var conflict = Assert.ThrowsExactly<TripItException>(() => MergeAir(
                "\"Segment\":{\"id\":\"111\",\"" + field + "\":\"AA\"}",
                "\"Segment\":{\"id\":\"111\",\"" + field + "\":\"ZZ\"}"), field);
            Assert.AreEqual("tripit_invalid_response", conflict.Code, field);
        }

        var unmapped = MergeAir("\"Segment\":{\"id\":\"111\",\"unmapped\":\"AA\"}", "\"Segment\":{\"id\":\"111\",\"unmapped\":\"ZZ\",\"extra\":null}");
        Assert.AreEqual("AA", unmapped.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty("unmapped").GetString());
        var whitespace = MergeAir("\"Segment\":{\"id\":\"111\",\"start_airport_code\":\"   \"}", "\"Segment\":{\"id\":\"111\",\"start_airport_code\":\"SYN-AIR\"}");
        Assert.AreEqual("SYN-AIR", whitespace.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty("start_airport_code").GetString());

        var flags = MergeAir(
            "\"is_cancelled\":\"\",\"is_canceled\":\"false\",\"Segment\":{\"id\":\"111\",\"is_cancelled\":\"maybe\",\"is_canceled\":\"false\",\"date\":\"\",\"start_date\":\"not-a-date\",\"tags\":[],\"Status\":{\"flight_status\":\"\"}}",
            "\"is_cancelled\":\"false\",\"is_canceled\":\"false\",\"Segment\":{\"id\":\"111\",\"is_cancelled\":\"false\",\"is_canceled\":\"false\",\"date\":\"2027-04-02\",\"start_date\":\"2027-04-02\",\"tags\":[\"synthetic\"],\"Status\":{\"flight_status\":\"200\",\"detail\":\"synthetic\"}}");
        Assert.AreEqual("false", flags.GetProperty("AirObject")[0].GetProperty("is_cancelled").GetString());
        var segment = flags.GetProperty("AirObject")[0].GetProperty("Segment")[0];
        Assert.AreEqual("false", segment.GetProperty("is_cancelled").GetString());
        Assert.AreEqual("2027-04-02", segment.GetProperty("date").GetString());
        Assert.AreEqual("2027-04-02", segment.GetProperty("start_date").GetString());
        Assert.AreEqual("synthetic", segment.GetProperty("Status").GetProperty("detail").GetString());

        var nested = MergeAir(
            "\"Segment\":{\"id\":\"111\",\"start_airport_code\":\"SYN\"}",
            "\"Segment\":[{\"id\":\"111\",\"end_airport_code\":\"AIR\"},{\"id\":\"222\",\"start_city_name\":\"SYN City\"}],\"AirSegment\":{\"id\":\"111\",\"carrier\":\"SYN\"}");
        Assert.AreEqual("AIR", nested.GetProperty("AirObject")[0].GetProperty("Segment").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "111").GetProperty("end_airport_code").GetString());
        Assert.AreEqual("SYN", nested.GetProperty("AirObject")[0].GetProperty("AirSegment").GetProperty("carrier").GetString());

        var empty = MergeAir("\"Segment\":[]", "\"Segment\":{\"id\":\"111\",\"start_airport_code\":\"SYN-AIR\"}");
        Assert.AreEqual("SYN-AIR", empty.GetProperty("AirObject")[0].GetProperty("Segment").GetProperty("start_airport_code").GetString());
        var nullSegment = MergeAir("\"Segment\":null", "\"Segment\":[{\"id\":\"111\",\"end_city_name\":\"SYN\"}]");
        Assert.AreEqual("SYN", nullSegment.GetProperty("AirObject")[0].GetProperty("Segment")[0].GetProperty("end_city_name").GetString());
        var stringSegment = MergeAir("\"Segment\":\"nope\"", "\"Segment\":{\"id\":\"111\",\"number\":\"7\"}");
        Assert.AreEqual("nope", stringSegment.GetProperty("AirObject")[0].GetProperty("Segment").GetString());
        var identical = MergeAir("\"Segment\":[{\"id\":\"111\",\"number\":\"7\"},{\"number\":\"7\"}]", "\"Segment\":[{\"id\":\"111\",\"number\":\"7\"},{\"number\":\"7\"}]");
        Assert.AreEqual(2, identical.GetProperty("AirObject")[0].GetProperty("Segment").GetArrayLength());

        var dates = MergeLodging(
            "\"display_name\":\"\",\"name\":null,\"primary_location\":\"   \",\"description\":\"\",\"text\":null,\"StartDateTime\":{\"date\":\"2027-04-02\"},\"EndDateTime\":null,\"Address\":{\"address\":\"\",\"city\":\"   \",\"country\":\"\"}",
            "\"display_name\":\"Synthetic stay\",\"primary_location\":\"SYN City\",\"description\":\"Synthetic\",\"text\":\"Ignored\",\"EndDateTime\":\"2027-04-03\",\"Address\":{\"address\":\"1 Synthetic Way\",\"city\":\"SYN City\",\"country\":\"ZZ\"}");
        var stay = dates.GetProperty("LodgingObject")[0];
        Assert.AreEqual("Synthetic stay", stay.GetProperty("display_name").GetString());
        Assert.AreEqual("SYN City", stay.GetProperty("primary_location").GetString());
        Assert.AreEqual("Synthetic", stay.GetProperty("description").GetString());
        Assert.AreEqual("1 Synthetic Way", stay.GetProperty("Address").GetProperty("address").GetString());
        Assert.AreEqual("SYN City", stay.GetProperty("Address").GetProperty("city").GetString());
        Assert.AreEqual("", stay.GetProperty("Address").GetProperty("country").GetString());
        var stayDraft = TripItDrafts.Map("100", dates, Checked);
        Assert.AreEqual("2027-04-03", stayDraft.Items.Single(item => item.Kind == "Lodging").Time!.LocalEnd);

        var stringDate = MergeLodging("\"StartDateTime\":\"2027-04-02\"", "\"StartDateTime\":{\"time\":\"09:30\",\"timezone\":\"UTC\",\"utc_offset\":\"Z\"}");
        Assert.AreEqual("2027-04-02", stringDate.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("date").GetString());
        Assert.AreEqual("09:30", stringDate.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("time").GetString());
        var invalidLeft = MergeLodging("\"StartDateTime\":\"not-a-date\"", "\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"09:30\",\"timezone\":\"\",\"utc_offset\":null}");
        Assert.AreEqual("2027-04-02", invalidLeft.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("date").GetString());
        var objectThenString = MergeLodging("\"StartDateTime\":{\"time\":\"10:00\"}", "\"StartDateTime\":\"2027-04-02\"");
        Assert.AreEqual("2027-04-02", objectThenString.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("date").GetString());
        var nullDate = MergeLodging("\"StartDateTime\":{\"date\":null,\"timezone\":\"\"}", "\"StartDateTime\":\"2027-04-02\"");
        Assert.AreEqual("2027-04-02", nullDate.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("date").GetString());
        var clocks = MergeLodging(
            "\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00\",\"timezone\":\"UTC\"}",
            "\"StartDateTime\":{\"date\":\"2027-04-02\",\"time\":\"10:00:00\",\"timezone\":\"UTC\",\"utc_offset\":\"+00:00\"}");
        Assert.AreEqual("10:00", clocks.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("time").GetString());
        Assert.AreEqual("+00:00", clocks.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetProperty("utc_offset").GetString());
        var bothStrings = MergeLodging("\"EndDateTime\":\"not-a-date\"", "\"EndDateTime\":\"2027-04-03\"");
        Assert.AreEqual("2027-04-03", bothStrings.GetProperty("LodgingObject")[0].GetProperty("EndDateTime").GetString());
        var keepLeft = MergeLodging("\"EndDateTime\":\"2027-04-03\"", "\"EndDateTime\":\"not-a-date\"");
        Assert.AreEqual("2027-04-03", keepLeft.GetProperty("LodgingObject")[0].GetProperty("EndDateTime").GetString());
        var bothInvalid = MergeLodging("\"EndDateTime\":1", "\"EndDateTime\":false");
        Assert.AreEqual(JsonValueKind.Number, bothInvalid.GetProperty("LodgingObject")[0].GetProperty("EndDateTime").ValueKind);
        var numberToString = MergeLodging("\"StartDateTime\":20270402", "\"StartDateTime\":\"2027-04-02\"");
        Assert.AreEqual("2027-04-02", numberToString.GetProperty("LodgingObject")[0].GetProperty("StartDateTime").GetString());

        var note = TripItDrafts.Merge(
            Envelope("NoteObject", "\"description\":\"\",\"text\":\"Left\""),
            [Envelope("NoteObject", "\"description\":\"Synthetic\",\"text\":\"Right\"")]);
        Assert.AreEqual("", note.GetProperty("NoteObject")[0].GetProperty("description").GetString());
        var supplier = MergeAir("\"Supplier\":{\"name\":\"\",\"meta\":{\"code\":null}}", "\"Supplier\":{\"name\":\"SYN\",\"meta\":{\"code\":\"1\"},\"rank\":\"A\"}");
        Assert.AreEqual("", supplier.GetProperty("AirObject")[0].GetProperty("Supplier").GetProperty("name").GetString());
        Assert.AreEqual("1", supplier.GetProperty("AirObject")[0].GetProperty("Supplier").GetProperty("meta").GetProperty("code").GetString());
        Assert.AreEqual("A", supplier.GetProperty("AirObject")[0].GetProperty("Supplier").GetProperty("rank").GetString());
        var mismatchedSupplier = MergeAir("\"Supplier\":\"left\"", "\"Supplier\":{\"name\":\"SYN\"}");
        Assert.AreEqual("left", mismatchedSupplier.GetProperty("AirObject")[0].GetProperty("Supplier").GetString());

        var added = TripItDrafts.Merge(Envelope("AirObject", "\"display_name\":\"SYN\""), [Envelope("LodgingObject", "\"display_name\":\"Stay\""), Doc("{\"ignored\":1}")]);
        Assert.AreEqual("Stay", added.GetProperty("LodgingObject")[0].GetProperty("display_name").GetString());
        var tripArray = TripItDrafts.Merge(Doc("{\"Trip\":[{\"id\":\"100\"}]}"), [Doc("{\"AirObject\":{\"id\":\"101\",\"trip_id\":\"100\"}}")]);
        Assert.AreEqual(JsonValueKind.Array, tripArray.GetProperty("Trip").ValueKind);

        foreach (var root in new[] { Doc("{\"AirObject\":{\"id\":\"101\"}}"), Doc("{\"Trip\":null}"), Doc("{\"Trip\":1}"), Doc("{\"Trip\":\"100\"}") })
        {
            var error = Assert.ThrowsExactly<TripItException>(() => TripItDrafts.Merge(root, []));
            Assert.AreEqual("tripit_not_found", error.Code);
        }
        var dateConflict = Assert.ThrowsExactly<TripItException>(() => MergeLodging("\"StartDateTime\":\"2027-04-02\"", "\"StartDateTime\":\"2027-04-03\""));
        Assert.AreEqual("tripit_invalid_response", dateConflict.Code);
        Assert.AreEqual("TripIt returned an invalid response.", dateConflict.Message);
    }

    [TestMethod]
    public async Task Callback_and_Revoke_cover_display_class_continuations()
    {
        await using var host = new Host();
        var stateToken = TokenService.NewToken();
        var missing = await host.Callback((stateToken, host.Cookie(stateToken, TokenService.NewToken())));
        Assert.AreEqual(400, missing.Status);
        Assert.AreEqual("tripit_invalid_callback", missing.ErrorCode);
        Assert.AreEqual(403, (await host.Callback((stateToken, host.Cookie(TokenService.NewToken(), TokenService.NewToken())))).Status);

        var kind = await host.Start();
        await host.Gateway.Query("UPDATE tripit_state SET kind='access' WHERE kind='request'", [], default);
        Assert.AreEqual("tripit_invalid_callback", (await host.Callback(kind)).ErrorCode);

        var expired = await host.Start();
        await host.Gateway.Query("UPDATE tripit_state SET expires_at='2020-01-01T00:00:00.0000000Z' WHERE kind='request'", [], default);
        Assert.AreEqual(400, (await host.Callback(expired)).Status);
        var unparsed = await host.Start();
        await host.Gateway.Query("UPDATE tripit_state SET expires_at='not-a-date' WHERE kind='request'", [], default);
        Assert.AreEqual(400, (await host.Callback(unparsed)).Status);
        var equalNow = await host.Start();
        await host.Gateway.Query("UPDATE tripit_state SET expires_at=? WHERE kind='request'", [host.Now], default);
        Assert.AreEqual(400, (await host.Callback(equalNow)).Status);

        var state = TokenService.NewToken();
        host.Gate.Replace = sql => sql == Statement("State") ? new QueryResult([RequestRow(null)]) : null;
        Assert.AreEqual(400, (await host.Callback((state, host.Cookie(state, TokenService.NewToken())))).Status);
        host.Gate.Reset();

        var mismatch = await host.Start();
        Assert.AreEqual("tripit_access_denied", (await host.Callback((mismatch.State, host.Cookie(mismatch.State, TokenService.NewToken())))).ErrorCode);
        Assert.AreEqual(200, (await host.Callback(await host.Start())).Status);

        using (var cts = new CancellationTokenSource())
        {
            var binding = await host.Start();
            host.Gate.Reset();
            host.Gate.Cancel = cts;
            host.Gate.CancelWhenThrowing = true;
            host.Gate.ThrowOnceSql = Statement("Complete");
            host.Gate.ThrowOnceException = new OperationCanceledException(cts.Token);
            host.Gate.FailStateAfterComplete = true;
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => host.Callback(binding, token: cts.Token));
        }
        host.Gate.Reset();
        var open = await host.Start();
        host.Gate.ThrowOnceSql = Statement("Complete");
        host.Gate.ThrowOnceException = new OperationCanceledException();
        host.Gate.FailStateAfterComplete = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => host.Callback(open));

        host.Gate.Reset();
        await host.Gateway.Query("DELETE FROM tripit_state WHERE id=?", [host.AccessId], default);
        host.Gate.Replace = sql => sql == Statement("Complete") ? new QueryResult([]) : null;
        var discarded = await host.Callback(await host.Start());
        Assert.AreEqual(409, discarded.Status);
        Assert.IsGreaterThan(0, host.Handler.Revocations.Count);

        host.Gate.Reset();
        host.Handler.Revocations.Clear();
        await host.Gateway.Query("DELETE FROM tripit_revocations", [], default);
        var recover = await host.Start();
        host.Gate.Replace = sql => sql == Statement("Complete") ? new QueryResult([]) : null;
        host.Gate.FailStateAfterComplete = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => host.Callback(recover));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT id FROM tripit_revocations", [], default)).Rows.Count);

        host.Options.Value.TripIt.RevocationUrl = null;
        host.Gate.Reset();
        await host.Gateway.Query("DELETE FROM tripit_revocations", [], default);
        var localRecovery = await host.Start();
        host.Gate.Replace = sql => sql == Statement("Complete") ? new QueryResult([]) : null;
        host.Gate.FailStateAfterComplete = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => host.Callback(localRecovery));
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT id FROM tripit_revocations", [], default)).Rows.Count);
        host.Options.Value.TripIt.RevocationUrl = "https://api.tripit.com/oauth/revoke";
        host.Gate.Reset();

        await Probe(host, host.OtherTrip, host.Owner, "access", 0, "access-token", "access-secret", 409);
        await Probe(host, host.Trip, host.Editor, "access", 0, "access-token", "access-secret", 409);
        await Probe(host, host.Trip, host.Owner, "access", 9, "access-token", "access-secret", 409);
        await Probe(host, host.Trip, host.Owner, "request", 0, "access-token", "access-secret", 409);
        await Probe(host, host.Trip, host.Owner, "access", 0, "other-token", "access-secret", 409);
        await Probe(host, host.Trip, host.Owner, "access", 0, "access-token", "other-secret", 409);
        await host.Gateway.Query("DELETE FROM tripit_state WHERE id=?", [host.AccessId], default);
        var garbage = await host.Start();
        await host.Gateway.Query(
            "INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation) VALUES(?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET token='garbage', secret='garbage', kind='access', generation=0",
            [host.AccessId, host.Trip, host.Owner, "access", "garbage", "garbage", host.Future, host.Now, 0], default);
        host.Gate.ThrowOnceSql = Statement("Complete");
        Assert.AreEqual(409, (await host.Callback(garbage)).Status);
        host.Gate.Reset();
        var matched = await host.Start();
        await host.SeedAccess("access-token", "access-secret");
        host.Gate.ThrowOnceSql = Statement("Complete");
        var committed = await host.Callback(matched);
        Assert.AreEqual(200, committed.Status, committed.Body.ToString());

        await using var revoke = new Host();
        Assert.AreEqual("not_found", (await revoke.Execute(await revoke.Service.Revoke("not-a-guid", revoke.Owner, default))).ErrorCode);
        Assert.AreEqual("forbidden", (await revoke.Execute(await revoke.Service.Revoke(revoke.Trip, revoke.Editor, default))).ErrorCode);
        Assert.AreEqual("not_authorized", (await revoke.Revoke()).Body.GetProperty("providerRevocation").GetString());
        revoke.Gate.Replace = sql => sql == Statement("Revoke") ? new QueryResult([]) : null;
        Assert.AreEqual(409, (await revoke.Revoke()).Status);
        revoke.Gate.Reset();

        revoke.Options.Value.TripIt.Enabled = false;
        Assert.AreEqual("tripit_unconfigured", (await revoke.Execute(await revoke.Service.Start(revoke.Trip, revoke.Owner, revoke.Context(), default))).ErrorCode);
        revoke.Options.Value.TripIt.Enabled = true;
        await revoke.Authorize();

        await revoke.Gateway.Query("UPDATE tripit_state SET token='garbage' WHERE kind='access'", [], default);
        await revoke.Gateway.Query(Statement("SaveRevocation"), ["pending-bad", revoke.AccessId, "garbage", "garbage", revoke.Now], default);
        var failedDecrypt = await revoke.Revoke();
        Assert.AreEqual("failed", failedDecrypt.Body.GetProperty("providerRevocation").GetString());
        Assert.AreEqual("provider_revocation_failed", failedDecrypt.Body.GetProperty("warning").GetString());

        await using var pending = new Host();
        await pending.Authorize();
        await pending.Gateway.Query(Statement("SaveRevocation"), ["tripit:credential:other", pending.AccessId, "cipher", "cipher", pending.Now], default);
        await pending.Gateway.Query(Statement("SaveRevocation"), ["plain-row", pending.AccessId, "cipher", "cipher", pending.Now], default);
        pending.Handler.RevokeStatus = HttpStatusCode.ServiceUnavailable;
        var failed = await pending.Revoke();
        Assert.AreEqual("failed", failed.Body.GetProperty("providerRevocation").GetString());
        var rows = (await pending.Gateway.Query("SELECT id,deferred FROM tripit_revocations", [], default)).Rows;
        Assert.AreEqual(1, rows.Single(row => row.GetProperty("id").GetString() == "tripit:credential:other").GetProperty("deferred").GetInt32());
        Assert.AreEqual(0, rows.Single(row => row.GetProperty("id").GetString() == "plain-row").GetProperty("deferred").GetInt32());

        await using var thrown = new Host();
        await thrown.Authorize();
        await thrown.Gateway.Query("UPDATE tripit_state SET token='garbage' WHERE kind='access'", [], default);
        thrown.Gate.ThrowAlwaysSql = Statement("PendingOwnerRevocations");
        var unavailable = await thrown.Revoke();
        Assert.AreEqual("provider_revocation_failed", unavailable.Body.GetProperty("warning").GetString());

        pending.Gate.Reset();
        pending.Options.Value.TripIt.RevocationUrl = null;
        pending.Gate.ThrowAlwaysSql = Statement("PendingOwnerRevocations");
        var localThrow = await pending.Revoke();
        Assert.AreEqual(JsonValueKind.Null, localThrow.Body.GetProperty("warning").ValueKind);
        pending.Gate.Reset();
        pending.Handler.Revocations.Clear();
        await pending.Gateway.Query(Statement("SaveRevocation"), ["local-row", pending.AccessId, "cipher", "cipher", pending.Now], default);
        var local = await pending.Revoke();
        Assert.AreEqual("local_only", local.Body.GetProperty("providerRevocation").GetString());
        Assert.AreEqual(0, (await pending.Gateway.Query("SELECT id FROM tripit_revocations WHERE id='local-row'", [], default)).Rows.Count);
        Assert.IsEmpty(pending.Handler.Revocations);
    }

    [TestMethod]
    public async Task Reads_cover_owner_page_and_provider_shape_branches()
    {
        await using var host = new Host();
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Trips(host.Trip, host.Editor, 1, false, default))).ErrorCode);
        Assert.AreEqual("invalid_request", (await host.Execute(await host.Service.Trips(host.Trip, host.Owner, 0, false, default))).ErrorCode);
        Assert.AreEqual("invalid_request", (await host.Execute(await host.Service.Trips(host.Trip, host.Owner, 10001, true, default))).ErrorCode);
        Assert.AreEqual("tripit_authorization_required", (await host.Execute(await host.Service.Trips(host.Trip, host.Owner, 1, false, default))).ErrorCode);
        Assert.AreEqual("tripit_authorization_required", (await host.Execute(await host.Service.Trips(host.Trip, host.Owner, 10000, true, default))).ErrorCode);
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Object(host.Trip, host.Editor, "note", "110", default))).ErrorCode);
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Preview(host.Trip, host.Editor, "100", default))).ErrorCode);
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Select(host.Trip, host.Editor, "100", default))).ErrorCode);
        Assert.AreEqual("invalid_request", (await host.Execute(await host.Service.Select(host.Trip, host.Owner, " ", default))).ErrorCode);
        Assert.AreEqual("invalid_request", (await host.Execute(await host.Service.Select(host.Trip, host.Owner, null, default))).ErrorCode);
        Assert.AreEqual("invalid_request", (await host.Execute(await host.Service.Select(host.Trip, host.Owner, "\t", default))).ErrorCode);
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Draft(host.Trip, host.Editor, "100", default))).ErrorCode);
        Assert.AreEqual("forbidden", (await host.Execute(await host.Service.Discard(host.Trip, host.Editor, "100", default))).ErrorCode);

        await host.Authorize();
        host.Handler.Body = "{}";
        Assert.AreEqual("tripit_not_found", (await host.Execute(await host.Service.Preview(host.Trip, host.Owner, "100", default))).ErrorCode);
        host.Handler.Body = "{\"Trip\":\"100\"}";
        Assert.AreEqual("tripit_not_found", (await host.Execute(await host.Service.Preview(host.Trip, host.Owner, "100", default))).ErrorCode);
        host.Handler.Body = "{\"Trip\":null}";
        Assert.AreEqual("tripit_not_found", (await host.Execute(await host.Service.Preview(host.Trip, host.Owner, "100", default))).ErrorCode);

        var longId = new string('1', 4097);
        host.Handler.Body = """
            {"Trip":{"id":"100","display_name":"Synthetic","start_date":"2027-04-02","end_date":"2027-04-09"},
             "AirObject":"skip","CarObject":1,"WeatherObject":null,
             "NoteObject":[{"id":"110","trip_id":"100"},{"trip_id":"100"},{"id":true,"trip_id":"100"},{"id":"   ","trip_id":"100"},{"id":101,"trip_id":"100"},{"id":"LONG_ID","trip_id":"100"},{"id":{"nested":1},"trip_id":"100"}],
             "MapObject":{"id":"120","trip_id":"100","Segment":[{"start_location":"SYN"},{"id":"1","start_location":"AAA"},{"id":"1","start_location":"AAA"}]}}
            """.Replace("LONG_ID", longId, StringComparison.Ordinal);
        var preview = await host.Execute(await host.Service.Preview(host.Trip, host.Owner, "100", default));
        Assert.AreEqual(200, preview.Status, preview.Body.ToString());
        Assert.Contains("missing_object_id:note", preview.Body.GetProperty("warnings").EnumerateArray().Select(item => item.GetString()));
        Assert.IsTrue(preview.Body.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("providerObjectId").GetString() == "101"));

        host.Handler.Body = "{\"Trip\":{\"id\":\"100\"},\"AirObject\":{\"id\":\"200\",\"trip_id\":\"100\",\"description\":\"" + new string('B', 4_000) + "\",\"Segment\":[" +
            string.Join(",", Enumerable.Range(1, 700).Select(index => "{\"id\":\"" + index + "\"}")) + "]}}";
        var tooLarge = await host.Execute(await host.Service.Select(host.Trip, host.Owner, "100", default));
        Assert.AreEqual(502, tooLarge.Status, tooLarge.Body.ToString());
        Assert.AreEqual("tripit_draft_too_large", tooLarge.ErrorCode);
        Assert.AreEqual("The TripIt draft is too large to save.", tooLarge.Body.GetProperty("error").GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task Cleanup_and_retry_cover_failure_continuations()
    {
        var logger = new CountingLogger();
        await Cleanup(new CleanupGate { Fault = new DataUnavailableException() }, CancellationToken.None, logger);
        await Cleanup(new CleanupGate { Fault = new DataUnavailableException() }, CancellationToken.None, null);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Cleanup(new CleanupGate { Fault = new OperationCanceledException(cancelled.Token) }, cancelled.Token, logger);
        }
        await Cleanup(new CleanupGate { Fault = new OperationCanceledException() }, CancellationToken.None, logger);
        await Cleanup(new CleanupGate { Fault = new InvalidOperationException("synthetic") }, CancellationToken.None, logger);
        await Cleanup(new CleanupGate { Fault = new InvalidOperationException("synthetic") }, CancellationToken.None, null);
        await Cleanup(new CleanupGate { Fault = new DataUnavailableException(), FaultDeletes = true }, CancellationToken.None, logger);
        await Cleanup(new CleanupGate { Fault = new InvalidOperationException("synthetic"), FaultDeletes = true }, CancellationToken.None, logger);
        Assert.IsGreaterThan(0, logger.Warnings);
        Assert.IsGreaterThan(0, logger.Errors);

        await using var host = new Host();
        var before = host.Gateway.Statements.Count;
        await (Task)typeof(TripItService).GetMethod("FinishRevocation", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [host.Gateway, null, CancellationToken.None])!;
        Assert.AreEqual(before, host.Gateway.Statements.Count);

        await host.Gateway.Query(Statement("SaveRevocation"), ["retry-row", "cred-1", Encrypt("synthetic-token", "cred-1:token"), Encrypt("synthetic-secret", "cred-1:secret"), host.Now], default);
        host.Gate.ThrowAlwaysSql = Statement("State");
        await Retry(host);
        Assert.IsEmpty(host.Handler.Revocations);
        host.Gate.Reset();
        await Retry(host);
        Assert.HasCount(1, host.Handler.Revocations);
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT id FROM tripit_revocations WHERE id='retry-row'", [], default)).Rows.Count);

        await host.Gateway.Query(Statement("SaveRevocation"), ["save-row", "cred-2", Encrypt("synthetic-token", "cred-2:token"), Encrypt("synthetic-secret", "cred-2:secret"), host.Now], default);
        host.Handler.RevokeStatus = HttpStatusCode.ServiceUnavailable;
        host.Gate.ThrowAlwaysSql = Statement("SaveRevocation");
        await Retry(host);
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT id FROM tripit_revocations WHERE id='save-row'", [], default)).Rows.Count);
        host.Gate.Reset();
        host.Handler.RevokeStatus = HttpStatusCode.OK;
        await Retry(host);
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT id FROM tripit_revocations WHERE id='save-row'", [], default)).Rows.Count);
    }

    [TestMethod]
    [DataRow(401, 403, "tripit_authorization_denied")]
    [DataRow(403, 403, "tripit_access_denied")]
    [DataRow(404, 404, "tripit_not_found")]
    [DataRow(400, 400, "tripit_invalid_response")]
    [DataRow(503, 503, "tripit_unavailable")]
    [DataRow(500, 502, "tripit_unavailable")]
    [DataRow(418, 502, "tripit_unavailable")]
    public async Task Send_maps_provider_status_without_echoing_the_body(int status, int expected, string code)
    {
        var client = Client(new StatusHandler { Status = (HttpStatusCode)status, Body = "private-provider-sentinel" });
        var error = await Assert.ThrowsExactlyAsync<TripItException>(() => client.GetTrip("100", new("synthetic", "synthetic"), default));
        Assert.AreEqual((HttpStatusCode)expected, error.Status);
        Assert.AreEqual(code, error.Code);
        Assert.IsFalse(error.Message.Contains("private-provider-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Send_covers_configuration_throttle_form_and_validation_branches()
    {
        foreach (var options in new[]
        {
            new TripItOptions { Enabled = false, ConsumerKey = "consumer", ConsumerSecret = "secret" },
            new TripItOptions { Enabled = true, ConsumerKey = null, ConsumerSecret = "secret" },
            new TripItOptions { Enabled = true, ConsumerKey = " ", ConsumerSecret = "secret" },
            new TripItOptions { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = null },
            new TripItOptions { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = " " }
        })
        {
            var unconfigured = Client(new StatusHandler(), options);
            var error = await Assert.ThrowsExactlyAsync<TripItException>(() => unconfigured.RequestToken(default));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.Status);
            Assert.AreEqual("tripit_unconfigured", error.Code);
        }

        Assert.AreEqual(1, await Throttle(new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1))));
        Assert.AreEqual(37, await Throttle(new RetryConditionHeaderValue(TimeSpan.FromSeconds(37))));
        Assert.AreEqual(86400, await Throttle(new RetryConditionHeaderValue(TimeSpan.FromDays(3))));
        Assert.AreEqual(1, await Throttle(new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(-30))));
        Assert.AreEqual(86400, await Throttle(new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddDays(3))));
        var dated = await Throttle(new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2)));
        Assert.IsNotNull(dated);
        Assert.IsGreaterThan(1, dated.Value);
        Assert.IsLessThan(86400, dated.Value);
        Assert.IsNull(await Throttle(null));

        var handler = new StatusHandler { Body = "{}" };
        var client = Client(handler);
        var past = await client.ListTrips(new("synthetic", "synthetic"), 1, true, default);
        var future = await client.ListTrips(new("synthetic", "synthetic"), 2, false, default);
        Assert.AreEqual(JsonValueKind.Object, past.ValueKind);
        Assert.AreEqual(JsonValueKind.Object, future.ValueKind);
        Assert.IsTrue(handler.Paths.Any(path => path.Contains("/past/true", StringComparison.Ordinal)));
        Assert.IsTrue(handler.Paths.Any(path => path.Contains("/past/false", StringComparison.Ordinal)));
        await client.GetObject("air", "100", new("synthetic", "synthetic"), default);
        foreach (var type in new[] { "trip", "spaceship" })
        {
            var invalidType = await Assert.ThrowsExactlyAsync<TripItException>(() => client.GetObject(type, "100", new("synthetic", "synthetic"), default));
            Assert.AreEqual("invalid_object_type", invalidType.Code);
        }
        foreach (var id in new[] { "", "12a", new string('1', 65) })
        {
            var invalidId = await Assert.ThrowsExactlyAsync<TripItException>(() => client.GetTrip(id, new("synthetic", "synthetic"), default));
            Assert.AreEqual("invalid_tripit_id", invalidId.Code);
        }
        await client.ListObjects("100", 1, new("synthetic", "synthetic"), default);

        var included = await CallGet(client, true);
        Assert.AreEqual(JsonValueKind.Object, included.ValueKind);
        Assert.IsTrue(handler.Paths.Any(path => path.Contains("/include_objects/true", StringComparison.Ordinal)));
        await CallSend(client, new Dictionary<string, string> { ["oauth_callback"] = "https://travel.test/callback" });
        Assert.IsTrue(handler.HadForm.Any(value => value));
        await CallSend(client, null);
        Assert.Contains(false, handler.HadForm);

        foreach (var (type, filters) in new (string Type, Dictionary<string, string> Filters)[]
        {
            ("spaceship", []),
            ("trip", new() { ["evil"] = "1" }),
            ("trip", new() { ["page_num"] = "x" }),
            ("trip", new() { ["page_num"] = "0" }),
            ("object", new() { ["page_num"] = "1", ["type"] = "spaceship" }),
            ("trip", new() { ["past"] = "maybe" }),
            ("trip", new() { ["traveler"] = "none" }),
            ("trip", new() { ["page_num"] = "1", ["past"] = "true", ["traveler"] = "all", ["type"] = "air" })
        })
        {
            if (type == "trip" && filters.TryGetValue("past", out var pastValue) && pastValue == "true")
            {
                var listed = await CallList(client, type, filters);
                Assert.AreEqual(JsonValueKind.Object, listed.ValueKind);
            }
            else
            {
                var invalid = await Assert.ThrowsExactlyAsync<TripItException>(() => CallList(client, type, filters));
                Assert.AreEqual("invalid_request", invalid.Code);
            }
        }

        foreach (var body in new[] { "[]", "\"text\"", "1", "null" })
        {
            var rejected = Client(new StatusHandler { Body = body });
            var error = await Assert.ThrowsExactlyAsync<TripItException>(() => rejected.GetTrip("100", new("synthetic", "synthetic"), default));
            Assert.AreEqual("tripit_invalid_response", error.Code);
        }

        var quiet = new StatusHandler { Body = "" };
        var localOnly = Client(quiet, new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "secret", RevocationUrl = null });
        await localOnly.Revoke(new("synthetic", "synthetic"), default);
        Assert.IsEmpty(quiet.Paths);
        var bodies = new StatusHandler();
        var revocation = Client(bodies, new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "secret", RevocationUrl = "https://api.tripit.com/oauth/revoke" });
        foreach (var body in new[] { "", "{\"Error\":[]}", "{\"Error\":null}", "a=1&b=2" })
        {
            bodies.Body = body;
            await revocation.Revoke(new("synthetic", "synthetic"), default);
        }
        foreach (var body in new[] { "null", "true", "false", "[]", "\"ok\"", "{", "=1", "novalue", "a=1&", "&a=1" })
        {
            bodies.Body = body;
            var error = await Assert.ThrowsExactlyAsync<TripItException>(() => revocation.Revoke(new("synthetic", "synthetic"), default));
            Assert.AreEqual("tripit_invalid_response", error.Code);
        }

        var withPort = TripItOAuth.Header(HttpMethod.Post, new Uri("https://api.tripit.com:8443/oauth/request_token?oauth_signature=skip&file=a"), "consumer", "secret", new("tok", "sec"), DateTimeOffset.UnixEpoch, "nonce", new Dictionary<string, string> { ["a"] = "b" });
        var formOnly = TripItOAuth.Header(HttpMethod.Post, new Uri("https://api.tripit.com/oauth/request_token"), "consumer", "secret", null, DateTimeOffset.UnixEpoch, "nonce", new Dictionary<string, string> { ["a"] = "b" });
        var neither = TripItOAuth.Header(HttpMethod.Post, new Uri("https://api.tripit.com/oauth/request_token"), "consumer", "secret", null, DateTimeOffset.UnixEpoch, "nonce");
        Assert.AreNotEqual(withPort, neither);
        Assert.AreNotEqual(formOnly, neither);
        Assert.Contains("oauth_signature=", withPort);
    }

    [TestMethod]
    public void Parse_covers_reachable_period_quote_and_zone_branches()
    {
        var periods = Parse(Calendar("""
            BEGIN:VEVENT
            UID:synthetic-periods
            DTSTART:20270401T090000Z
            RDATE;VALUE=PERIOD:20270405T090000Z/20270405T100000Z
            RDATE;VALUE=PERIOD:20270405T090000Z/20270405T100000
            RDATE;VALUE=PERIOD:20270405T090000/20270405T100000Z
            RDATE;VALUE=PERIOD:20270406T090000/20270406T100000
            END:VEVENT
            """));
        var dates = Assert.ContainsSingle(periods.Items).RecurrenceDates!;
        Assert.Contains("20270405T090000Z/20270405T100000Z", dates);
        Assert.Contains("20270405T090000Z/20270405T100000", dates);
        Assert.Contains("20270405T090000/20270405T100000Z", dates);
        Assert.Contains("20270406T090000/20270406T100000", dates);

        var mixed = ParseItem("DTSTART:20270401T090000Z\nDTEND:20270401T100000");
        Assert.IsNotNull(mixed.Time!.StartsAtUtc);
        Assert.IsNull(mixed.Time.EndsAtUtc);
        Assert.AreEqual("2027-04-01T10:00:00", mixed.Time.LocalEnd);
        var floating = ParseItem("DTSTART:20270402T090000\nDTEND:20270402T100000");
        Assert.IsTrue(floating.Time!.Floating);
        Assert.AreEqual("2027-04-02T10:00:00", floating.Time.LocalEnd);
        var open = ParseItem("DTSTART:20270401T090000Z");
        Assert.IsNull(open.Time!.EndsAtUtc);
        Assert.IsNull(open.Time.LocalEnd);
        var allDay = ParseItem("DTSTART;VALUE=DATE:20270401\nDURATION:P2D");
        Assert.IsTrue(allDay.Time!.AllDay);
        Assert.AreEqual("2027-04-03", allDay.Time.LocalEnd);
        var timed = ParseItem("DTSTART:20270401T090000Z\nDURATION:PT90M");
        Assert.AreEqual("2027-04-01T10:30:00Z", TripImport.UtcText(timed.Time!.EndsAtUtc!.Value));

        AssertCode(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nX-SYN;CN=\":mailto:guest@example.invalid\nDTSTART:20270401T090000Z\nEND:VEVENT"), "malformed_calendar");
        AssertCode(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nX-SYN;CN=Guest\":mailto:guest@example.invalid\nDTSTART:20270401T090000Z\nEND:VEVENT"), "malformed_calendar");
        AssertCode(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nX-SYN;CN=\"Guest\nDTSTART:20270401T090000Z\nEND:VEVENT"), "malformed_calendar");

        var zones = Parse(Calendar(string.Concat(
            Observance("Synthetic/ByHour", "20260101T000000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYHOUR=1\n"),
            Observance("Synthetic/DailyGap", "20260101T000000", "+0800", "+0800", "RRULE:FREQ=DAILY\n"),
            Observance("Synthetic/Future", "20280101T000000", "+0200", "+0300", ""),
            EventAt("synthetic-byhour", "Synthetic/ByHour", "20270401T090000"),
            "BEGIN:VEVENT\nUID:synthetic-daily-duration\nDTSTART;TZID=Synthetic/DailyGap:20270401T090000\nDURATION:PT1H\nEND:VEVENT\n",
            EventAt("synthetic-future", "Synthetic/Future", "20270401T090000"),
            "BEGIN:VEVENT\nUID:synthetic-future-duration\nDTSTART;TZID=Synthetic/Future:20270401T090000\nDURATION:PT2H\nEND:VEVENT\n")));
        Assert.Contains("unresolved-timezone", zones.Warnings);
        Assert.IsNull(Item(zones, "synthetic-byhour").Time!.StartsAtUtc);
        Assert.IsNull(Item(zones, "synthetic-daily-duration").Time!.EndsAtUtc);
        Assert.AreEqual("2027-04-01T07:00:00Z", TripImport.UtcText(Item(zones, "synthetic-future").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T09:00:00Z", TripImport.UtcText(Item(zones, "synthetic-future-duration").Time!.EndsAtUtc!.Value));
    }

    private static async Task Probe(Host host, string trip, string owner, string kind, long generation, string token, string secret, int expected)
    {
        host.Gate.Reset();
        await host.Gateway.Query("DELETE FROM tripit_state WHERE id=?", [host.AccessId], default);
        var binding = await host.Start();
        var cipherToken = token == "garbage" ? token : Encrypt(token, host.AccessId + ":token");
        var cipherSecret = secret == "garbage" ? secret : Encrypt(secret, host.AccessId + ":secret");
        await host.Gateway.Query(
            "INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation) VALUES(?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET trip_id=excluded.trip_id, owner_id=excluded.owner_id, kind=excluded.kind, token=excluded.token, secret=excluded.secret, generation=excluded.generation",
            [host.AccessId, trip, owner, kind, cipherToken, cipherSecret, host.Future, host.Now, generation], default);
        host.Gate.ThrowOnceSql = Statement("Complete");
        var result = await host.Callback(binding);
        Assert.AreEqual(expected, result.Status, result.Body.ToString());
    }

    private static async Task<int?> Throttle(RetryConditionHeaderValue? retry)
    {
        var client = Client(new StatusHandler { Status = HttpStatusCode.TooManyRequests, RetryAfter = retry, Body = "private-provider-sentinel" });
        var error = await Assert.ThrowsExactlyAsync<TripItException>(() => client.GetTrip("100", new("synthetic", "synthetic"), default));
        Assert.AreEqual("tripit_throttled", error.Code);
        Assert.IsFalse(error.Message.Contains("private-provider-sentinel", StringComparison.Ordinal));
        return error.RetryAfter;
    }

    private static TripItClient Client(StatusHandler handler, TripItOptions? options = null)
    {
        options ??= new TripItOptions { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "secret" };
        return new TripItClient(new HttpClient(handler), Microsoft.Extensions.Options.Options.Create(new TravelOptions { TripIt = options }), TimeProvider.System);
    }

    private static async Task<JsonElement> CallGet(TripItClient client, bool include)
    {
        var method = typeof(TripItClient).GetMethod("Get", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string), typeof(string), typeof(bool), typeof(TripItToken), typeof(CancellationToken)])!;
        return await (Task<JsonElement>)method.Invoke(client, ["air", "100", include, new TripItToken("synthetic", "synthetic"), CancellationToken.None])!;
    }

    private static async Task<JsonElement> CallList(TripItClient client, string type, Dictionary<string, string> filters)
    {
        var method = typeof(TripItClient).GetMethod("List", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string), typeof(Dictionary<string, string>), typeof(TripItToken), typeof(CancellationToken)])!;
        return await (Task<JsonElement>)method.Invoke(client, [type, filters, new TripItToken("synthetic", "synthetic"), CancellationToken.None])!;
    }

    private static async Task CallSend(TripItClient client, IReadOnlyDictionary<string, string>? form)
    {
        var method = typeof(TripItClient).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(candidate => candidate.Name == "Send" && candidate.IsGenericMethodDefinition && candidate.GetParameters()[1].ParameterType == typeof(Uri));
        var closed = method.MakeGenericMethod(typeof(string));
        await (Task<string>)closed.Invoke(client, [HttpMethod.Post, new Uri("https://api.tripit.com/oauth/request_token"), form, null, (Func<string, string>)(body => body), CancellationToken.None])!;
    }

    private static Task Cleanup(IWorkerGateway gate, CancellationToken token, ILogger? logger) =>
        (Task)typeof(TripItService).GetMethod("CleanupOwnership", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [gate, "synthetic-trip", "synthetic-user", token, logger, null])!;

    private static Task Retry(Host host) =>
        (Task)typeof(TripItService).GetMethod("RetryRevocations", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [host.Gate, host.Client, host.Options, CancellationToken.None])!;

    private static string Encrypt(string value, string context) =>
        (string)typeof(TripItClient).Assembly.GetType("Travel.Api.TripItProtection")!
            .GetMethod("Encrypt", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [Protection, value, context])!;

    private static string Statement(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private static JsonElement RequestRow(string? expires) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
    {
        ["trip_id"] = "ignored", ["owner_id"] = "ignored", ["kind"] = "request", ["token"] = "x", ["secret"] = "x",
        ["expires_at"] = expires, ["generation"] = 0, ["binding"] = "x", ["session_id"] = null, ["credential_id"] = null
    });

    private static JsonElement Doc(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static JsonElement Envelope(string type, string fields) => Doc("{\"Trip\":{\"id\":\"100\",\"display_name\":\"Synthetic trip\",\"start_date\":\"2027-04-02\",\"end_date\":\"2027-04-09\"},\"" + type + "\":{\"id\":\"101\",\"trip_id\":\"100\"," + fields + "}}");
    private static JsonElement MergeAir(string left, string right) => TripItDrafts.Merge(Envelope("AirObject", left), [Envelope("AirObject", right)]);
    private static JsonElement MergeLodging(string left, string right) => TripItDrafts.Merge(Envelope("LodgingObject", left), [Envelope("LodgingObject", right)]);
    private static TripItDraft Map(string json) => TripItDrafts.Map("100", Doc(json), Checked);

    private static ImportDraft Parse(string content) => TripItCalendarParser.Parse(content, Checked);
    private static string Calendar(string content) => "BEGIN:VCALENDAR\nVERSION:2.0\n" + content + "\nEND:VCALENDAR\n";
    private static ImportItem ParseItem(string body) => Assert.ContainsSingle(Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\n" + body + "\nEND:VEVENT")).Items);
    private static void AssertCode(string content, string code)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(content, Checked));
        Assert.AreEqual(code, error.Code);
    }
    private static ImportItem Item(ImportDraft draft, string uid) => draft.Items.Single(item => item.Reference.Value == uid);
    private static string Observance(string id, string start, string from, string to, string extra) =>
        "BEGIN:VTIMEZONE\nTZID:" + id + "\nBEGIN:STANDARD\nDTSTART:" + start + "\nTZOFFSETFROM:" + from + "\nTZOFFSETTO:" + to + "\n" + extra + "END:STANDARD\nEND:VTIMEZONE\n";
    private static string EventAt(string uid, string zone, string start) =>
        "BEGIN:VEVENT\nUID:" + uid + "\nDTSTART;TZID=" + zone + ":" + start + "\nEND:VEVENT\n";

    private sealed class Host : IAsyncDisposable
    {
        public string Trip { get; } = TokenService.NewId();
        public string OtherTrip { get; } = TokenService.NewId();
        public string Owner { get; } = TokenService.NewId();
        public string Editor { get; } = TokenService.NewId();
        public string Session { get; } = TokenService.NewId();
        public string AccessId => TokenService.Hash("tripit:access:" + Trip + "\0" + Owner);
        public TestGateway Gateway { get; } = new();
        public FaultGate Gate { get; }
        public ScriptHandler Handler { get; } = new();
        public TestClock Clock { get; } = new();
        public IOptions<TravelOptions> Options { get; }
        public TripItClient Client { get; }
        public TripItService Service { get; }
        public string Now => Http.Stamp(Clock.GetUtcNow());
        public string Future => Http.Stamp(Clock.GetUtcNow().AddDays(1));
        private readonly HttpClient http;
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().BuildServiceProvider();

        public Host()
        {
            Gate = new(Gateway);
            Options = Microsoft.Extensions.Options.Options.Create(new TravelOptions
            {
                TripIt = new()
                {
                    Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "consumer-secret",
                    CallbackUrl = "https://travel.test/api/v1/integrations/tripit/callback", TokenProtectionKey = Protection,
                    RevocationUrl = "https://api.tripit.com/oauth/revoke"
                }
            });
            http = new HttpClient(Handler);
            Client = new(http, Options, Clock);
            Service = new(Gate, Client, Options, Clock);
            var now = Now;
            Gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,1,?)", [Owner, "Synthetic owner", now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,0,?)", [Editor, "Synthetic editor", now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "synthetic", "Synthetic", now, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [OtherTrip, "synthetic-other", "Synthetic other", now, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'owner',?)", [Trip, Owner, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'editor',?)", [Trip, Editor, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
                [Session, Owner, TokenService.Hash("session"), TokenService.Hash("csrf"), Future, now], default).GetAwaiter().GetResult();
        }

        public DefaultHttpContext Context()
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Items[typeof(Principal)] = new Principal(Owner, Session, TokenService.Hash("csrf"), true);
            return context;
        }

        public string Cookie(string state, string value) => TripItRegistration.CookiePrefix + state + "=" + value;

        public async Task<(string State, string Cookie)> Start()
        {
            var context = Context();
            var result = await Execute(await Service.Start(Trip, Owner, context, default));
            Assert.AreEqual(201, result.Status, result.Body.ToString());
            var authorization = new Uri(result.Body.GetProperty("authorizationUrl").GetString()!);
            var callback = new Uri(Uri.UnescapeDataString(authorization.Query.Split("oauth_callback=", 2)[1]));
            var state = Uri.UnescapeDataString(callback.Query.Split("state=", 2)[1]);
            var cookie = context.Response.Headers.SetCookie.Single(value => value!.StartsWith(TripItRegistration.CookiePrefix, StringComparison.Ordinal))!;
            return (state, cookie.Split(';')[0]);
        }

        public async Task<Result> Callback((string State, string Cookie) binding, string providerToken = "request-token", CancellationToken token = default)
        {
            var context = Context();
            context.Request.Headers.Cookie = binding.Cookie;
            return await Execute(await Service.Callback(binding.State, providerToken, context, token));
        }

        public async Task Authorize()
        {
            var result = await Callback(await Start());
            Assert.AreEqual(200, result.Status, result.Body.ToString());
        }

        public async Task<Result> Revoke() => await Execute(await Service.Revoke(Trip, Owner, default));

        public async Task SeedAccess(string token, string secret) =>
            await Gateway.Query(
                "INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation) VALUES(?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET token=excluded.token, secret=excluded.secret, kind='access', trip_id=excluded.trip_id, owner_id=excluded.owner_id, generation=0",
                [AccessId, Trip, Owner, "access", Encrypt(token, AccessId + ":token"), Encrypt(secret, AccessId + ":secret"), Future, Now, 0], default);

        public async Task<Result> Execute(IResult result)
        {
            var context = Context();
            context.Response.Body = new MemoryStream();
            await result.ExecuteAsync(context);
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body);
            return new(context.Response.StatusCode, JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.Clone());
        }

        public ValueTask DisposeAsync()
        {
            http.Dispose();
            services.Dispose();
            Gateway.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Result(int Status, JsonElement Body)
    {
        public string ErrorCode => Body.GetProperty("error").GetProperty("code").GetString()!;
    }

    private sealed class FaultGate(IWorkerGateway inner) : IWorkerGateway
    {
        public string? ThrowOnceSql { get; set; }
        public Exception ThrowOnceException { get; set; } = new DataUnavailableException();
        public bool CancelWhenThrowing { get; set; }
        public CancellationTokenSource? Cancel { get; set; }
        public string? ThrowAlwaysSql { get; set; }
        public Func<string, QueryResult?>? Replace { get; set; }
        public bool FailStateAfterComplete { get; set; }
        private bool sawComplete;

        public void Reset()
        {
            ThrowOnceSql = null;
            ThrowOnceException = new DataUnavailableException();
            CancelWhenThrowing = false;
            ThrowAlwaysSql = null;
            Replace = null;
            FailStateAfterComplete = false;
            sawComplete = false;
        }

        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (sql == Statement("Complete")) sawComplete = true;
            if (ThrowOnceSql is not null && sql == ThrowOnceSql)
            {
                ThrowOnceSql = null;
                if (CancelWhenThrowing) Cancel?.Cancel();
                throw ThrowOnceException;
            }
            if (ThrowAlwaysSql is not null && sql == ThrowAlwaysSql) throw new DataUnavailableException();
            if (FailStateAfterComplete && sawComplete && sql == Statement("State")) throw new DataUnavailableException();
            if (Replace?.Invoke(sql) is { } replaced) return replaced;
            return await inner.Query(sql, parameters, token);
        }

        public Task<bool> Health(CancellationToken token) => inner.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
    }

    private sealed class ScriptHandler : HttpMessageHandler
    {
        public string Body { get; set; } = "{\"Trip\":{\"id\":\"100\"}}";
        public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;
        public List<string> Revocations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/request_token") return Task.FromResult(Text("oauth_token=request-token&oauth_token_secret=request-secret"));
            if (path == "/oauth/access_token") return Task.FromResult(Text("oauth_token=access-token&oauth_token_secret=access-secret"));
            if (path == "/oauth/revoke")
            {
                Revocations.Add(request.Headers.Authorization?.ToString() ?? "");
                return Task.FromResult(new HttpResponseMessage(RevokeStatus) { Content = new StringContent("") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }

        private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = "{}";
        public RetryConditionHeaderValue? RetryAfter { get; set; }
        public List<string> Paths { get; } = [];
        public List<bool> HadForm { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            HadForm.Add(request.Content is FormUrlEncodedContent);
            var response = new HttpResponseMessage(Status) { Content = new StringContent(Body) };
            if (RetryAfter is not null) response.Headers.RetryAfter = RetryAfter;
            return Task.FromResult(response);
        }
    }

    private sealed class CleanupGate : IWorkerGateway
    {
        public Exception? Fault { get; init; }
        public bool FaultDeletes { get; init; }

        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (FaultDeletes && sql.Contains("DELETE FROM tripit_", StringComparison.Ordinal)) throw Fault!;
            if (!FaultDeletes && Fault is not null) throw Fault;
            if (sql.Contains("tripit_generation", StringComparison.Ordinal))
                return Task.FromResult(new QueryResult([JsonSerializer.SerializeToElement(new { generation = 1 })]));
            return Task.FromResult(new QueryResult([]));
        }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class CountingLogger : ILogger
    {
        public int Warnings { get; private set; }
        public int Errors { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings++;
            if (logLevel == LogLevel.Error) Errors++;
        }
    }
}
