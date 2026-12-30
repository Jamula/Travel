using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItCalendarFixtureTests
{
    private static readonly DateTimeOffset Checked = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Published_fixtures_parse_into_explicit_temporal_recurrence_and_cancellation_evidence()
    {
        var checkedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        static ImportDraft Parse(string name, DateTimeOffset checkedAt, IReadOnlySet<string>? known = null) =>
            TripItCalendarParser.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", $"tripit-style-{name}.ics")), checkedAt, known);

        var mixed = Parse("mixed", checkedAt);
        Assert.AreEqual(4, mixed.Items.Count);
        Assert.AreEqual(ImportSourceType.TripItCalendar, mixed.Source.Type);
        Assert.AreEqual(checkedAt, mixed.Source.CheckedAt);
        Assert.IsNull(mixed.CalendarTimeZone);
        CollectionAssert.AreEqual(new[] { ImportItemKind.Flight, ImportItemKind.Lodging, ImportItemKind.Unknown, ImportItemKind.Unknown },
            mixed.Items.Select(item => item.Kind).ToArray());
        Assert.AreEqual("2027-04-02T09:30:00Z", TripImport.UtcText(mixed.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T07:00:00Z", TripImport.UtcText(mixed.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-04T03:00:00Z", TripImport.UtcText(mixed.Items[1].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("Asia/Singapore", mixed.Items[1].Time!.TimeZone);
        Assert.IsTrue(mixed.Items[2].Time!.AllDay);
        Assert.AreEqual("2027-04-03", mixed.Items[2].Time!.LocalDate);
        Assert.AreEqual("2027-04-04", mixed.Items[2].Time!.LocalEnd);
        Assert.IsNull(mixed.Items[2].Time!.StartsAtUtc);
        Assert.IsNull(mixed.Items[2].Time!.EndsAtUtc);
        Assert.IsTrue(mixed.Items[3].Time!.Floating);
        Assert.IsNull(mixed.Items[3].Time!.TimeZone);
        Assert.IsNull(mixed.Items[3].Time!.StartsAtUtc);
        CollectionAssert.Contains(mixed.Warnings.ToArray(), "calendar-booking-details-may-be-missing");
        CollectionAssert.Contains(mixed.Warnings.ToArray(), "unknown-event-type");
        Assert.AreEqual("opaque-field", mixed.Items[0].UnknownValues!["X-TRAVEL-SYNTHETIC-EXTRA"][0]);

        var boundaries = Parse("date-boundaries", checkedAt);
        Assert.AreEqual(4, boundaries.Items.Count);
        Assert.AreEqual("2027-03-14T06:30:00Z", TripImport.UtcText(boundaries.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(boundaries.Items[0].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T05:30:00Z", TripImport.UtcText(boundaries.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T07:30:00Z", TripImport.UtcText(boundaries.Items[1].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T16:15:00Z", TripImport.UtcText(boundaries.Items[2].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-03", boundaries.Items[2].Time!.LocalStart![..10]);
        Assert.IsNull(boundaries.Items[3].Time!.StartsAtUtc);
        Assert.IsTrue(boundaries.Items[3].Time!.Floating);

        var recurrence = Parse("recurrence", checkedAt);
        Assert.AreEqual(2, recurrence.Items.Count);
        var master = recurrence.Items[0];
        var moved = recurrence.Items[1];
        Assert.AreEqual(master.Reference.Value, moved.Reference.Value);
        Assert.AreNotEqual(master.Key, moved.Key);
        Assert.AreEqual("FREQ=DAILY;COUNT=3", master.RecurrenceRule);
        CollectionAssert.AreEqual(new[] { "20270406T090000" }, master.ExcludedDates!.ToArray());
        CollectionAssert.AreEqual(new[] { "20270408T090000" }, master.RecurrenceDates!.ToArray());
        Assert.AreEqual("20270407T090000", moved.RecurrenceId);
        Assert.AreEqual("America/New_York", moved.RecurrenceTimeZone);
        Assert.AreEqual("2027-04-07T15:00:00Z", TripImport.UtcText(moved.Time!.StartsAtUtc!.Value));

        var cancellation = Parse("cancellation", checkedAt, new HashSet<string> { mixed.Items[0].Key, moved.Key });
        Assert.AreEqual(2, cancellation.Items.Count);
        CollectionAssert.AreEqual(new[] { mixed.Items[0].Key, moved.Key }, cancellation.KnownDuplicates!.ToArray());
        Assert.IsTrue(cancellation.Items.All(item => item.Cancelled && item.Time is null && item.Status.Status == ImportFieldStatus.Cancelled));
        Assert.AreEqual(moved.RecurrenceId, cancellation.Items[1].RecurrenceId);
        Assert.AreEqual(3, cancellation.Items[1].Sequence);
        Assert.AreEqual(0, cancellation.Duplicates!.Count);
    }

    [TestMethod]
    public void Calendars_use_crlf_unfolded_content_and_synthetic_provenance()
    {
        foreach (var name in new[] { "mixed", "date-boundaries", "recurrence", "cancellation" })
        {
            var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", $"tripit-style-{name}.ics"));
            var text = Encoding.ASCII.GetString(raw);
            StringAssert.EndsWith(text, "\r\n", name);
            Assert.IsFalse(text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n'), name);
            Assert.IsFalse(text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\r'), name);
            var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual("BEGIN:VCALENDAR", lines[0], name);
            Assert.AreEqual("END:VCALENDAR", lines[^1], name);
            Assert.IsTrue(lines.All(line => Encoding.ASCII.GetByteCount(line) <= 75), name);
            var calendar = Calendar(name);
            Assert.AreEqual("2.0", Field(calendar, "VERSION"), name);
            Assert.AreEqual("-//Jamula Travel//Synthetic TripIt-style fixture//EN", Field(calendar, "PRODID"), name);
            Assert.AreEqual("GREGORIAN", Field(calendar, "CALSCALE"), name);
            Assert.AreEqual(name == "cancellation" ? "CANCEL" : "PUBLISH", Field(calendar, "METHOD"), name);
            foreach (var evt in Events(calendar))
            {
                StringAssert.EndsWith(Field(evt, "UID")!, "@fixtures.travel.invalid", name);
                Assert.AreEqual("20261222T" + (name == "cancellation" ? "010000Z" : "000000Z"), Field(evt, "DTSTAMP"), name);
                Assert.AreEqual("mailto:calendar@fixtures.travel.invalid", Field(evt, "ORGANIZER"), name);
            }
        }
    }

    [TestMethod]
    public void Mixed_fixture_distinguishes_utc_named_zone_all_day_and_floating_events()
    {
        var calendar = Calendar("mixed");
        Assert.AreEqual("Synthetic itinerary", Field(calendar, "X-WR-CALNAME"));
        var timeZone = Component(calendar, "VTIMEZONE").Single();
        Assert.AreEqual("Asia/Singapore", Field(timeZone, "TZID"));
        var standard = Component(timeZone, "STANDARD").Single();
        Assert.AreEqual("+0800", Field(standard, "TZOFFSETFROM"));
        Assert.AreEqual("+0800", Field(standard, "TZOFFSETTO"));
        var events = Events(calendar);
        CollectionAssert.AreEqual(new[]
        {
            "synthetic-flight@fixtures.travel.invalid", "synthetic-lodging@fixtures.travel.invalid",
            "synthetic-all-day@fixtures.travel.invalid", "synthetic-minimal@fixtures.travel.invalid"
        }, events.Select(evt => Field(evt, "UID")).ToArray());
        var flight = events[0];
        Assert.AreEqual("20270402T093000Z", Field(flight, "DTSTART"));
        Assert.AreEqual("20270402T123000Z", Field(flight, "DTEND"));
        Assert.AreEqual("Synthetic flight: AAA to BBB", Field(flight, "SUMMARY"));
        Assert.AreEqual("AAA to BBB", Field(flight, "LOCATION"));
        Assert.AreEqual("CONFIRMED", Field(flight, "STATUS"));
        Assert.AreEqual("1", Field(flight, "SEQUENCE"));
        Assert.AreEqual("opaque-field", Field(flight, "X-TRAVEL-SYNTHETIC-EXTRA"));
        var lodging = events[1];
        Assert.AreEqual("20270402T150000", Field(lodging, "DTSTART;TZID=Asia/Singapore"));
        Assert.AreEqual("20270404T110000", Field(lodging, "DTEND;TZID=Asia/Singapore"));
        Assert.AreEqual("Synthetic lodging", Field(lodging, "SUMMARY"));
        Assert.IsNull(Field(lodging, "STATUS"));
        var allDay = events[2];
        Assert.AreEqual("20270403", Field(allDay, "DTSTART;VALUE=DATE"));
        Assert.AreEqual("20270404", Field(allDay, "DTEND;VALUE=DATE"));
        Assert.IsNull(Field(allDay, "DTSTART"));
        Assert.IsNull(Field(allDay, "DTSTART;TZID=Asia/Singapore"));
        var minimal = events[3];
        Assert.AreEqual("20270404T090000", Field(minimal, "DTSTART"));
        Assert.AreEqual("20270404T100000", Field(minimal, "DTEND"));
        CollectionAssert.AreEqual(new[] { "UID", "DTSTAMP", "ORGANIZER", "DTSTART", "DTEND", "SUMMARY" },
            minimal.Select(line => line[..line.IndexOf(':')]).ToArray());
    }

    [TestMethod]
    public void Mixed_fixture_preserves_folded_text_and_escaped_punctuation()
    {
        var calendar = Calendar("mixed");
        var flight = Events(calendar)[0];
        Assert.AreEqual("This synthetic description is deliberately folded to exercise" +
            " a continuation with escaped punctuation\\, a semicolon\\; and a newline\\n followed by a final line.",
            Field(flight, "DESCRIPTION"));
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", "tripit-style-mixed.ics"));
        StringAssert.Contains(raw, "exercise\r\n  a continuation");
        StringAssert.Contains(raw, "punctuation\\, a semicolon\\; and a newline\\n");
    }

    [TestMethod]
    public void Date_boundaries_pin_embedded_dst_rules_midnight_and_unzoned_time()
    {
        var calendar = Calendar("date-boundaries");
        var timeZones = Component(calendar, "VTIMEZONE");
        Assert.HasCount(2, timeZones);
        var timeZone = timeZones.Single(zone => Field(zone, "TZID") == "America/New_York");
        Assert.AreEqual("America/New_York", Field(timeZone, "TZID"));
        var daylight = Component(timeZone, "DAYLIGHT").Single();
        Assert.AreEqual("20260308T020000", Field(daylight, "DTSTART"));
        Assert.AreEqual("-0500", Field(daylight, "TZOFFSETFROM"));
        Assert.AreEqual("-0400", Field(daylight, "TZOFFSETTO"));
        Assert.AreEqual("FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", Field(daylight, "RRULE"));
        var standard = Component(timeZone, "STANDARD").Single();
        Assert.AreEqual("20261101T020000", Field(standard, "DTSTART"));
        Assert.AreEqual("-0400", Field(standard, "TZOFFSETFROM"));
        Assert.AreEqual("-0500", Field(standard, "TZOFFSETTO"));
        Assert.AreEqual("FREQ=YEARLY;BYMONTH=11;BYDAY=1SU", Field(standard, "RRULE"));
        var singapore = timeZones.Single(zone => Field(zone, "TZID") == "Asia/Singapore");
        var singaporeStandard = Component(singapore, "STANDARD").Single();
        Assert.AreEqual("+0800", Field(singaporeStandard, "TZOFFSETFROM"));
        Assert.AreEqual("+0800", Field(singaporeStandard, "TZOFFSETTO"));
        var events = Events(calendar);
        Assert.AreEqual("20270314T013000", Field(events[0], "DTSTART;TZID=America/New_York"));
        Assert.AreEqual("20270314T033000", Field(events[0], "DTEND;TZID=America/New_York"));
        Assert.AreEqual("20271107T013000", Field(events[1], "DTSTART;TZID=America/New_York"));
        Assert.AreEqual("20271107T023000", Field(events[1], "DTEND;TZID=America/New_York"));
        Assert.AreEqual("20270403T001500", Field(events[2], "DTSTART;TZID=Asia/Singapore"));
        Assert.AreEqual("20270403T011500", Field(events[2], "DTEND;TZID=Asia/Singapore"));
        Assert.AreEqual("20270404T090000", Field(events[3], "DTSTART"));
        Assert.AreEqual("20270404T100000", Field(events[3], "DTEND"));
        Assert.IsNull(Field(events[3], "DTSTART;TZID=America/New_York"));
        Assert.IsNull(Field(events[3], "DTSTART;TZID=Asia/Singapore"));
    }

    [TestMethod]
    public void Recurrence_fixture_links_a_moved_occurrence_and_pins_exclusion_and_extra_date()
    {
        var calendar = Calendar("recurrence");
        Assert.AreEqual("America/New_York", Field(Component(calendar, "VTIMEZONE").Single(), "TZID"));
        var events = Events(calendar);
        Assert.HasCount(2, events);
        var master = events[0];
        var moved = events[1];
        Assert.AreEqual("synthetic-recurring@fixtures.travel.invalid", Field(master, "UID"));
        Assert.AreEqual(Field(master, "UID"), Field(moved, "UID"));
        Assert.AreEqual("20270405T090000", Field(master, "DTSTART;TZID=America/New_York"));
        Assert.AreEqual("20270405T100000", Field(master, "DTEND;TZID=America/New_York"));
        Assert.AreEqual("FREQ=DAILY;COUNT=3", Field(master, "RRULE"));
        Assert.AreEqual("20270406T090000", Field(master, "EXDATE;TZID=America/New_York"));
        Assert.AreEqual("20270408T090000", Field(master, "RDATE;TZID=America/New_York"));
        Assert.AreEqual("1", Field(master, "SEQUENCE"));
        Assert.AreEqual("20270407T090000", Field(moved, "RECURRENCE-ID;TZID=America/New_York"));
        Assert.AreEqual("20270407T110000", Field(moved, "DTSTART;TZID=America/New_York"));
        Assert.AreEqual("20270407T120000", Field(moved, "DTEND;TZID=America/New_York"));
        Assert.AreEqual("2", Field(moved, "SEQUENCE"));
        Assert.IsNull(Field(moved, "RRULE"));
    }

    [TestMethod]
    public void Cancellation_fixture_references_mixed_and_recurring_uids_without_start_or_end()
    {
        var calendar = Calendar("cancellation");
        Assert.AreEqual("America/New_York", Field(Component(calendar, "VTIMEZONE").Single(), "TZID"));
        var events = Events(calendar);
        Assert.HasCount(2, events);
        Assert.AreEqual("CANCEL", Field(calendar, "METHOD"));
        var flight = Events(Calendar("mixed"))[0];
        var recurring = Events(Calendar("recurrence"))[0];
        Assert.AreEqual(Field(flight, "UID"), Field(events[0], "UID"));
        Assert.AreEqual(Field(recurring, "UID"), Field(events[1], "UID"));
        Assert.AreEqual("20270407T090000", Field(events[1], "RECURRENCE-ID;TZID=America/New_York"));
        Assert.AreEqual("2", Field(events[0], "SEQUENCE"));
        Assert.AreEqual("3", Field(events[1], "SEQUENCE"));
        foreach (var evt in events)
        {
            Assert.AreEqual("CANCELLED", Field(evt, "STATUS"));
            Assert.IsNull(Field(evt, "DTSTART"));
            Assert.IsNull(Field(evt, "DTEND"));
        }
    }

    [TestMethod]
    public void Mixed_fixture_parses_supported_fields_and_keeps_booking_details_unverified()
    {
        var draft = Parse("mixed");
        Assert.AreEqual(ImportSourceType.TripItCalendar, draft.Source.Type);
        Assert.AreEqual("tripit-calendar", draft.Source.Reference);
        Assert.AreEqual(Checked, draft.Source.CheckedAt);
        Assert.IsNull(draft.CalendarTimeZone);
        Assert.HasCount(4, draft.Items);
        Assert.IsEmpty(draft.Duplicates!);
        CollectionAssert.Contains(draft.Warnings.ToArray(), "calendar-snapshot-one-time");
        CollectionAssert.Contains(draft.Warnings.ToArray(), "calendar-booking-details-may-be-missing");
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unknown-event-type");
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unknown-event-fields");
        var flight = draft.Items[0];
        Assert.AreEqual(ImportItemKind.Flight, flight.Kind);
        Assert.AreEqual("Synthetic flight: AAA to BBB", flight.Title.Value);
        Assert.AreEqual("AAA to BBB", flight.Location.Value);
        Assert.AreEqual("This synthetic description is deliberately folded to exercise" +
            " a continuation with escaped punctuation, a semicolon; and a newline\n followed by a final line.", flight.Description.Value);
        Assert.AreEqual("confirmed", flight.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Suggested, flight.Status.Status);
        Assert.AreEqual("2027-04-02T09:30:00Z", TripImport.UtcText(flight.Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T12:30:00Z", TripImport.UtcText(flight.Time.EndsAtUtc!.Value));
        Assert.AreEqual(1, flight.Sequence);
        CollectionAssert.Contains(flight.UnknownFields.ToArray(), "X-TRAVEL-SYNTHETIC-EXTRA");
        Assert.AreEqual("opaque-field", flight.UnknownValues!["X-TRAVEL-SYNTHETIC-EXTRA"][0]);
        var lodging = draft.Items[1];
        Assert.AreEqual(ImportItemKind.Lodging, lodging.Kind);
        Assert.AreEqual("Asia/Singapore", lodging.Time!.TimeZone);
        Assert.AreEqual("2027-04-02T07:00:00Z", TripImport.UtcText(lodging.Time.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-04T03:00:00Z", TripImport.UtcText(lodging.Time.EndsAtUtc!.Value));
        Assert.IsNull(lodging.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Unverified, lodging.Status.Status);
        Assert.AreEqual("Synthetic stay without booking details.", lodging.Description.Value);
        var allDay = draft.Items[2];
        Assert.AreEqual(ImportItemKind.Unknown, allDay.Kind);
        Assert.IsTrue(allDay.Time!.AllDay);
        Assert.AreEqual("2027-04-03", allDay.Time.LocalDate);
        Assert.AreEqual("2027-04-04", allDay.Time.LocalEnd);
        Assert.IsNull(allDay.Time.StartsAtUtc);
        Assert.IsNull(allDay.Time.EndsAtUtc);
        var minimal = draft.Items[3];
        Assert.AreEqual(ImportItemKind.Unknown, minimal.Kind);
        Assert.IsTrue(minimal.Time!.Floating);
        Assert.IsNull(minimal.Time.TimeZone);
        Assert.IsNull(minimal.Time.StartsAtUtc);
        Assert.IsNull(minimal.Time.EndsAtUtc);
        Assert.AreEqual("2027-04-04T09:00:00", minimal.Time.LocalStart);
        Assert.AreEqual("2027-04-04T10:00:00", minimal.Time.LocalEnd);
        Assert.AreEqual(ImportFieldStatus.Unverified, minimal.Location.Status);
        Assert.AreEqual(ImportFieldStatus.Unverified, minimal.Description.Status);
        CollectionAssert.AreEquivalent(new[] { "DTSTAMP", "ORGANIZER" }, minimal.UnknownFields.ToArray());
        Assert.IsFalse(draft.Warnings.Contains("unresolved-timezone"));
    }

    [TestMethod]
    public void Date_boundaries_fixture_parses_embedded_dst_midnight_and_floating_time()
    {
        var draft = Parse("date-boundaries");
        Assert.HasCount(4, draft.Items);
        var spring = draft.Items[0].Time!;
        Assert.AreEqual("America/New_York", spring.TimeZone);
        Assert.AreEqual("2027-03-14T06:30:00Z", TripImport.UtcText(spring.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(spring.EndsAtUtc!.Value));
        var fall = draft.Items[1].Time!;
        Assert.AreEqual("America/New_York", fall.TimeZone);
        Assert.AreEqual("2027-11-07T05:30:00Z", TripImport.UtcText(fall.StartsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T07:30:00Z", TripImport.UtcText(fall.EndsAtUtc!.Value));
        CollectionAssert.Contains(draft.Warnings.ToArray(), "ambiguous-local-time");
        var midnight = draft.Items[2].Time!;
        Assert.AreEqual("Asia/Singapore", midnight.TimeZone);
        Assert.AreEqual("2027-04-03T00:15:00", midnight.LocalStart);
        Assert.AreEqual("2027-04-02T16:15:00Z", TripImport.UtcText(midnight.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T17:15:00Z", TripImport.UtcText(midnight.EndsAtUtc!.Value));
        var floating = draft.Items[3].Time!;
        Assert.IsTrue(floating.Floating);
        Assert.IsNull(floating.TimeZone);
        Assert.IsNull(floating.StartsAtUtc);
        Assert.IsNull(floating.EndsAtUtc);
        Assert.IsFalse(draft.Warnings.Contains("unresolved-timezone"));
    }

    [TestMethod]
    public void Recurrence_and_cancellation_fixtures_parse_as_distinct_known_candidates()
    {
        var mixed = Parse("mixed");
        var recurrence = Parse("recurrence");
        Assert.HasCount(2, recurrence.Items);
        var master = recurrence.Items[0];
        var moved = recurrence.Items[1];
        Assert.AreEqual(master.Reference.Value, moved.Reference.Value);
        Assert.AreNotEqual(master.Key, moved.Key);
        Assert.AreEqual("FREQ=DAILY;COUNT=3", master.RecurrenceRule);
        Assert.AreEqual("20270406T090000", master.ExcludedDates![0]);
        Assert.AreEqual("20270408T090000", master.RecurrenceDates![0]);
        var dateDetails = master.RecurrenceDateDetails!;
        Assert.AreEqual("America/New_York", dateDetails.Single(detail => detail.Field == "EXDATE").Parameters["TZID"]);
        Assert.AreEqual("America/New_York", dateDetails.Single(detail => detail.Field == "RDATE").Parameters["TZID"]);
        Assert.AreEqual("20270407T090000", moved.RecurrenceId);
        Assert.AreEqual("America/New_York", moved.RecurrenceTimeZone);
        Assert.AreEqual(2, moved.Sequence);
        Assert.AreEqual("2027-04-07T15:00:00Z", TripImport.UtcText(moved.Time!.StartsAtUtc!.Value));
        var cancellation = Parse("cancellation");
        Assert.HasCount(2, cancellation.Items);
        var flight = cancellation.Items[0];
        var occurrence = cancellation.Items[1];
        Assert.AreEqual(mixed.Items[0].Key, flight.Key);
        Assert.AreEqual(moved.Key, occurrence.Key);
        Assert.AreEqual("20270407T090000", occurrence.RecurrenceId);
        Assert.AreEqual("America/New_York", occurrence.RecurrenceTimeZone);
        Assert.AreEqual(2, flight.Sequence);
        Assert.AreEqual(3, occurrence.Sequence);
        foreach (var item in cancellation.Items)
        {
            Assert.IsTrue(item.Cancelled);
            Assert.AreEqual("cancelled", item.Status.Value);
            Assert.AreEqual(ImportFieldStatus.Cancelled, item.Status.Status);
            Assert.IsNull(item.Time);
        }
        var known = Parse("cancellation", new HashSet<string> { mixed.Items[0].Key, moved.Key, master.Key });
        CollectionAssert.AreEquivalent(new[] { flight.Key, occurrence.Key }, known.KnownDuplicates!.ToArray());
        Assert.IsEmpty(known.Duplicates!);
    }

    private static ImportDraft Parse(string name, IReadOnlySet<string>? known = null) =>
        TripItCalendarParser.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", $"tripit-style-{name}.ics")), Checked, known);

    private static string[] Calendar(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", $"tripit-style-{name}.ics");
        var lines = File.ReadAllLines(path);
        var unfolded = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                Assert.IsTrue(unfolded.Count > 0);
                unfolded[^1] += line[1..];
            }
            else unfolded.Add(line);
        }
        return unfolded.ToArray();
    }

    private static List<string[]> Events(string[] lines) => Component(lines, "VEVENT");

    private static List<string[]> Component(string[] lines, string name)
    {
        var result = new List<string[]>();
        var start = "BEGIN:" + name;
        var end = "END:" + name;
        var depth = 0;
        List<string>? current = null;
        foreach (var line in lines)
        {
            if (line == start) { if (depth++ == 0) current = []; continue; }
            if (line == end) { if (--depth == 0) { result.Add(current!.ToArray()); current = null; } continue; }
            if (depth > 0) current!.Add(line);
        }
        Assert.AreEqual(0, depth);
        return result;
    }

    private static string? Field(string[] lines, string name)
    {
        var prefix = name + ":";
        var matches = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        Assert.IsTrue(matches.Length <= 1, name);
        return matches.Length == 0 ? null : matches[0][prefix.Length..];
    }
}
