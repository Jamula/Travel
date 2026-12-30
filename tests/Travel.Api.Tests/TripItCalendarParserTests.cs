using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItCalendarParserTests
{
    private static readonly DateTimeOffset Checked = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void Preserves_zoned_all_day_floating_and_unresolved_times()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            X-WR-TIMEZONE:Asia/Singapore
            BEGIN:VEVENT
            UID:flight
            DTSTART;TZID=Asia/Singapore:20270402T093000
            DTEND;TZID=Asia/Singapore:20270402T120000
            SUMMARY:Flight to Synthetic
            LOCATION:Airport
            STATUS:CONFIRMED
            END:VEVENT
            BEGIN:VEVENT
            UID:all-day
            DTSTART;VALUE=DATE:20270403
            DTEND;VALUE=DATE:20270405
            SUMMARY:Hotel
            END:VEVENT
            BEGIN:VEVENT
            UID:floating
            DTSTART:20270403T090000
            END:VEVENT
            BEGIN:VEVENT
            UID:unresolved
            DTSTART;TZID=Private/Unknown:20270403T090000
            END:VEVENT
            """), Checked);
        Assert.AreEqual(4, draft.Items.Count);
        Assert.AreEqual("Asia/Singapore", draft.CalendarTimeZone);
        Assert.AreEqual(ImportSourceType.TripItCalendar, draft.Source.Type);
        Assert.AreEqual(Checked, draft.Source.CheckedAt);
        var flight = draft.Items[0];
        Assert.AreEqual(ImportItemKind.Flight, flight.Kind);
        Assert.AreEqual("2027-04-02T01:30:00Z", TripImport.UtcText(flight.Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T04:00:00Z", TripImport.UtcText(flight.Time.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-02T09:30:00", flight.Time.LocalStart);
        Assert.AreEqual("Asia/Singapore", flight.Time.TimeZone);
        Assert.AreEqual(ImportFieldStatus.Suggested, flight.Status.Status);
        Assert.AreEqual("confirmed", flight.Status.Value);
        var allDay = draft.Items[1].Time!;
        Assert.IsTrue(allDay.AllDay);
        Assert.AreEqual("2027-04-03", allDay.LocalDate);
        Assert.AreEqual("2027-04-05", allDay.LocalEnd);
        Assert.IsNull(allDay.StartsAtUtc);
        Assert.IsNull(allDay.EndsAtUtc);
        Assert.IsTrue(draft.Items[2].Time!.Floating);
        Assert.IsNull(draft.Items[2].Time!.StartsAtUtc);
        Assert.AreEqual("2027-04-03T09:00:00", draft.Items[3].Time!.LocalStart);
        Assert.AreEqual("Private/Unknown", draft.Items[3].Time!.TimeZone);
        Assert.IsFalse(draft.Items[3].Time!.Floating);
        Assert.IsNull(draft.Items[3].Time!.StartsAtUtc);
        Assert.IsNull(draft.KnownDuplicates);
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unresolved-timezone");
    }

    [TestMethod]
    public void All_day_duration_is_exclusive_and_dst_ambiguity_uses_first_occurrence()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:hotel
            DTSTART;VALUE=DATE:20270402
            DURATION:P2D
            END:VEVENT
            BEGIN:VEVENT
            UID:dst-before
            DTSTART;TZID=America/New_York:20270314T013000
            END:VEVENT
            BEGIN:VEVENT
            UID:dst-gap
            DTSTART;TZID=America/New_York:20270314T023000
            END:VEVENT
            BEGIN:VEVENT
            UID:dst-after
            DTSTART;TZID=America/New_York:20270314T033000
            END:VEVENT
            BEGIN:VEVENT
            UID:dst-fall
            DTSTART;TZID=America/New_York:20271107T013000
            END:VEVENT
            BEGIN:VEVENT
            UID:dst-duration
            DTSTART;TZID=America/New_York:20270313T120000
            DURATION:P1D
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-04-04", draft.Items[0].Time!.LocalEnd);
        Assert.AreEqual("2027-03-14T06:30:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(draft.Items[2].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(draft.Items[3].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T05:30:00Z", TripImport.UtcText(draft.Items[4].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T16:00:00Z", TripImport.UtcText(draft.Items[5].Time!.EndsAtUtc!.Value));
        CollectionAssert.Contains(draft.Warnings.ToArray(), "ambiguous-local-time");
        CollectionAssert.Contains(draft.Warnings.ToArray(), "nonexistent-local-time");
    }

    [TestMethod]
    public void All_day_without_an_end_defaults_to_the_next_exclusive_date()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:leap
            DTSTART;VALUE=DATE:20280229
            END:VEVENT
            BEGIN:VEVENT
            UID:year-end
            DTSTART:20271231
            END:VEVENT
            BEGIN:VEVENT
            UID:timed
            DTSTART:20271231T230000
            END:VEVENT
            """), Checked);
        var leap = draft.Items[0].Time!;
        Assert.AreEqual("2028-02-29", leap.LocalDate);
        Assert.AreEqual("2028-03-01", leap.LocalEnd);
        Assert.AreEqual(ImportFieldStatus.Suggested, leap.LocalEndConfidence);
        Assert.IsNull(leap.StartsAtUtc);
        Assert.IsNull(leap.EndsAtUtc);
        var yearEnd = draft.Items[1].Time!;
        Assert.AreEqual("2028-01-01", yearEnd.LocalEnd);
        Assert.AreEqual(ImportFieldStatus.Suggested, yearEnd.LocalEndConfidence);
        Assert.IsNull(draft.Items[2].Time!.LocalEnd);
        Assert.IsNull(draft.Items[2].Time!.LocalEndConfidence);
        var overflow = Calendar("BEGIN:VEVENT\nUID:overflow\nDTSTART;VALUE=DATE:99991231\nEND:VEVENT");
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(overflow, Checked));
        Assert.AreEqual("invalid_event_time", error.Code);
    }

    [TestMethod]
    public void Unknown_event_type_and_status_preserve_decoded_text()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:unknown
            DTSTART:20270401T090000Z
            X-TRIPIT-TYPE:Unmapped\, kind\; detail\nnext\\line
            STATUS:On\, hold
            END:VEVENT
            """), Checked);
        var item = draft.Items[0];
        Assert.AreEqual(ImportItemKind.Unknown, item.Kind);
        Assert.IsNull(item.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Unverified, item.Status.Status);
        CollectionAssert.AreEqual(new[] { "Unmapped, kind; detail\nnext\\line" }, item.UnknownValues!["X-TRIPIT-TYPE"]);
        CollectionAssert.AreEqual(new[] { "On, hold" }, item.UnknownValues!["STATUS"]);
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unknown-event-type");
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unknown-event-status");
    }

    [TestMethod]
    public void Preserves_recurrence_exceptions_cancellation_duplicate_uids_and_unknown_fields()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:series
            DTSTART:20270401T090000Z
            RRULE:FREQ=DAILY;COUNT=3
            RDATE:20270405T090000Z,20270406T090000Z
            EXDATE:20270404T090000Z
            X-PRIVATE-FIELD:synthetic\,value
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID:20270402T090000Z
            DTSTART:20270402T100000Z
            SEQUENCE:2
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID:20270402T090000Z
            STATUS:CANCELLED
            SEQUENCE:3
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            DTSTART:20270401T090000Z
            END:VEVENT
            """), Checked);
        Assert.AreEqual(4, draft.Items.Count);
        var master = draft.Items[0];
        Assert.AreEqual("FREQ=DAILY;COUNT=3", master.RecurrenceRule);
        CollectionAssert.AreEqual(new[] { "20270405T090000Z", "20270406T090000Z" }, master.RecurrenceDates!.ToArray());
        CollectionAssert.AreEqual(new[] { "20270404T090000Z" }, master.ExcludedDates!.ToArray());
        Assert.AreEqual("synthetic,value", master.UnknownValues!["X-PRIVATE-FIELD"][0]);
        Assert.AreEqual("series", master.Reference.Value);
        Assert.AreEqual("20270402T090000Z", draft.Items[1].RecurrenceId);
        Assert.AreEqual(2, draft.Items[1].Sequence);
        Assert.AreNotEqual(master.Key, draft.Items[1].Key);
        Assert.IsTrue(draft.Items[2].Cancelled);
        Assert.IsNull(draft.Items[2].Time);
        Assert.AreEqual(ImportFieldStatus.Cancelled, draft.Items[2].Status.Status);
        Assert.AreEqual(master.Key, draft.Items[3].Key);
        Assert.AreEqual(2, draft.Duplicates!.Count);
        CollectionAssert.Contains(draft.Duplicates!.Select(d => d.Key).ToArray(), master.Key);
        CollectionAssert.Contains(draft.Duplicates!.Select(d => d.Key).ToArray(), draft.Items[1].Key);
        var known = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:series
            DTSTART:20270401T090000Z
            END:VEVENT
            """), Checked, new HashSet<string> { master.Key });
        CollectionAssert.AreEqual(new[] { master.Key }, known.KnownDuplicates!.ToArray());
        Assert.AreEqual(master.Key, known.Items[0].Key);
    }

    [TestMethod]
    public void Unfolds_text_and_rejects_malformed_documents_without_echoing_private_values()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:folded
            DTSTART:20270401T090000Z
            SUMMARY:First
              second
            DESCRIPTION:Private\, synthetic\; data\nsecond line
            END:VEVENT
            """), Checked);
        Assert.AreEqual("First second", draft.Items[0].Title.Value);
        Assert.AreEqual("Private, synthetic; data\nsecond line", draft.Items[0].Description.Value);
        var failures = new Dictionary<string, string>
        {
            ["broken"] = "malformed_calendar",
            [Calendar("BEGIN:VEVENT\nUID:private-sentinel\nEND:VEVENT")] = "missing_event_start",
            [Calendar("BEGIN:VEVENT\nDTSTART:20270401T090000Z\nEND:VEVENT")] = "missing_event_uid",
            [Calendar("BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270230T090000Z\nEND:VEVENT")] = "invalid_event_time",
            [Calendar("BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nDTEND:20270331T090000Z\nEND:VEVENT")] = "invalid_event_range",
            [Calendar("BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nRRULE:FREQ=BAD\nEND:VEVENT")] = "invalid_recurrence_rule"
        };
        foreach (var failure in failures)
        {
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(failure.Key, Checked));
            Assert.AreEqual(failure.Value, error.Code);
            Assert.IsFalse(error.Message.Contains("private-sentinel", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Calendar_cancellation_and_custom_timezone_keep_explicit_state()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            METHOD:CANCEL
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:STANDARD
            DTSTART:20261101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
            END:STANDARD
            BEGIN:DAYLIGHT
            DTSTART:20270314T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
            END:DAYLIGHT
            END:VTIMEZONE
            BEGIN:VEVENT
            UID:cancelled
            END:VEVENT
            BEGIN:VEVENT
            UID:custom
            DTSTART;TZID=Synthetic/Zone:20270701T090000
            END:VEVENT
            BEGIN:VEVENT
            UID:custom-winter
            DTSTART;TZID=Synthetic/Zone:20271201T090000
            END:VEVENT
            """), Checked);
        Assert.IsTrue(draft.Items[0].Cancelled);
        Assert.IsTrue(draft.Items[1].Cancelled);
        Assert.AreEqual("2027-07-01T13:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-12-01T14:00:00Z", TripImport.UtcText(draft.Items[2].Time!.StartsAtUtc!.Value));
        Assert.IsFalse(draft.Warnings.Contains("unresolved-timezone"));
    }

    [TestMethod]
    public void Embedded_zones_override_host_and_duration_keeps_wall_and_utc_consistent()
    {
        var fixedZone = """
            BEGIN:VTIMEZONE
            TZID:America/New_York
            BEGIN:STANDARD
            DTSTART:20260101T000000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(fixedZone + """

            BEGIN:VEVENT
            UID:fixed
            DTSTART;TZID=America/New_York:20270701T090000
            DURATION:P1D
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-07-01T14:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-07-02T14:00:00Z", TripImport.UtcText(draft.Items[0].Time!.EndsAtUtc!.Value));
        var dst = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:dst
            DTSTART;TZID=America/New_York:20270314T013000
            DURATION:PT2H
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-03-14T08:30:00Z", TripImport.UtcText(dst.Items[0].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T04:30:00", dst.Items[0].Time!.LocalEnd);
        var elapsed = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:elapsed
            DTSTART;TZID=America/New_York:20270313T120000
            DURATION:PT24H
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-03-14T17:00:00Z", TripImport.UtcText(elapsed.Items[0].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T13:00:00", elapsed.Items[0].Time!.LocalEnd);
    }

    [TestMethod]
    public void Embedded_timezone_duration_across_dst_preserves_elapsed_time()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Elapsed
            BEGIN:DAYLIGHT
            DTSTART:20270314T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20271107T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:spring-day
            DTSTART;TZID=Synthetic/Elapsed:20270313T120000
            DURATION:P1D
            END:VEVENT
            BEGIN:VEVENT
            UID:spring-hours
            DTSTART;TZID=Synthetic/Elapsed:20270313T120000
            DURATION:PT24H
            END:VEVENT
            BEGIN:VEVENT
            UID:fall-day
            DTSTART;TZID=Synthetic/Elapsed:20271106T120000
            DURATION:P1D
            END:VEVENT
            BEGIN:VEVENT
            UID:fall-hours
            DTSTART;TZID=Synthetic/Elapsed:20271106T120000
            DURATION:PT24H
            END:VEVENT
            """), Checked);

        var springDay = draft.Items[0].Time!;
        var springHours = draft.Items[1].Time!;
        Assert.AreEqual("2027-03-13T17:00:00Z", TripImport.UtcText(springDay.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T17:00:00Z", TripImport.UtcText(springDay.EndsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T13:00:00", springDay.LocalEnd);
        Assert.AreEqual(springDay.EndsAtUtc, springHours.EndsAtUtc);
        Assert.AreEqual(springDay.LocalEnd, springHours.LocalEnd);
        var fallDay = draft.Items[2].Time!;
        var fallHours = draft.Items[3].Time!;
        Assert.AreEqual("2027-11-06T16:00:00Z", TripImport.UtcText(fallDay.StartsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T16:00:00Z", TripImport.UtcText(fallDay.EndsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T11:00:00", fallDay.LocalEnd);
        Assert.AreEqual(fallDay.EndsAtUtc, fallHours.EndsAtUtc);
        Assert.AreEqual(fallDay.LocalEnd, fallHours.LocalEnd);
    }

    [TestMethod]
    public void Recurrence_dates_and_rules_are_validated_and_parameters_are_preserved()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:recurrence
            DTSTART;VALUE=date:20270403
            RDATE;TZID=Asia/Singapore:20270403T090000
            RDATE;TZID=Asia/Tokyo:20270404T090000
            EXDATE:20270405T090000Z
            DTSTAMP:20270401T090000Z
            ATTENDEE;CN="Synthetic; Guest":mailto:guest@example.invalid
            END:VEVENT
            """), Checked);
        var item = draft.Items[0];
        Assert.AreEqual("Asia/Singapore", item.RecurrenceDateDetails![0].Parameters["TZID"]);
        Assert.AreEqual("Asia/Tokyo", item.RecurrenceDateDetails![1].Parameters["TZID"]);
        Assert.AreEqual("20270401T090000Z", item.UnknownValues!["DTSTAMP"][0]);
        Assert.AreEqual("mailto:guest@example.invalid", item.UnknownValues!["ATTENDEE"][0]);
        var invalid = new[] { "EXDATE:20270230T090000Z", "RDATE;VALUE=PERIOD:20270405T090000Z/20270404T090000Z",
            "RRULE:FREQ=DAILY;BYHOUR=99", "RRULE:FREQ=MONTHLY;BYDAY=99MO", "RRULE:FREQ=DAILY;UNTIL=20270230T090000Z", "RRULE:FREQ=DAILY;COUNT=2;UNTIL=20270405T090000Z",
            "RECURRENCE-ID:" };
        foreach (var property in invalid)
        {
            var content = "BEGIN:VEVENT\nUID:invalid\nDTSTART:20270401T090000Z\n" + property + "\nEND:VEVENT";
            Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(content), Checked), property);
        }
    }

    [TestMethod]
    public void Recurrence_periods_require_explicit_types_and_preserve_source_values()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:periods
            DTSTART:20270401T090000Z
            RDATE;VALUE=PERIOD;TZID=Asia/Singapore:20270405T090000/20270405T100000,20270406T090000/PT2H
            RDATE;VALUE=PERIOD:20270407T090000Z/PT1H30M
            RDATE;VALUE=DATE:20270408
            RDATE:20270409T090000Z/20270409T100000Z
            END:VEVENT
            """), Checked);
        var item = draft.Items[0];
        CollectionAssert.AreEqual(new[] { "20270405T090000/20270405T100000", "20270406T090000/PT2H",
            "20270407T090000Z/PT1H30M", "20270408", "20270409T090000Z/20270409T100000Z" }, item.RecurrenceDates!.ToArray());
        Assert.AreEqual("Asia/Singapore", item.RecurrenceDateDetails![0].Parameters["TZID"]);
        Assert.AreEqual("PERIOD", item.RecurrenceDateDetails![2].Parameters["VALUE"]);
        Assert.AreEqual("DATE", item.RecurrenceDateDetails![3].Parameters["VALUE"]);
        Assert.IsFalse(item.RecurrenceDateDetails![4].Parameters.ContainsKey("VALUE"));

        foreach (var property in new[]
        {
            "RDATE;VALUE=DATE-TIME:20270405T090000Z/20270405T100000Z",
            "RDATE;VALUE=PERIOD:20270405T090000Z",
            "RDATE;VALUE=PERIOD:20270405T090000Z/20270405T080000Z",
            "RDATE;VALUE=PERIOD:20270405T090000/20270405T080000",
            "RDATE;VALUE=PERIOD:20270405T090000Z/-PT1H",
            "RDATE;VALUE=PERIOD:20270405T090000Z/PT",
            "RDATE;VALUE=TEXT:20270405T090000Z",
            "RDATE:20270408",
            "EXDATE;VALUE=PERIOD:20270405T090000Z/20270405T100000Z"
        })
        {
            var content = "BEGIN:VEVENT\nUID:invalid\nDTSTART:20270401T090000Z\n" + property + "\nEND:VEVENT";
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(content), Checked), property);
            Assert.AreEqual("invalid_recurrence_date", error.Code, property);
        }
    }

    [TestMethod]
    public void Unsupported_calendar_and_recurrence_fields_fail_without_echoing_content()
    {
        var invalid = new Dictionary<string, string>
        {
            ["VERSION:1.0"] = "unsupported_calendar_version",
            ["BEGIN:VTODO\nEND:VEVENT"] = "malformed_calendar",
            ["BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nDTEND:20270401T100000Z\nDURATION:PT1H\nEND:VEVENT"] = "conflicting_event_end",
            ["BEGIN:VEVENT\nUID:private-sentinel\nSTATUS:CANCELLED\nDTEND:20270401T100000Z\nEND:VEVENT"] = "missing_event_start",
            ["BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nSEQUENCE:-1\nEND:VEVENT"] = "invalid_event_sequence",
            ["BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nSUMMARY:A\nSUMMARY:B\nEND:VEVENT"] = "duplicate_event_property",
            ["BEGIN:VEVENT\nUID:private-sentinel\nDTSTART:20270401T090000Z\nDURATION:PT\nEND:VEVENT"] = "invalid_event_duration",
            ["BEGIN:VEVENT\nUID:private-sentinel\nDTSTART;TZID=Asia/Singapore:20270401T090000Z\nEND:VEVENT"] = "conflicting_event_timezone"
        };
        foreach (var (content, code) in invalid)
        {
            var calendar = code == "unsupported_calendar_version" ? "BEGIN:VCALENDAR\n" + content + "\nEND:VCALENDAR" : Calendar(content);
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(calendar, Checked), content);
            Assert.AreEqual(code, error.Code, content);
            Assert.IsFalse(error.Message.Contains("private-sentinel", StringComparison.Ordinal));
        }
        var duplicateZone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Duplicate\nBEGIN:STANDARD\nDTSTART:20270101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE";
        var duplicate = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
            TripItCalendarParser.Parse(Calendar(duplicateZone + "\n" + duplicateZone), Checked));
        Assert.AreEqual("malformed_calendar", duplicate.Code);
        var unsupported = TripItCalendarParser.Parse(Calendar("BEGIN:VTODO\nEND:VTODO"), Checked);
        CollectionAssert.Contains(unsupported.Warnings.ToArray(), "unsupported-component");
        CollectionAssert.Contains(unsupported.Warnings.ToArray(), "no-events");
    }

    [TestMethod]
    public void Unsupported_classification_remains_unknown_and_empty_known_keys_are_checked()
    {
        var content = Calendar("""
            BEGIN:VEVENT
            UID:unknown
            DTSTART:20270401T090000Z
            SUMMARY:Visit the flight museum
            END:VEVENT
            """);
        var draft = TripItCalendarParser.Parse(content, Checked, new HashSet<string>());
        Assert.AreEqual(ImportItemKind.Unknown, draft.Items[0].Kind);
        Assert.AreEqual(0, draft.KnownDuplicates!.Count);
        CollectionAssert.Contains(draft.Warnings.ToArray(), "unknown-event-type");
    }

    [TestMethod]
    public void Long_folded_properties_and_quoted_parameters_do_not_fail_or_echo_input()
    {
        var payload = string.Join("\n ", Enumerable.Repeat(new string('x', 70), 1000));
        var calendar = Calendar("BEGIN:VEVENT\nUID:folded\nDTSTART:20270401T090000Z\nDESCRIPTION:" + payload +
            "\nATTENDEE;CN=\"Synthetic; Guest\":mailto:guest@example.invalid\nEND:VEVENT");
        var draft = TripItCalendarParser.Parse(calendar, Checked);
        Assert.AreEqual(new string('x', 70000), draft.Items[0].Description.Value);
        Assert.AreEqual("mailto:guest@example.invalid", draft.Items[0].UnknownValues!["ATTENDEE"][0]);
        var invalid = Calendar("BEGIN:VEVENT\nUID:bad\nDTSTART:20270401T090000Z\nATTENDEE;CN=\"\":mailto:guest@example.invalid\nEND:VEVENT");
        Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(invalid, Checked));
    }

    [TestMethod]
    public void Custom_timezone_recurrence_count_default_day_and_invalid_rules_are_explicit()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Count
            BEGIN:DAYLIGHT
            DTSTART:20270314T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;COUNT=1
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20271107T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            """;
        var content = zone + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20280701T090000\nEND:VEVENT";
        var draft = TripItCalendarParser.Parse(Calendar(content), Checked);
        Assert.AreEqual("2028-07-01T14:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        var dayZone = zone.Replace("Synthetic/Count", "Synthetic/Day").Replace("20270314", "20270315").Replace("BYDAY=2SU;COUNT=1", "COUNT=2");
        var dayContent = dayZone + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Day:20280301T090000\nEND:VEVENT";
        var day = TripItCalendarParser.Parse(Calendar(dayContent), Checked);
        Assert.AreEqual("2028-03-01T14:00:00Z", TripImport.UtcText(day.Items[0].Time!.StartsAtUtc!.Value));
        var badZone = zone.Replace("COUNT=1", "FREQ=YEARLY");
        var bad = badZone + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20280701T090000\nEND:VEVENT";
        Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(bad), Checked));
        var badOffset = zone.Replace("-0400", "-040021") + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20280701T090000\nEND:VEVENT";
        Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(badOffset), Checked));
        var badOffsetDigits = zone.Replace("-0400", "-040099") + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20280701T090000\nEND:VEVENT";
        Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(badOffsetDigits), Checked));
        var single = "BEGIN:VTIMEZONE\nTZID:Synthetic/Count\nBEGIN:DAYLIGHT\nDTSTART:20270314T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;COUNT=1\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var future = TripItCalendarParser.Parse(Calendar(single + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20300701T090000\nEND:VEVENT"), Checked);
        Assert.AreEqual("2030-07-01T13:00:00Z", TripImport.UtcText(future.Items[0].Time!.StartsAtUtc!.Value));
        var overlapZone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Overlap\nBEGIN:DAYLIGHT\nDTSTART:20270314T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nEND:DAYLIGHT\nBEGIN:STANDARD\nDTSTART:20271107T020000\nTZOFFSETFROM:-0400\nTZOFFSETTO:-0500\nEND:STANDARD\nEND:VTIMEZONE";
        var overlapDuration = TripItCalendarParser.Parse(Calendar(overlapZone + "\nBEGIN:VEVENT\nUID:overlap\nDTSTART;TZID=Synthetic/Overlap:20271107T003000\nDURATION:PT2H\nEND:VEVENT"), Checked);
        Assert.AreEqual("2027-11-07T06:30:00Z", TripImport.UtcText(overlapDuration.Items[0].Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T01:30:00", overlapDuration.Items[0].Time!.LocalEnd);
        var gap = zone.Replace("COUNT=1", "COUNT=3") + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20270314T023000\nEND:VEVENT";
        var gapDraft = TripItCalendarParser.Parse(Calendar(gap), Checked);
        CollectionAssert.Contains(gapDraft.Warnings.ToArray(), "nonexistent-local-time");
        var overlap = Calendar(zone.Replace("COUNT=1", "COUNT=3") + "\nBEGIN:VEVENT\nUID:custom\nDTSTART;TZID=Synthetic/Count:20271107T013000\nEND:VEVENT");
        var overlapDraft = TripItCalendarParser.Parse(overlap, Checked);
        CollectionAssert.Contains(overlapDraft.Warnings.ToArray(), "ambiguous-local-time");
    }

    [TestMethod]
    public void Custom_timezone_utc_until_includes_the_transition_at_the_cutoff()
    {
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Until\nBEGIN:DAYLIGHT\nDTSTART:20270328T030000\nTZOFFSETFROM:+0200\nTZOFFSETTO:+0300\nEND:DAYLIGHT\nBEGIN:STANDARD\nDTSTART:20271031T030000\nTZOFFSETFROM:+0300\nTZOFFSETTO:+0200\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU;UNTIL=20271031T000000Z\nEND:STANDARD\nEND:VTIMEZONE";
        var draft = TripItCalendarParser.Parse(Calendar(zone + "\nBEGIN:VEVENT\nUID:until\nDTSTART;TZID=Synthetic/Until:20271101T090000\nEND:VEVENT"), Checked);
        Assert.AreEqual("2027-11-01T07:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    private static string Calendar(string content) => "BEGIN:VCALENDAR\nVERSION:2.0\n" + content + "\nEND:VCALENDAR\n";

    [TestMethod]
    public void Custom_timezone_until_and_interval_keep_the_last_historical_transition()
    {
        var daylight = "BEGIN:DAYLIGHT\nDTSTART:20270314T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;UNTIL=20270314T020000\nEND:DAYLIGHT";
        var standard = "BEGIN:STANDARD\nDTSTART:20261101T020000\nTZOFFSETFROM:-0400\nTZOFFSETTO:-0500\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU;UNTIL=20261101T020000\nEND:STANDARD";
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Until\n" + daylight + "\n" + standard + "\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:future\nDTSTART;TZID=Synthetic/Until:20300701T090000\nEND:VEVENT";
        var draft = TripItCalendarParser.Parse(Calendar(zone + "\n" + eventText), Checked);
        Assert.AreEqual("2030-07-01T13:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        var interval = zone.Replace("UNTIL=20270314T020000", "INTERVAL=2").Replace("UNTIL=20261101T020000", "INTERVAL=2");
        var intervalDraft = TripItCalendarParser.Parse(Calendar(interval + "\n" + eventText), Checked);
        Assert.AreEqual("2030-07-01T13:00:00Z", TripImport.UtcText(intervalDraft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Custom_timezone_explicit_dates_survive_until_and_utc_cutoffs_include_next_local_year()
    {
        var daylight = "BEGIN:DAYLIGHT\nDTSTART:20270314T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;UNTIL=20270314T020000\nRDATE:20290401T020000\nEND:DAYLIGHT";
        var standard = "BEGIN:STANDARD\nDTSTART:20261101T020000\nTZOFFSETFROM:-0400\nTZOFFSETTO:-0500\nRRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU;UNTIL=20281105T020000\nEND:STANDARD";
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Explicit\n" + daylight + "\n" + standard + "\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:explicit\nDTSTART;TZID=Synthetic/Explicit:20300701T090000\nEND:VEVENT";
        var draft = TripItCalendarParser.Parse(Calendar(zone + "\n" + eventText), Checked);
        Assert.AreEqual("2030-07-01T13:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));

        var boundary = "BEGIN:VTIMEZONE\nTZID:Synthetic/Boundary\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0400\nTZOFFSETTO:+0300\nEND:STANDARD\nBEGIN:DAYLIGHT\nDTSTART:20270101T020000\nTZOFFSETFROM:+0300\nTZOFFSETTO:+0400\nRRULE:FREQ=YEARLY;BYMONTH=1;BYMONTHDAY=1;UNTIL=20261231T230000Z\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var boundaryEvent = "BEGIN:VEVENT\nUID:boundary\nDTSTART;TZID=Synthetic/Boundary:20300701T090000\nEND:VEVENT";
        var boundaryDraft = TripItCalendarParser.Parse(Calendar(boundary + "\n" + boundaryEvent), Checked);
        Assert.AreEqual("2030-07-01T05:00:00Z", TripImport.UtcText(boundaryDraft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Custom_timezone_interval_targets_the_latest_eligible_year()
    {
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Interval\nBEGIN:DAYLIGHT\nDTSTART:00010301T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;INTERVAL=1\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:interval\nDTSTART;TZID=Synthetic/Interval:99980701T090000\nEND:VEVENT";
        var draft = TripItCalendarParser.Parse(Calendar(zone + "\n" + eventText), Checked);
        Assert.AreEqual("9998-07-01T13:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Custom_timezone_count_expansion_is_bounded_per_calendar()
    {
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Budget\nBEGIN:DAYLIGHT\nDTSTART:00010101T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;COUNT=2147483647;BYMONTH=1,2,3,4,5,6,7,8,9,10,11,12;BYDAY=SU,MO,TU,WE,TH,FR,SA\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:budget\nDTSTART;TZID=Synthetic/Budget:99980701T090000\nEND:VEVENT";
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(zone + "\n" + eventText), Checked));
        Assert.AreEqual("invalid_recurrence_rule", error.Code);
    }

    [TestMethod]
    public void Custom_timezone_zero_result_rules_and_explicit_dates_share_the_budget()
    {
        var months = string.Join(",", Enumerable.Repeat("2", 1000));
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Empty\nBEGIN:DAYLIGHT\nDTSTART:00010101T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRRULE:FREQ=YEARLY;BYMONTH=" + months + ";BYMONTHDAY=30;INTERVAL=1\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:empty\nDTSTART;TZID=Synthetic/Empty:99980701T090000\nEND:VEVENT";
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(zone + "\n" + eventText), Checked));
        Assert.AreEqual("invalid_recurrence_rule", error.Code);

        var dates = string.Join(",", Enumerable.Range(0, 10001).Select(index => new DateTime(2000, 1, 1).AddDays(index).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)));
        var explicitZone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Explicit\nBEGIN:DAYLIGHT\nDTSTART:20000101T020000\nTZOFFSETFROM:-0500\nTZOFFSETTO:-0400\nRDATE:" + dates + "\nEND:DAYLIGHT\nEND:VTIMEZONE";
        var explicitEvent = "BEGIN:VEVENT\nUID:explicit\nDTSTART;TZID=Synthetic/Explicit:20300701T090000\nEND:VEVENT";
        var explicitError = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(explicitZone + "\n" + explicitEvent), Checked));
        Assert.AreEqual("invalid_recurrence_rule", explicitError.Code);
    }

    [TestMethod]
    public void Custom_timezone_dtstart_only_observances_do_not_retain_yearly_results()
    {
        const int observances = 1000;
        const int events = 200;
        var transitions = Enumerable.Range(0, observances).Select(index =>
            "BEGIN:STANDARD\nDTSTART:" + new DateTime(1900, 1, 1).AddDays(index).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture) +
            "\nTZOFFSETFROM:+0100\nTZOFFSETTO:+0200\nEND:STANDARD");
        var items = Enumerable.Range(0, events).Select(index =>
            "BEGIN:VEVENT\nUID:event-" + index + "\nDTSTART;TZID=Synthetic/Fixed:" +
            new DateTime(2000 + index * 3, 1, 1).ToString("yyyyMMdd'T'090000", CultureInfo.InvariantCulture) + "\nEND:VEVENT");
        var content = Calendar("BEGIN:VTIMEZONE\nTZID:Synthetic/Fixed\n" + string.Join("\n", transitions) + "\nEND:VTIMEZONE\n" + string.Join("\n", items));
        Assert.IsTrue(content.Length < TripItCalendarParser.MaximumBytes);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var draft = TripItCalendarParser.Parse(content, Checked);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(events, draft.Items.Count);
        Assert.AreEqual("2000-01-01T07:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2597-01-01T07:00:00Z", TripImport.UtcText(draft.Items[^1].Time!.StartsAtUtc!.Value));
        Assert.IsTrue(allocated < 250_000_000, $"DTSTART-only observances allocated {allocated:N0} bytes.");
    }

    [TestMethod]
    public void Custom_timezone_offsets_reject_signed_hour_or_minute_slices()
    {
        var zone = "BEGIN:VTIMEZONE\nTZID:Synthetic/Offset\nBEGIN:STANDARD\nDTSTART:20270101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE";
        var eventText = "BEGIN:VEVENT\nUID:offset\nDTSTART;TZID=Synthetic/Offset:20270402T090000\nEND:VEVENT";
        foreach (var offset in new[] { "+00-1", "+-100", "-0+00", "+0-00" })
        {
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
                TripItCalendarParser.Parse(Calendar(zone.Replace("+0000", offset) + "\n" + eventText), Checked));
            Assert.AreEqual("invalid_event_time", error.Code);
        }
    }
}
