using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapCalendarTests
{
    private static readonly DateTimeOffset Checked = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ValidRule_MissingDuplicateCountAndRanges_RejectsRule()
    {
        string[] rules =
        [
            "FREQ",
            "FREQ=",
            "=DAILY",
            "FREQ=DAILY;",
            "FREQ=DAILY;;INTERVAL=1",
            "FREQ=DAILY;FREQ=WEEKLY",
            "FREQ=DAILY;COUNT=1;count=2",
            "COUNT=1",
            "INTERVAL=1",
            "FREQ=BAD",
            "FREQ=YEARLY;COUNT=1;UNTIL=20271231",
            "FREQ=DAILY;COUNT=0",
            "FREQ=DAILY;COUNT=-1",
            "FREQ=DAILY;COUNT=abc",
            "FREQ=DAILY;INTERVAL=0",
            "FREQ=DAILY;INTERVAL=-1",
            "FREQ=DAILY;INTERVAL=abc",
            "FREQ=DAILY;BYSECOND=61",
            "FREQ=DAILY;BYSECOND=-1",
            "FREQ=DAILY;BYSECOND=1,61",
            "FREQ=DAILY;BYSECOND=no",
            "FREQ=DAILY;BYMINUTE=60",
            "FREQ=DAILY;BYMINUTE=-1",
            "FREQ=DAILY;BYHOUR=24",
            "FREQ=DAILY;BYHOUR=-1",
            "FREQ=DAILY;BYHOUR=no",
            "FREQ=DAILY;BYHOUR=1,",
            "FREQ=DAILY;BYHOUR=,1",
            "FREQ=YEARLY;BYMONTH=0",
            "FREQ=YEARLY;BYMONTH=13",
            "FREQ=YEARLY;BYMONTH=-1",
            "FREQ=YEARLY;BYMONTHDAY=0",
            "FREQ=YEARLY;BYMONTHDAY=32",
            "FREQ=YEARLY;BYMONTHDAY=-32",
            "FREQ=YEARLY;BYYEARDAY=0",
            "FREQ=YEARLY;BYYEARDAY=367",
            "FREQ=YEARLY;BYYEARDAY=-367",
            "FREQ=YEARLY;BYWEEKNO=0",
            "FREQ=YEARLY;BYWEEKNO=54",
            "FREQ=YEARLY;BYWEEKNO=-54",
            "FREQ=YEARLY;BYSETPOS=0",
            "FREQ=YEARLY;BYSETPOS=367",
            "FREQ=YEARLY;BYSETPOS=-367",
            "FREQ=DAILY;BYDAY=1MO",
            "FREQ=WEEKLY;BYDAY=-1SU",
            "FREQ=HOURLY;BYDAY=1TU",
            "FREQ=MINUTELY;BYDAY=+1WE",
            "FREQ=SECONDLY;BYDAY=1TH",
            "FREQ=YEARLY;BYWEEKNO=1;BYDAY=1MO",
            "FREQ=YEARLY;BYWEEKNO=1;BYDAY=-1SU",
            "FREQ=MONTHLY;BYDAY=6MO",
            "FREQ=MONTHLY;BYDAY=-6FR",
            "FREQ=MONTHLY;BYDAY=+6MO",
            "FREQ=YEARLY;BYMONTH=3;BYDAY=6SA",
            "FREQ=YEARLY;BYDAY=54MO",
            "FREQ=YEARLY;BYDAY=-54SU",
            "FREQ=WEEKLY;BYDAY=XX",
            "FREQ=WEEKLY;BYDAY=0MO",
            "FREQ=WEEKLY;BYDAY=",
            "FREQ=WEEKLY;BYDAY=MOO",
            "FREQ=DAILY;UNTIL=2027-04-05",
            "FREQ=DAILY;UNTIL=20270230",
            "FREQ=DAILY;UNTIL=20270230T090000Z",
            "FREQ=DAILY;UNTIL=20270405T0900",
            "FREQ=DAILY;WKST=XX",
            "FREQ=DAILY;WKST=SUN",
            "FREQ=DAILY;WKST=",
            "FREQ=DAILY;FOO=1",
            "FREQ=DAILY;BYEASTER=1",
            "FREQ=DAILY;BYYEARDAY=1",
            "FREQ=WEEKLY;BYYEARDAY=1",
            "FREQ=MONTHLY;BYYEARDAY=1",
            "FREQ=DAILY;BYWEEKNO=1",
            "FREQ=WEEKLY;BYWEEKNO=1",
            "FREQ=MONTHLY;BYWEEKNO=1",
            "FREQ=HOURLY;BYWEEKNO=1",
            "FREQ=MINUTELY;BYWEEKNO=1",
            "FREQ=SECONDLY;BYWEEKNO=1",
            "FREQ=WEEKLY;BYMONTHDAY=1"
        ];
        foreach (var rule in rules) AssertEventCode("DTSTART:20270401T090000Z\nRRULE:" + rule, "invalid_recurrence_rule");
    }

    [TestMethod]
    public void ValidRule_FrequenciesLimitsAndCompatibilities_PreservesRule()
    {
        string[] rules =
        [
            "FREQ=SECONDLY",
            "FREQ=MINUTELY",
            "FREQ=HOURLY",
            "FREQ=DAILY",
            "FREQ=WEEKLY",
            "FREQ=MONTHLY",
            "FREQ=YEARLY",
            "freq=daily;count=1",
            "FREQ=DAILY;COUNT=3",
            "FREQ=DAILY;INTERVAL=2",
            "FREQ=DAILY;UNTIL=20270405",
            "FREQ=DAILY;UNTIL=20270405T090000Z",
            "FREQ=DAILY;UNTIL=20270405T090000",
            "FREQ=DAILY;UNTIL=20270405T090000z",
            "FREQ=WEEKLY;BYDAY=SU,MO,TU,WE,TH,FR,SA",
            "FREQ=MONTHLY;BYDAY=1MO,-1SU,5FR,+5MO",
            "FREQ=YEARLY;BYMONTH=6;BYDAY=-5MO,1SU",
            "FREQ=YEARLY;BYDAY=53MO,-53SU,+53MO",
            "FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO",
            "FREQ=YEARLY;BYYEARDAY=-366,366",
            "FREQ=DAILY;BYMONTHDAY=15",
            "FREQ=MONTHLY;BYMONTHDAY=-1,1",
            "FREQ=YEARLY;BYMONTHDAY=-31,31",
            "FREQ=HOURLY;BYYEARDAY=1",
            "FREQ=SECONDLY;BYYEARDAY=1",
            "FREQ=MINUTELY;BYYEARDAY=-1",
            "FREQ=DAILY;WKST=SU",
            "FREQ=DAILY;WKST=MO",
            "FREQ=DAILY;WKST=TU",
            "FREQ=DAILY;WKST=WE",
            "FREQ=DAILY;WKST=TH",
            "FREQ=DAILY;WKST=FR",
            "FREQ=DAILY;WKST=SA",
            "FREQ=DAILY;WKST=mo",
            "FREQ=DAILY;BYSECOND=0,60",
            "FREQ=DAILY;BYMINUTE=0,59",
            "FREQ=DAILY;BYHOUR=0,23",
            "FREQ=YEARLY;BYWEEKNO=-53,53",
            "FREQ=YEARLY;BYSETPOS=-366,366",
            "FREQ=YEARLY;INTERVAL=1;COUNT=1;BYSECOND=0,60;BYMINUTE=0,59;BYHOUR=0,23;BYDAY=MO;BYMONTH=1,12;BYMONTHDAY=-31,31;BYYEARDAY=1;BYWEEKNO=1;BYSETPOS=-366,366;WKST=MO"
        ];
        foreach (var rule in rules)
        {
            var item = ParseItem("DTSTART:20270401T090000Z\nRRULE:" + rule);
            Assert.AreEqual(rule, item.RecurrenceRule, rule);
        }
    }

    [TestMethod]
    public void Kind_TypeAliasesAndSummaryPrefixes_ClassifiesItem()
    {
        (string Uid, string Body, ImportItemKind Kind)[] events =
        [
            ("synthetic-trip", "X-TRIPIT-TYPE:trip\nX-TRIPIT-SEGMENT-TYPE:flight\nSUMMARY:flight override", ImportItemKind.Trip),
            ("synthetic-flight", "X-TRIPIT-TYPE:FLIGHT", ImportItemKind.Flight),
            ("synthetic-air", "X-TRIPIT-TYPE:air", ImportItemKind.Flight),
            ("synthetic-airline", "X-TRIPIT-TYPE:AirLine", ImportItemKind.Flight),
            ("synthetic-lodging", "X-TRIPIT-TYPE:lodging", ImportItemKind.Lodging),
            ("synthetic-hotel", "X-TRIPIT-TYPE:HOTEL", ImportItemKind.Lodging),
            ("synthetic-accommodation", "X-TRIPIT-TYPE:accommodation", ImportItemKind.Lodging),
            ("synthetic-ground", "X-TRIPIT-TYPE:ground", ImportItemKind.GroundTransport),
            ("synthetic-groundtransport", "X-TRIPIT-TYPE:groundtransport", ImportItemKind.GroundTransport),
            ("synthetic-ground-transport", "X-TRIPIT-TYPE:Ground-Transport", ImportItemKind.GroundTransport),
            ("synthetic-car", "X-TRIPIT-TYPE:car", ImportItemKind.GroundTransport),
            ("synthetic-train-type", "X-TRIPIT-TYPE:train", ImportItemKind.GroundTransport),
            ("synthetic-bus-type", "X-TRIPIT-TYPE:bus", ImportItemKind.GroundTransport),
            ("synthetic-taxi-type", "X-TRIPIT-TYPE:TAXI", ImportItemKind.GroundTransport),
            ("synthetic-activity", "X-TRIPIT-TYPE:activity", ImportItemKind.Itinerary),
            ("synthetic-itinerary", "X-TRIPIT-TYPE:itinerary", ImportItemKind.Itinerary),
            ("synthetic-event-type", "X-TRIPIT-TYPE:event", ImportItemKind.Itinerary),
            ("synthetic-cruise", "X-TRIPIT-TYPE:cruise", ImportItemKind.Unknown),
            ("synthetic-blank-type", "X-TRIPIT-TYPE:", ImportItemKind.Unknown),
            ("synthetic-segment", "X-TRIPIT-SEGMENT-TYPE:air", ImportItemKind.Flight),
            ("synthetic-event-field", "X-TRIPIT-EVENT-TYPE:hotel", ImportItemKind.Lodging),
            ("synthetic-segment-unknown", "X-TRIPIT-SEGMENT-TYPE:cruise", ImportItemKind.Unknown),
            ("synthetic-event-unknown", "X-TRIPIT-EVENT-TYPE:cruise", ImportItemKind.Unknown),
            ("synthetic-summary-flight", "SUMMARY:Synthetic flight", ImportItemKind.Flight),
            ("synthetic-summary-flight-lower", "SUMMARY:synthetic flight to nowhere", ImportItemKind.Flight),
            ("synthetic-summary-airline", "SUMMARY:AIRLINE hop", ImportItemKind.Flight),
            ("synthetic-summary-airline-prefix", "SUMMARY:synthetic airline hop", ImportItemKind.Flight),
            ("synthetic-summary-hotel", "SUMMARY:Synthetic Hotel", ImportItemKind.Lodging),
            ("synthetic-summary-hotel-lower", "SUMMARY:hotel stay", ImportItemKind.Lodging),
            ("synthetic-summary-lodging", "SUMMARY:lodging block", ImportItemKind.Lodging),
            ("synthetic-summary-lodging-prefix", "SUMMARY:synthetic lodging", ImportItemKind.Lodging),
            ("synthetic-summary-accommodation", "SUMMARY:accommodation block", ImportItemKind.Lodging),
            ("synthetic-summary-accommodation-prefix", "SUMMARY:synthetic accommodation", ImportItemKind.Lodging),
            ("synthetic-summary-car", "SUMMARY:car rental", ImportItemKind.GroundTransport),
            ("synthetic-summary-car-prefix", "SUMMARY:synthetic car rental", ImportItemKind.GroundTransport),
            ("synthetic-summary-train", "SUMMARY:train ride", ImportItemKind.GroundTransport),
            ("synthetic-summary-train-prefix", "SUMMARY:synthetic train", ImportItemKind.GroundTransport),
            ("synthetic-summary-bus", "SUMMARY:bus ride", ImportItemKind.GroundTransport),
            ("synthetic-summary-bus-prefix", "SUMMARY:synthetic bus", ImportItemKind.GroundTransport),
            ("synthetic-summary-taxi", "SUMMARY:taxi ride", ImportItemKind.GroundTransport),
            ("synthetic-summary-taxi-prefix", "SUMMARY:synthetic taxi", ImportItemKind.GroundTransport),
            ("synthetic-summary-transfer", "SUMMARY:transfer hop", ImportItemKind.GroundTransport),
            ("synthetic-summary-transfer-prefix", "SUMMARY:synthetic transfer", ImportItemKind.GroundTransport),
            ("synthetic-summary-ground", "SUMMARY:ground transport", ImportItemKind.GroundTransport),
            ("synthetic-summary-ground-prefix", "SUMMARY:synthetic ground transport", ImportItemKind.GroundTransport),
            ("synthetic-summary-unknown", "SUMMARY:Visit the museum", ImportItemKind.Unknown),
            ("synthetic-summary-boundary", "SUMMARY:flighting away", ImportItemKind.Unknown),
            ("synthetic-summary-gap", "SUMMARY:synthetic  flight", ImportItemKind.Unknown),
            ("synthetic-summary-event", "SUMMARY:event dinner", ImportItemKind.Unknown),
            ("synthetic-summary-transfers", "SUMMARY:transfers downtown", ImportItemKind.Unknown),
            ("synthetic-no-summary", "", ImportItemKind.Unknown),
            ("synthetic-prefixed-summary", "X-FOO.SUMMARY:Synthetic flight", ImportItemKind.Flight)
        ];
        var body = string.Join("\n", events.Select(item =>
            "BEGIN:VEVENT\nUID:" + item.Uid + "\nDTSTART:20270401T090000Z\n" +
            (item.Body.Length == 0 ? "" : item.Body + "\n") + "END:VEVENT"));
        var draft = Parse(Calendar(body));
        Assert.HasCount(events.Length, draft.Items);
        foreach (var expected in events)
        {
            var item = Item(draft, expected.Uid);
            Assert.AreEqual(expected.Kind, item.Kind, expected.Uid);
        }

        var cruise = Item(draft, "synthetic-cruise");
        Assert.AreEqual("cruise", cruise.UnknownValues!["X-TRIPIT-TYPE"][0]);
        Assert.AreEqual("", Item(draft, "synthetic-blank-type").UnknownValues!["X-TRIPIT-TYPE"][0]);
        Assert.AreEqual("cruise", Item(draft, "synthetic-segment-unknown").UnknownValues!["X-TRIPIT-SEGMENT-TYPE"][0]);
        Assert.AreEqual("cruise", Item(draft, "synthetic-event-unknown").UnknownValues!["X-TRIPIT-EVENT-TYPE"][0]);
        Assert.IsFalse(Item(draft, "synthetic-flight").UnknownFields.Contains("X-TRIPIT-TYPE"));
        Assert.AreEqual("Synthetic flight", Item(draft, "synthetic-prefixed-summary").Title.Value);
        Assert.AreEqual(ImportFieldStatus.Unverified, Item(draft, "synthetic-no-summary").Title.Status);
        Assert.AreEqual(ImportFieldStatus.Suggested, Item(draft, "synthetic-summary-flight").Title.Status);
        Assert.Contains("unknown-event-type", draft.Warnings);
    }

    [TestMethod]
    public void DurationParts_InvalidZeroNegativeOverflowAndAllDayTime_RejectsDuration()
    {
        string[] bodies =
        [
            "DTSTART:20270401T090000Z\nDURATION:PT",
            "DTSTART:20270401T090000Z\nDURATION:P",
            "DTSTART:20270401T090000Z\nDURATION:P1DT",
            "DTSTART:20270401T090000Z\nDURATION:-PT1H",
            "DTSTART:20270401T090000Z\nDURATION:-P1D",
            "DTSTART:20270401T090000Z\nDURATION:P0D",
            "DTSTART:20270401T090000Z\nDURATION:PT0S",
            "DTSTART:20270401T090000Z\nDURATION:PT0H",
            "DTSTART:20270401T090000Z\nDURATION:PT0M",
            "DTSTART:20270401T090000Z\nDURATION:PT0H0M0S",
            "DTSTART:20270401T090000Z\nDURATION:P0W",
            "DTSTART:20270401T090000Z\nDURATION:P365001D",
            "DTSTART:20270401T090000Z\nDURATION:PT365001H",
            "DTSTART:20270401T090000Z\nDURATION:PT365001M",
            "DTSTART:20270401T090000Z\nDURATION:PT365001S",
            "DTSTART:20270401T090000Z\nDURATION:P52143W",
            "DTSTART:20270401T090000Z\nDURATION:P1H",
            "DTSTART:20270401T090000Z\nDURATION:PT1H30",
            "DTSTART;VALUE=DATE:20270401\nDURATION:PT1H",
            "DTSTART;VALUE=DATE:20270401\nDURATION:PT1M",
            "DTSTART;VALUE=DATE:20270401\nDURATION:PT1S",
            "DTSTART;VALUE=DATE:20270401\nDURATION:P1DT1H",
            "DTSTART:99991231T230000Z\nDURATION:P1D",
            "DTSTART;VALUE=DATE:99991231\nDURATION:P1D",
            "DTSTART:99991231T235959Z\nDURATION:PT1S",
            "DTSTART:99991231T235959\nDURATION:PT1S"
        ];
        foreach (var body in bodies) AssertEventCode(body, "invalid_event_duration");
    }

    [TestMethod]
    public void DurationParts_WeeksDaysTimeAndZones_AddsDuration()
    {
        var utc = ParseItem("DTSTART:20270401T090000Z\nDURATION:PT1H30M15S");
        Assert.AreEqual("2027-04-01T10:30:15Z", TripImport.UtcText(utc.Time!.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T10:30:15", utc.Time.LocalEnd);

        var week = ParseItem("DTSTART:20270401T090000Z\nDURATION:P1W");
        Assert.AreEqual("2027-04-08T09:00:00Z", TripImport.UtcText(week.Time!.EndsAtUtc!.Value));
        var days = ParseItem("DTSTART:20270401T090000Z\nDURATION:P2D");
        Assert.AreEqual("2027-04-03T09:00:00Z", TripImport.UtcText(days.Time!.EndsAtUtc!.Value));
        var plus = ParseItem("DTSTART:20270401T090000Z\nDURATION:+P1D");
        Assert.AreEqual("2027-04-02T09:00:00Z", TripImport.UtcText(plus.Time!.EndsAtUtc!.Value));
        var mixed = ParseItem("DTSTART:20270401T090000Z\nDURATION:P1DT2H3M4S");
        Assert.AreEqual("2027-04-02T11:03:04Z", TripImport.UtcText(mixed.Time!.EndsAtUtc!.Value));
        var lower = ParseItem("DTSTART:20270401T090000z\nDURATION:PT1H");
        Assert.AreEqual("2027-04-01T10:00:00Z", TripImport.UtcText(lower.Time!.EndsAtUtc!.Value));
        Assert.AreEqual("UTC", lower.Time.TimeZone);

        var floating = ParseItem("DTSTART:20270401T090000\nDURATION:PT2H");
        Assert.IsTrue(floating.Time!.Floating);
        Assert.IsNull(floating.Time.StartsAtUtc);
        Assert.IsNull(floating.Time.EndsAtUtc);
        Assert.AreEqual("2027-04-01T11:00:00", floating.Time.LocalEnd);

        var allDay = ParseItem("DTSTART;VALUE=DATE:20270401\nDURATION:P1W");
        Assert.IsTrue(allDay.Time!.AllDay);
        Assert.AreEqual("2027-04-01", allDay.Time.LocalDate);
        Assert.AreEqual("2027-04-08", allDay.Time.LocalEnd);
        var allDayPlus = ParseItem("DTSTART;VALUE=DATE:20270401\nDURATION:+P3D");
        Assert.AreEqual("2027-04-04", allDayPlus.Time!.LocalEnd);

        var unresolved = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nDTSTART;TZID=Private/Unknown:20270401T090000\nDURATION:PT1H\nEND:VEVENT"));
        var unresolvedItem = Assert.ContainsSingle(unresolved.Items);
        Assert.IsFalse(unresolvedItem.Time!.Floating);
        Assert.IsNull(unresolvedItem.Time.EndsAtUtc);
        Assert.AreEqual("2027-04-01T10:00:00", unresolvedItem.Time.LocalEnd);
        Assert.Contains("unresolved-timezone", unresolved.Warnings);

        var custom = Parse(Calendar(FixedZone("Synthetic/Fixed", "+0800") + """
            BEGIN:VEVENT
            UID:synthetic-event
            DTSTART;TZID=Synthetic/Fixed:20270401T090000
            DURATION:PT2H
            END:VEVENT
            """));
        var customTime = custom.Items[0].Time!;
        Assert.AreEqual("2027-04-01T01:00:00Z", TripImport.UtcText(customTime.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T03:00:00Z", TripImport.UtcText(customTime.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T11:00:00", customTime.LocalEnd);

        var normal = ParseItem("DTSTART;TZID=America/New_York:20270401T090000\nDURATION:P1D");
        Assert.AreEqual("2027-04-02T13:00:00Z", TripImport.UtcText(normal.Time!.EndsAtUtc!.Value));
        var withTime = ParseItem("DTSTART;TZID=America/New_York:20270401T090000\nDURATION:P1DT2H");
        Assert.AreEqual("2027-04-02T15:00:00Z", TripImport.UtcText(withTime.Time!.EndsAtUtc!.Value));
        var hours = ParseItem("DTSTART;TZID=America/New_York:20270401T090000\nDURATION:PT2H");
        Assert.AreEqual("2027-04-01T15:00:00Z", TripImport.UtcText(hours.Time!.EndsAtUtc!.Value));
        var ambiguous = ParseItem("DTSTART;TZID=America/New_York:20271106T013000\nDURATION:P1D");
        Assert.AreEqual("2027-11-07T05:30:00Z", TripImport.UtcText(ambiguous.Time!.EndsAtUtc!.Value));
        var gap = ParseItem("DTSTART;TZID=America/New_York:20270313T023000\nDURATION:P1D");
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(gap.Time!.EndsAtUtc!.Value));
    }

    [TestMethod]
    public void ParseTime_EmptyBadValueDateAndZone_RejectsOrResolves()
    {
        string[] invalidStarts =
        [
            "DTSTART:",
            "DTSTART;VALUE=PERIOD:20270401T090000Z",
            "DTSTART;VALUE=TEXT:20270401",
            "DTSTART;TZID=Asia/Singapore:20270401",
            "DTSTART;VALUE=DATE-TIME:20270401",
            "DTSTART:20270230",
            "DTSTART:20270431",
            "DTSTART;VALUE=DATE:20270401T090000Z",
            "DTSTART:20270401T256000Z",
            "DTSTART:20270401T0900Z",
            "DTSTART:not-a-time"
        ];
        foreach (var body in invalidStarts) AssertEventCode(body, "invalid_event_time");
        foreach (var body in new[]
        {
            "RECURRENCE-ID:20270230T090000Z",
            "RECURRENCE-ID;TZID=Asia/Singapore:20270401",
            "RECURRENCE-ID;VALUE=DATE:20270401T090000Z"
        })
            AssertEventCode("DTSTART:20270401T090000Z\n" + body, "invalid_event_time");
        AssertEventCode("DTSTART;TZID=Asia/Singapore:20270401T090000Z", "conflicting_event_timezone");
        AssertEventCode("DTSTART;TZID=Asia/Singapore:20270401T090000z", "conflicting_event_timezone");

        var zoned = ParseItem("DTSTART;TZID=Asia/Singapore:20270401T090000");
        Assert.AreEqual("2027-04-01T01:00:00Z", TripImport.UtcText(zoned.Time!.StartsAtUtc!.Value));
        Assert.AreEqual("Asia/Singapore", zoned.Time.TimeZone);
        Assert.IsFalse(zoned.Time.Floating);
        var utc = ParseItem("DTSTART:20270401T090000z");
        Assert.AreEqual("2027-04-01T09:00:00Z", TripImport.UtcText(utc.Time!.StartsAtUtc!.Value));
        var date = ParseItem("DTSTART;VALUE=DATE:20270402");
        Assert.IsTrue(date.Time!.AllDay);
        Assert.AreEqual("2027-04-02", date.Time.LocalDate);
        Assert.IsNull(date.Time.LocalEnd);
        var quoted = ParseItem("DTSTART;TZID=\"Asia/Singapore\":20270401T090000");
        Assert.AreEqual("2027-04-01T01:00:00Z", TripImport.UtcText(quoted.Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void EventTime_InconsistentRangeAndTimezoneMismatch_ReportsOutcome()
    {
        AssertEventCode("DTSTART;VALUE=DATE:20270401\nDTEND:20270402T000000Z", "inconsistent_event_time");
        var inconsistent = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
            Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nDTSTART:20270401T000000Z\nDTEND;VALUE=DATE:20270402\nEND:VEVENT")));
        Assert.AreEqual("inconsistent_event_time", inconsistent.Code);
        Assert.AreEqual("DTSTART and DTEND must use the same date or date-time type.", inconsistent.Message);

        string[] ranges =
        [
            "DTSTART:20270402T090000Z\nDTEND:20270402T090000Z",
            "DTSTART:20270402T090000Z\nDTEND:20270402T080000Z",
            "DTSTART:20270402T090000\nDTEND:20270402T090000",
            "DTSTART:20270402T090000\nDTEND:20270401T090000",
            "DTSTART;VALUE=DATE:20270402\nDTEND;VALUE=DATE:20270402",
            "DTSTART;VALUE=DATE:20270405\nDTEND;VALUE=DATE:20270403",
            "DTSTART;TZID=Asia/Singapore:20270402T090000\nDTEND;TZID=Asia/Singapore:20270402T080000"
        ];
        foreach (var body in ranges) AssertEventCode(body, "invalid_event_range");

        var differs = ParseItem("DTSTART;TZID=Asia/Singapore:20270401T090000\nDTEND;TZID=Asia/Tokyo:20270401T120000");
        Assert.AreEqual("Asia/Singapore", differs.Time!.TimeZone);
        Assert.AreEqual("Asia/Tokyo", differs.Time.EndTimeZone);
        Assert.AreEqual("2027-04-01T01:00:00Z", TripImport.UtcText(differs.Time.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T03:00:00Z", TripImport.UtcText(differs.Time.EndsAtUtc!.Value));
        var differDraft = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nDTSTART;TZID=Asia/Singapore:20270401T090000\nDTEND;TZID=Asia/Tokyo:20270401T120000\nEND:VEVENT"));
        Assert.Contains("end-timezone-differs", differDraft.Warnings);

        var mixed = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nDTSTART:20270402T090000\nDTEND;TZID=Asia/Singapore:20270402T080000\nEND:VEVENT"));
        var mixedTime = mixed.Items[0].Time!;
        Assert.IsNull(mixedTime.StartsAtUtc);
        Assert.IsNotNull(mixedTime.EndsAtUtc);
        Assert.Contains("end-timezone-differs", mixed.Warnings);

        var localLooksEarlier = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\nDTSTART;TZID=Asia/Singapore:20270401T180000\nDTEND:20270401T110000Z\nEND:VEVENT"));
        var earlierTime = localLooksEarlier.Items[0].Time!;
        Assert.AreEqual("2027-04-01T10:00:00Z", TripImport.UtcText(earlierTime.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T11:00:00Z", TripImport.UtcText(earlierTime.EndsAtUtc!.Value));
        Assert.Contains("end-timezone-differs", localLooksEarlier.Warnings);

        var sameCase = Parse(Calendar(FixedZone("Synthetic/Case", "+0800") + """
            BEGIN:VEVENT
            UID:synthetic-event
            DTSTART;TZID=Synthetic/Case:20270401T090000
            DTEND;TZID=synthetic/case:20270401T100000
            END:VEVENT
            """));
        Assert.AreEqual("2027-04-01T02:00:00Z", TripImport.UtcText(sameCase.Items[0].Time!.EndsAtUtc!.Value));
        Assert.DoesNotContain("end-timezone-differs", sameCase.Warnings);

        var allDay = ParseItem("DTSTART;VALUE=DATE:20270401\nDTEND;VALUE=DATE:20270403");
        Assert.AreEqual("2027-04-01", allDay.Time!.LocalStart);
        Assert.AreEqual("2027-04-03", allDay.Time.LocalEnd);
        Assert.IsNull(allDay.Time.StartsAtUtc);
    }

    [TestMethod]
    public void Dates_PeriodsBareDatesAndEqualEnds_RejectsOrPreservesValues()
    {
        string[] invalid =
        [
            "RDATE:20270408",
            "RDATE;VALUE=PERIOD:20270405T090000Z",
            "RDATE;VALUE=DATE-TIME:20270405T090000Z/20270405T100000Z",
            "RDATE:20270405/PT1H",
            "RDATE;VALUE=PERIOD:20270405T090000Z/20270405T090000Z",
            "RDATE;VALUE=PERIOD:20270405T090000Z/20270405T080000Z",
            "RDATE;VALUE=PERIOD:20270405T090000/20270405T090000",
            "RDATE;VALUE=PERIOD:20270405T090000/20270405T080000",
            "RDATE;VALUE=PERIOD:20270405T090000Z/P0D",
            "RDATE;VALUE=PERIOD:20270405T090000Z/P",
            "RDATE;VALUE=PERIOD:20270405T090000Z/PT0S",
            "RDATE;VALUE=PERIOD:20270405T090000Z/-P1D",
            "RDATE;VALUE=PERIOD:20270405T090000Z/P365001D",
            "RDATE;VALUE=PERIOD:20270405T090000Z/20270405T100000Z/PT1H",
            "RDATE;TZID=Private/Missing;VALUE=PERIOD:20270401T090000/20270401T080000",
            "RDATE;TZID=Private/Missing;VALUE=PERIOD:20270401T090000/20270401T090000",
            "EXDATE;VALUE=PERIOD:20270405T090000Z/PT1H",
            "EXDATE;VALUE=TEXT:20270405T090000Z"
        ];
        foreach (var body in invalid)
            AssertEventCode("DTSTART:20270401T090000Z\n" + body, "invalid_recurrence_date");
        foreach (var body in new[] { "RDATE:", "RDATE:20270405T090000Z,", "EXDATE:" })
            AssertEventCode("DTSTART:20270401T090000Z\n" + body, "invalid_event_time");

        var draft = Parse(Calendar(FixedZone("Synthetic/Period", "+0800") + """
            BEGIN:VEVENT
            UID:synthetic-dates
            DTSTART:20270401T090000Z
            RDATE;VALUE=PERIOD:20270405T090000Z/P1W,20270406T090000Z/+PT30M
            RDATE;VALUE=PERIOD:20270407T090000/20270407T100000
            RDATE;TZID=Private/Missing;VALUE=PERIOD:20270408T090000/20270408T100000
            RDATE;VALUE=PERIOD:20270405T090000Z/20270405T080000
            RDATE;TZID=Synthetic/Period;VALUE=PERIOD:20270409T090000/20270409T100000
            EXDATE:20270410,20270411T090000Z
            EXDATE;VALUE=DATE:20270412
            RDATE;VALUE=DATE-TIME:20270413T090000Z
            RDATE;VALUE=DATE:20270414
            END:VEVENT
            """));
        var item = Assert.ContainsSingle(draft.Items);
        CollectionAssert.Contains(item.RecurrenceDates!.ToArray(), "20270405T090000Z/P1W");
        CollectionAssert.Contains(item.RecurrenceDates!.ToArray(), "20270406T090000Z/+PT30M");
        CollectionAssert.Contains(item.RecurrenceDates!.ToArray(), "20270405T090000Z/20270405T080000");
        CollectionAssert.Contains(item.ExcludedDates!.ToArray(), "20270410");
        CollectionAssert.Contains(item.ExcludedDates!.ToArray(), "20270412");
        Assert.AreEqual("Synthetic/Period", item.RecurrenceDateDetails!.Single(d => d.Value.StartsWith("20270409", StringComparison.Ordinal)).Parameters["TZID"]);
        Assert.AreEqual("DATE", item.RecurrenceDateDetails!.Single(d => d.Value == "20270414").Parameters["VALUE"]);

        var zonedReject = FixedZone("Synthetic/Period", "+0800") +
            "BEGIN:VEVENT\nUID:synthetic-event\nDTSTART:20270401T090000Z\nRDATE;TZID=Synthetic/Period;VALUE=PERIOD:20270401T090000/20270401T080000\nEND:VEVENT";
        AssertCode(Calendar(zonedReject), "invalid_recurrence_date");
    }

    [TestMethod]
    public void Parse_MalformedLimitsStructureAndText_RejectsOrUnfolds()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => TripItCalendarParser.Parse(null!, Checked));
        var huge = Assert.ThrowsExactly<TripItCalendarParseException>(() =>
            TripItCalendarParser.Parse(new string('x', TripItCalendarParser.MaximumBytes + 1), Checked));
        Assert.AreEqual("calendar_too_large", huge.Code);
        Assert.AreEqual("The calendar exceeds the supported size or event limit.", huge.Message);

        var many = new StringBuilder("BEGIN:VCALENDAR\nVERSION:2.0\n");
        for (var i = 0; i < 1001; i++)
            many.Append("BEGIN:VEVENT\nUID:synthetic-event-").Append(i).Append("\nDTSTART:20270401T090000Z\nEND:VEVENT\n");
        many.Append("END:VCALENDAR\n");
        AssertCode(many.ToString(), "calendar_too_large");

        var deep = new StringBuilder("BEGIN:VCALENDAR\n");
        for (var i = 0; i < 12; i++) deep.Append("BEGIN:C").Append(i).Append('\n');
        AssertCode(deep.ToString(), "malformed_calendar");

        string[] malformed =
        [
            "",
            "   \n\t\n",
            "\tBEGIN:VCALENDAR",
            "VERSION:2.0",
            "BEGIN:VEVENT\nEND:VEVENT",
            "BEGIN:\nEND:VCALENDAR",
            "BEGIN:has space\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nEND:VCALENDAR\nBEGIN:VCALENDAR\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nEND:VCALENDAR\nVERSION:2.0",
            "BEGIN:VCALENDAR\nVERSION:2.0",
            "END:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nEND:VTODO\nEND:VCALENDAR",
            "BEGIN",
            ":VALUE",
            "BEGIN:VCALENDAR\nA.B.C:value\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\n*BAD:value\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nDTSTART;TZID:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nDTSTART;TZID=:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nDTSTART;TZID=Asia/Singapore;TZID=Asia/Tokyo:20270401T090000\nEND:VEVENT\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nATTENDEE;CN=Synthetic\":mailto:guest@example.invalid\nDTSTART:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nATTENDEE;CN=\"\":mailto:guest@example.invalid\nDTSTART:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR",
            "BEGIN:VCALENDAR\nBEGIN:VEVENT\nUID:synthetic-sentinel\nATTENDEE;CN=\"Synthetic:mailto:guest@example.invalid\nDTSTART:20270401T090000Z\nEND:VEVENT\nEND:VCALENDAR"
        ];
        foreach (var content in malformed)
        {
            var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(content, Checked), content);
            Assert.AreEqual("malformed_calendar", error.Code, content);
            Assert.IsFalse(error.Message.Contains("synthetic-sentinel", StringComparison.Ordinal), content);
        }

        var folded = Parse("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:synthetic-event\r\nDTSTART:20270401T090000Z\r\nSUMMARY:Synthetic \r\n\tflight\r\nDESCRIPTION:line\\Nand\\ncomma\\,semi\\;slash\\\\weird\\xend\\\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        Assert.AreEqual("Synthetic flight", folded.Items[0].Title.Value);
        Assert.AreEqual("line\nand\ncomma,semi;slash\\weird\\xend\\", folded.Items[0].Description.Value);
        Assert.AreEqual(ImportItemKind.Flight, folded.Items[0].Kind);

        var quoted = ParseItem("DTSTART:20270401T090000Z\nATTENDEE;CN=\"Synthetic: Guest\";RSVP=TRUE:mailto:guest@example.invalid");
        Assert.AreEqual("mailto:guest@example.invalid", quoted.UnknownValues!["ATTENDEE"][0]);

        var lower = Parse("begin:vcalendar\nbegin:vevent\nuid:synthetic-event\ndtstart:20270401T090000Z\nend:vevent\nend:vcalendar\n");
        Assert.AreEqual("synthetic-event", lower.Items[0].Reference.Value);

        var empty = Parse("BEGIN:VCALENDAR\nEND:VCALENDAR\n");
        Assert.IsEmpty(empty.Items);
        Assert.IsNull(empty.CalendarTimeZone);
        Assert.Contains("no-events", empty.Warnings);
        Assert.IsNull(empty.KnownDuplicates);
    }

    [TestMethod]
    public void CustomZone_OffsetsRulesAndTransitions_ResolveOrReject()
    {
        string[] invalidTimes =
        [
            "BEGIN:VTIMEZONE\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Empty\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Other\nBEGIN:X-OTHER\nNOTE:synthetic\nEND:X-OTHER\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Missing\nBEGIN:STANDARD\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Missing\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Missing\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Missing\nBEGIN:STANDARD\nDTSTART:20260101T000000Z\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            "BEGIN:VTIMEZONE\nTZID:Synthetic/Missing\nBEGIN:STANDARD\nDTSTART:20270230T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\nEND:STANDARD\nEND:VTIMEZONE",
            ZoneWithOffsets("+1500", "+0000"),
            ZoneWithOffsets("+1401", "+0000"),
            ZoneWithOffsets("+0060", "+0000"),
            ZoneWithOffsets("+000001", "+0000"),
            ZoneWithOffsets("+00", "+0000"),
            ZoneWithOffsets("+00000", "+0000"),
            ZoneWithOffsets("abcde", "+0000"),
            ZoneWithOffsets("+0a00", "+0000"),
            ZoneWithOffsets("+00b0", "+0000"),
            ZoneWithOffsets("*0000", "+0000"),
            ZoneWithOffsets("+000010", "+0000")
        ];
        foreach (var zone in invalidTimes) AssertCode(Calendar(zone), "invalid_event_time");
        AssertCode(Calendar(ZoneWithExtra("RDATE:20271301T000000")), "invalid_recurrence_date");
        AssertCode(Calendar(ZoneWithExtra("RDATE:20280401T000000,not-a-date")), "invalid_recurrence_date");
        AssertCode(Calendar(ZoneWithExtra("RRULE:FREQ=YEARLY;BYHOUR=99")), "invalid_recurrence_rule");
        AssertCode(Calendar(ZoneWithExtra("RRULE:FREQ=YEARLY;FREQ=DAILY")), "invalid_recurrence_rule");

        var duplicate = FixedZone("Synthetic/Zone", "+0000") + FixedZone("synthetic/zone", "+0000");
        AssertCode(Calendar(duplicate), "malformed_calendar");

        (string Offset, string Expected)[] offsets =
        [
            ("+0000", "2027-04-01T09:00:00Z"),
            ("-0000", "2027-04-01T09:00:00Z"),
            ("+0800", "2027-04-01T01:00:00Z"),
            ("-0500", "2027-04-01T14:00:00Z"),
            ("+1400", "2027-03-31T19:00:00Z"),
            ("-1400", "2027-04-01T23:00:00Z"),
            ("+053000", "2027-04-01T03:30:00Z"),
            ("-053000", "2027-04-01T14:30:00Z"),
            ("+0059", "2027-04-01T08:01:00Z")
        ];
        foreach (var (offset, expected) in offsets)
        {
            var draft = Parse(Calendar(FixedZone("Synthetic/Offset", offset) + """
                BEGIN:VEVENT
                UID:synthetic-event
                DTSTART;TZID=Synthetic/Offset:20270401T090000
                END:VEVENT
                """));
            Assert.AreEqual(expected, TripImport.UtcText(draft.Items[0].Time!.StartsAtUtc!.Value), offset);
        }

        var expansion = Parse(Calendar(string.Concat(
            Observance("Synthetic/SetPos", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=SU;BYSETPOS=1,-1\n"),
            Observance("Synthetic/MonthDay", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1,-1\n"),
            Observance("Synthetic/Weekday", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=SU\n"),
            Observance("Synthetic/Interval", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;INTERVAL=3;BYMONTH=3;BYMONTHDAY=1\n"),
            Observance("Synthetic/UntilDate", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1;UNTIL=20260301\n"),
            Observance("Synthetic/UntilZ", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1;UNTIL=20260301T010000z\n"),
            Observance("Synthetic/UntilLocal", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1;UNTIL=20260301T020000\n"),
            Observance("Synthetic/EmptyUntil", "20260301T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=1;UNTIL=20200101\n"),
            Observance("Synthetic/Count", "20260101T020000", "+0100", "+0200", "RRULE:FREQ=YEARLY;BYMONTH=1,2,3,4,5,6;BYMONTHDAY=1;COUNT=2\n"),
            Observance("Synthetic/Before", "20280101T000000", "+0200", "+0300", ""),
            Observance("Synthetic/After", "20260101T000000", "+0200", "+0300", ""),
            Observance("Synthetic/Daily", "20260101T000000", "+0800", "+0800", "RRULE:FREQ=DAILY;INTERVAL=1\n"),
            Observance("Synthetic/ByHour", "20260101T000000", "+0800", "+0800", "RRULE:FREQ=YEARLY;BYHOUR=1\n"),
            Observance("Synthetic/Explicit", "20260101T000000", "+0100", "+0200", "RDATE:20280401T000000z\n"),
            "BEGIN:VTIMEZONE\nTZID:Synthetic/ExtraChild\nBEGIN:X-COMMENT\nNOTE:synthetic\nEND:X-COMMENT\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0100\nTZOFFSETTO:+0200\nEND:STANDARD\nEND:VTIMEZONE\n",
            EventAt("synthetic-setpos", "Synthetic/SetPos", "20270401T090000"),
            EventAt("synthetic-monthday", "Synthetic/MonthDay", "20270401T090000"),
            EventAt("synthetic-weekday", "Synthetic/Weekday", "20270401T090000"),
            EventAt("synthetic-interval", "Synthetic/Interval", "20270401T090000"),
            EventAt("synthetic-untildate", "Synthetic/UntilDate", "20280401T090000"),
            EventAt("synthetic-untilz", "Synthetic/UntilZ", "20280401T090000"),
            EventAt("synthetic-untillocal", "Synthetic/UntilLocal", "20280401T090000"),
            EventAt("synthetic-emptyuntil", "Synthetic/EmptyUntil", "20280401T090000"),
            EventAt("synthetic-count", "Synthetic/Count", "20270401T090000"),
            EventAt("synthetic-before", "Synthetic/Before", "20270401T090000"),
            "BEGIN:VEVENT\nUID:synthetic-before-duration\nDTSTART;TZID=Synthetic/Before:20270401T090000\nDURATION:PT2H\nEND:VEVENT\n",
            "BEGIN:VEVENT\nUID:synthetic-after-duration\nDTSTART;TZID=Synthetic/After:20270401T090000\nDURATION:PT2H\nEND:VEVENT\n",
            EventAt("synthetic-daily", "Synthetic/Daily", "20270401T090000"),
            "BEGIN:VEVENT\nUID:synthetic-byhour-duration\nDTSTART;TZID=Synthetic/ByHour:20270401T090000\nDURATION:PT1H\nEND:VEVENT\n",
            EventAt("synthetic-explicit", "Synthetic/Explicit", "20280701T090000"),
            EventAt("synthetic-extra", "Synthetic/ExtraChild", "20270401T090000"))));

        foreach (var uid in new[] { "synthetic-setpos", "synthetic-monthday", "synthetic-weekday", "synthetic-interval", "synthetic-count" })
            Assert.AreEqual("2027-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, uid).Time!.StartsAtUtc!.Value), uid);
        Assert.AreEqual("2028-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-untildate").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2028-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-untilz").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2028-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-untillocal").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2028-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-emptyuntil").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-before").Time!.StartsAtUtc!.Value));
        var beforeDuration = Item(expansion, "synthetic-before-duration");
        Assert.AreEqual("2027-04-01T07:00:00Z", TripImport.UtcText(beforeDuration.Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T09:00:00Z", TripImport.UtcText(beforeDuration.Time.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T11:00:00", beforeDuration.Time.LocalEnd);
        var afterDuration = Item(expansion, "synthetic-after-duration");
        Assert.AreEqual("2027-04-01T06:00:00Z", TripImport.UtcText(afterDuration.Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T08:00:00Z", TripImport.UtcText(afterDuration.Time.EndsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T11:00:00", afterDuration.Time.LocalEnd);
        var daily = Item(expansion, "synthetic-daily");
        Assert.IsNull(daily.Time!.StartsAtUtc);
        Assert.IsFalse(daily.Time.Floating);
        Assert.AreEqual("Synthetic/Daily", daily.Time.TimeZone);
        var byHour = Item(expansion, "synthetic-byhour-duration");
        Assert.IsNull(byHour.Time!.EndsAtUtc);
        Assert.AreEqual("2027-04-01T10:00:00", byHour.Time.LocalEnd);
        Assert.Contains("unresolved-timezone", expansion.Warnings);
        Assert.AreEqual("2028-07-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-explicit").Time!.StartsAtUtc!.Value));
        Assert.AreEqual("2027-04-01T07:00:00Z", TripImport.UtcText(Item(expansion, "synthetic-extra").Time!.StartsAtUtc!.Value));
    }

    [TestMethod]
    public void Event_StatusSequenceFieldsAndDuplicates_PreservesPublicState()
    {
        var draft = Parse(Calendar("""
            X-WR-TIMEZONE:Synthetic/Zone
            BEGIN:VTODO
            UID:synthetic-todo
            END:VTODO
            BEGIN:VEVENT
            UID:synthetic-cancelled
            STATUS:CANCELLED
            DTSTART:20270401T090000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-tentative
            STATUS:TENTATIVE
            DTSTART:20270401T090000Z
            SEQUENCE:0
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-unknown-status
            STATUS:Needs-Action
            DTSTART:20270401T090000Z
            X-SYNTHETIC:one
            X-SYNTHETIC:a\,b
            BEGIN:VALARM
            ACTION:DISPLAY
            END:VALARM
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-unknown-status
            STATUS:Needs-Action
            DTSTART:20270401T100000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-duplicate
            DTSTART:20270401T090000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-duplicate
            DTSTART:20270401T100000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-duplicate
            DTSTART:20270401T110000Z
            END:VEVENT
            BEGIN:VEVENT
            UID:synthetic-recurrence
            RECURRENCE-ID;TZID=Asia/Singapore;RANGE=THISANDFUTURE:20270402T090000
            DTSTART:20270402T100000Z
            SEQUENCE:2
            SUMMARY:line\Nbreak
            END:VEVENT
            """));

        Assert.AreEqual("Synthetic/Zone", draft.CalendarTimeZone);
        var cancelled = Item(draft, "synthetic-cancelled");
        Assert.IsTrue(cancelled.Cancelled);
        Assert.AreEqual("cancelled", cancelled.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Cancelled, cancelled.Status.Status);
        Assert.IsNotNull(cancelled.Time);
        var methodCancel = Parse(Calendar("METHOD:cancel\nBEGIN:VEVENT\nUID:synthetic-method\nSTATUS:CONFIRMED\nDTSTART:20270401T090000Z\nEND:VEVENT"));
        Assert.IsTrue(methodCancel.Items[0].Cancelled);
        Assert.AreEqual("cancelled", methodCancel.Items[0].Status.Value);
        Assert.AreEqual(ImportFieldStatus.Cancelled, methodCancel.Items[0].Status.Status);
        var publish = Parse(Calendar("METHOD:PUBLISH\nBEGIN:VEVENT\nUID:synthetic-publish\nSTATUS:CONFIRMED\nDTSTART:20270401T090000Z\nEND:VEVENT"));
        Assert.IsFalse(publish.Items[0].Cancelled);
        Assert.AreEqual("confirmed", publish.Items[0].Status.Value);
        AssertEventCode("STATUS:CANCELLED\nDURATION:PT1H", "missing_event_start");
        AssertEventCode("STATUS:CANCELLED\nDTEND:20270401T100000Z\nDURATION:PT1H", "conflicting_event_end");

        var tentative = Item(draft, "synthetic-tentative");
        Assert.AreEqual("tentative", tentative.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Suggested, tentative.Status.Status);
        Assert.AreEqual(0, tentative.Sequence);
        var unknown = Item(draft, "synthetic-unknown-status");
        Assert.IsNull(unknown.Status.Value);
        Assert.AreEqual(ImportFieldStatus.Unverified, unknown.Status.Status);
        Assert.AreEqual("Needs-Action", unknown.UnknownValues!["STATUS"][0]);
        Assert.AreEqual("one", unknown.UnknownValues["X-SYNTHETIC"][0]);
        Assert.AreEqual("a,b", unknown.UnknownValues["X-SYNTHETIC"][1]);
        Assert.Contains("unknown-event-status", draft.Warnings);
        Assert.AreEqual(1, draft.Warnings.Count(warning => warning == "unknown-event-status"));
        Assert.Contains("unsupported-component", draft.Warnings);
        Assert.AreEqual(1, draft.Warnings.Count(warning => warning == "unsupported-component"));
        Assert.Contains("unknown-event-fields", draft.Warnings);

        var duplicates = draft.Duplicates!.Where(duplicate => duplicate.Key == Item(draft, "synthetic-duplicate").Key).ToArray();
        Assert.HasCount(1, duplicates);
        var recurrence = Item(draft, "synthetic-recurrence");
        Assert.AreEqual("20270402T090000", recurrence.RecurrenceId);
        Assert.AreEqual("Asia/Singapore", recurrence.RecurrenceTimeZone);
        Assert.AreEqual("THISANDFUTURE", recurrence.RecurrenceRange);
        Assert.AreEqual(2, recurrence.Sequence);
        Assert.AreEqual("line\nbreak", recurrence.Title.Value);

        AssertEventCode("DTSTART:20270401T090000Z\nSEQUENCE:-1", "invalid_event_sequence");
        AssertEventCode("DTSTART:20270401T090000Z\nSEQUENCE:abc", "invalid_event_sequence");
        AssertEventCode("DTSTART:20270401T090000Z\nSEQUENCE:+1", "invalid_event_sequence");
        AssertEventCode("DTSTART:20270401T090000Z\nSUMMARY:A\nsummary:B", "duplicate_event_property");
        AssertCode(Calendar("X-WR-TIMEZONE:Synthetic/A\nX-WR-TIMEZONE:Synthetic/B"), "duplicate_event_property");

        var key = Item(draft, "synthetic-recurrence").Key;
        var known = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-recurrence\nRECURRENCE-ID:20270402T090000\nDTSTART:20270402T100000Z\nEND:VEVENT\nBEGIN:VEVENT\nUID:synthetic-other\nDTSTART:20270401T090000Z\nEND:VEVENT"),
            new HashSet<string> { key, "not-a-real-key" });
        CollectionAssert.AreEqual(new[] { key }, known.KnownDuplicates!.ToArray());
        var none = Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-other\nDTSTART:20270401T090000Z\nEND:VEVENT"), new HashSet<string>());
        Assert.IsNotNull(none.KnownDuplicates);
        Assert.IsEmpty(none.KnownDuplicates);
    }

    private static ImportDraft Parse(string content, IReadOnlySet<string>? knownKeys = null) =>
        TripItCalendarParser.Parse(content, Checked, knownKeys);

    private static string Calendar(string content) => "BEGIN:VCALENDAR\nVERSION:2.0\n" + content + "\nEND:VCALENDAR\n";

    private static ImportItem ParseItem(string body) =>
        Assert.ContainsSingle(Parse(Calendar("BEGIN:VEVENT\nUID:synthetic-event\n" + body + "\nEND:VEVENT")).Items);

    private static void AssertCode(string content, string code)
    {
        var detail = content.Length > 180 ? content[..180] : content;
        var error = Assert.ThrowsExactly<TripItCalendarParseException>(() => TripItCalendarParser.Parse(content, Checked), detail);
        Assert.AreEqual(code, error.Code, detail);
    }

    private static void AssertEventCode(string body, string code) =>
        AssertCode(Calendar("BEGIN:VEVENT\nUID:synthetic-event\n" + body + "\nEND:VEVENT"), code);

    private static ImportItem Item(ImportDraft draft, string uid)
    {
        var item = draft.Items.FirstOrDefault(candidate => candidate.Reference.Value == uid);
        Assert.IsNotNull(item, uid);
        return item;
    }

    private static string FixedZone(string id, string offset) =>
        "BEGIN:VTIMEZONE\nTZID:" + id + "\nBEGIN:STANDARD\nDTSTART:20200101T000000\nTZOFFSETFROM:" + offset +
        "\nTZOFFSETTO:" + offset + "\nEND:STANDARD\nEND:VTIMEZONE\n";

    private static string ZoneWithOffsets(string from, string to) =>
        "BEGIN:VTIMEZONE\nTZID:Synthetic/Offset\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:" + from +
        "\nTZOFFSETTO:" + to + "\nEND:STANDARD\nEND:VTIMEZONE";

    private static string ZoneWithExtra(string extra) =>
        "BEGIN:VTIMEZONE\nTZID:Synthetic/Extra\nBEGIN:STANDARD\nDTSTART:20260101T000000\nTZOFFSETFROM:+0000\nTZOFFSETTO:+0000\n" +
        extra + "\nEND:STANDARD\nEND:VTIMEZONE";

    private static string Observance(string id, string start, string from, string to, string extra) =>
        "BEGIN:VTIMEZONE\nTZID:" + id + "\nBEGIN:STANDARD\nDTSTART:" + start + "\nTZOFFSETFROM:" + from +
        "\nTZOFFSETTO:" + to + "\n" + extra + "END:STANDARD\nEND:VTIMEZONE\n";

    private static string EventAt(string uid, string zone, string start) =>
        "BEGIN:VEVENT\nUID:" + uid + "\nDTSTART;TZID=" + zone + ":" + start + "\nEND:VEVENT\n";
}
