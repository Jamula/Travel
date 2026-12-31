using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItCalendarRecurrenceCoverageTests
{
    private static readonly DateTimeOffset Checked = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow("FREQ=SECONDLY;BYSECOND=60", true)]
    [DataRow("FREQ=MINUTELY;BYMINUTE=0", true)]
    [DataRow("FREQ=HOURLY;BYHOUR=23", true)]
    [DataRow("FREQ=WEEKLY;BYDAY=MO,FR;WKST=SU", true)]
    [DataRow("FREQ=MONTHLY;BYDAY=-1FR;BYSETPOS=-1", true)]
    [DataRow("FREQ=YEARLY;BYMONTH=12;BYDAY=5MO", true)]
    [DataRow("FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO", true)]
    [DataRow("FREQ=YEARLY;BYYEARDAY=-366", true)]
    [DataRow("FREQ=DAILY;UNTIL=20270402", true)]
    [DataRow("FREQ=DAILY;BYDAY=1MO", false)]
    [DataRow("FREQ=MONTHLY;BYDAY=6MO", false)]
    [DataRow("FREQ=YEARLY;BYMONTH=1;BYDAY=-6MO", false)]
    [DataRow("FREQ=YEARLY;BYWEEKNO=1;BYDAY=1MO", false)]
    [DataRow("FREQ=WEEKLY;BYMONTHDAY=1", false)]
    [DataRow("FREQ=MONTHLY;BYYEARDAY=1", false)]
    [DataRow("FREQ=DAILY;BYWEEKNO=1", false)]
    [DataRow("FREQ=DAILY;BYSECOND=-1", false)]
    [DataRow("FREQ=DAILY;BYMINUTE=60", false)]
    [DataRow("FREQ=DAILY;BYHOUR=24", false)]
    [DataRow("FREQ=DAILY;BYMONTH=0", false)]
    [DataRow("FREQ=DAILY;BYMONTHDAY=0", false)]
    [DataRow("FREQ=DAILY;BYSETPOS=367", false)]
    [DataRow("FREQ=DAILY;WKST=XX", false)]
    [DataRow("FREQ=DAILY;COUNT=0", false)]
    [DataRow("FREQ=DAILY;INTERVAL=0", false)]
    [DataRow("FREQ=DAILY;COUNT=1;COUNT=2", false)]
    [DataRow("FREQ=DAILY;X-PRIVATE=1", false)]
    [DataRow("FREQ=DAILY;UNTIL=20271301", false)]
    [DataRow("FREQ=DAILY;UNTIL=20270401T090000+0100", false)]
    [DataRow("FREQ=DAILY;", false)]
    [DataRow("COUNT=2", false)]
    public void Parse_Recurrence_rule_partitions_are_validated_without_echoing_content(string rule, bool valid)
    {
        var calendar = Calendar("BEGIN:VEVENT\nUID:recurrence\nDTSTART:20270401T090000Z\nRRULE:" + rule + "\nEND:VEVENT");
        if (valid)
        {
            var item = TripItCalendarParser.Parse(calendar, Checked).Items.Single();
            Assert.AreEqual(rule, item.RecurrenceRule);
        }
        else
        {
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(calendar, Checked));
            Assert.AreEqual("invalid_recurrence_rule", error.Code);
            Assert.IsFalse(error.Message.Contains(rule, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Parse_Custom_zone_negative_monthdays_set_positions_and_explicit_dates_resolve()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Positions
            BEGIN:DAYLIGHT
            DTSTART:20270301T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=-1;BYDAY=SU;BYSETPOS=-1
            RDATE:20270501T020000
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20271001T020000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            RRULE:FREQ=YEARLY;BYMONTH=10;BYMONTHDAY=1,2,3,4,5,6,7;BYDAY=SU;BYSETPOS=1
            END:STANDARD
            END:VTIMEZONE
            """;
        var calendar = Calendar(zone + """

            BEGIN:VEVENT
            UID:positions
            DTSTART;TZID=Synthetic/Positions:20270515T090000
            DURATION:PT2H
            END:VEVENT
            BEGIN:VEVENT
            UID:fall
            DTSTART;TZID=Synthetic/Positions:20271005T090000
            END:VEVENT
            """);
        var draft = TripItCalendarParser.Parse(calendar, Checked);
        Assert.AreEqual("2027-05-15T07:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-05-15T09:00:00Z", TripImport.UtcText(draft.Items[0].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-10-05T08:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Parse_Custom_zone_rejects_invalid_observances_and_keeps_unsupported_rules_unresolved()
    {
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Invalid\nBEGIN:STANDARD\nDTSTART:20270101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\n{0}\nEND:STANDARD\nEND:VTIMEZONE";
        foreach (var property in new[] { "RRULE:FREQ=DAILY;COUNT=2", "RRULE:FREQ=YEARLY;BYYEARDAY=1" })
        {
            var content = string.Format(zone, property) + "\nBEGIN:VEVENT\nUID:unsupported\nDTSTART;TZID=Synthetic/Invalid:20270401T090000\nDURATION:PT1H\nEND:VEVENT";
            var draft = TripItCalendarParser.Parse(Calendar(content), Checked);
            Assert.IsNull(draft.Items[0].Time!.StartsAtUtc);
            Assert.IsNull(draft.Items[0].Time!.EndsAtUtc);
            Assert.IsFalse(draft.Items[0].Time!.Floating);
            Assert.Contains("unresolved-timezone", draft.Warnings);
        }
        foreach (var replacement in new[] { ("DTSTART:20270101T000000", "DTSTART:invalid"), ("TZID:Synthetic/Invalid", "TZID:"),
            ("TZOFFSETTO:+0000", "TZOFFSETTO:+1500"), ("TZOFFSETTO:+0000", "TZOFFSETTO:+1459"),
            ("TZOFFSETTO:+0000", "TZOFFSETTO:+0060"), ("{0}", "RDATE:invalid"), ("{0}", "RRULE:FREQ=BAD") })
        {
            var content = string.Format(zone.Replace(replacement.Item1, replacement.Item2), "");
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
                TripItCalendarParser.Parse(Calendar(content), Checked), replacement.Item2);
            Assert.IsTrue(error.Code is "invalid_event_time" or "invalid_recurrence_date" or "invalid_recurrence_rule");
        }
    }

    [TestMethod]
    public void Parse_Malformed_components_properties_and_duration_are_rejected_with_safe_codes()
    {
        var cases = new Dictionary<string, string>
        {
            ["BEGIN:VCALENDAR\nEND:VCALENDAR\nVERSION:2.0"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\nBEGIN:\nEND:VCALENDAR"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nEND:VCALENDAR"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\nVERSION:2.0\nEND:VCALENDAR\nBEGIN:VCALENDAR\nEND:VCALENDAR"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\n FOLDED\nEND:VCALENDAR"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:private\nDTSTART:20270401T090000Z\nDURATION:P0D\nEND:VEVENT\nEND:VCALENDAR"] = "invalid_event_duration",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:private\nDTSTART;VALUE=DATE:20270401\nDURATION:PT1H\nEND:VEVENT\nEND:VCALENDAR"] = "invalid_event_duration",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:private\nDTSTART;VALUE=DATE:20270401\nDTEND:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR"] = "inconsistent_event_time",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:private\nDTSTART:20270401T090000Z\nSTATUS:UNKNOWN\nX-PRIVATE;P=\"unterminated:value\nEND:VEVENT\nEND:VCALENDAR"] = "malformed_calendar",
            ["BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:private\nDTSTART:20270401T090000Z\nX-PRIVATE;P=1;P=2:value\nEND:VEVENT\nEND:VCALENDAR"] = "malformed_calendar"
        };
        foreach (var (content, expected) in cases)
        {
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(content, Checked));
            Assert.AreEqual(expected, error.Code);
            Assert.IsFalse(error.Message.Contains("private", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Parse_Calendar_limits_duplicate_keys_and_nested_components_fail_safely()
    {
        var eventText = "BEGIN:VEVENT\nUID:duplicate\nDTSTART:20270401T090000Z\nEND:VEVENT";
        var duplicates = TripItCalendarParser.Parse(Calendar(string.Join("\n", Enumerable.Repeat(eventText, 3))), Checked);
        Assert.HasCount(3, duplicates.Items);
        Assert.HasCount(1, duplicates.Duplicates!);
        Assert.AreEqual(duplicates.Items[0].Key, duplicates.Duplicates![0].Key);
        var tooMany = Calendar(string.Join("\n", Enumerable.Range(0, 1001).Select(index => eventText.Replace("duplicate", "event-" + index))));
        var limit = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(tooMany, Checked));
        Assert.AreEqual("calendar_too_large", limit.Code);
        var large = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(new string('x', TripItCalendarParser.MaximumBytes + 1), Checked));
        Assert.AreEqual("calendar_too_large", large.Code);
        var nested = string.Join("\n", Enumerable.Range(0, 13).Select(index => "BEGIN:X-LEVEL" + index)) + "\n" +
            string.Join("\n", Enumerable.Range(0, 13).Reverse().Select(index => "END:X-LEVEL" + index));
        var depth = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(nested), Checked));
        Assert.AreEqual("malformed_calendar", depth.Code);
    }

    [TestMethod]
    public void Parse_Event_fallback_fields_status_and_recurrence_shapes_are_preserved()
    {
        var calendar = Calendar("""
            BEGIN:VEVENT
            UID:fallback
            DTSTART:20270401T090000Z
            X-TRIPIT-SEGMENT-TYPE:ground-transport
            SUMMARY:Hotel
            STATUS:TENTATIVE
            DESCRIPTION:Private\q\,text\;
            RDATE;VALUE=PERIOD:20270402T090000/PT1H,20270403T090000/20270403T100000
            EXDATE;VALUE=DATE:20270404
            END:VEVENT
            BEGIN:VEVENT
            UID:unknown
            DTSTART:20270401T090000Z
            X-TRIPIT-EVENT-TYPE:private
            STATUS:private
            END:VEVENT
            """);
        var draft = TripItCalendarParser.Parse(calendar, Checked);
        var first = draft.Items[0];
        Assert.AreEqual(ImportItemKind.GroundTransport, first.Kind);
        Assert.AreEqual(ImportFieldStatus.Suggested, first.Status.Status);
        Assert.AreEqual("tentative", first.Status.Value);
        Assert.AreEqual(@"Private\q,text;", first.Description.Value);
        Assert.AreEqual("20270404", first.ExcludedDates![0]);
        Assert.HasCount(3, first.RecurrenceDateDetails!);
        Assert.AreEqual("private", draft.Items[1].UnknownValues!["X-TRIPIT-EVENT-TYPE"][0]);
        Assert.AreEqual("private", draft.Items[1].UnknownValues!["STATUS"][0]);
        Assert.Contains("unknown-event-status", draft.Warnings);
        foreach (var property in new[] { "RDATE;VALUE=PERIOD:20270401T090000/P0D", "RDATE;VALUE=PERIOD:20270401T090000/P9999999999D",
            "RDATE;VALUE=PERIOD:20270401T090000/PT9999999999H", "EXDATE;VALUE=DATE-TIME:20270401", "EXDATE;VALUE=DATE:20270401T090000Z" })
        {
            var content = "BEGIN:VEVENT\nUID:invalid\nDTSTART:20270401T090000Z\n" + property + "\nEND:VEVENT";
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(content), Checked), property);
            Assert.IsTrue(error.Code is "invalid_recurrence_date" or "invalid_event_time");
        }
    }

    private static string Calendar(string content) => "BEGIN:VCALENDAR\nVERSION:2.0\n" + content + "\nEND:VCALENDAR";
}
