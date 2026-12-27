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
    public void Unfold_concatenates_many_continuation_lines()
    {
        var continuation = string.Join("\n", Enumerable.Repeat(" x", 3000));
        var draft = TripItCalendarParser.Parse(Calendar("BEGIN:VEVENT\nUID:folded\nDTSTART:20270401T090000Z\nSUMMARY:start\n" +
            continuation + "\nEND:VEVENT"), Checked);

        Assert.AreEqual("start" + new string('x', 3000), draft.Items[0].Title.Value);
    }

    [TestMethod]
    public void ReadProperty_keeps_semicolons_and_colons_inside_quoted_parameters()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VTIMEZONE
            TZID:Synthetic;Zone:East
            BEGIN:STANDARD
            DTSTART:20260101T000000
            TZOFFSETFROM:+0530
            TZOFFSETTO:+0530
            END:STANDARD
            END:VTIMEZONE
            BEGIN:VEVENT
            UID:quoted
            DTSTART;TZID="Synthetic;Zone:East":20270401T090000
            RECURRENCE-ID;RANGE=THISANDFUTURE;X-LABEL="one;two:three":20270401T090000
            ORGANIZER;CN="Example; Inc";ROLE=REQ-PARTICIPANT:mailto:synthetic@example.invalid
            END:VEVENT
            """), Checked);

        var item = draft.Items[0];
        Assert.AreEqual("Synthetic;Zone:East", item.Time!.TimeZone);
        Assert.AreEqual("2027-04-01T03:30:00Z", TripImport.UtcText(item.Time.StartsAtUtc!.Value));
        Assert.AreEqual("THISANDFUTURE", item.RecurrenceRange);
        Assert.AreEqual("mailto:synthetic@example.invalid", item.UnknownValues!["ORGANIZER"][0]);
    }

    [TestMethod]
    [DataRow("FREQ=BAD")]
    [DataRow("FREQ=YEARLY;BYMONTH=13")]
    [DataRow("FREQ=YEARLY;BYDAY=99SU")]
    [DataRow("FREQ=YEARLY;BYSETPOS=0")]
    [DataRow("FREQ=YEARLY;COUNT=2;UNTIL=20270401")]
    [DataRow("FREQ=YEARLY;UNTIL=20270230")]
    [DataRow("FREQ=YEARLY;UNTIL=20270401T250000Z")]
    [DataRow("FREQ=YEARLY;FREQ=MONTHLY")]
    [DataRow("FREQ=YEARLY;PRIVATE-SENTINEL=1")]
    public void Vtimezone_rejects_invalid_rrules_with_sanitized_errors(string rule)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
            TripItCalendarParser.Parse(Calendar(Zone("Synthetic/Zone", rule)), Checked));

        Assert.AreEqual("invalid_recurrence_rule", error.Code);
        Assert.AreEqual("A recurrence rule is invalid.", error.Message);
        Assert.IsFalse(error.Message.Contains("PRIVATE-SENTINEL", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true, "+053001")]
    [DataRow(false, "-043059")]
    [DataRow(true, "+140001")]
    [DataRow(true, "+001932")]
    [DataRow(true, "+1500")]
    public void Vtimezone_marks_nonzero_second_offsets_unresolved_without_rejecting_unused_zones(bool from, string offset)
    {
        var zone = Zone("Synthetic/Zone", from: from ? offset : "+0530", to: from ? "+0530" : offset);
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:utc
            DTSTART:20270401T090000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:unsupported
            DTSTART;TZID=Synthetic/Zone:20270401T090000
            END:VEVENT
            """), Checked);

        Assert.AreEqual("2027-04-01T09:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.IsNull(draft.Items[1].Time!.StartsAtUtc);
        Assert.AreEqual("Synthetic/Zone", draft.Items[1].Time!.TimeZone);
        Assert.Contains("unresolved-timezone", draft.Warnings);
        Assert.IsFalse(draft.Warnings.Any(warning => warning.Contains(offset, StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("+240001")]
    [DataRow("+05 0")]
    [DataRow("+056099")]
    public void Vtimezone_rejects_malformed_offsets_with_sanitized_errors(string offset)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
            TripItCalendarParser.Parse(Calendar(Zone("Synthetic/Zone", from: offset)), Checked));
        Assert.AreEqual("invalid_event_time", error.Code);
        Assert.IsFalse(error.Message.Contains(offset, StringComparison.Ordinal));
    }

    [TestMethod]
    public void Vtimezone_accepts_zero_second_offset_representations()
    {
        var draft = TripItCalendarParser.Parse(Calendar(Zone("Synthetic/Zone", from: "+053000", to: "+053000") + """

            BEGIN:VEVENT
            UID:whole-minutes
            DTSTART;TZID=Synthetic/Zone:20270401T090000
            END:VEVENT
            """), Checked);

        Assert.AreEqual("2027-04-01T03:30:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    [DataRow("RDATE", "20270229")]
    [DataRow("EXDATE", "20270229")]
    [DataRow("RDATE", "20270431")]
    [DataRow("EXDATE", "20270001")]
    [DataRow("RDATE", "20270401T246000Z")]
    [DataRow("EXDATE", "20270401T126060Z")]
    [DataRow("EXDATE", "20270401T090000Z/20270401T100000Z")]
    public void Recurrence_dates_reject_invalid_calendar_values(string field, string value)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            "BEGIN:VEVENT\nUID:dates\nDTSTART:20270401T090000Z\n" + field + ":" + value + "\nEND:VEVENT"), Checked));

        Assert.AreEqual("invalid_recurrence_date", error.Code);
        Assert.IsFalse(error.Message.Contains(value, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("20270401T090000Z/20270401T080000Z")]
    [DataRow("20270401T090000Z/20270401T090000Z")]
    [DataRow("20270401T090000Z/20270401T100000")]
    [DataRow("20270230T090000Z/20270401T100000Z")]
    [DataRow("20270401T090000Z/20270431T100000Z")]
    [DataRow("20270401T090000Z/P0D")]
    [DataRow("20270401T090000Z/PT0S")]
    [DataRow("20270401T090000Z/P1DT")]
    [DataRow("20270401T090000Z/-PT1H")]
    [DataRow("99991231T230000Z/P1D")]
    public void Recurrence_periods_reject_nonpositive_or_invalid_endpoints(string period)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            "BEGIN:VEVENT\nUID:period\nDTSTART:20270401T090000Z\nRDATE:" + period + "\nEND:VEVENT"), Checked));

        Assert.AreEqual("invalid_recurrence_date", error.Code);
    }

    [TestMethod]
    public void Recurrence_periods_preserve_positive_endpoints_and_real_calendar_dates()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:periods
            DTSTART:20270401T090000Z
            RDATE:20280229,20270401T090000Z/20270401T100000Z,20270402T090000/20270402T100000,20270403T090000Z/PT1H,20270404T090000Z/P1DT0H,20270405t090000z
            EXDATE:20280229,20270430T235959Z
            END:VEVENT
            """), Checked);

        var item = draft.Items[0];
        Assert.HasCount(6, item.RecurrenceDates!);
        Assert.AreEqual("20280229", item.RecurrenceDates![0]);
        Assert.AreEqual("20270401T090000Z/20270401T100000Z", item.RecurrenceDates![1]);
        Assert.AreEqual("20270402T090000/20270402T100000", item.RecurrenceDates![2]);
        Assert.AreEqual("20270403T090000Z/PT1H", item.RecurrenceDates![3]);
        Assert.AreEqual("20270404T090000Z/P1DT0H", item.RecurrenceDates![4]);
        Assert.AreEqual("20270405t090000z", item.RecurrenceDates![5]);
        CollectionAssert.AreEqual(new[] { "20280229", "20270430T235959Z" }, item.ExcludedDates!.ToArray());
    }

    [TestMethod]
    [DataRow("FREQ=YEARLY;UNTIL=20270229")]
    [DataRow("FREQ=YEARLY;UNTIL=20270431")]
    [DataRow("FREQ=YEARLY;UNTIL=20270401T250000Z")]
    [DataRow("FREQ=YEARLY;UNTIL=20270401T126060Z")]
    public void Rrule_until_rejects_invalid_calendar_dates(string rule)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            "BEGIN:VEVENT\nUID:rule\nDTSTART:20270401T090000Z\nRRULE:" + rule + "\nEND:VEVENT"), Checked));

        Assert.AreEqual("invalid_recurrence_rule", error.Code);
    }

    [TestMethod]
    public void Rrule_until_preserves_valid_calendar_dates()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:rule-date
            DTSTART:20270401T090000Z
            RRULE:FREQ=YEARLY;UNTIL=20280229
            END:VEVENT
            BEGIN:VEVENT
            UID:rule-time
            DTSTART:20270401T090000Z
            RRULE:FREQ=YEARLY;UNTIL=20280430T235959Z
            END:VEVENT
            """), Checked);

        Assert.AreEqual("FREQ=YEARLY;UNTIL=20280229", draft.Items[0].RecurrenceRule);
        Assert.AreEqual("FREQ=YEARLY;UNTIL=20280430T235959Z", draft.Items[1].RecurrenceRule);
    }

    [TestMethod]
    [DataRow("20270230T020000")]
    [DataRow("20270314T250000")]
    [DataRow("20270314")]
    [DataRow("20270314T020000Z")]
    public void Vtimezone_rejects_invalid_rdate_calendar_values(string date)
    {
        var zone = Zone("Synthetic/Zone").Replace("END:DAYLIGHT", "RDATE:" + date + "\nEND:DAYLIGHT");
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(zone), Checked));

        Assert.AreEqual("invalid_recurrence_date", error.Code);
    }

    [TestMethod]
    public void Vtimezone_retains_valid_rdate_transitions()
    {
        var zone = Zone("Synthetic/Zone").Replace("END:DAYLIGHT", "RDATE:20270315T020000\nEND:DAYLIGHT")
            .Replace("END:VTIMEZONE", """
                BEGIN:STANDARD
                DTSTART:20261101T020000
                TZOFFSETFROM:-0400
                TZOFFSETTO:-0500
                END:STANDARD
                END:VTIMEZONE
                """);
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:before
            DTSTART;TZID=Synthetic/Zone:20270314T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:explicit
            DTSTART;TZID=Synthetic/Zone:20270316T120000
            END:VEVENT
            """), Checked);

        Assert.AreEqual("2027-03-14T17:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-16T16:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Recurrence_periods_accept_large_representable_components_and_reject_unrepresentable_totals()
    {
        var draft = TripItCalendarParser.Parse(Calendar("""
            BEGIN:VEVENT
            UID:period
            DTSTART:20270401T090000Z
            RDATE:20270401T090000Z/PT604800S,20270401T090000Z/PT10080M,20270401T090000Z/PT168H,20270401T090000Z/P365001D,99991231T235958Z/PT1S
            END:VEVENT
            """), Checked);
        Assert.HasCount(5, draft.Items[0].RecurrenceDates!);
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            "BEGIN:VEVENT\nUID:period\nDTSTART:20270401T090000Z\nRDATE:20270401T090000Z/PT999999999999999999999S\nEND:VEVENT"), Checked));
        Assert.AreEqual("invalid_recurrence_date", error.Code);
        error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            "BEGIN:VEVENT\nUID:period\nDTSTART:20270401T090000Z\nRDATE:99991231T235958Z/PT2S\nEND:VEVENT"), Checked));
        Assert.AreEqual("invalid_recurrence_date", error.Code);
    }

    [TestMethod]
    public void Vtimezone_utc_until_is_inclusive_in_the_observance_local_frame()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20260329T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU;UNTIL=20270328T010000Z
            END:DAYLIGHT
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:transition
            DTSTART;TZID=Synthetic/Zone:20270328T020000
            DURATION:PT1H
            END:VEVENT
            BEGIN:VEVENT
            UID:later
            DTSTART;TZID=Synthetic/Zone:20280328T120000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-03-28T00:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-28T03:00:00", draft.Items[0].Time!.LocalEnd);
        Assert.AreEqual("2028-03-28T10:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_year_day_and_week_number_select_actual_dates()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20260331T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYMONTH=3;BYYEARDAY=90
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20261101T020000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            RRULE:FREQ=YEARLY;BYMONTH=11;BYMONTHDAY=1
            END:STANDARD
            END:VTIMEZONE
            BEGIN:VTIMEZONE
            TZID:Synthetic/Week
            BEGIN:DAYLIGHT
            DTSTART:20260330T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYWEEKNO=13;BYDAY=MO
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20261101T020000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            RRULE:FREQ=YEARLY;BYMONTH=11;BYMONTHDAY=1
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:year-before
            DTSTART;TZID=Synthetic/Zone:20280329T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:year-after
            DTSTART;TZID=Synthetic/Zone:20280330T030000
            END:VEVENT
            BEGIN:VEVENT
            UID:week-before
            DTSTART;TZID=Synthetic/Week:20270328T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:week-after
            DTSTART;TZID=Synthetic/Week:20270329T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-03-29T11:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2028-03-30T01:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-28T11:00:00Z", TripImport.UtcText(draft.Items[2].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-29T01:00:00Z", TripImport.UtcText(draft.Items[3].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_week_number_includes_adjacent_year_week_one()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20250101T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO
            END:DAYLIGHT
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:week-one
            DTSTART;TZID=Synthetic/Zone:20251229T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2025-12-29T01:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_count_with_large_interval_terminates()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYMONTH=3;BYDAY=SU;COUNT=3;INTERVAL=2147483647");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:large-interval
            DTSTART;TZID=Synthetic/Zone:20281231T180000
            DURATION:PT2H
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-12-31T20:00:00", draft.Items[0].Time!.LocalEnd);
    }

    [TestMethod]
    public void Vtimezone_supported_rules_remain_valid_and_unsupported_expansion_is_unresolved()
    {
        foreach (var rule in new[] { "FREQ=YEARLY;BYMONTH=3;BYDAY=2SU;BYHOUR=2", "FREQ=MONTHLY;BYMONTHDAY=15" })
        {
            var draft = TripItCalendarParser.Parse(Calendar(Zone("Synthetic/Zone", rule) + """

                BEGIN:VEVENT
                UID:utc
                DTSTART:20270401T090000Z
                END:VEVENT
                BEGIN:VEVENT
                UID:custom
                DTSTART;TZID=Synthetic/Zone:20270401T090000
                END:VEVENT
                """), Checked);
            Assert.AreEqual("2027-04-01T09:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
            Assert.IsNull(draft.Items[1].Time!.StartsAtUtc);
            Assert.Contains("unresolved-timezone", draft.Warnings);
        }
    }

    [TestMethod]
    public void Vtimezone_count_historical_selection_is_independent_of_event_order()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20260315T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;INTERVAL=4;COUNT=3
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20271101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            """;
        var early = "BEGIN:VEVENT\nUID:early\nDTSTART;TZID=Synthetic/Zone:20320316T120000\nEND:VEVENT";
        var late = "BEGIN:VEVENT\nUID:late\nDTSTART;TZID=Synthetic/Zone:20351231T120000\nEND:VEVENT";
        var forward = TripItCalendarParser.Parse(Calendar(zone + "\n" + late + "\n" + early), Checked);
        var backward = TripItCalendarParser.Parse(Calendar(zone + "\n" + early + "\n" + late), Checked);
        Assert.AreEqual("2032-03-16T16:00:00Z", TripImport.UtcText(forward.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2032-03-16T16:00:00Z", TripImport.UtcText(backward.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_sparse_unbounded_rule_searches_before_observation_window()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:STANDARD
            DTSTART:20200101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            BEGIN:DAYLIGHT
            DTSTART:20200101T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;BYYEARDAY=366
            END:DAYLIGHT
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:sparse
            DTSTART;TZID=Synthetic/Zone:20270101T120000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-01-01T16:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_week_year_2025_starts_in_december_2024()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20240101T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO
            END:DAYLIGHT
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:week
            DTSTART;TZID=Synthetic/Zone:20241230T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2024-12-30T01:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_until_includes_adjacent_recurrence_year_and_month()
    {
        foreach (var selector in new[] { "BYWEEKNO=1;BYDAY=MO", "BYMONTH=12;BYWEEKNO=1;BYDAY=MO" })
        {
            var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;" + selector + ";UNTIL=20251229T010000Z", "+0100", "+0200")
                .Replace("20260315", "20240101");
            var draft = TripItCalendarParser.Parse(Calendar(zone + """

                BEGIN:VEVENT
                UID:adjacent
                DTSTART;TZID=Synthetic/Zone:20251229T030000
                END:VEVENT
                """), Checked);
            Assert.AreEqual("2025-12-29T01:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        }
    }

    [TestMethod]
    public void Vtimezone_duplicate_months_and_weekdays_are_bounded()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYMONTH=" + string.Join(',', Enumerable.Repeat("2", 500)) +
            ";BYDAY=" + string.Join(',', Enumerable.Repeat("TU", 950)) + ";COUNT=1000");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:bounded
            DTSTART;TZID=Synthetic/Zone:20270202T090000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-02-02T13:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_historical_january_and_year_day_do_not_leak_into_adjacent_years()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20250101T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYWEEKNO=-1;BYDAY=SU
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20260101T020000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            END:STANDARD
            END:VTIMEZONE
            BEGIN:VTIMEZONE
            TZID:Synthetic/YearDay
            BEGIN:DAYLIGHT
            DTSTART:20240101T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYWEEKNO=1,52;BYYEARDAY=365
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20241101T020000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:historical
            DTSTART;TZID=Synthetic/Zone:20280110T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:year-day
            DTSTART;TZID=Synthetic/YearDay:20241230T120000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-01-10T10:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2024-12-30T11:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_explicit_january_rdate_does_not_hide_later_week_spillover()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Zone
            BEGIN:DAYLIGHT
            DTSTART:20251228T020000
            TZOFFSETFROM:+0100
            TZOFFSETTO:+0200
            RRULE:FREQ=YEARLY;BYMONTH=1,12;BYMONTHDAY=1,2,28;BYWEEKNO=-1;BYDAY=SU
            RDATE:20280101T020000
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20280101T030000
            TZOFFSETFROM:+0200
            TZOFFSETTO:+0100
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:spillover
            DTSTART;TZID=Synthetic/Zone:20280301T120000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-03-01T10:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_unsupported_count_and_unaligned_years_are_bounded()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=MONTHLY;COUNT=1001");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:utc
            DTSTART:20270401T090000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:custom
            DTSTART;TZID=Synthetic/Zone:20270401T090000
            END:VEVENT
            """), Checked);
        Assert.IsNull(draft.Items[1].Time!.StartsAtUtc);
        Assert.Contains("unresolved-timezone", draft.Warnings);
        zone = Zone("Synthetic/Zone", "FREQ=YEARLY;INTERVAL=2147483647");
        var events = string.Join("\n", Enumerable.Range(0, 1000).Select(index =>
            $"BEGIN:VEVENT\nUID:{index}\nDTSTART;TZID=Synthetic/Zone:{4000 + index * 2}0101T120000\nEND:VEVENT"));
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(zone + "\n" + events), Checked));
        Assert.AreEqual("calendar_too_large", error.Code);
    }

    [TestMethod]
    public void Vtimezone_final_week_of_year_9999_is_53_for_tuesday()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYWEEKNO=-1;BYDAY=TU;WKST=TU", "+0100", "+0200")
            .Replace("20260315", "99990101").Replace("END:VTIMEZONE", """
                BEGIN:STANDARD
                DTSTART:99991220T020000
                TZOFFSETFROM:+0200
                TZOFFSETTO:+0100
                END:STANDARD
                END:VTIMEZONE
                """);
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:week-52
            DTSTART;TZID=Synthetic/Zone:99991221T030000
            END:VEVENT
            BEGIN:VEVENT
            UID:week-53
            DTSTART;TZID=Synthetic/Zone:99991228T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("9999-12-21T02:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("9999-12-28T01:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_count_uses_requested_window_and_sparse_unexpired_history()
    {
        var zone = """
            BEGIN:VTIMEZONE
            TZID:Synthetic/Count
            BEGIN:DAYLIGHT
            DTSTART:20260301T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;INTERVAL=4;COUNT=4
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20270101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            BEGIN:VTIMEZONE
            TZID:Synthetic/Sparse
            BEGIN:DAYLIGHT
            DTSTART:20241231T020000
            TZOFFSETFROM:-0500
            TZOFFSETTO:-0400
            RRULE:FREQ=YEARLY;BYYEARDAY=366
            END:DAYLIGHT
            BEGIN:STANDARD
            DTSTART:20250101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            """;
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:late
            DTSTART;TZID=Synthetic/Count:20400701T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:early
            DTSTART;TZID=Synthetic/Count:20330701T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:sparse
            DTSTART;TZID=Synthetic/Sparse:20300101T120000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2040-07-01T16:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2033-07-01T16:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2030-01-01T16:00:00Z", TripImport.UtcText(draft.Items[2].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_year_one_week_number_uses_signed_anchors()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO;WKST=SU", "+0100", "+0200")
            .Replace("20260315", "00010101");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:week
            DTSTART;TZID=Synthetic/Zone:00010103T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("0001-01-03T01:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_repeated_rule_numbers_are_deduplicated_and_value_is_case_insensitive()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYMONTH=" + string.Join(',', Enumerable.Repeat("1", 800)) +
            ";BYMONTHDAY=" + string.Join(',', Enumerable.Repeat("31", 800)) + ";COUNT=1000");
        zone = zone.Replace("END:DAYLIGHT", "RDATE;VALUE=date-time:20270315T020000\nEND:DAYLIGHT");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:case
            DTSTART;TZID=Synthetic/Zone:20270315T030000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-03-15T07:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    [DataRow("99991231T230000", "PT2H")]
    [DataRow("99991231T220000", "PT3H")]
    public void Zoned_maximum_date_rejects_local_duration_overflow(string start, string duration)
    {
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(
            $"BEGIN:VEVENT\nUID:maximum\nDTSTART;TZID=Asia/Singapore:{start}\nDURATION:{duration}\nEND:VEVENT"), Checked));
        Assert.AreEqual("invalid_event_duration", error.Code);
    }

    [TestMethod]
    [DataRow("America/New_York")]
    [DataRow("Synthetic/Zone")]
    public void Zoned_day_duration_overflow_is_invalid_event_duration(string zone)
    {
        var source = Zone("Synthetic/Zone", from: "-0500", to: "-0500") +
            $"\nBEGIN:VEVENT\nUID:overflow\nDTSTART;TZID={zone}:99991230T200000\nDURATION:P1D\nEND:VEVENT";
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(source), Checked));
        Assert.AreEqual("invalid_event_duration", error.Code);
    }

    [TestMethod]
    public void Vtimezone_count_is_bounded_and_expired_rules_keep_last_effective_offset()
    {
        var zone = DstZone.Replace("BYMONTH=11;BYDAY=1SU", "BYMONTH=11;BYDAY=1SU;COUNT=2")
            .Replace("BYMONTH=3;BYDAY=2SU", "BYMONTH=3;BYDAY=2SU;COUNT=2");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:count
            DTSTART;TZID=Synthetic/Zone:20281231T180000
            DURATION:PT2H
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-12-31T20:00:00", draft.Items[0].Time!.LocalEnd);
        Assert.AreEqual("2029-01-01T00:00:00Z", TripImport.UtcText(draft.Items[0].Time!.EndsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_expired_rules_keep_the_last_effective_offset()
    {
        var zone = DstZone.Replace("BYMONTH=11;BYDAY=1SU", "BYMONTH=11;BYDAY=1SU;UNTIL=20271107T020000")
            .Replace("BYMONTH=3;BYDAY=2SU", "BYMONTH=3;BYDAY=2SU;UNTIL=20270314T020000");
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:expired
            DTSTART;TZID=Synthetic/Zone:20281231T180000
            DURATION:PT2H
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2028-12-31T20:00:00", draft.Items[0].Time!.LocalEnd);
        Assert.AreEqual("2029-01-01T01:00:00Z", TripImport.UtcText(draft.Items[0].Time!.EndsAtUtc!.Value));
    }

    [TestMethod]
    public void Vtimezone_warns_for_gaps_and_overlaps()
    {
        var draft = TripItCalendarParser.Parse(Calendar(DstZone + """

            BEGIN:VEVENT
            UID:gap
            DTSTART;TZID=Synthetic/Zone:20270314T023000
            END:VEVENT
            BEGIN:VEVENT
            UID:overlap
            DTSTART;TZID=Synthetic/Zone:20271107T013000
            END:VEVENT
            """), Checked);
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-11-07T05:30:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.Contains("nonexistent-local-time", draft.Warnings);
        Assert.Contains("ambiguous-local-time", draft.Warnings);
    }

    [TestMethod]
    [DataRow("Asia/Singapore")]
    [DataRow("Synthetic/Zone")]
    public void Zoned_minimum_date_rejects_out_of_range_conversions(string zone)
    {
        var source = Zone("Synthetic/Zone", from: "+0100", to: "+0100") +
            $"\nBEGIN:VEVENT\nUID:minimum\nDTSTART;TZID={zone}:00010101T000000\nEND:VEVENT";
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(source), Checked));
        Assert.AreEqual("invalid_event_time", error.Code);
    }

    [TestMethod]
    public void Vtimezone_bounds_observance_counts_and_expansion_years()
    {
        var zone = Zone("Synthetic/Zone").Replace("END:DAYLIGHT", "RDATE:" +
            string.Join(',', Enumerable.Repeat("20270315T020000", 1001)) + "\nEND:DAYLIGHT");
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(zone), Checked));
        Assert.AreEqual("calendar_too_large", error.Code);
        var source = Zone("Synthetic/Zone", "FREQ=YEARLY;BYMONTH=3;BYDAY=SU;COUNT=1001");
        error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(Calendar(source), Checked));
        Assert.AreEqual("invalid_recurrence_rule", error.Code);
    }

    [TestMethod]
    public void Yearly_custom_zone_defaults_to_dtstart_day()
    {
        var zone = Zone("Synthetic/Zone", "FREQ=YEARLY;BYMONTH=3").Replace("END:VTIMEZONE", """
            BEGIN:STANDARD
            DTSTART:20261101T020000
            TZOFFSETFROM:-0400
            TZOFFSETTO:-0500
            END:STANDARD
            END:VTIMEZONE
            """);
        var draft = TripItCalendarParser.Parse(Calendar(zone + """

            BEGIN:VEVENT
            UID:before
            DTSTART;TZID=Synthetic/Zone:20270302T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:day-before
            DTSTART;TZID=Synthetic/Zone:20270314T120000
            END:VEVENT
            BEGIN:VEVENT
            UID:day
            DTSTART;TZID=Synthetic/Zone:20270315T030000
            END:VEVENT
            BEGIN:VEVENT
            UID:day-after
            DTSTART;TZID=Synthetic/Zone:20270316T120000
            END:VEVENT
            """), Checked);

        Assert.AreEqual("2027-03-02T17:00:00Z", TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-14T17:00:00Z", TripImport.UtcText(draft.Items[1].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-15T07:00:00Z", TripImport.UtcText(draft.Items[2].Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-03-16T16:00:00Z", TripImport.UtcText(draft.Items[3].Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    [DataRow("America/New_York")]
    [DataRow("Synthetic/Zone")]
    public void Dst_duration_derives_local_end_from_computed_utc_in_resolved_zone(string zone)
    {
        var draft = TripItCalendarParser.Parse(Calendar(DstZone + $"""

            BEGIN:VEVENT
            UID:spring-nominal
            DTSTART;TZID={zone}:20270313T120000
            DURATION:P1D
            END:VEVENT
            BEGIN:VEVENT
            UID:fall-nominal
            DTSTART;TZID={zone}:20271106T120000
            DURATION:P1D
            END:VEVENT
            BEGIN:VEVENT
            UID:spring-gap
            DTSTART;TZID={zone}:20270313T023000
            DURATION:P1D
            END:VEVENT
            BEGIN:VEVENT
            UID:spring-time
            DTSTART;TZID={zone}:20270314T013000
            DURATION:PT2H
            END:VEVENT
            BEGIN:VEVENT
            UID:fall-time
            DTSTART;TZID={zone}:20271107T003000
            DURATION:PT3H
            END:VEVENT
            BEGIN:VEVENT
            UID:spring-mixed
            DTSTART;TZID={zone}:20270313T013000
            DURATION:P1DT2H
            END:VEVENT
            BEGIN:VEVENT
            UID:fall-mixed
            DTSTART;TZID={zone}:20271106T013000
            DURATION:P1DT2H
            END:VEVENT
            """), Checked);

        var expected = new[]
        {
            ("2027-03-14T12:00:00", "2027-03-14T16:00:00Z"),
            ("2027-11-07T12:00:00", "2027-11-07T17:00:00Z"),
            ("2027-03-14T03:30:00", "2027-03-14T07:30:00Z"),
            ("2027-03-14T04:30:00", "2027-03-14T08:30:00Z"),
            ("2027-11-07T02:30:00", "2027-11-07T07:30:00Z"),
            ("2027-03-14T04:30:00", "2027-03-14T08:30:00Z"),
            ("2027-11-07T02:30:00", "2027-11-07T07:30:00Z")
        };
        Assert.HasCount(expected.Length, draft.Items);
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.AreEqual(expected[index].Item1, draft.Items[index].Time!.LocalEnd);
            Assert.AreEqual(expected[index].Item2, TripImport.UtcText(draft.Items[index].Time!.EndsAtUtc!.Value));
        }
    }

    private static string Zone(string id, string? rule = null, string from = "-0500", string to = "-0400") => $"""
        BEGIN:VTIMEZONE
        TZID:{id}
        BEGIN:DAYLIGHT
        DTSTART:20260315T020000
        TZOFFSETFROM:{from}
        TZOFFSETTO:{to}
        {(rule is null ? "" : "RRULE:" + rule)}
        END:DAYLIGHT
        END:VTIMEZONE
        """;

    private const string DstZone = """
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
        """;

    private static string Calendar(string content) => "BEGIN:VCALENDAR\nVERSION:2.0\n" + content + "\nEND:VCALENDAR\n";
}
