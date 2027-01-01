using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics.Metrics;
using System.Text.Json;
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
    private const int MaximumKnownKeys = 1000;
    private const int MaximumTransitionWork = 10000;
    private static readonly Counter<long> Previews = Observability.Meter.CreateCounter<long>("travel.import.calendar.preview");
    private static readonly Regex PropertyName = new(@"^(?:[A-Za-z0-9-]+\.)?([A-Za-z0-9-]+)$", RegexOptions.CultureInvariant);
    private static readonly Regex Date = new(@"^\d{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex DateTime = new(@"^\d{8}T\d{6}Z?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Duration = new(@"^\+?P(?:(\d+)W|(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> StandardEventFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "UID", "DTSTART", "DTEND", "DURATION", "SUMMARY", "DESCRIPTION", "LOCATION", "STATUS", "RECURRENCE-ID",
        "RRULE", "RDATE", "EXDATE", "SEQUENCE",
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
        if (media is not null && media is not ("text/calendar" or "text/plain" or "application/octet-stream" or "application/json"))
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
            var query = context.Request.Query["knownKey"];
            var known = query.Count == 0 ? null : query.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToHashSet(StringComparer.Ordinal);
            if (media == "application/json")
            {
                var envelope = JsonSerializer.Deserialize<PreviewEnvelope>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (envelope?.Content is null || envelope.KnownKeys is null || known is not null) return Http.Error(new ApiError(400, "invalid_calendar_envelope", "Supply calendar content and knownKeys in the JSON envelope."));
                known = envelope.KnownKeys.ToHashSet(StringComparer.Ordinal);
                text = envelope.Content;
            }
            if (known?.Count > MaximumKnownKeys || known?.Any(key => key is null || key.Length != 64 || !key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F')) == true)
            {
                Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
                return Http.Error(new ApiError(400, "invalid_known_keys", "At most 1000 64-character uppercase hexadecimal known keys are supported."));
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
        catch (JsonException)
        {
            Previews.Add(1, new KeyValuePair<string, object?>("outcome", "invalid"));
            return Http.Error(new ApiError(400, "malformed_calendar", "The calendar envelope is malformed."));
        }
    }

    private sealed record PreviewEnvelope(string? Content, string[]? KnownKeys);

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
        var budget = new RecurrenceBudget();
        var zones = calendar.Children.Where(c => c.Name == "VTIMEZONE").Select(component => CustomZone.Parse(component, budget)).ToArray();
        if (zones.GroupBy(z => z.Id, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)) throw Invalid("malformed_calendar");
        var items = new List<ImportItem>();
        var duplicates = new List<ImportDuplicate>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in events)
        {
            var eventItem = Event(component, zones, method, warnings);
            if (!keys.Add(eventItem.Key) && !duplicates.Any(d => d.Key == eventItem.Key)) duplicates.Add(new(eventItem.Key, eventItem.RecurrenceId));
            items.Add(eventItem);
        }
        var known = knownKeys is null ? null : keys.Where(knownKeys.Contains).ToArray();
        return new(new(ImportSourceType.TripItCalendar, "tripit-calendar", checkedAt), items, warnings.Distinct(StringComparer.Ordinal).ToArray(),
            duplicates, known, calendarZone);
    }

    private static ImportItem Event(Component component, CustomZone[] zones, string? method, List<string> warnings)
    {
        var uid = Single(component, "UID");
        if (uid is null || string.IsNullOrWhiteSpace(uid.Value)) throw Invalid("missing_event_uid");
        var recurrence = Single(component, "RECURRENCE-ID");
        if (recurrence is not null) _ = ParseTime(recurrence, zones, warnings, true);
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
        var dateDetails = Dates(component, "RDATE", zones).Concat(Dates(component, "EXDATE", zones)).ToArray();
        var recurrenceDates = dateDetails.Where(d => d.Field == "RDATE").Select(d => d.Value).ToArray();
        var exclusions = dateDetails.Where(d => d.Field == "EXDATE").Select(d => d.Value).ToArray();
        var sequence = Single(component, "SEQUENCE");
        if (sequence is not null && (!int.TryParse(sequence.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0))
            throw Invalid("invalid_event_sequence");
        var type = Single(component, "X-TRIPIT-TYPE") ?? Single(component, "X-TRIPIT-SEGMENT-TYPE") ?? Single(component, "X-TRIPIT-EVENT-TYPE");
        var summary = Single(component, "SUMMARY");
        var kind = Kind(type?.Value, summary?.Value);
        if (kind == ImportItemKind.Unknown) warnings.Add("unknown-event-type");
        var unknown = component.Properties.Where(p => !StandardEventFields.Contains(p.Name)).GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(p => Unescape(p.Value)).ToArray(), StringComparer.Ordinal);
        if (type is not null && kind == ImportItemKind.Unknown) unknown[type.Name] = [Unescape(type.Value)];
        if (unknownStatus) unknown["STATUS"] = [Unescape(statusProperty!.Value)];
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
            recurrence?.Parameters.GetValueOrDefault("TZID"), recurrence?.Parameters.GetValueOrDefault("RANGE"), dateDetails);
    }

    private static ImportField<string> Text(Component component, string name)
    {
        var value = Single(component, name);
        return new(value is null ? null : Unescape(value.Value), value is null ? ImportFieldStatus.Unverified : ImportFieldStatus.Suggested);
    }

    private static ImportRecurrenceDate[] Dates(Component component, string name, CustomZone[] zones)
    {
        var result = new List<ImportRecurrenceDate>();
        foreach (var property in component.Properties.Where(p => p.Name == name))
        {
            var type = property.Parameters.GetValueOrDefault("VALUE")?.ToUpperInvariant();
            if (type is not null && type is not ("DATE" or "DATE-TIME" or "PERIOD") || name == "EXDATE" && type == "PERIOD")
                throw Invalid("invalid_recurrence_date");
            foreach (var value in property.Value.Split(','))
            {
                if (name == "RDATE" && value.Contains('/'))
                {
                    var period = value.Split('/', 2);
                    if (type is not null && type != "PERIOD" || period.Length != 2 || !DateTime.IsMatch(period[0])) throw Invalid("invalid_recurrence_date");
                    var start = ParseTime(new(property.Name, property.Parameters.Where(p => p.Key != "VALUE").ToDictionary(p => p.Key, p => p.Value), period[0]), zones, [], true);
                    if (DateTime.IsMatch(period[1]))
                    {
                        var end = ParseTime(new(property.Name, property.Parameters.Where(p => p.Key != "VALUE").ToDictionary(p => p.Key, p => p.Value), period[1]), zones, [], true);
                        if (start.Utc is not null && end.Utc is not null && end.Utc <= start.Utc ||
                            (start.Utc is null || end.Utc is null) && start.Local is not null && end.Local is not null && end.Local <= start.Local)
                            throw Invalid("invalid_recurrence_date");
                    }
                    else if (!Duration.IsMatch(period[1]) || period[1].StartsWith('-') || !DurationParts(period[1], false, out _))
                        throw Invalid("invalid_recurrence_date");
                }
                else
                {
                    if (type == "PERIOD") throw Invalid("invalid_recurrence_date");
                    var parsed = ParseTime(property with { Value = value }, zones, [], true);
                    if (type is null && parsed.AllDay && name == "RDATE") throw Invalid("invalid_recurrence_date");
                }
                result.Add(new(name, value, new Dictionary<string, string>(property.Parameters, StringComparer.OrdinalIgnoreCase)));
            }
        }
        return result.ToArray();
    }

    private static bool ValidRule(string value)
    {
        var parts = value.Split(';').Select(p => p.Split('=', 2)).ToArray();
        if (parts.Any(p => p.Length != 2 || p.Any(v => v.Length == 0)) || parts.GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return false;
        var values = parts.ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant(), StringComparer.Ordinal);
        if (!values.TryGetValue("FREQ", out var frequency) || frequency is not ("SECONDLY" or "MINUTELY" or "HOURLY" or "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
            return false;
        if (values.ContainsKey("COUNT") && values.ContainsKey("UNTIL")) return false;
        foreach (var name in new[] { "COUNT", "INTERVAL" })
            if (values.TryGetValue(name, out var field) && (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0))
                return false;
        foreach (var (name, minimum, maximum, allowZero) in new[] { ("BYSECOND", 0, 60, true), ("BYMINUTE", 0, 59, true), ("BYHOUR", 0, 23, true),
            ("BYMONTH", 1, 12, false), ("BYMONTHDAY", -31, 31, false), ("BYYEARDAY", -366, 366, false), ("BYWEEKNO", -53, 53, false), ("BYSETPOS", -366, 366, false) })
            if (values.TryGetValue(name, out var field) && field.Split(',').Any(item => !int.TryParse(item, out var n) || n < minimum || n > maximum || !allowZero && n == 0))
                return false;
        if (values.TryGetValue("BYDAY", out var days) && days.Split(',').Any(day => !Regex.IsMatch(day, @"^([+-]?[1-9][0-9]?)?(SU|MO|TU|WE|TH|FR|SA)$", RegexOptions.CultureInvariant) ||
            frequency is not ("MONTHLY" or "YEARLY") && day.Length > 2 || frequency == "YEARLY" && values.ContainsKey("BYWEEKNO") && day.Length > 2 ||
            day.Length > 2 && int.TryParse(day[..^2], out var ordinal) && Math.Abs(ordinal) > (frequency == "MONTHLY" || frequency == "YEARLY" && values.ContainsKey("BYMONTH") ? 5 : 53))) return false;
        if (values.TryGetValue("UNTIL", out var until) && (!Date.IsMatch(until) && !DateTime.IsMatch(until) ||
            !System.DateTime.TryParseExact(until.TrimEnd('Z', 'z'), Date.IsMatch(until) ? ["yyyyMMdd"] : ["yyyyMMdd'T'HHmmss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))) return false;
        if (values.TryGetValue("WKST", out var weekStart) && weekStart is not ("SU" or "MO" or "TU" or "WE" or "TH" or "FR" or "SA")) return false;
        if (values.Keys.Any(name => name is not ("FREQ" or "COUNT" or "INTERVAL" or "UNTIL" or "BYSECOND" or "BYMINUTE" or "BYHOUR" or "BYDAY" or "BYMONTH" or "BYMONTHDAY" or "BYYEARDAY" or "BYWEEKNO" or "BYSETPOS" or "WKST"))) return false;
        if (frequency is "DAILY" or "WEEKLY" or "MONTHLY" && values.ContainsKey("BYYEARDAY") ||
            frequency is not "YEARLY" && values.ContainsKey("BYWEEKNO") || frequency is "WEEKLY" && values.ContainsKey("BYMONTHDAY")) return false;
        return true;
    }

    private static bool DurationParts(string value, bool allDay, out TimeSpan duration)
    {
        duration = default;
        var match = Duration.Match(value);
        if (!match.Success || match.Groups.Values.Skip(1).All(g => !g.Success) ||
            value.Contains('T', StringComparison.OrdinalIgnoreCase) && !match.Groups[3].Success && !match.Groups[4].Success && !match.Groups[5].Success)
            return false;
        int Number(int i) => match.Groups[i].Success ? int.TryParse(match.Groups[i].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            && result <= 365000 ? result : -1 : 0;
        var days = Number(1) == -1 || Number(2) == -1 ? -1 : Number(1) * 7 + Number(2);
        var hours = Number(3); var minutes = Number(4); var seconds = Number(5);
        if (days < 0 || hours < 0 || minutes < 0 || seconds < 0 || days > 365000 ||
            allDay && (match.Groups[3].Success || match.Groups[4].Success || match.Groups[5].Success) || days == 0 && hours == 0 && minutes == 0 && seconds == 0) return false;
        duration = new(days, hours, minutes, seconds);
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
        if (summary is not null && Regex.IsMatch(summary, @"^(?:synthetic )?(?:flight|airline|hotel|lodging|accommodation|car rental|train|bus|taxi|transfer|ground transport)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            if (Regex.IsMatch(summary, @"^(?:synthetic )?(?:flight|airline)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ImportItemKind.Flight;
            if (Regex.IsMatch(summary, @"^(?:synthetic )?(?:hotel|lodging|accommodation)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ImportItemKind.Lodging;
            return ImportItemKind.GroundTransport;
        }
        return ImportItemKind.Unknown;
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
        var inferredEnd = end is null && duration is null && from.AllDay;
        if (inferredEnd)
        {
            if (from.Local is null || from.Local.Value.Date == System.DateTime.MaxValue.Date) throw Invalid("invalid_event_time");
            to = new(from.Local.Value.AddDays(1), null, null, true, false);
        }
        if (to is not null && from.Utc is not null && to.Utc is not null && to.Utc <= from.Utc) throw Invalid("invalid_event_range");
        if (to is not null && from.Utc is null && to.Utc is null && from.Local is not null && to.Local is not null && to.Local <= from.Local)
            throw Invalid("invalid_event_range");
        if (to is not null && (from.Floating != to.Floating || to.Zone is not null && from.Zone is not null &&
            !string.Equals(to.Zone, from.Zone, StringComparison.OrdinalIgnoreCase)))
            warnings.Add("end-timezone-differs");
        return new(from.AllDay ? from.Local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null, from.Utc, to?.Utc,
            from.Zone, from.AllDay, from.Floating, Local(from), Local(to), to?.Zone,
            LocalEndConfidence: inferredEnd ? ImportFieldStatus.Suggested : null);
    }

    private static string? Local(ParsedTime? value) => value?.AllDay == true ? value.Local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) :
        value?.Local?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static ParsedTime ParseTime(Property property, CustomZone[] zones, List<string> warnings, bool requireValue)
    {
        if (property.Value.Length == 0 && !requireValue) return new(null, null, null, false, false);
        var value = property.Value;
        var type = property.Parameters.GetValueOrDefault("VALUE")?.ToUpperInvariant();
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
        var custom = zones.FirstOrDefault(item => item.Id.Equals(zone, StringComparison.OrdinalIgnoreCase));
        if (custom is not null)
        {
            var resolution = custom.Resolve(local);
            if (resolution.Warning is not null) warnings.Add(resolution.Warning);
            if (resolution.Offset is { } embeddedOffset) return new(local, new DateTimeOffset(local, embeddedOffset).ToUniversalTime(), zone, false, false);
            if (resolution.Warning == "unresolved-timezone") return new(local, null, zone, false, false);
        }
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
        warnings.Add("unresolved-timezone");
        return new(local, null, zone, false, false);
    }

    private static ParsedTime AddDuration(ParsedTime from, string value, CustomZone[] zones)
    {
        if (!DurationParts(value, from.AllDay, out var span)) throw Invalid("invalid_event_duration");
        var match = Duration.Match(value);
        int Component(int index) => match.Groups[index].Success ? int.Parse(match.Groups[index].Value, CultureInfo.InvariantCulture) : 0;
        var days = Component(1) * 7 + Component(2); var hours = Component(3); var minutes = Component(4); var seconds = Component(5);
        if (from.Local is null) throw Invalid("invalid_event_duration");
        System.DateTime local;
        try { local = from.Local.Value.Add(span); }
        catch (ArgumentOutOfRangeException) { throw Invalid("invalid_event_duration"); }
        if (from.Floating || from.AllDay) return new(local, null, from.Zone, from.AllDay, from.Floating);
        if (from.Utc is null) return new(local, null, from.Zone, false, false);
        if (from.Zone is null or "UTC") return new(from.Zone == "UTC" ? from.Utc.Value.Add(span).DateTime : local, from.Utc.Value.Add(span), from.Zone, false, false);
        var custom = zones.FirstOrDefault(zone => zone.Id.Equals(from.Zone, StringComparison.OrdinalIgnoreCase));
        if (custom is not null)
        {
            var instant = from.Utc.Value.Add(span);
            var resolution = custom.Resolve(instant.UtcDateTime, true);
            if (resolution.Local is { } end) return new(end, instant, from.Zone, false, false);
            if (resolution.Warning == "unresolved-timezone") return new(local, null, from.Zone, false, false);
        }
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(from.Zone);
            if (days == 0)
            {
                var instant = from.Utc.Value.Add(span);
                return new(TimeZoneInfo.ConvertTime(instant, zone).DateTime, instant, from.Zone, false, false);
            }
            var date = from.Local.Value.AddDays(days);
            var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() :
                zone.IsInvalidTime(date) ? zone.GetUtcOffset(date.AddDays(-1)) : zone.GetUtcOffset(date);
            var utc = new DateTimeOffset(date, offset).ToUniversalTime().Add(new TimeSpan(hours, minutes, seconds));
            return new(TimeZoneInfo.ConvertTime(utc, zone).DateTime, utc, from.Zone, false, false);
        }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        return new(local, from.Utc.Value.Add(span), from.Zone, false, false);
    }

    private static IEnumerable<string> Unfold(string content)
    {
        var raw = content.Split('\n');
        var lines = new List<string>();
        StringBuilder? current = null;
        foreach (var entry in raw)
        {
            var line = entry.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t')
            {
                if (current is null) throw Invalid("malformed_calendar");
                current.Append(line.AsSpan(1));
            }
            else
            {
                if (current is not null) lines.Add(current.ToString());
                current = new StringBuilder(line);
            }
        }
        if (current is not null) lines.Add(current.ToString());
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
        var parts = new List<string>();
        var position = 0;
        quoted = false;
        for (var index = 0; index < colon; index++)
        {
            if (line[index] == '"') quoted = !quoted;
            if (line[index] == ';' && !quoted) { parts.Add(line[position..index]); position = index + 1; }
        }
        parts.Add(line[position..colon]);
        var name = PropertyName.Match(parts[0]);
        if (!name.Success) throw Invalid("malformed_calendar");
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !PropertyName.IsMatch(pair[0]) || pair[1].Length == 0) throw Invalid("malformed_calendar");
            if (pair[1].StartsWith('"') != pair[1].EndsWith('"') || pair[1] == "\"") throw Invalid("malformed_calendar");
            var param = pair[1].Length >= 2 && pair[1].StartsWith('"') && pair[1].EndsWith('"') ? pair[1][1..^1] : pair[1];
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

    private sealed class RecurrenceBudget
    {
        private int remaining = MaximumTransitionWork;

        public void Consume()
        {
            if (remaining == 0) throw Invalid("invalid_recurrence_rule");
            remaining--;
        }
    }

    private sealed record Transition(System.DateTime Start, TimeSpan From, TimeSpan To, string? Rule, string[] Dates, RecurrenceBudget Budget)
    {
        private readonly Dictionary<int, System.DateTime[]> cache = [];
        private readonly Dictionary<int, System.DateTime[]> ruleCache = [];
        private System.DateTime[]? startDate;
        private System.DateTime[]? explicitDates;

        public bool Supported
        {
            get
            {
                if (Rule is null) return true;
                var values = Rule.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0].ToUpperInvariant(), p => p[1], StringComparer.OrdinalIgnoreCase);
                return values.GetValueOrDefault("FREQ")?.Equals("YEARLY", StringComparison.OrdinalIgnoreCase) == true &&
                    values.Keys.All(key => key is "FREQ" or "COUNT" or "UNTIL" or "INTERVAL" or "BYMONTH" or "BYMONTHDAY" or "BYDAY" or "BYSETPOS");
            }
        }

        public IEnumerable<System.DateTime> Occurrences(int year)
        {
            if (Start.Year <= year) yield return Start;
            if (Rule is not null)
                foreach (var date in CountedRuleOccurrences(year)) yield return date;
        }

        public IEnumerable<System.DateTime> ExplicitDates()
        {
            if (explicitDates is null)
            {
                var dates = new HashSet<System.DateTime>();
                foreach (var date in Dates)
                {
                    Budget.Consume();
                    if (System.DateTime.TryParseExact(date.TrimEnd('Z', 'z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        dates.Add(parsed);
                }
                explicitDates = dates.Order().ToArray();
            }
            return explicitDates;
        }

        private System.DateTime[] CountedRuleOccurrences(int year)
        {
            if (!ruleCache.TryGetValue(year, out var result))
            {
                Budget.Consume();
                var dates = new List<System.DateTime>();
                foreach (var date in RuleOccurrences(year)) dates.Add(date);
                result = dates.ToArray();
                ruleCache.Add(year, result);
            }
            return result;
        }

        private IEnumerable<System.DateTime> RuleOccurrences(int year)
        {
            if (Rule is null) yield break;
            var pairs = Rule.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1], StringComparer.Ordinal);
            if (!Supported || !pairs.TryGetValue("FREQ", out var frequency) || !frequency.Equals("YEARLY", StringComparison.OrdinalIgnoreCase)) yield break;
            var months = pairs.GetValueOrDefault("BYMONTH") ?? Start.Month.ToString(CultureInfo.InvariantCulture);
            if (pairs.TryGetValue("INTERVAL", out var interval) && int.TryParse(interval, out var step) && step > 0 && (year - Start.Year) % step != 0) yield break;
            foreach (var month in months.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value is >= 1 and <= 12).Distinct())
            {
                var days = Enumerable.Range(1, System.DateTime.DaysInMonth(year, month)).Select(day =>
                {
                    Budget.Consume();
                    return new System.DateTime(year, month, day, Start.Hour, Start.Minute, Start.Second);
                }).ToArray();
                if (!pairs.ContainsKey("BYMONTHDAY") && !pairs.ContainsKey("BYDAY"))
                    days = days.Where(day => day.Day == Start.Day).ToArray();
                if (pairs.TryGetValue("BYMONTHDAY", out var monthDays))
                {
                    var values = monthDays.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value != 0).Distinct().ToHashSet();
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
                    }).Where(value => value.Day is not null).Distinct().ToArray();
                    days = days.Where(day => filters.Any(filter => day.DayOfWeek == filter.Day && (filter.Position == 0 ||
                        filter.Position > 0 && (day.Day - 1) / 7 + 1 == filter.Position ||
                        filter.Position < 0 && -((System.DateTime.DaysInMonth(year, month) - day.Day) / 7 + 1) == filter.Position))).ToArray();
                }
                if (pairs.TryGetValue("BYSETPOS", out var positions))
                {
                    var values = positions.Split(',').Select(value => int.TryParse(value, out var number) ? number : 0).Where(value => value != 0).Distinct().ToHashSet();
                    days = days.Where((_, index) => values.Contains(index + 1) || values.Contains(index - days.Length)).ToArray();
                }
                foreach (var day in days)
                {
                    if (day < Start) continue;
                    if (pairs.TryGetValue("UNTIL", out var ending) == false || WithinUntil(day, ending))
                        yield return day;
                }
            }
        }

        private bool WithinUntil(System.DateTime day, string until)
        {
            if (!System.DateTime.TryParseExact(until.TrimEnd('Z', 'z'), ["yyyyMMdd'T'HHmmss", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var boundary))
                return true;
            if (until.EndsWith('Z') || until.EndsWith('z')) return day.Add(-From) <= boundary;
            return until.Length == 8 ? day.Date <= boundary.Date : day <= boundary;
        }

        public IEnumerable<System.DateTime> BoundedOccurrences(int year)
        {
            if (Rule is null) return Start.Year <= year ? startDate ??= [Start] : [];
            if (!cache.TryGetValue(year, out var result))
            {
                result = Expand(year);
                cache.Add(year, result);
            }
            return result;
        }

        private System.DateTime[] Expand(int year)
        {
            if (Rule is null || !Supported) return Occurrences(year).Distinct().Order().ToArray();
            var values = Rule.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0].ToUpperInvariant(), p => p[1], StringComparer.OrdinalIgnoreCase);
            if (!values.ContainsKey("COUNT") && !values.ContainsKey("UNTIL") && !values.ContainsKey("INTERVAL"))
                return Occurrences(year).Distinct().Order().ToArray();
            var occurrences = new HashSet<System.DateTime>();
            if (Start.Year <= year) occurrences.Add(Start);
            var limit = values.TryGetValue("UNTIL", out var until) && System.DateTime.TryParseExact(until.TrimEnd('Z', 'z'), ["yyyyMMdd'T'HHmmss", "yyyyMMdd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var boundary) ? Math.Min(year, Math.Min(9999, boundary.Year + 1)) : year;
            var step = values.TryGetValue("INTERVAL", out var interval) && int.TryParse(interval, out var parsedStep) && parsedStep > 0 ? parsedStep : 1;
            if (values.TryGetValue("COUNT", out var count) && int.TryParse(count, out var maximum))
            {
                var generated = new HashSet<System.DateTime>();
                if (Start.Year <= limit) generated.Add(Start);
                for (var current = Start.Year; current <= limit && generated.Count < maximum;)
                {
                    foreach (var date in CountedRuleOccurrences(current).Order())
                    {
                        if (generated.Count >= maximum) break;
                        generated.Add(date);
                    }
                    if (step > limit - current) break;
                    current += step;
                }
                occurrences.UnionWith(generated);
            }
            else
            {
                var current = Start.Year + (Math.Max(0, limit - Start.Year) / step) * step;
                for (var attempts = 0; current >= Start.Year && attempts < 400; attempts++)
                {
                    var generated = CountedRuleOccurrences(current);
                    if (generated.Length > 0)
                    {
                        occurrences.UnionWith(generated);
                        break;
                    }
                    if (step > current - Start.Year) break;
                    current -= step;
                }
            }
            return occurrences.Order().ToArray();
        }
    }

    private sealed record CustomZone(string Id, IReadOnlyList<Transition> Transitions)
    {
        public static CustomZone Parse(Component component, RecurrenceBudget budget)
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
                if (rule is not null && !ValidRule(rule)) throw Invalid("invalid_recurrence_rule");
                var dates = child.Properties.Where(p => p.Name == "RDATE").SelectMany(p => p.Value.Split(',')).ToArray();
                foreach (var date in dates)
                    if (!System.DateTime.TryParseExact(date.TrimEnd('Z', 'z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        throw Invalid("invalid_recurrence_date");
                transitions.Add(new(local, old, next, rule, dates, budget));
            }
            if (transitions.Count == 0) throw Invalid("invalid_event_time");
            return new(id, transitions);
        }

        public (TimeSpan? Offset, string? Warning, System.DateTime? Local) Resolve(System.DateTime input, bool utc = false)
        {
            if (Transitions.Any(t => !t.Supported)) return (null, "unresolved-timezone", utc ? null : input);
            if (utc)
            {
                var instants = Transitions.SelectMany(t => t.BoundedOccurrences(Math.Max(1, input.Year - 1)).Concat(t.BoundedOccurrences(input.Year))
                    .Concat(t.BoundedOccurrences(Math.Min(9999, input.Year + 1))).Concat(t.ExplicitDates()).Distinct().Select(date => (Transition: t, Instant: date.Subtract(t.From)))).ToArray();
                var transition = instants.Where(value => value.Instant <= input).OrderByDescending(value => value.Instant).FirstOrDefault();
                var offset = transition.Transition?.To ?? Transitions.OrderBy(t => t.Start).FirstOrDefault()?.From;
                return offset is { } value ? (value, null, input.Add(value)) : (null, null, null);
            }
            var local = input;
            var values = Transitions.Where(t => t.Supported).SelectMany(t => t.BoundedOccurrences(Math.Max(1, local.Year - 1)).Concat(t.BoundedOccurrences(local.Year))
                .Concat(t.BoundedOccurrences(Math.Min(9999, local.Year + 1))).Concat(t.ExplicitDates()).Distinct().Select(date => (Transition: t, Local: date))).ToArray();
            var gaps = values.Where(value => value.Transition.To > value.Transition.From && local >= value.Local && local < value.Local.Add(value.Transition.To - value.Transition.From)).ToArray();
            if (gaps.Length > 0) return (gaps[0].Transition.From, "nonexistent-local-time", local);
            var overlaps = values.Where(value => value.Transition.To < value.Transition.From && local >= value.Local.Add(value.Transition.To - value.Transition.From) && local < value.Local).ToArray();
            if (overlaps.Length > 0) return (overlaps[0].Transition.From, "ambiguous-local-time", local);
            var applicable = values.Select(value => (value.Transition, Threshold: value.Local)).Where(value => value.Threshold <= local)
                .OrderByDescending(value => value.Threshold).FirstOrDefault();
            if (applicable.Transition is not null) return (applicable.Transition.To, null, local);
            return (Transitions.OrderBy(t => t.Start).FirstOrDefault()?.From, Transitions.Any(t => !t.Supported) ? "unresolved-timezone" : null, local);
        }

        private static TimeSpan? Offset(string value)
        {
            if (value.Length is not (5 or 7) || value[0] is not ('+' or '-') ||
                !value.AsSpan(1, 2).ToString().All(char.IsAsciiDigit) || !value.AsSpan(3, 2).ToString().All(char.IsAsciiDigit) ||
                !int.TryParse(value.AsSpan(1, 2), out var hours) || !int.TryParse(value.AsSpan(3, 2), out var minutes) ||
                hours > 14 || hours == 14 && minutes > 0 || minutes > 59) return null;
            if (value.Length == 7 && (value[5] != '0' || value[6] != '0')) return null;
            var offset = new TimeSpan(hours, minutes, 0);
            return value[0] == '-' ? -offset : offset;
        }
    }
}
