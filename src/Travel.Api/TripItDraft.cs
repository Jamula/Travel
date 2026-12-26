using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Travel.Api;

public sealed record TripItDraft(TripItSource Source, IReadOnlyList<TripItItem> Items, IReadOnlyList<string> Warnings);
public sealed record TripItSource(string Type, string Reference, string CheckedAt);
public sealed record TripItItem(string Key, string Kind, TripItField<string?> Title, TripItTime? Time, TripItField<string?> Status,
    TripItField<string?> Location, TripItField<string?> Description, TripItField<string?> Reference, string? RecurrenceId, bool Cancelled,
    IReadOnlyList<string> UnknownFields, string? ProviderType = null, string? ProviderObjectId = null, string? ProviderSegmentId = null);
public sealed record TripItField<T>(T Value, string Status);
public sealed record TripItTime(string? LocalDate, string? StartsAtUtc, string? EndsAtUtc, string? TimeZone, bool AllDay,
    bool Floating, string? LocalStart = null, string? LocalEnd = null);
public sealed record TripItTrip(string Id, string? Title, string? StartDate, string? EndDate);

public static class TripItDrafts
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal)
    {
        ["AirObject"] = "Flight", ["LodgingObject"] = "Lodging", ["CarObject"] = "GroundTransport",
        ["ParkingObject"] = "GroundTransport", ["RailObject"] = "GroundTransport", ["TransportObject"] = "GroundTransport",
        ["CruiseObject"] = "Itinerary", ["RestaurantObject"] = "Itinerary", ["ActivityObject"] = "Itinerary",
        ["DirectionsObject"] = "Unknown", ["MapObject"] = "Unknown", ["NoteObject"] = "Unknown", ["WeatherObject"] = "Unknown"
    };
    private static readonly string[] SegmentFields = ["Segment", "AirSegment", "RailSegment", "CarSegment", "CruiseSegment", "TransportSegment"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string Serialize(TripItDraft draft) => JsonSerializer.Serialize(draft, Json);
    public static TripItDraft Deserialize(string value) => JsonSerializer.Deserialize<TripItDraft>(value, Json)!;

    public static IReadOnlyList<TripItTrip> Trips(JsonElement root)
    {
        var result = new List<TripItTrip>();
        foreach (var trip in Values(root, "Trip"))
            if (Text(trip, "id") is { } id && id.Length <= 64 && id.All(c => c is >= '0' and <= '9'))
                result.Add(new(id, Text(trip, "display_name"), Text(trip, "start_date"), Text(trip, "end_date")));
        return result;
    }

    public static IReadOnlyList<string> TripWarnings(JsonElement root)
    {
        var warnings = new List<string>();
        foreach (var trip in Values(root, "Trip"))
        {
            var id = Text(trip, "id");
            if (id is null || id.Length > 64 || !id.All(c => c is >= '0' and <= '9')) warnings.Add("missing_trip_id");
            if (Text(trip, "display_name") is null) warnings.Add("missing_trip_title");
            if (DateText(trip, "start_date") is null) warnings.Add("missing_trip_start_date");
            if (DateText(trip, "end_date") is null) warnings.Add("missing_trip_end_date");
        }
        return warnings.Distinct().ToArray();
    }

    public static int? MaxPage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("max_page", out _)) return null;
        if (int.TryParse(Text(root, "max_page"), NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page is > 0 and <= 10000)
            return page;
        throw InvalidResponse();
    }

    public static TripItDraft Map(string tripId, JsonElement root, DateTimeOffset now)
    {
        var trip = Values(root, "Trip").SingleOrDefault(value => Text(value, "id") == tripId);
        if (trip.ValueKind != JsonValueKind.Object) throw new TripItException(System.Net.HttpStatusCode.NotFound, "tripit_not_found", "The selected TripIt trip was not returned.");
        var warnings = new List<string>();
        var items = new List<TripItItem>();
        var tripTitle = Text(trip, "display_name") ?? Text(trip, "primary_location");
        var tripStart = DateText(trip, "start_date");
        var tripEnd = DateText(trip, "end_date");
        var tripStatus = "Unverified";
        if (tripTitle is null) warnings.Add("missing_trip_title");
        if (tripStart is null) warnings.Add("missing_trip_start_date");
        if (tripEnd is null) warnings.Add("missing_trip_end_date");
        var tripLocation = Text(trip, "primary_location");
        items.Add(new(Key(tripId), "Trip", Field(tripTitle, tripTitle is null ? "Unverified" : "Suggested"), new(tripStart, null, null, null, true, true, tripStart, tripEnd),
            Field<string?>(null, tripStatus), Field(tripLocation, tripLocation is null ? "Unverified" : "Suggested"), Field<string?>(null, tripStatus),
            Field<string?>(tripId, "Suggested"), null, false, []));
        foreach (var pair in root.EnumerateObject())
        {
            if (pair.Name == "Trip" || !pair.Name.EndsWith("Object", StringComparison.Ordinal)) continue;
            if (!Types.TryGetValue(pair.Name, out var kind))
            {
                warnings.Add("unsupported_object_type:" + (pair.Name.Length <= 64 && pair.Name.All(c => char.IsAsciiLetter(c)) ? pair.Name : "unknown"));
                continue;
            }
            var providerType = pair.Name[..^"Object".Length].ToLowerInvariant();
            foreach (var value in Values(root, pair.Name))
            {
                var id = Text(value, "id");
                if (id is null || id.Length > 64 || !id.All(c => c is >= '0' and <= '9'))
                { warnings.Add("missing_object_id:" + providerType); continue; }
                if (Text(value, "trip_id") is { } parent && parent != tripId)
                { warnings.Add("trip_mismatch:" + providerType); continue; }
                var title = Text(value, "display_name") ?? Text(value, "name");
                if (title is null) warnings.Add("missing_object_title:" + providerType);
                var cancelled = Text(value, "is_cancelled") == "true" || Text(value, "is_canceled") == "true";
                var status = cancelled ? "Cancelled" : "Unverified";
                var fieldStatus = "Suggested";
                var location = Text(value, "primary_location") ?? Address(value);
                var description = kind == "Unknown" ? null : Text(value, "description") ?? Text(value, "text");
                var segments = Segments(value);
                if (segments.Count == 0)
                {
                    var time = Time(value, providerType);
                    if (time.LocalDate is null && time.StartsAtUtc is null) warnings.Add("missing_object_time:" + providerType);
                    items.Add(new(Key(id), kind, Field(title, title is null ? "Unverified" : fieldStatus),
                        time.LocalDate is null && time.StartsAtUtc is null ? null : time, Field<string?>(cancelled ? "cancelled" : null, status),
                        Field(location, location is null ? "Unverified" : fieldStatus), Field(description, description is null ? "Unverified" : fieldStatus),
                        Field<string?>(id, fieldStatus), null, cancelled, kind == "Unknown" ? ["provider_type:" + providerType] : [], providerType, id));
                }
                else
                {
                    foreach (var segment in segments)
                    {
                        var segmentId = Text(segment, "id");
                        var ownCancellation = SegmentCancelled(segment);
                        if (segmentId is null)
                        {
                            warnings.Add("missing_segment_id:" + providerType);
                            segmentId = SegmentIdentity(segment);
                            if (segmentId == "unknown")
                            {
                                warnings.Add("ambiguous_segment_identity:" + providerType);
                                // Cancellation distinguishes otherwise empty segments without changing keys for identifiable segments.
                                if (ownCancellation) segmentId = "unknown:cancelled";
                            }
                        }
                        var time = Time(segment, providerType);
                        if (time.LocalDate is null && time.StartsAtUtc is null) warnings.Add("missing_segment_time:" + providerType);
                        var segmentLocation = Location(segment) ?? location;
                        var segmentCancelled = cancelled || ownCancellation;
                        var segmentStatus = segmentCancelled ? "Cancelled" : status;
                        var reference = id + ":segment:" + segmentId;
                        items.Add(new(Key(reference), kind, Field(title, title is null ? "Unverified" : fieldStatus),
                            time.LocalDate is null && time.StartsAtUtc is null ? null : time, Field<string?>(segmentCancelled ? "cancelled" : null, segmentStatus),
                            Field(segmentLocation, segmentLocation is null ? "Unverified" : fieldStatus), Field(description, description is null ? "Unverified" : fieldStatus),
                            Field<string?>(id, fieldStatus), null, segmentCancelled,
                            kind == "Unknown" ? ["provider_type:" + providerType] : [], providerType, id, segmentId));
                    }
                }
            }
        }
        var duplicate = items.GroupBy(item => item.Key, StringComparer.Ordinal).Where(group => group.Count() > 1).ToArray();
        if (duplicate.Any(group => group.Any(item => Conflicting(group.First(), item))))
            throw InvalidResponse();
        if (duplicate.Length > 0)
            warnings.Add("duplicate_object_reference");
        return new(new("TripItApi", tripId, Http.Stamp(now)), items.DistinctBy(item => item.Key, StringComparer.Ordinal).ToArray(), warnings.Distinct().ToArray());
    }

    public static string Key(string reference)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { "tripit-api", reference, "" })
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            digest.AppendData(length);
            digest.AppendData(bytes);
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    public static JsonElement Merge(JsonElement trip, IReadOnlyList<JsonElement> pages)
    {
        var fields = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        foreach (var root in new[] { trip }.Concat(pages))
            foreach (var pair in root.EnumerateObject())
                if (pair.Name.EndsWith("Object", StringComparison.Ordinal))
                    foreach (var item in Values(root, pair.Name))
                    {
                        if (!fields.TryGetValue(pair.Name, out var entries)) fields[pair.Name] = entries = [];
                        if (Text(item, "id") is { } id && entries.FindIndex(entry => Text(entry, "id") == id) is var index && index >= 0)
                        { entries[index] = MergeObject(entries[index], item); continue; }
                        entries.Add(item.Clone());
                    }
        if (!trip.TryGetProperty("Trip", out var tripValue) || tripValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new TripItException(System.Net.HttpStatusCode.NotFound, "tripit_not_found", "The selected TripIt trip was not returned.");
        var result = new Dictionary<string, object?> { ["Trip"] = tripValue };
        foreach (var field in fields) result[field.Key] = field.Value;
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement MergeObject(JsonElement left, JsonElement right)
    {
        var fields = left.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.Clone(), StringComparer.Ordinal);
        foreach (var pair in right.EnumerateObject())
            if (!fields.TryGetValue(pair.Name, out var existing) || existing.ValueKind == JsonValueKind.Null ||
                existing.ValueKind == JsonValueKind.Array && existing.GetArrayLength() == 0)
                fields[pair.Name] = pair.Value.Clone();
            else if (IsSegmentField(pair.Name) && existing.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                pair.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                var segments = Values(left, pair.Name);
                foreach (var segment in Values(right, pair.Name))
                    if (!segments.Any(item => JsonElement.DeepEquals(item, segment))) segments.Add(segment.Clone());
                fields[pair.Name] = JsonSerializer.SerializeToElement(segments);
            }
            else if (existing.ValueKind == JsonValueKind.Object && pair.Value.ValueKind == JsonValueKind.Object)
                fields[pair.Name] = MergeObject(existing, pair.Value);
        return JsonSerializer.SerializeToElement(fields);
    }

    private static TripItField<T> Field<T>(T value, string status) => new(value, status);

    private static TripItException InvalidResponse() =>
        new(System.Net.HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned an invalid response.");

    private static bool Conflicting(TripItItem left, TripItItem right) =>
        left.Kind != right.Kind || left.Title != right.Title || left.Time != right.Time || left.Status != right.Status ||
        left.Location != right.Location || left.Description != right.Description || left.Reference != right.Reference ||
        left.RecurrenceId != right.RecurrenceId || left.Cancelled != right.Cancelled || left.ProviderType != right.ProviderType ||
        left.ProviderObjectId != right.ProviderObjectId || left.ProviderSegmentId != right.ProviderSegmentId ||
        !left.UnknownFields.SequenceEqual(right.UnknownFields, StringComparer.Ordinal);

    private static bool SegmentCancelled(JsonElement segment) =>
        Text(segment, "is_cancelled") == "true" || Text(segment, "is_canceled") == "true" ||
        (segment.TryGetProperty("Status", out var flightStatus) && Text(flightStatus, "flight_status") == "400");

    private static bool IsSegmentField(string name) => SegmentFields.Contains(name, StringComparer.Ordinal);

    private static List<JsonElement> Segments(JsonElement value)
    {
        foreach (var key in SegmentFields)
            if (Values(value, key) is { Count: > 0 } segments) return segments;
        return [];
    }

    private static string SegmentIdentity(JsonElement value)
    {
        var start = Date(value, "StartDateTime", "StartDate", "DateTime");
        var end = Date(value, "EndDateTime", "EndDate");
        var fields = new[] { start.Date, start.Clock, start.Zone, start.Offset, end.Date, end.Clock, end.Zone, end.Offset,
            Text(value, "start_airport_code"), Text(value, "end_airport_code"), Text(value, "start_city_name"), Text(value, "end_city_name"),
            Text(value, "start_station_name"), Text(value, "end_station_name"), Text(value, "start_location"), Text(value, "end_location"),
            Text(value, "marketing_airline_code"), Text(value, "marketing_airline"), Text(value, "marketing_flight_number"),
            Text(value, "carrier"), Text(value, "number") };
        if (fields.All(string.IsNullOrWhiteSpace)) return "unknown";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));
    }

    private static TripItTime Time(JsonElement value, string type)
    {
        var start = Date(value, "StartDateTime", "StartDate", "DateTime");
        var end = Date(value, "EndDateTime", "EndDate");
        if (type == "lodging") { start = Date(value, "StartDateTime", "CheckInDateTime", "DateTime"); end = Date(value, "EndDateTime", "CheckOutDateTime"); }
        if (type == "parking") { start = Date(value, "StartDateTime", "DateTime"); end = Date(value, "EndDateTime"); }
        if (type == "activity" || type == "restaurant") { start = Date(value, "StartDateTime", "DateTime"); end = Date(value, "EndDateTime"); }
        var day = start.Date ?? DateText(value, "date") ?? DateText(value, "start_date");
        var localStart = start.Date is null ? null : start.Clock is null ? start.Date : start.Date + "T" + start.Clock;
        var localEnd = end.Date is null ? null : end.Clock is null ? end.Date : end.Date + "T" + end.Clock;
        var starts = Utc(start);
        var ends = Utc(end);
        var zone = start.Zone ?? end.Zone;
        return new(day, starts, ends, zone, start.Clock is null && end.Clock is null, start.Clock is not null && starts is null,
            localStart, localEnd);
    }

    private static (string? Date, string? Clock, string? Zone, string? Offset) Date(JsonElement value, params string[] names)
    {
        foreach (var name in names)
            if (value.TryGetProperty(name, out var date) && date.ValueKind == JsonValueKind.Object)
                return (Text(date, "date"), Text(date, "time"), Text(date, "timezone"), Text(date, "utc_offset"));
            else if (value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String)
                return (text.GetString(), null, null, null);
        return (null, null, null, null);
    }

    private static string? Utc((string? Date, string? Clock, string? Zone, string? Offset) value)
    {
        if (value.Date is null || value.Clock is null || !DateTime.TryParseExact(value.Date + "T" + value.Clock, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
        if (Offset(value.Offset) is { } offset && offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14))
            return new DateTimeOffset(date, offset).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (value.Zone is null) return null;
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(value.Zone);
            if (zone.IsInvalidTime(date)) return null;
            if (zone.IsAmbiguousTime(date)) return null;
            return new DateTimeOffset(date, zone.GetUtcOffset(date)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    private static TimeSpan? Offset(string? value)
    {
        if (value == "Z") return TimeSpan.Zero;
        if (value is not { Length: 6 } || value[0] is not ('+' or '-') || value[3] != ':' ||
            !int.TryParse(value.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || hours > 23 || minutes > 59)
            return null;
        return (value[0] == '-' ? -1 : 1) * new TimeSpan(hours, minutes, 0);
    }

    private static string? Address(JsonElement value) =>
        value.TryGetProperty("Address", out var address) ? Text(address, "address") ?? Text(address, "city") : null;

    private static string? DateText(JsonElement value, string name)
    {
        var text = Text(value, name);
        return text is not null && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null;
    }

    private static string? Location(JsonElement value)
    {
        var origin = Text(value, "start_airport_code") ?? Text(value, "start_city_name") ?? Text(value, "start_station_name") ??
            Text(value, "start_location");
        var destination = Text(value, "end_airport_code") ?? Text(value, "end_city_name") ?? Text(value, "end_station_name") ??
            Text(value, "end_location");
        return origin is null ? destination : destination is null ? origin : origin + " -> " + destination;
    }

    private static List<JsonElement> Values(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field)) return [];
        return field.ValueKind == JsonValueKind.Array ? field.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).ToList() :
            field.ValueKind == JsonValueKind.Object ? [field] : [];
    }

    private static string? Text(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var field)) return null;
        var result = field.ValueKind == JsonValueKind.String ? field.GetString() : field.ValueKind == JsonValueKind.Number ? field.GetRawText() :
            field.ValueKind is JsonValueKind.True or JsonValueKind.False ? field.GetRawText() : null;
        return string.IsNullOrWhiteSpace(result) || result.Length > 4096 ? null : result;
    }
}
