using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics.Metrics;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class TripItCalendarParseException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class TripItCalendarParser
{
    public const int MaximumBytes = 1024 * 1024;
    private const int MaximumEvents = 1000;
    private static readonly Counter<long> Previews = Observability.Meter.CreateCounter<long>("travel.import.calendar.preview");
    private static readonly Regex PropertyName = new(@"^(?:[A-Za-z0-9-]+\.)?([A-Za-z0-9-]+)$", RegexOptions.CultureInvariant);
    private static readonly Regex Date = new(@"^\d{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex DateTime = new(@"^\d{8}T\d{6}Z?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Duration = new(@"^\+?P(?:(\d+)W|(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> StandardEventFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "UID", "DTSTART", "DTEND", "DURATION", "SUMMARY", "DESCRIPTION", "LOCATION", "STATUS", "RECURRENCE-ID",
        "RRULE", "RDATE", "EXDATE", "SEQUENCE", "DTSTAMP", "CREATED", "LAST-MODIFIED", "TRANSP", "CLASS",
        "X-TRIPIT-TYPE", "X-TRIPIT-SEGMENT-TYPE", "X-TRIPIT-EVENT-TYPE"
    };

    public static RouteGroupBuilder MapTripItCalendarPreview(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/imports/icalendar/preview", (string tripId, HttpContext context, IWorkerGateway data,
            TimeProvider clock, CancellationToken token) => Preview(tripId, context, data, clock, token))
            .WithMetadata(new OperationName("trip.import.calendar.preview"));
        return api;
    }

    private static async Task<IResult> Preview(string tripId, HttpContext context, IWorkerGateway data, TimeProvider clock, CancellationToken token)
    {
        if (!Guid.TryParseExact(tripId, "D", out _)) return Http.Error(Http.NotFound);
        var role = (await data.Query(Sql.Member, [tripId, Http.Principal(context).UserId], token)).First?.Text("role");
        if (role is null) return Http.Error(Http.NotFound);
        if (role != "owner")
        {
            Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "import"));
            return Http.Error(Http.Forbidden);
        }
        if (context.Request.ContentLength > MaximumBytes)
        {
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "too_large"));
            return Http.Error(new ApiError(413, "calendar_too_large", "The calendar exceeds the supported size or event limit."));
        }
        var media = context.Request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (media is not null && media is not ("text/calendar" or "text/plain" or "application/octet-stream"))
        {
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
            return Http.Error(new ApiError(415, "unsupported_calendar_media", "Use text/calendar for an iCalendar export."));
        }
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await context.Request.Body.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + count > MaximumBytes)
                {
                    Previews.Add(1, new KeyValuePair<string, object?>("outcome", "too_large"));
                    return Http.Error(new ApiError(413, "calendar_too_large", "The calendar exceeds the supported size or event limit."));
                }
                buffer.Write(chunk, 0, count);
            }
            var text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
            var known = context.Request.Query["knownKey"].Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToHashSet(StringComparer.Ordinal);
            if (known.Count > MaximumEvents)
            {
                Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
                return Http.Error(new ApiError(400, "invalid_known_keys", "At most 1000 known keys are supported."));
            }
            var draft = Parse(text, clock.GetUtcNow(), known);
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "previewed"));
            return Http.Json(draft);
        }
        catch (TripItCalendarParseException error)
        {
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
            return Http.Error(new ApiError(400, error.Code, error.Message));
        }
        catch (DecoderFallbackException)
        {
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
            return Http.Error(new ApiError(400, "malformed_calendar", "The calendar must be UTF-8 encoded."));
        }
    }

    public static ImportDraft Parse(string content, DateTimeOffset checkedAt, IReadOnlySet<string>? knownKeys = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Encoding.UTF8.GetByteCount(content) > MaximumBytes) throw Invalid("calendar_too_large");
        var lines = Unfold(content);
        var calendar = new Component("VCALENDAR");
        var stack = new Stack<Component>();
        var root = false;
        var closed = false;
        foreach (var line in lines)
        {
            var property = ReadProperty(line);
            if (property.Name == "BEGIN")
            {
                if (property.Value.Length == 0 || !PropertyName.IsMatch(property.Value)) throw Invalid("malformed_calendar");
                if (stack.Count == 0)
                {
                    if (root || !property.Value.Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw Invalid("malformed_calendar");
                    root = true;
                }
                else if (stack.Count >= 12) throw Invalid("malformed_calendar");
                if (closed) throw Invalid("malformed_calendar");
                var component = stack.Count == 0 ? calendar : new Component(property.Value.ToUpperInvariant());
                if (stack.TryPeek(out var parent)) parent.Children.Add(component);
                stack.Push(component);
                continue;
            }
            if (property.Name == "END")
            {
                if (!stack.TryPop(out var current) || !current.Name.Equals(property.Value, StringComparison.OrdinalIgnoreCase))
                    throw Invalid("malformed_calendar");
                if (stack.Count == 0) closed = true;
                continue;
            }
            if (closed || !stack.TryPeek(out var target)) throw Invalid("malformed_calendar");
            target.Properties.Add(property);
        }
        if (!root || !closed || stack.Count > 0) throw Invalid("malformed_calendar");
        var version = Single(calendar, "VERSION");
        if (version is not null && version.Value != "2.0") throw Invalid("unsupported_calendar_version");
        var warnings = new List<string> { "calendar-snapshot-one-time", "calendar-booking-details-may-be-missing" };
        var events = calendar.Children.Where(c => c.Name == "VEVENT").ToArray();
        if (events.Length > MaximumEvents) throw Invalid("calendar_too_large");
        if (events.Length == 0) warnings.Add("no-events");
        if (calendar.Children.Any(c => c.Name is not ("VEVENT" or "VTIMEZONE"))) warnings.Add("unsupported-component");
        var calendarZone = Single(calendar, "X-WR-TIMEZONE")?.Value;
        var method = Single(calendar, "METHOD")?.Value;
        var zones = calendar.Children.Where(c => c.Name == "VTIMEZONE").Select(CustomZone.Parse).ToArray();
        var items = new List<ImportItem>();
        var duplicates = new List<ImportDuplicate>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in events)
        {
            var eventItem = Event(component, zones, method, warnings);
            if (!keys.Add(eventItem.Key) && !duplicates.Any(d => d.Key == eventItem.Key)) duplicates.Add(new(eventItem.Key, eventItem.RecurrenceId));
            items.Add(eventItem);
        }
        var known = keys.Where(key => knownKeys?.Contains(key) == true).ToArray();
        return new(new(ImportSourceType.TripItCalendar, "tripit-calendar", checkedAt), items, warnings.Distinct(StringComparer.Ordinal).ToArray(),
            duplicates, known, calendarZone);
    }

    private static ImportItem Event(Component component, CustomZone[] zones, string? method, List<string> warnings)
    {
        var uid = Single(component, "UID");
        if (uid is null || string.IsNullOrWhiteSpace(uid.Value)) throw Invalid("missing_event_uid");
        var recurrence = Single(component, "RECURRENCE-ID");
        if (recurrence is not null) _ = ParseTime(recurrence, zones, warnings, false);
        var statusProperty = Single(component, "STATUS");
        var status = statusProperty?.Value.ToLowerInvariant();
        var unknownStatus = status is not null && status is not ("confirmed" or "tentative" or "cancelled");
        if (unknownStatus) warnings.Add("unknown-event-status");
        var cancelled = status == "cancelled" || string.Equals(method, "CANCEL", StringComparison.OrdinalIgnoreCase);
        var start = Single(component, "DTSTART");
        var end = Single(component, "DTEND");
        var duration = Single(component, "DURATION");
        if (end is not null && duration is not null) throw Invalid("conflicting_event_end");
        if (start is null && !cancelled) throw Invalid("missing_event_start");
        if (start is null && (end is not null || duration is not null)) throw Invalid("missing_event_start");
        var time = start is null ? null : EventTime(start, end, duration, zones, warnings);
        var rule = Single(component, "RRULE")?.Value;
        if (rule is not null && !ValidRule(rule)) throw Invalid("invalid_recurrence_rule");
        var recurrenceDates = Dates(component, "RDATE");
        var exclusions = Dates(component, "EXDATE");
        var sequence = Single(component, "SEQUENCE");
        if (sequence is not null && (!int.TryParse(sequence.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0))
            throw Invalid("invalid_event_sequence");
        var type = Single(component, "X-TRIPIT-TYPE") ?? Single(component, "X-TRIPIT-SEGMENT-TYPE") ?? Single(component, "X-TRIPIT-EVENT-TYPE");
        var summary = Single(component, "SUMMARY");
        var kind = Kind(type?.Value, summary?.Value);
        if (kind == ImportItemKind.Unknown) warnings.Add("unknown-event-type");
        var unknown = component.Properties.Where(p => !StandardEventFields.Contains(p.Name)).GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(p => Unescape(p.Value)).ToArray(), StringComparer.Ordinal);
        if (type is not null && kind == ImportItemKind.Unknown) unknown[type.Name] = [type.Value];
        if (unknownStatus) unknown["STATUS"] = [statusProperty!.Value];
        foreach (var dateProperty in component.Properties.Where(p => p.Name is "RDATE" or "EXDATE" && p.Parameters.ContainsKey("TZID")))
            unknown[dateProperty.Name + "-TZID"] = [dateProperty.Parameters["TZID"]];
        if (unknown.Count > 0) warnings.Add("unknown-event-fields");
        if (component.Children.Count > 0) warnings.Add("unsupported-component");
        var title = Text(component, "SUMMARY");
        var location = Text(component, "LOCATION");
        var description = Text(component, "DESCRIPTION");
        var fieldStatus = cancelled ? ImportFieldStatus.Cancelled : status == "confirmed" || status == "tentative" ? ImportFieldStatus.Suggested : ImportFieldStatus.Unverified;
        var recurrenceId = recurrence?.Value;
        return new(ImportContract.DuplicateKey("tripit-calendar", Unescape(uid.Value), recurrenceId), kind,
            title, time, new(cancelled ? "cancelled" : unknownStatus ? null : status, fieldStatus), location, description,
            new(Unescape(uid.Value), ImportFieldStatus.Suggested), recurrenceId, cancelled, unknown.Keys.ToArray(), rule, recurrenceDates, exclusions,
            sequence is null ? null : int.Parse(sequence.Value, NumberStyles.None, CultureInfo.InvariantCulture), unknown,
            recurrence?.Parameters.GetValueOrDefault("TZID"), recurrence?.Parameters.GetValueOrDefault("RANGE"));
    }

    private static ImportField<string> Text(Component component, string name)
    {
        var value = Single(component, name);
        return new(value is null ? null : Unescape(value.Value), value is null ? ImportFieldStatus.Unverified : ImportFieldStatus.Suggested);
    }

    private static string[] Dates(Component component, string name)
    {
        var values = component.Properties.Where(p => p.Name == name).SelectMany(p => p.Value.Split(',')).ToArray();
        foreach (var value in values)
        {
            if (name == "RDATE" && value.Contains('/'))
            {
                var period = value.Split('/', 2);
                if (period.Length != 2 || !DateTime.IsMatch(period[0]) || !DateTime.IsMatch(period[1]) && !Duration.IsMatch(period[1]))
                    throw Invalid("invalid_recurrence_date");
            }
            else if (!Date.IsMatch(value) && !DateTime.IsMatch(value)) throw Invalid("invalid_recurrence_date");
        }
        return values;
    }

    private static bool ValidRule(string value)
    {
        var parts = value.Split(';').Select(p => p.Split('=', 2)).ToArray();
        if (parts.Any(p => p.Length != 2 || p.Any(v => v.Length == 0)) || parts.GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return false;
        var values = parts.ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant(), StringComparer.Ordinal);
        if (!values.TryGetValue("FREQ", out var frequency) || frequency is not ("SECONDLY" or "MINUTELY" or "HOURLY" or "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
            return false;
        foreach (var name in new[] { "COUNT", "INTERVAL" })
            if (values.TryGetValue(name, out var field) && (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0))
                return false;
        if (values.TryGetValue("BYMONTH", out var months) && months.Split(',').Any(m => !int.TryParse(m, out var n) || n is < 1 or > 12)) return false;
        if (values.TryGetValue("BYMONTHDAY", out var monthDays) && monthDays.Split(',').Any(m => !int.TryParse(m, out var n) || n is < -31 or > 31 || n == 0)) return false;
        if (values.TryGetValue("BYDAY", out var days) && days.Split(',').Any(day => !Regex.IsMatch(day, @"^([+-]?[1-9][0-9]?)?(SU|MO|TU|WE|TH|FR|SA)$",
            RegexOptions.CultureInvariant))) return false;
        if (values.TryGetValue("UNTIL", out var until) && !Date.IsMatch(until) && !DateTime.IsMatch(until)) return false;
        return true;
    }

    private static ImportItemKind Kind(string? type, string? summary)
    {
        if (type is not null)
        {
            return type.ToLowerInvariant() switch
            {
                "trip" => ImportItemKind.Trip, "flight" or "air" or "airline" => ImportItemKind.Flight,
                "lodging" or "hotel" or "accommodation" => ImportItemKind.Lodging,
                "ground" or "groundtransport" or "ground-transport" or "car" or "train" or "bus" or "taxi" => ImportItemKind.GroundTransport,
                "activity" or "itinerary" or "event" => ImportItemKind.Itinerary, _ => ImportItemKind.Unknown
            };
        }
        if (summary is not null)
        {
            if (Regex.IsMatch(summary, @"\bflight\b|\bairline\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ImportItemKind.Flight;
            if (Regex.IsMatch(summary, @"\bhotel\b|\blodging\b|\baccommodation\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ImportItemKind.Lodging;
            if (Regex.IsMatch(summary, @"\bcar rental\b|\btrain\b|\bbus\b|\btaxi\b|\btransfer\b|\bground transport\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return ImportItemKind.GroundTransport;
        }
        return ImportItemKind.Itinerary;
    }

    private static ImportTime EventTime(Property start, Property? end, Property? duration, CustomZone[] zones, List<string> warnings)
    {
        var from = ParseTime(start, zones, warnings, true);
        var to = end is null ? null : ParseTime(end, zones, warnings, true);
        if (to is not null && from.AllDay != to.AllDay) throw Invalid("inconsistent_event_time");
        if (duration is not null)
        {
            to = AddDuration(from, duration.Value, zones);
            if (from.AllDay && to.Local is not null && to.Local.Value.TimeOfDay != TimeSpan.Zero) throw Invalid("invalid_event_duration");
        }
        if (to is not null && from.Utc is not null && to.Utc is not null && to.Utc <= from.Utc) throw Invalid("invalid_event_range");
        if (to is not null && from.Utc is null && to.Utc is null && from.Local is not null && to.Local is not null && to.Local <= from.Local)
            throw Invalid("invalid_event_range");
        if (to is not null && (from.Floating != to.Floating || to.Zone is not null && from.Zone is not null &&
            !string.Equals(to.Zone, from.Zone, StringComparison.OrdinalIgnoreCase)))
            warnings.Add("end-timezone-differs");
        return new(from.AllDay ? from.Local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null, from.Utc, to?.Utc,
            from.Zone, from.AllDay, from.Floating, Local(from), Local(to), to?.Zone);
    }

    private static string? Local(ParsedTime? value) => value?.AllDay == true ? value.Local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) :
        value?.Local?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static ParsedTime ParseTime(Property property, CustomZone[] zones, List<string> warnings, bool requireValue)
    {
        if (property.Value.Length == 0 && !requireValue) return new(null, null, null, false, false);
        var value = property.Value;
        var type = property.Parameters.GetValueOrDefault("VALUE");
        if (type is not null && type is not ("DATE" or "DATE-TIME")) throw Invalid("invalid_event_time");
        var zone = property.Parameters.GetValueOrDefault("TZID");
        if (Date.IsMatch(value))
        {
            if (zone is not null || type == "DATE-TIME" || !System.DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw Invalid("invalid_event_time");
            return new(day, null, null, true, false);
        }
        if (!DateTime.IsMatch(value) || type == "DATE" || !System.DateTime.TryParseExact(value.TrimEnd('Z', 'z'), "yyyyMMdd'T'HHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) throw Invalid("invalid_event_time");
        var utc = value.EndsWith('Z') || value.EndsWith('z');
        if (utc && zone is not null) throw Invalid("conflicting_event_timezone");
        if (utc) return new(local, new DateTimeOffset(local, TimeSpan.Zero), "UTC", false, false);
        if (zone is null) return new(local, null, null, false, true);
        try
        {
            var found = TimeZoneInfo.FindSystemTimeZoneById(zone);
            if (found.IsAmbiguousTime(local)) warnings.Add("ambiguous-local-time");
            if (found.IsInvalidTime(local)) warnings.Add("nonexistent-local-time");
            var offset = found.IsAmbiguousTime(local) ? found.GetAmbiguousTimeOffsets(local).Max() :
                found.IsInvalidTime(local) ? found.GetUtcOffset(local.AddDays(-1)) : found.GetUtcOffset(local);
            return new(local, new DateTimeOffset(local, offset).ToUniversalTime(), zone, false, false);
        }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        var custom = zones.FirstOrDefault(item => item.Id.Equals(zone, StringComparison.OrdinalIgnoreCase));
        if (custom is not null && custom.Offset(local) is { } customOffset)
            return new(local, new DateTimeOffset(local, customOffset).ToUniversalTime(), zone, false, false);
        warnings.Add("unresolved-timezone");
        return new(local, null, zone, false, false);
    }

    private static ParsedTime AddDuration(ParsedTime from, string value, CustomZone[] zones)
    {
        var match = Duration.Match(value);
        if (!match.Success || match.Groups.Values.Skip(1).All(g => !g.Success)) throw Invalid("invalid_event_duration");
        if (value.Contains('T', StringComparison.OrdinalIgnoreCase) && !match.Groups[3].Success && !match.Groups[4].Success && !match.Groups[5].Success)
            throw Invalid("invalid_event_duration");
        int Number(int i) => match.Groups[i].Success ? int.TryParse(match.Groups[i].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            && result <= 365000 ? result : throw Invalid("invalid_event_duration") : 0;
        var days = checked(Number(1) * 7 + Number(2));
        var hours = Number(3);
        var minutes = Number(4);
        var seconds = Number(5);
        if (from.AllDay && (match.Groups[3].Success || match.Groups[4].Success || match.Groups[5].Success)) throw Invalid("invalid_event_duration");
        if (days == 0 && hours == 0 && minutes == 0 && seconds == 0) throw Invalid("invalid_event_duration");
        if (days > 365000 || hours > 365000 || minutes > 365000 || seconds > 365000) throw Invalid("invalid_event_duration");
        var span = new TimeSpan(days, hours, minutes, seconds);
        if (from.Local is null) throw Invalid("invalid_event_duration");
        System.DateTime local;
        try { local = from.Local.Value.Add(span); }
        catch (ArgumentOutOfRangeException) { throw Invalid("invalid_event_duration"); }
        if (from.Floating || from.AllDay) return new(local, null, from.Zone, from.AllDay, from.Floating);
        if (from.Utc is null) return new(local, null, from.Zone, false, false);
        if (days == 0 || from.Zone is null or "UTC") return new(local, from.Utc.Value.Add(span), from.Zone, false, false);
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(from.Zone);
            var date = from.Local.Value.AddDays(days);
            var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() :
                zone.IsInvalidTime(date) ? zone.GetUtcOffset(date.AddDays(-1)) : zone.GetUtcOffset(date);
            var utc = new DateTimeOffset(date, offset).ToUniversalTime().Add(new TimeSpan(hours, minutes, seconds));
            return new(local, utc, from.Zone, false, false);
        }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        var custom = zones.FirstOrDefault(zone => zone.Id.Equals(from.Zone, StringComparison.OrdinalIgnoreCase));
        if (custom?.Offset(from.Local.Value.AddDays(days)) is { } customOffset)
        {
            var utc = new DateTimeOffset(from.Local.Value.AddDays(days), customOffset).ToUniversalTime().Add(new TimeSpan(hours, minutes, seconds));
            return new(local, utc, from.Zone, false, false);
        }
        return new(local, from.Utc.Value.Add(span), from.Zone, false, false);
    }

    private static IEnumerable<string> Unfold(string content)
    {
        var raw = content.Split('\n');
        var lines = new List<string>();
        foreach (var entry in raw)
        {
            var line = entry.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t')
            {
                if (lines.Count == 0) throw Invalid("malformed_calendar");
                lines[^1] += line[1..];
            }
            else lines.Add(line);
        }
        return lines;
    }

    private static Property ReadProperty(string line)
    {
        var colon = -1;
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            if (line[index] == '"') quoted = !quoted;
            if (line[index] == ':' && !quoted) { colon = index; break; }
        }
        if (colon < 1 || quoted) throw Invalid("malformed_calendar");
        var parts = line[..colon].Split(';');
        var name = PropertyName.Match(parts[0]);
        if (!name.Success) throw Invalid("malformed_calendar");
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !PropertyName.IsMatch(pair[0]) || pair[1].Length == 0) throw Invalid("malformed_calendar");
            var param = pair[1].StartsWith('"') && pair[1].EndsWith('"') ? pair[1][1..^1] : pair[1];
            if (param.Length == 0 || !parameters.TryAdd(pair[0].ToUpperInvariant(), param)) throw Invalid("malformed_calendar");
        }
        return new(name.Groups[1].Value.ToUpperInvariant(), parameters, line[(colon + 1)..]);
    }

    private static Property? Single(Component component, string name)
    {
        var values = component.Properties.Where(p => p.Name == name).ToArray();
        if (values.Length > 1) throw Invalid("duplicate_event_property");
        return values.FirstOrDefault();
    }

    private static string Unescape(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\' || index + 1 == value.Length) { result.Append(value[index]); continue; }
            var next = value[++index];
            if (next is not ('n' or 'N' or ',' or ';' or '\\')) result.Append('\\');
            result.Append(next switch { 'n' or 'N' => '\n', ',' => ',', ';' => ';', '\\' => '\\', _ => next });
        }
        return result.ToString();
    }

    private static TripItCalendarParseException Invalid(string code) => new(code, code switch
    {
        "calendar_too_large" => "The calendar exceeds the supported size or event limit.",
        "unsupported_calendar_version" => "Only iCalendar version 2.0 is supported.",
        "missing_event_uid" => "An event is missing its UID.",
        "missing_event_start" => "A non-cancelled event is missing DTSTART.",
        "conflicting_event_end" => "An event cannot specify both DTEND and DURATION.",
        "inconsistent_event_time" => "DTSTART and DTEND must use the same date or date-time type.",
        "invalid_event_range" => "An event end cannot precede its start.",
        "invalid_event_time" => "An event date or time is invalid.",
        "invalid_event_duration" => "An event duration is invalid.",
        "conflicting_event_timezone" => "A UTC event time cannot also specify TZID.",
        "invalid_recurrence_date" => "A recurrence date is invalid.",
        "invalid_recurrence_rule" => "A recurrence rule is invalid.",
        "invalid_event_sequence" => "An event sequence must be a non-negative integer.",
        "duplicate_event_property" => "A single-value calendar property occurs more than once.",
        _ => "The input is not a well-formed iCalendar document."
    });

    private sealed record Property(string Name, Dictionary<string, string> Parameters, string Value);
    private sealed record Component(string Name)
    {
        public List<Property> Properties { get; } = [];
        public List<Component> Children { get; } = [];
    }
    private sealed record ParsedTime(System.DateTime? Local, DateTimeOffset? Utc, string? Zone, bool AllDay, bool Floating);

    private sealed record Transition(System.DateTime Start, TimeSpan From, TimeSpan To, string? Rule, string[] Dates)
    {
        public IEnumerable<System.DateTime> Occurrences(int year)
        {
            if (Start.Year <= year) yield return Start;
            foreach (var date in Dates)
                if (System.DateTime.TryParseExact(date.TrimEnd('Z', 'z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    yield return parsed;
            if (Rule is null) yield break;
            var pairs = Rule.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1], StringComparer.Ordinal);
            if (!pairs.TryGetValue("FREQ", out var frequency) || !frequency.Equals("YEARLY", StringComparison.OrdinalIgnoreCase)) yield break;
            var months = pairs.GetValueOrDefault("BYMONTH") ?? Start.Month.ToString(CultureInfo.InvariantCulture);
            if (pairs.TryGetValue("INTERVAL", out var interval) && int.TryParse(interval, out var step) && step > 0 && (year - Start.Year) % step != 0) yield break;
            if (pairs.TryGetValue("UNTIL", out var until) && System.DateTime.TryParseExact(until.TrimEnd('Z', 'z'), ["yyyyMMdd'T'HHmmss", "yyyyMMdd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var limit) && new System.DateTime(year, 1, 1) > limit) yield break;
            foreach (var month in months.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value is >= 1 and <= 12))
            {
                var days = Enumerable.Range(1, System.DateTime.DaysInMonth(year, month)).Select(day => new System.DateTime(year, month, day, Start.Hour, Start.Minute, Start.Second)).ToArray();
                if (pairs.TryGetValue("BYMONTHDAY", out var monthDays))
                {
                    var values = monthDays.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value != 0).ToArray();
                    days = days.Where(day => values.Contains(day.Day) || values.Contains(day.Day - System.DateTime.DaysInMonth(year, month) - 1)).ToArray();
                }
                if (pairs.TryGetValue("BYDAY", out var weekdays))
                {
                    var filters = weekdays.Split(',').Select(value =>
                    {
                        var token = value.Trim();
                        if (token.Length < 2) return (Position: 0, Day: (DayOfWeek?)null);
                        var weekday = token[^2..].ToUpperInvariant() switch { "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday,
                            "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, _ => (DayOfWeek?)null };
                        return (Position: token.Length > 2 && int.TryParse(token[..^2], out var number) ? number : 0, Day: weekday);
                    }).Where(value => value.Day is not null).ToArray();
                    days = days.Where(day => filters.Any(filter => day.DayOfWeek == filter.Day && (filter.Position == 0 ||
                        filter.Position > 0 && (day.Day - 1) / 7 + 1 == filter.Position ||
                        filter.Position < 0 && -((System.DateTime.DaysInMonth(year, month) - day.Day) / 7 + 1) == filter.Position))).ToArray();
                }
                if (pairs.TryGetValue("BYSETPOS", out var positions))
                {
                    var values = positions.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value != 0).ToArray();
                    days = days.Where((_, index) => values.Contains(index + 1) || values.Contains(index - days.Length)).ToArray();
                }
                foreach (var day in days)
                    if (day >= Start && (pairs.TryGetValue("UNTIL", out var ending) == false || !System.DateTime.TryParseExact(ending.TrimEnd('Z', 'z'),
                        ["yyyyMMdd'T'HHmmss", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var boundary) || day <= boundary))
                        yield return day;
            }
        }
    }

    private sealed record CustomZone(string Id, IReadOnlyList<Transition> Transitions)
    {
        public static CustomZone Parse(Component component)
        {
            var id = Single(component, "TZID")?.Value ?? "";
            var transitions = new List<Transition>();
            if (id.Length == 0) throw Invalid("invalid_event_time");
            foreach (var child in component.Children.Where(child => child.Name is "STANDARD" or "DAYLIGHT"))
            {
                var start = Single(child, "DTSTART");
                var from = Single(child, "TZOFFSETFROM");
                var to = Single(child, "TZOFFSETTO");
                if (start is null || from is null || to is null || !System.DateTime.TryParseExact(start.Value, "yyyyMMdd'T'HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) || Offset(from.Value) is not { } old || Offset(to.Value) is not { } next)
                    throw Invalid("invalid_event_time");
                var rule = Single(child, "RRULE")?.Value;
                var dates = child.Properties.Where(p => p.Name == "RDATE").SelectMany(p => p.Value.Split(',')).ToArray();
                transitions.Add(new(local, old, next, rule, dates));
            }
            if (transitions.Count == 0) throw Invalid("invalid_event_time");
            return new(id, transitions);
        }

        public TimeSpan? Offset(System.DateTime local)
        {
            var applicable = Transitions.SelectMany(t => t.Occurrences(Math.Max(1, local.Year - 1)).Concat(t.Occurrences(local.Year)).Concat(t.Occurrences(Math.Min(9999, local.Year + 1)))
                .Distinct().Select(date => (Transition: t, Local: date, Threshold: date.Add(t.To > t.From ? t.To - t.From : TimeSpan.Zero))))
                .Where(value => value.Threshold <= local).OrderByDescending(value => value.Threshold).FirstOrDefault();
            if (applicable.Transition is not null) return applicable.Transition.To;
            return Transitions.OrderBy(t => t.Start).FirstOrDefault()?.From;
        }

        private static TimeSpan? Offset(string value)
        {
            if (value.Length is not (5 or 7) || value[0] is not ('+' or '-') || !int.TryParse(value.AsSpan(1, 2), out var hours) ||
                !int.TryParse(value.AsSpan(3, 2), out var minutes) || hours > 14 || hours == 14 && minutes > 0 || minutes > 59) return null;
            var seconds = value.Length == 7 && int.TryParse(value.AsSpan(5, 2), out var parsed) && parsed < 60 ? parsed : 0;
            if (value.Length == 7 && (value[5] < '0' || value[5] > '9' || value[6] < '0' || value[6] > '9')) return null;
            if (hours == 14 && seconds != 0) return null;
            var offset = new TimeSpan(hours, minutes, seconds);
            return value[0] == '-' ? -offset : offset;
        }
    }
}
