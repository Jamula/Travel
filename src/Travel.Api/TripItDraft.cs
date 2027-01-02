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
    bool Floating, string? LocalStart = null, string? LocalEnd = null, string? StartTimeZone = null, string? EndTimeZone = null);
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
        var trip = SelectedTrip(root, tripId);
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
            var values = ValidateParents(Values(root, pair.Name), pair.Name, warnings);
            foreach (var value in values)
            {
                var id = Text(value, "id");
                if (id is null || id.Length > 64 || !id.All(c => c is >= '0' and <= '9'))
                { warnings.Add("missing_object_id:" + providerType); continue; }
                if (ObjectTripWarning(pair.Name, value, tripId) is { } mismatch)
                { warnings.Add(mismatch); continue; }
                var title = Text(value, "display_name") ?? Text(value, "name");
                if (title is null) warnings.Add("missing_object_title:" + providerType);
                var cancelled = ParentCancelled(value) == true;
                var status = cancelled ? "Cancelled" : "Unverified";
                var fieldStatus = "Suggested";
                var location = Text(value, "primary_location") ?? Address(value);
                var description = kind == "Unknown" ? null : Text(value, "description") ?? Text(value, "text");
                var segments = Segments(value, pair.Name, warnings);
                if (segments.Count == 0)
                {
                    var time = Time(value, providerType, warnings);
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
                        var time = Time(segment, providerType, warnings);
                        if (time.LocalDate is null && time.StartsAtUtc is null) warnings.Add("missing_segment_time:" + providerType);
                        var segmentLocation = Location(segment) ?? location;
                        var segmentCancelled = cancelled || ownCancellation;
                        var segmentStatus = segmentCancelled ? "Cancelled" : status;
                        var reference = id + ":segment:" + segmentId;
                        var segmentTitle = providerType == "air" ? FlightTitle(segment, title) : title;
                        items.Add(new(Key(reference), kind, Field(segmentTitle, segmentTitle is null ? "Unverified" : fieldStatus),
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

    internal static JsonElement SelectedTrip(JsonElement root, string tripId)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Trip", out var field) ||
            field.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new TripItException(System.Net.HttpStatusCode.NotFound, "tripit_not_found", "The selected TripIt trip was not returned.");
        var matches = Values(root, "Trip").Where(value => Text(value, "id") == tripId).Take(2).ToArray();
        if (matches.Length == 0) throw new TripItException(System.Net.HttpStatusCode.NotFound, "tripit_not_found", "The selected TripIt trip was not returned.");
        if (matches.Length > 1) throw InvalidResponse();
        return matches[0];
    }

    internal static string? ObjectTripWarning(string type, JsonElement value, string tripId) =>
        Types.ContainsKey(type) && Text(value, "trip_id") is { } parent && parent != tripId ?
            "trip_mismatch:" + type[..^"Object".Length].ToLowerInvariant() : null;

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
                        { entries[index] = MergeObject(entries[index], item, pair.Name); continue; }
                        if (Types.ContainsKey(pair.Name)) ValidateParent(item, pair.Name);
                        entries.Add(item.Clone());
                    }
        if (!trip.TryGetProperty("Trip", out var tripValue) || tripValue.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new TripItException(System.Net.HttpStatusCode.NotFound, "tripit_not_found", "The selected TripIt trip was not returned.");
        var result = new Dictionary<string, object?> { ["Trip"] = tripValue };
        foreach (var field in fields) result[field.Key] = field.Value;
        return JsonSerializer.SerializeToElement(result);
    }

    private static List<JsonElement> ValidateParents(IReadOnlyList<JsonElement> values, string type, List<string> warnings)
    {
        var parents = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<JsonElement>();
        foreach (var value in values)
        {
            ValidateParent(value, type);
            if (Text(value, "id") is { } id && parents.TryGetValue(id, out var index))
            {
                if (JsonElement.DeepEquals(result[index], value)) warnings.Add("duplicate_object_reference");
                result[index] = MergeObject(result[index], value, type);
            }
            else
            {
                if (Text(value, "id") is { } key) parents[key] = result.Count;
                result.Add(value.Clone());
            }
        }
        return result;
    }

    private static void ValidateParent(JsonElement value, string type)
    {
        ParentCancelled(value);
        ValidateDates(value, type);
        Segments(value, type);
    }

    private static void ValidateDates(JsonElement value, string type)
    {
        var (start, end) = DateFields(type);
        foreach (var names in new[] { start, end })
        {
            var previous = (Date: (string?)null, Clock: (string?)null, Zone: (string?)null, Offset: (string?)null);
            foreach (var name in names)
                if (value.TryGetProperty(name, out var field))
                {
                    var part = DatePart(field);
                    CheckDate(previous, part);
                    previous = (previous.Date ?? part.Date, previous.Clock ?? part.Clock, previous.Zone ?? part.Zone, previous.Offset ?? part.Offset);
                }
        }
        var day = DateText(value, "date");
        var startDay = DateText(value, "start_date");
        CheckText(day, startDay);
        CheckText(Date(value, start).Date, day ?? startDay);
    }

    private static bool? ParentCancelled(JsonElement value)
    {
        var first = Flag(value, "is_cancelled");
        var second = Flag(value, "is_canceled");
        if (first is { } known && second is { } other && known != other) throw InvalidResponse();
        return first ?? second;
    }

    private static bool? Flag(JsonElement value, string name) =>
        bool.TryParse(Text(value, name), out var flag) ? flag : null;

    private static void CheckParent(JsonElement left, JsonElement right, string type)
    {
        var leftCancellation = ParentCancelled(left);
        var rightCancellation = ParentCancelled(right);
        if (leftCancellation is { } first && rightCancellation is { } second && first != second) throw InvalidResponse();
        CheckText(Text(left, "trip_id"), Text(right, "trip_id"));
        CheckText(Text(left, "display_name") ?? Text(left, "name"), Text(right, "display_name") ?? Text(right, "name"));
        CheckText(Text(left, "primary_location") ?? Address(left), Text(right, "primary_location") ?? Address(right));
        if (Types.TryGetValue(type, out var kind) && kind != "Unknown")
            CheckText(Text(left, "description") ?? Text(left, "text"), Text(right, "description") ?? Text(right, "text"));
        var (start, end) = DateFields(type);
        CheckDate(Date(left, start), Date(right, start));
        CheckDate(Date(left, end), Date(right, end));
        CheckText(DateText(left, "date") ?? DateText(left, "start_date"), DateText(right, "date") ?? DateText(right, "start_date"));
        ValidateParent(left, type);
        ValidateParent(right, type);
    }

    private static void CheckText(string? left, string? right)
    {
        if (left is not null && right is not null && left != right) throw InvalidResponse();
    }

    private static void CheckDate((string? Date, string? Clock, string? Zone, string? Offset) left,
        (string? Date, string? Clock, string? Zone, string? Offset) right)
    {
        CheckText(left.Date, right.Date);
        CheckText(ComparableClock(left.Clock), ComparableClock(right.Clock));
        CheckText(left.Zone, right.Zone);
        CheckText(left.Offset, right.Offset);
    }

    private static string? ComparableClock(string? clock) => clock is { Length: 8 } && clock.EndsWith(":00", StringComparison.Ordinal) ? clock[..5] : clock;

    private static JsonElement MergeObject(JsonElement left, JsonElement right, string? type = null)
    {
        if (type is not null && Types.ContainsKey(type)) CheckParent(left, right, type);
        var fields = left.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.Clone(), StringComparer.Ordinal);
        foreach (var pair in right.EnumerateObject())
            if (!fields.TryGetValue(pair.Name, out var existing) || existing.ValueKind == JsonValueKind.Null ||
                existing.ValueKind == JsonValueKind.Array && existing.GetArrayLength() == 0)
                fields[pair.Name] = pair.Value.Clone();
            else if (IsSegmentField(pair.Name) && existing.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                pair.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                fields[pair.Name] = JsonSerializer.SerializeToElement(MergeSegments(Values(left, pair.Name), Values(right, pair.Name), type));
            }
            else if (type is not null && IsDateField(pair.Name, type))
                fields[pair.Name] = MergeDate(existing, pair.Value);
            else if (type is not null && Types.ContainsKey(type) && pair.Name == "Address" &&
                existing.ValueKind == JsonValueKind.Object && pair.Value.ValueKind == JsonValueKind.Object)
            {
                CheckText(Address(left), Address(right));
                fields[pair.Name] = MergeObject(existing, pair.Value, "Address");
            }
            else if (existing.ValueKind == JsonValueKind.Object && pair.Value.ValueKind == JsonValueKind.Object)
                fields[pair.Name] = MergeObject(existing, pair.Value);
            else if (type is not null && (pair.Name == "date" || pair.Name == "start_date") && DateText(left, pair.Name) is null &&
                DateText(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
            else if (type is not null && MappedTextField(pair.Name, type) && Text(left, pair.Name) is null && Text(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
            else if (type is not null && Types.ContainsKey(type) && (pair.Name is "is_cancelled" or "is_canceled") &&
                Flag(left, pair.Name) is null && Flag(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
        var result = JsonSerializer.SerializeToElement(fields);
        if (type is not null && Types.ContainsKey(type)) Segments(result, type);
        return result;
    }

    private static bool MappedTextField(string name, string type) =>
        type == "Address" ? name is "address" or "city" :
        Types.TryGetValue(type, out var kind) && (name is "trip_id" or "display_name" or "name" or "primary_location" ||
            kind != "Unknown" && name is "description" or "text");

    private static List<JsonElement> MergeSegments(IReadOnlyList<JsonElement> left, IReadOnlyList<JsonElement> right, string? type)
    {
        var result = left.Select(value => value.Clone()).ToList();
        foreach (var segment in right)
        {
            var id = Text(segment, "id");
            var index = id is null ? -1 : result.FindIndex(item => Text(item, "id") == id);
            if (index >= 0) result[index] = MergeSegment(result[index], segment, type);
            else if (!result.Any(item => JsonElement.DeepEquals(item, segment))) result.Add(segment.Clone());
        }
        return result;
    }

    private static JsonElement MergeSegment(JsonElement left, JsonElement right, string? type)
    {
        CheckSegment(left, right, type);
        var fields = left.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.Clone(), StringComparer.Ordinal);
        foreach (var pair in right.EnumerateObject())
        {
            if (!fields.TryGetValue(pair.Name, out var existing) || existing.ValueKind == JsonValueKind.Null ||
                existing.ValueKind == JsonValueKind.Array && existing.GetArrayLength() == 0)
                fields[pair.Name] = pair.Value.Clone();
            else if (type is not null && IsDateField(pair.Name, type))
                fields[pair.Name] = MergeDate(existing, pair.Value);
            else if (existing.ValueKind == JsonValueKind.Object && pair.Value.ValueKind == JsonValueKind.Object)
                fields[pair.Name] = MergeObject(existing, pair.Value);
            else if (pair.Name is "is_cancelled" or "is_canceled" && Flag(left, pair.Name) is null && Flag(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
            else if (pair.Name is "date" or "start_date" && DateText(left, pair.Name) is null && DateText(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
            else if (SegmentTextField(pair.Name) && Text(left, pair.Name) is null && Text(right, pair.Name) is not null)
                fields[pair.Name] = pair.Value.Clone();
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    private static void CheckSegment(JsonElement left, JsonElement right, string? type)
    {
        ValidateSegment(left, type);
        ValidateSegment(right, type);
        var leftCancellation = SegmentCancellation(left);
        var rightCancellation = SegmentCancellation(right);
        if ((leftCancellation ?? false) != (rightCancellation ?? false)) throw InvalidResponse();
        foreach (var name in new[] { "start_airport_code", "end_airport_code", "start_city_name", "end_city_name",
            "start_station_name", "end_station_name", "start_location", "end_location", "marketing_airline_code", "marketing_airline",
            "marketing_flight_number", "carrier", "number" })
            CheckText(Text(left, name), Text(right, name));
        if (type is not null)
        {
            var (start, end) = DateFields(type);
            CheckDate(Date(left, start), Date(right, start));
            CheckDate(Date(left, end), Date(right, end));
            CheckText(DateText(left, "date") ?? DateText(left, "start_date"), DateText(right, "date") ?? DateText(right, "start_date"));
        }
    }

    private static void ValidateSegment(JsonElement value, string? type)
    {
        SegmentCancellation(value);
        if (type is not null) ValidateDates(value, type);
    }

    private static bool SegmentTextField(string name) => name is "start_airport_code" or "end_airport_code" or "start_city_name" or "end_city_name" or
        "start_station_name" or "end_station_name" or "start_location" or "end_location" or "marketing_airline_code" or "marketing_airline" or
        "marketing_flight_number" or "carrier" or "number";

    private static JsonElement MergeDate(JsonElement left, JsonElement right)
    {
        var leftPart = DatePart(left);
        var rightPart = DatePart(right);
        CheckDate(leftPart, rightPart);
        if (left.ValueKind == JsonValueKind.Object || right.ValueKind == JsonValueKind.Object)
        {
            var fields = left.ValueKind == JsonValueKind.Object
                ? left.EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.Clone(), StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (left.ValueKind == JsonValueKind.String && leftPart.Date is not null) fields["date"] = left.Clone();
            if (right.ValueKind == JsonValueKind.Object)
                foreach (var pair in right.EnumerateObject())
                {
                    if (!fields.TryGetValue(pair.Name, out var existing) || existing.ValueKind == JsonValueKind.Null ||
                        pair.Name == "date" && DateText(left, "date") is null && DateText(right, "date") is not null ||
                        pair.Name == "time" && DatePart(left).Clock is null && DatePart(right).Clock is not null ||
                        pair.Name is "timezone" or "utc_offset" && Text(left, pair.Name) is null && Text(right, pair.Name) is not null)
                        fields[pair.Name] = pair.Value.Clone();
                    else if (pair.Name == "time" && leftPart.Clock is not null && rightPart.Clock is not null &&
                        leftPart.Clock != rightPart.Clock)
                        fields[pair.Name] = JsonSerializer.SerializeToElement(ComparableClock(leftPart.Clock));
                }
            else if (rightPart.Date is not null && (!fields.TryGetValue("date", out var date) || DatePart(date).Date is null))
                fields["date"] = right.Clone();
            return JsonSerializer.SerializeToElement(fields);
        }
        return (leftPart.Date is null && rightPart.Date is not null ? right : left).Clone();
    }

    private static TripItField<T> Field<T>(T value, string status) => new(value, status);

    private static string? FlightTitle(JsonElement segment, string? title)
    {
        var airline = Text(segment, "marketing_airline_code") ?? Text(segment, "marketing_airline");
        var flight = Text(segment, "marketing_flight_number");
        var identifier = airline is null ? flight : flight is null ? airline : airline + " " + flight;
        return identifier is null ? title : title is null ? identifier : title + " (" + identifier + ")";
    }

    private static TripItException InvalidResponse() =>
        new(System.Net.HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned an invalid response.");

    private static bool Conflicting(TripItItem left, TripItItem right) =>
        left.Kind != right.Kind || left.Title != right.Title || !EquivalentTime(left.Time, right.Time) || left.Status != right.Status ||
        left.Location != right.Location || left.Description != right.Description || left.Reference != right.Reference ||
        left.RecurrenceId != right.RecurrenceId || left.Cancelled != right.Cancelled || left.ProviderType != right.ProviderType ||
        left.ProviderObjectId != right.ProviderObjectId || left.ProviderSegmentId != right.ProviderSegmentId ||
        !left.UnknownFields.SequenceEqual(right.UnknownFields, StringComparer.Ordinal);

    private static bool EquivalentTime(TripItTime? left, TripItTime? right) =>
        left == right || left is not null && right is not null &&
        left with { LocalStart = ComparableLocalTime(left.LocalStart), LocalEnd = ComparableLocalTime(left.LocalEnd) } ==
        right with { LocalStart = ComparableLocalTime(right.LocalStart), LocalEnd = ComparableLocalTime(right.LocalEnd) };

    private static string? ComparableLocalTime(string? value) =>
        value is { Length: 19 } && value.EndsWith(":00", StringComparison.Ordinal) ? value[..16] : value;

    private static bool SegmentCancelled(JsonElement segment) => SegmentCancellation(segment) == true;

    private static bool? SegmentCancellation(JsonElement segment)
    {
        var flag = ParentCancelled(segment);
        var flightCancelled = segment.TryGetProperty("Status", out var status) && Text(status, "flight_status") == "400";
        if (flag == false && flightCancelled) throw InvalidResponse();
        return flag ?? (flightCancelled ? true : null);
    }

    private static bool IsSegmentField(string name) => SegmentFields.Contains(name, StringComparer.Ordinal);

    private static List<JsonElement> Segments(JsonElement value, string type, List<string>? warnings = null)
    {
        var result = new List<JsonElement>();
        foreach (var key in SegmentFields)
            foreach (var segment in Values(value, key))
            {
                ValidateSegment(segment, type);
                var id = Text(segment, "id");
                var index = id is null ? -1 : result.FindIndex(item => Text(item, "id") == id);
                if (index >= 0)
                {
                    if (JsonElement.DeepEquals(result[index], segment)) warnings?.Add("duplicate_object_reference");
                    result[index] = MergeSegment(result[index], segment, type);
                }
                else result.Add(segment.Clone());
            }
        return result;
    }

    private static string SegmentIdentity(JsonElement value)
    {
        var start = Date(value, "StartDateTime", "StartDate", "DateTime");
        var end = Date(value, "EndDateTime", "EndDate");
        var fields = new[] { start.Date, ComparableClock(start.Clock), start.Zone, start.Offset, end.Date, ComparableClock(end.Clock), end.Zone, end.Offset,
            Text(value, "start_airport_code"), Text(value, "end_airport_code"), Text(value, "start_city_name"), Text(value, "end_city_name"),
            Text(value, "start_station_name"), Text(value, "end_station_name"), Text(value, "start_location"), Text(value, "end_location"),
            Text(value, "marketing_airline_code"), Text(value, "marketing_airline"), Text(value, "marketing_flight_number"),
            Text(value, "carrier"), Text(value, "number") };
        if (fields.All(string.IsNullOrWhiteSpace)) return "unknown";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));
    }

    private static (string[] Start, string[] End) DateFields(string type)
    {
        if (type.EndsWith("Object", StringComparison.Ordinal)) type = type[..^"Object".Length].ToLowerInvariant();
        if (type == "lodging") return (["StartDateTime", "CheckInDateTime", "DateTime"], ["EndDateTime", "CheckOutDateTime"]);
        if (type is "parking" or "activity" or "restaurant") return (["StartDateTime", "DateTime"], ["EndDateTime"]);
        return (["StartDateTime", "StartDate", "DateTime"], ["EndDateTime", "EndDate"]);
    }

    private static bool IsDateField(string name, string type)
    {
        var (start, end) = DateFields(type);
        return Types.ContainsKey(type) && (start.Contains(name, StringComparer.Ordinal) || end.Contains(name, StringComparer.Ordinal));
    }

    private static TripItTime Time(JsonElement value, string type, List<string> warnings)
    {
        var (startFields, endFields) = DateFields(type);
        var start = Date(value, startFields);
        var end = Date(value, endFields);
        var day = start.Date ?? DateText(value, "date") ?? DateText(value, "start_date");
        var localStart = start.Date is null ? null : start.Clock is null ? start.Date : start.Date + "T" + start.Clock;
        var localEnd = end.Date is null ? null : end.Clock is null ? end.Date : end.Date + "T" + end.Clock;
        var starts = Utc(start);
        var ends = Utc(end);
        var zone = start.Zone ?? end.Zone;
        if (Unresolved(start, starts) || Unresolved(end, ends)) warnings.Add("unresolved_zoned_time:" + type);
        var floating = start.Clock is not null ? start.Date is not null && starts is null && start.Zone is null && start.Offset is null :
            end.Clock is not null && end.Date is not null && ends is null && end.Zone is null && end.Offset is null;
        return new(day, starts, ends, zone, start.Clock is null && end.Clock is null, floating,
            localStart, localEnd, start.Zone, end.Zone);
    }

    private static bool Unresolved((string? Date, string? Clock, string? Zone, string? Offset) value, string? utc) =>
        value.Date is not null && value.Clock is not null && (value.Zone is not null || value.Offset is not null) && utc is null;

    private static (string? Date, string? Clock, string? Zone, string? Offset) Date(JsonElement value, params string[] names)
    {
        (string? Date, string? Clock, string? Zone, string? Offset) result = (null, null, null, null);
        foreach (var name in names)
            if (value.TryGetProperty(name, out var date))
            {
                var part = DatePart(date);
                result = (result.Date ?? part.Date, result.Clock ?? part.Clock, result.Zone ?? part.Zone, result.Offset ?? part.Offset);
            }
        return result;
    }

    private static (string? Date, string? Clock, string? Zone, string? Offset) DatePart(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return (DateText(value, "date"), Clock(value), Text(value, "timezone"), Text(value, "utc_offset"));
        if (value.ValueKind == JsonValueKind.String) return (DateText(value.GetString()), null, null, null);
        return (null, null, null, null);
    }

    private static string? Clock(JsonElement value)
    {
        if (!value.TryGetProperty("time", out var field) || field.ValueKind == JsonValueKind.Null) return null;
        if (field.ValueKind != JsonValueKind.String) throw InvalidResponse();
        var text = field.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!TimeOnly.TryParseExact(text, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw InvalidResponse();
        return text;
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
        return DateText(Text(value, name));
    }

    private static string? DateText(string? text)
    {
        return text is not null && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null;
    }

    private static string? Location(JsonElement value)
    {
        var origin = SegmentLocation(value, true);
        var destination = SegmentLocation(value, false);
        return origin is null ? destination : destination is null ? origin : origin + " -> " + destination;
    }

    private static string? SegmentLocation(JsonElement value, bool start) =>
        start ? Text(value, "start_airport_code") ?? Text(value, "start_city_name") ?? Text(value, "start_station_name") ?? Text(value, "start_location") :
            Text(value, "end_airport_code") ?? Text(value, "end_city_name") ?? Text(value, "end_station_name") ?? Text(value, "end_location");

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
