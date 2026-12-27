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
    private const int MaximumZones = 100;
    private const int MaximumObservances = 1000;
    private const int MaximumZoneYears = 1000;
    private const int MaximumZoneOccurrences = 10000;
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
        var zoneComponents = calendar.Children.Where(c => c.Name == "VTIMEZONE").ToArray();
        if (zoneComponents.Length > MaximumZones) throw Invalid("calendar_too_large");
        var budget = new ZoneBudget();
        var zones = zoneComponents.Select(component => CustomZone.Parse(component, budget)).ToArray();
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
                if (period.Length != 2 || !TryCalendarDateTime(period[0], out var start)) throw Invalid("invalid_recurrence_date");
                if (DateTime.IsMatch(period[1]))
                {
                    if (!TryCalendarDateTime(period[1], out var end) || IsUtc(period[0]) != IsUtc(period[1]) || end <= start)
                        throw Invalid("invalid_recurrence_date");
                }
                else if (ParseDuration(period[1], false) is not { } duration)
                    throw Invalid("invalid_recurrence_date");
                else
                {
                    try { _ = start.Add(duration.Span); }
                    catch (ArgumentOutOfRangeException) { throw Invalid("invalid_recurrence_date"); }
                }
            }
            else if (!TryCalendarDate(value, out _) && !TryCalendarDateTime(value, out _)) throw Invalid("invalid_recurrence_date");
        }
        return values;
    }

    private static bool IsUtc(string value) => value.EndsWith('Z') || value.EndsWith('z');

    private static bool TryCalendarDate(string value, out System.DateTime date)
    {
        date = default;
        return Date.IsMatch(value) && System.DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool TryCalendarDateTime(string value, out System.DateTime date)
    {
        date = default;
        return DateTime.IsMatch(value) && System.DateTime.TryParseExact(value.ToUpperInvariant().TrimEnd('Z'), "yyyyMMdd'T'HHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool ValidRule(string value)
    {
        var parts = value.Split(';').Select(p => p.Split('=', 2)).ToArray();
        if (parts.Any(p => p.Length != 2 || p.Any(v => v.Length == 0)) || parts.GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return false;
        var values = parts.ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant(), StringComparer.Ordinal);
        if (!values.TryGetValue("FREQ", out var frequency) || frequency is not ("SECONDLY" or "MINUTELY" or "HOURLY" or "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
            return false;
        if (values.Keys.Any(name => name is not ("FREQ" or "UNTIL" or "COUNT" or "INTERVAL" or "BYSECOND" or "BYMINUTE" or "BYHOUR" or "BYDAY" or
            "BYMONTHDAY" or "BYYEARDAY" or "BYWEEKNO" or "BYMONTH" or "BYSETPOS" or "WKST")) || values.ContainsKey("COUNT") && values.ContainsKey("UNTIL"))
            return false;
        foreach (var name in new[] { "COUNT", "INTERVAL" })
            if (values.TryGetValue(name, out var field) && (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0))
                return false;
        if (values.TryGetValue("BYSECOND", out var seconds) && !RuleNumbers(seconds, 0, 60, false) ||
            values.TryGetValue("BYMINUTE", out var minutes) && !RuleNumbers(minutes, 0, 59, false) ||
            values.TryGetValue("BYHOUR", out var hours) && !RuleNumbers(hours, 0, 23, false) ||
            values.TryGetValue("BYMONTH", out var months) && !RuleNumbers(months, 1, 12, false) ||
            values.TryGetValue("BYMONTHDAY", out var monthDays) && !RuleNumbers(monthDays, -31, 31, true) ||
            values.TryGetValue("BYYEARDAY", out var yearDays) && !RuleNumbers(yearDays, -366, 366, true) ||
            values.TryGetValue("BYWEEKNO", out var weekNumbers) && !RuleNumbers(weekNumbers, -53, 53, true) ||
            values.TryGetValue("BYSETPOS", out var positions) && !RuleNumbers(positions, -366, 366, true)) return false;
        if (values.TryGetValue("BYDAY", out var days) && days.Split(',').Any(day =>
        {
            if (!Regex.IsMatch(day, @"^([+-]?(0?[1-9]|[1-4][0-9]|5[0-3]))?(SU|MO|TU|WE|TH|FR|SA)$", RegexOptions.CultureInvariant)) return true;
            if (day.Length == 2) return false;
            return frequency is not ("MONTHLY" or "YEARLY") || frequency == "YEARLY" && values.ContainsKey("BYWEEKNO") ||
                !RuleNumbers(day[..^2], -53, 53, true);
        })) return false;
        if (values.TryGetValue("WKST", out var weekStart) && weekStart is not ("SU" or "MO" or "TU" or "WE" or "TH" or "FR" or "SA")) return false;
        if (values.ContainsKey("BYMONTHDAY") && frequency == "WEEKLY" || values.ContainsKey("BYYEARDAY") && frequency is ("DAILY" or "WEEKLY" or "MONTHLY") ||
            values.ContainsKey("BYWEEKNO") && frequency != "YEARLY" || values.ContainsKey("BYSETPOS") && !values.Keys.Any(name => name.StartsWith("BY", StringComparison.Ordinal) && name != "BYSETPOS"))
            return false;
        if (values.TryGetValue("UNTIL", out var until) && !TryCalendarDate(until, out _) && !TryCalendarDateTime(until, out _)) return false;
        return true;
    }

    private static bool RuleNumbers(string value, int minimum, int maximum, bool signed) => value.Split(',').All(item =>
        int.TryParse(item, signed ? NumberStyles.AllowLeadingSign : NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        number >= minimum && number <= maximum && (!signed || number != 0));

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
        if (type is not null && !type.Equals("DATE", StringComparison.OrdinalIgnoreCase) && !type.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase))
            throw Invalid("invalid_event_time");
        var zone = property.Parameters.GetValueOrDefault("TZID");
        if (Date.IsMatch(value))
        {
            if (zone is not null || type?.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase) == true || !TryCalendarDate(value, out var day))
                throw Invalid("invalid_event_time");
            return new(day, null, null, true, false);
        }
        if (type?.Equals("DATE", StringComparison.OrdinalIgnoreCase) == true || !TryCalendarDateTime(value, out var local)) throw Invalid("invalid_event_time");
        var utc = IsUtc(value);
        if (utc && zone is not null) throw Invalid("conflicting_event_timezone");
        if (utc) return new(local, new DateTimeOffset(local, TimeSpan.Zero), "UTC", false, false);
        if (zone is null) return new(local, null, null, false, true);
        try
        {
            var found = TimeZoneInfo.FindSystemTimeZoneById(zone);
            if (found.IsAmbiguousTime(local)) warnings.Add("ambiguous-local-time");
            if (found.IsInvalidTime(local)) warnings.Add("nonexistent-local-time");
            var offset = SystemOffset(found, local);
            return new(local, AsUtc(local, offset), zone, false, false);
        }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        var custom = zones.FirstOrDefault(item => item.Id.Equals(zone, StringComparison.OrdinalIgnoreCase));
        if (custom is not null && custom.Offset(local, warnings) is { } customOffset)
            return new(local, AsUtc(local, customOffset), zone, false, false);
        warnings.Add("unresolved-timezone");
        return new(local, null, zone, false, false);
    }

    private static DateTimeOffset AsUtc(System.DateTime local, TimeSpan offset)
    {
        try { return new DateTimeOffset(local.Add(-offset), TimeSpan.Zero); }
        catch (ArgumentException) { throw Invalid("invalid_event_time"); }
    }

    private static System.DateTime? CheckedLocal(System.DateTime utc, TimeSpan offset)
    {
        var ticks = utc.Ticks + offset.Ticks;
        return ticks >= System.DateTime.MinValue.Ticks && ticks <= System.DateTime.MaxValue.Ticks ? new System.DateTime(ticks) : null;
    }

    private static ParsedTime AddDuration(ParsedTime from, string value, CustomZone[] zones)
    {
        if (ParseDuration(value) is not { } duration || from.Local is not { } local || from.AllDay && duration.Timed) throw Invalid("invalid_event_duration");
        var span = duration.Span;
        var days = duration.Days;
        var elapsed = span - TimeSpan.FromDays(days);
        try
        {
            if (from.Floating || from.AllDay) return new(local.Add(span), null, from.Zone, from.AllDay, from.Floating);
            if (from.Utc is not { } start) return new(local.Add(span), null, from.Zone, false, false);
            if (from.Zone is null or "UTC")
            {
                var utc = start.Add(span);
                return new(utc.UtcDateTime, utc, from.Zone, false, false);
            }
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(from.Zone);
                var utc = days == 0 ? start.Add(elapsed) :
                    AsUtc(local.AddDays(days), SystemOffset(zone, local.AddDays(days))).Add(elapsed);
                return new(CheckedLocal(utc.UtcDateTime, zone.GetUtcOffset(utc)) ?? throw Invalid("invalid_event_duration"), utc, from.Zone, false, false);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
            var custom = zones.FirstOrDefault(zone => zone.Id.Equals(from.Zone, StringComparison.OrdinalIgnoreCase));
            if (custom is not null)
            {
                var utc = days == 0 ? start.Add(elapsed) :
                    AsUtc(local.AddDays(days), custom.Offset(local.AddDays(days)) ?? throw Invalid("invalid_event_duration")).Add(elapsed);
                return new(custom.Local(utc) ?? throw Invalid("invalid_event_duration"), utc, from.Zone, false, false);
            }
            return new(local.Add(span), start.Add(span), from.Zone, false, false);
        }
        catch (TripItCalendarParseException error) when (error.Code == "invalid_event_time") { throw Invalid("invalid_event_duration"); }
        catch (ArgumentOutOfRangeException) { throw Invalid("invalid_event_duration"); }
    }

    private sealed record ParsedDuration(TimeSpan Span, int Days, bool Timed);

    private static ParsedDuration? ParseDuration(string value, bool eventDuration = true)
    {
        var match = Duration.Match(value);
        if (!match.Success || match.Groups.Values.Skip(1).All(g => !g.Success)) return null;
        var timed = match.Groups[3].Success || match.Groups[4].Success || match.Groups[5].Success;
        if (value.Contains('T', StringComparison.OrdinalIgnoreCase) && !timed) return null;
        long? Number(int i) => match.Groups[i].Success ? long.TryParse(match.Groups[i].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            && (!eventDuration || result <= 365000) ? result : null : 0;
        var weeks = Number(1);
        var days = Number(2);
        var hours = Number(3);
        var minutes = Number(4);
        var seconds = Number(5);
        if (weeks is not { } w || days is not { } d || hours is not { } h || minutes is not { } m || seconds is not { } s ||
            w > int.MaxValue / 7 || d > int.MaxValue - w * 7 || (eventDuration && w * 7 + d > 365000) ||
            w == 0 && d == 0 && h == 0 && m == 0 && s == 0) return null;
        var total = w * 7 + d;
        var remaining = TimeSpan.MaxValue.Ticks;
        foreach (var (number, ticks) in new[] { (total, TimeSpan.TicksPerDay), (h, TimeSpan.TicksPerHour), (m, TimeSpan.TicksPerMinute), (s, TimeSpan.TicksPerSecond) })
        {
            if (number > remaining / ticks) return null;
            remaining -= number * ticks;
        }
        return new(new TimeSpan(TimeSpan.MaxValue.Ticks - remaining), (int)total, timed);
    }

    private static TimeSpan SystemOffset(TimeZoneInfo zone, System.DateTime date)
    {
        if (zone.IsAmbiguousTime(date)) return zone.GetAmbiguousTimeOffsets(date).Max();
        if (zone.IsInvalidTime(date)) return zone.GetUtcOffset(date.AddDays(date == System.DateTime.MinValue ? 1 : -1));
        return zone.GetUtcOffset(date);
    }

    private static IEnumerable<string> Unfold(string content)
    {
        var lines = new List<string>();
        StringBuilder? current = null;
        foreach (var entry in content.Split('\n'))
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
        var parts = ParameterParts(line[..colon]).ToArray();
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

    private static IEnumerable<string> ParameterParts(string value)
    {
        var quoted = false;
        var start = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '"') quoted = !quoted;
            else if (value[index] == ';' && !quoted)
            {
                yield return value[start..index];
                start = index + 1;
            }
        }
        if (quoted) throw Invalid("malformed_calendar");
        yield return value[start..];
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

    private sealed class ZoneBudget
    {
        public int Observances { get; private set; }
        public int Years { get; private set; }
        public int Occurrences { get; private set; }

        public void Observe(int count)
        {
            Observances += count;
            if (Observances > MaximumObservances) throw Invalid("calendar_too_large");
        }

        public void Year()
        {
            if (++Years > MaximumZoneYears) throw Invalid("calendar_too_large");
        }

        public void Occur(int count)
        {
            Occurrences += count;
            if (Occurrences > MaximumZoneOccurrences) throw Invalid("calendar_too_large");
        }
    }

    private sealed class Transition
    {
        private readonly Dictionary<string, string> rule;
        private readonly Dictionary<int, System.DateTime[]> years = [];
        private readonly Dictionary<int, System.DateTime?> history = [];
        private readonly ZoneBudget budget;
        private readonly int interval;
        private readonly int? count;
        private readonly System.DateTime? limit;
        private readonly bool dateOnly;
        private readonly System.DateTime[] dates;
        private int generated;
        private int through;
        public bool Unsupported { get; }
        private int LastYear => limit is { } boundary ? Math.Min(9999, boundary.Year + (rule.ContainsKey("BYWEEKNO") ? 1 : 0)) : 9999;

        public System.DateTime Start { get; }
        public TimeSpan From { get; }
        public TimeSpan To { get; }

        public Transition(System.DateTime start, TimeSpan from, TimeSpan to, string? value, System.DateTime[] dates, ZoneBudget budget)
        {
            Start = start;
            From = from;
            To = to;
            this.dates = dates;
            this.budget = budget;
            rule = value?.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0].ToUpperInvariant(), p => p[1].ToUpperInvariant(), StringComparer.Ordinal) ?? [];
            Unsupported = rule.TryGetValue("FREQ", out var frequency) && frequency != "YEARLY" ||
                rule.Keys.Any(key => key is "BYSECOND" or "BYMINUTE" or "BYHOUR");
            interval = rule.TryGetValue("INTERVAL", out var step) ? int.Parse(step, CultureInfo.InvariantCulture) : 1;
            count = rule.TryGetValue("COUNT", out var total) ? int.Parse(total, CultureInfo.InvariantCulture) : null;
            if (!Unsupported && count > MaximumObservances) throw Invalid("invalid_recurrence_rule");
            if (rule.TryGetValue("UNTIL", out var until))
            {
                dateOnly = TryCalendarDate(until, out var date);
                if (dateOnly) limit = date;
                else if (TryCalendarDateTime(until, out var time))
                {
                    limit = IsUtc(until) ? Shift(time, from) : time;
                }
            }
            through = start.Year - 1;
        }

        public IEnumerable<System.DateTime> Occurrences(int year)
        {
            if (Start.Year <= year) yield return Start;
            foreach (var date in dates.Where(date => date.Year <= year)) yield return date;
            if (rule.Count == 0 || Unsupported) yield break;
            if (count is not null)
            {
                if (year > through) Generate(year);
                if (years.TryGetValue(year, out var values))
                    foreach (var date in values) yield return date;
            }
            else
            {
                if (limit is { } && year > LastYear)
                {
                    if (Last(year) is { } final) yield return final;
                }
                else if (years.TryGetValue(year, out var cached))
                {
                    foreach (var date in cached) yield return date;
                }
                else
                {
                    var values = Expand(year);
                    years[year] = values;
                    foreach (var date in values) yield return date;
                }
            }
        }

        private System.DateTime? Last(int year)
        {
            if (limit is not { } boundary) return null;
            var finalYear = Math.Min(year, LastYear);
            var latest = years.Where(pair => pair.Key <= finalYear).SelectMany(pair => pair.Value).Where(date => date <= boundary).DefaultIfEmpty().Max();
            if (latest != default) return latest;
            if (finalYear < Start.Year) return null;
            var first = (long)finalYear - ((long)finalYear - Start.Year) % interval;
            for (var candidate = first; candidate >= Start.Year; candidate -= interval)
            {
                var index = (int)candidate;
                if (!years.TryGetValue(index, out var values))
                {
                    values = Expand(index);
                    years[index] = values;
                }
                if (values.Length > 0) return values[^1];
            }
            return Start <= boundary ? Start : null;
        }

        private void Generate(int year)
        {
            if (generated == 0)
            {
                generated = 1;
            }
            var minimum = Math.Max(Start.Year, through + 1);
            var first = minimum + (((long)interval - ((long)minimum - Start.Year) % interval) % interval);
            if (first > year) { through = year; return; }
            for (var candidate = first; candidate <= year && generated < count; candidate += interval)
            {
                if (limit is { } && candidate > LastYear) break;
                var index = (int)candidate;
                var values = Expand(index).Where(date => date > Start).ToArray();
                if (values.Length > count - generated) values = values.Take(count.Value - generated).ToArray();
                years[index] = values;
                generated += values.Length;
                through = index;
            }
            through = year;
        }

        public IEnumerable<System.DateTime> Historical(int year)
        {
            if (rule.Count == 0 || Unsupported || year <= 2) yield break;
            if (history.TryGetValue(year, out var saved)) { if (saved is { } prior) yield return prior; yield break; }
            if (count is not null && year > through) Generate(year);
            var cutoff = new System.DateTime(year, 1, 1);
            var latest = years.Where(pair => pair.Key <= year - 1).SelectMany(pair => pair.Value)
                .Concat(dates).Append(Start).Where(date => date < cutoff).DefaultIfEmpty().Max();
            if (count is null)
            {
                var end = Math.Min(year - 2, LastYear);
                if (end < Start.Year) { if (latest != default) yield return latest; yield break; }
                var first = (long)end - ((long)end - Start.Year) % interval;
                for (var candidate = first; candidate >= Start.Year; candidate -= interval)
                {
                    var index = (int)candidate;
                    if (!years.TryGetValue(index, out var values))
                    {
                        values = Expand(index);
                        years[index] = values;
                    }
                    var found = values.Where(date => date < cutoff).DefaultIfEmpty().Max();
                    if (found != default && found > latest) latest = found;
                    if (latest.Year >= index + (rule.ContainsKey("BYWEEKNO") && latest.Month == 1 && latest.Day <= 7 ? 1 : 0)) break;
                }
            }
            if (history.Count >= 3) history.Clear();
            history[year] = latest == default ? null : latest;
            if (latest != default) yield return latest;
        }

        private System.DateTime[] Expand(int year)
        {
            budget.Year();
            if (year < Start.Year || (year - Start.Year) % interval != 0) return [];
            if (limit is { } && year > LastYear) return [];
            var months = rule.TryGetValue("BYMONTH", out var monthValue) ? Numbers(monthValue) :
                rule.Keys.Any(key => key is "BYMONTHDAY" or "BYDAY" or "BYYEARDAY" or "BYWEEKNO") ? Enumerable.Range(1, 12).ToArray() : [Start.Month];
            var days = months.Where(month => month is >= 1 and <= 12).SelectMany(month =>
                Enumerable.Range(1, System.DateTime.DaysInMonth(year, month)).Select(day => new System.DateTime(year, month, day, Start.Hour, Start.Minute, Start.Second)));
            if (rule.ContainsKey("BYWEEKNO"))
            {
                var adjacent = new List<System.DateTime>();
                if (year > 1)
                    for (var day = 25; day <= 31; day++) adjacent.Add(new System.DateTime(year - 1, 12, day, Start.Hour, Start.Minute, Start.Second));
                if (year < 9999)
                    for (var day = 1; day <= 7; day++) adjacent.Add(new System.DateTime(year + 1, 1, day, Start.Hour, Start.Minute, Start.Second));
                days = days.Concat(rule.ContainsKey("BYMONTH") ? adjacent.Where(day => months.Contains(day.Month)) : adjacent);
            }
            if (rule.TryGetValue("BYMONTHDAY", out var monthDays))
            {
                var values = Numbers(monthDays);
                days = days.Where(day => values.Contains(day.Day) || values.Contains(day.Day - System.DateTime.DaysInMonth(year, day.Month) - 1));
            }
            if (rule.TryGetValue("BYYEARDAY", out var yearDays))
            {
                var values = Numbers(yearDays);
                days = days.Where(day => day.Year == year && (values.Contains(day.DayOfYear) ||
                    values.Contains(day.DayOfYear - (System.DateTime.IsLeapYear(year) ? 366 : 365) - 1)));
            }
            if (rule.TryGetValue("BYWEEKNO", out var weekNumbers))
            {
                var values = Numbers(weekNumbers);
                var weekStart = rule.GetValueOrDefault("WKST") ?? "MO";
                days = days.Where(day =>
                {
                    var week = Week(day, weekStart, out var weekYear);
                    var weeks = weekYear == year ? Weeks(year, weekStart) : Weeks(weekYear, weekStart);
                    return weekYear == year && (values.Contains(week) || values.Contains(week - weeks - 1));
                });
            }
            if (rule.TryGetValue("BYDAY", out var weekdays))
            {
                var filters = weekdays.Split(',').Distinct(StringComparer.Ordinal).Select(token => (Position: token.Length > 2 ? int.Parse(token[..^2], CultureInfo.InvariantCulture) : 0,
                    Day: token[^2..] switch { "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday,
                        "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, _ => DayOfWeek.Saturday })).ToArray();
                days = days.Where(day => filters.Any(filter => day.DayOfWeek == filter.Day && (filter.Position == 0 ||
                    filter.Position > 0 && (rule.ContainsKey("BYMONTH") ? (day.Day - 1) / 7 + 1 : (day.DayOfYear - 1) / 7 + 1) == filter.Position ||
                    filter.Position < 0 && (rule.ContainsKey("BYMONTH") ? -((System.DateTime.DaysInMonth(year, day.Month) - day.Day) / 7 + 1) :
                        -(((System.DateTime.IsLeapYear(year) ? 366 : 365) - day.DayOfYear) / 7 + 1)) == filter.Position)));
            }
            if (!rule.Keys.Any(key => key is "BYMONTHDAY" or "BYDAY" or "BYYEARDAY" or "BYWEEKNO")) days = days.Where(day => day.Day == Start.Day);
            var selected = days.Distinct().Order().ToArray();
            if (rule.TryGetValue("BYSETPOS", out var positions))
            {
                var values = Numbers(positions);
                selected = selected.Where((_, index) => values.Contains(index + 1) || values.Contains(index - selected.Length)).ToArray();
            }
            var result = selected.Where(day => day >= Start && (limit is not { } ending || (dateOnly ? day.Date <= ending.Date : day <= ending))).ToArray();
            budget.Occur(result.Length);
            return result;
        }

        private static int[] Numbers(string value) => value.Split(',').Select(item => int.Parse(item, CultureInfo.InvariantCulture)).Distinct().ToArray();

        private static int Week(System.DateTime date, string start, out int weekYear)
        {
            var first = start switch { "SU" => 0, "TU" => 2, "WE" => 3, "TH" => 4, "FR" => 5, "SA" => 6, _ => 1 };
            long Anchor(int year)
            {
                var january = new System.DateTime(year, 1, 4);
                return january.Ticks - ((int)january.DayOfWeek - first + 7) % 7 * TimeSpan.TicksPerDay;
            }
            var current = Anchor(date.Year);
            if (date.Ticks < current && date.Year > 1) { weekYear = date.Year - 1; return (int)((date.Ticks - Anchor(weekYear)) / (7 * TimeSpan.TicksPerDay)) + 1; }
            if (date.Year < 9999)
            {
                var next = Anchor(date.Year + 1);
                if (date.Ticks >= next) { weekYear = date.Year + 1; return 1; }
            }
            weekYear = date.Year;
            return date.Ticks < current ? 1 : (int)((date.Ticks - current) / (7 * TimeSpan.TicksPerDay)) + 1;
        }

        private static int Weeks(int year, string start)
        {
            var date = new System.DateTime(year, 12, 28);
            return Week(date, start, out _);
        }

        private static System.DateTime? Shift(System.DateTime date, TimeSpan offset)
        {
            var ticks = date.Ticks + offset.Ticks;
            return ticks < 0 ? System.DateTime.MinValue : ticks > System.DateTime.MaxValue.Ticks ? System.DateTime.MaxValue : new System.DateTime(ticks);
        }
    }

    private sealed record CustomZone(string Id, IReadOnlyList<Transition> Transitions, bool Unsupported = false)
    {
        private readonly Dictionary<int, (Transition Transition, System.DateTime Local)[]> cache = [];

        public static CustomZone Parse(Component component, ZoneBudget budget)
        {
            var id = Single(component, "TZID")?.Value ?? "";
            var transitions = new List<Transition>();
            if (id.Length == 0) throw Invalid("invalid_event_time");
            var children = component.Children.Where(child => child.Name is "STANDARD" or "DAYLIGHT").ToArray();
            budget.Observe(children.Length);
            foreach (var child in children)
            {
                var start = Single(child, "DTSTART");
                var from = Single(child, "TZOFFSETFROM");
                var to = Single(child, "TZOFFSETTO");
                if (start is null || from is null || to is null || IsUtc(start.Value) || !TryCalendarDateTime(start.Value, out var local) ||
                    Offset(from.Value) is not { } old || Offset(to.Value) is not { } next)
                    throw Invalid("invalid_event_time");
                var rule = Single(child, "RRULE")?.Value;
                if (rule is not null && (rule.Length > 4096 || !ValidRule(rule))) throw Invalid("invalid_recurrence_rule");
                var dates = child.Properties.Where(p => p.Name == "RDATE").ToArray();
                if (dates.Any(date => date.Parameters.GetValueOrDefault("VALUE") is { } type && !type.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase)))
                    throw Invalid("invalid_recurrence_date");
                var values = dates.SelectMany(p => p.Value.Split(',')).ToArray();
                budget.Observe(values.Length);
                if (values.Any(date => IsUtc(date) || !TryCalendarDateTime(date, out _))) throw Invalid("invalid_recurrence_date");
                var parsed = values.Select(value => { TryCalendarDateTime(value, out var date); return date; }).ToArray();
                transitions.Add(new(local, old, next, rule, parsed, budget));
            }
            if (transitions.Count == 0) throw Invalid("invalid_event_time");
            return new(id, transitions, transitions.Any(transition => transition.Unsupported || transition.From.Ticks % TimeSpan.TicksPerMinute != 0 ||
                transition.To.Ticks % TimeSpan.TicksPerMinute != 0 || transition.From < -TimeSpan.FromHours(14) || transition.From > TimeSpan.FromHours(14) ||
                transition.To < -TimeSpan.FromHours(14) || transition.To > TimeSpan.FromHours(14)));
        }

        private (Transition Transition, System.DateTime Local)[] Observances(int year)
        {
            if (cache.TryGetValue(year, out var cached)) return cached;
            if (cache.Count >= 3) cache.Clear();
            var values = Transitions.SelectMany(t => t.Historical(year).Concat(t.Occurrences(Math.Max(1, year - 1))).Concat(t.Occurrences(year)).Concat(t.Occurrences(Math.Min(9999, year + 1)))
                .Distinct().Select(date => (Transition: t, Local: date))).ToArray();
            cache[year] = values;
            return values;
        }

        public TimeSpan? Offset(System.DateTime local, List<string>? warnings = null)
        {
            if (Unsupported) return null;
            if (warnings is not null)
            {
                foreach (var value in Observances(local.Year))
                {
                    var delta = value.Transition.To - value.Transition.From;
                    var start = value.Local.Ticks;
                    var end = start + (delta > TimeSpan.Zero ? delta.Ticks : 0);
                    if (delta > TimeSpan.Zero && local.Ticks >= start && local.Ticks < end) warnings.Add("nonexistent-local-time");
                    if (delta < TimeSpan.Zero && local.Ticks >= start + delta.Ticks && local.Ticks < start) warnings.Add("ambiguous-local-time");
                }
            }
            var applicable = Observances(local.Year).Select(value => (value.Transition, Threshold: value.Local.Ticks +
                (value.Transition.To > value.Transition.From ? (value.Transition.To - value.Transition.From).Ticks : 0)))
                .Where(value => value.Threshold <= local.Ticks).OrderByDescending(value => value.Threshold).FirstOrDefault();
            if (applicable.Transition is not null) return applicable.Transition.To;
            return Transitions.OrderBy(t => t.Start).FirstOrDefault()?.From;
        }

        public System.DateTime? Local(DateTimeOffset utc)
        {
            var applicable = Observances(utc.UtcDateTime.Year).Select(value => (value.Transition, Threshold: value.Local.Ticks - value.Transition.From.Ticks))
                .Where(value => value.Threshold <= utc.UtcDateTime.Ticks).OrderByDescending(value => value.Threshold).FirstOrDefault();
                var offset = applicable.Transition?.To ?? Transitions.OrderBy(t => t.Start).FirstOrDefault()?.From ?? throw Invalid("invalid_event_duration");
                return CheckedLocal(utc.UtcDateTime, offset);
        }

        private static TimeSpan? Offset(string value)
        {
            if (value.Length is not (5 or 7) || value[0] is not ('+' or '-') || value.AsSpan(1).ContainsAnyExceptInRange('0', '9') ||
                !int.TryParse(value.AsSpan(1, 2), out var hours) || !int.TryParse(value.AsSpan(3, 2), out var minutes) ||
                hours > 23 || minutes > 59) return null;
            if (value.Length == 7 && (!int.TryParse(value.AsSpan(5, 2), out var seconds) || seconds > 59)) return null;
            var offset = new TimeSpan(hours, minutes, value.Length == 7 ? int.Parse(value.AsSpan(5, 2), CultureInfo.InvariantCulture) : 0);
            return value[0] == '-' ? -offset : offset;
        }
    }
}
