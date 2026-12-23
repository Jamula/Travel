using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItCalendarFixtureTests
{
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
