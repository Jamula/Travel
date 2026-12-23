using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ImportContractTests
{
    [TestMethod]
    public void DuplicateKey_SeparatelyFramesUtf8Fields_ProducesStableHash()
    {
        const string expected = "143E8CAB2709571E449D92319B0C3859F8912B168D228930C6ABD46B48C27ED2";
        const string recurrence = "984A221B1D4BC31216B01D6B683D7F7171179B3355F8881CCA07AC6163A9ED46";

        Assert.AreEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-1"));
        Assert.AreEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-1", ""));
        Assert.AreEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-1", null));
        Assert.AreEqual(recurrence, ImportContract.DuplicateKey("tripit-calendar", "fixture-1", "2027-04-02T09:30:00Z"));
        Assert.AreNotEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-1", " "));
        Assert.AreNotEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-1", "fixture"));
        Assert.AreNotEqual(expected, ImportContract.DuplicateKey("tripit-api", "fixture-1"));
        Assert.AreNotEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "fixture-2"));
        Assert.AreNotEqual(expected, ImportContract.DuplicateKey("tripit-calendar", "Fixture-1"));
        Assert.AreNotEqual(ImportContract.DuplicateKey("fixture\u00e9", "reference"), ImportContract.DuplicateKey("fixturee", "reference"));
    }

    [TestMethod]
    public void DuplicateKey_DelimiterCollisions_KeepFieldsAndRecurrencesDistinct()
    {
        var keys = new[]
        {
            ImportContract.DuplicateKey("source", "ref:tail", "id"),
            ImportContract.DuplicateKey("source:ref", "tail", "id"),
            ImportContract.DuplicateKey("source", "ref", "tail:id"),
            ImportContract.DuplicateKey("source", "ref\u0000tail", "id"),
            ImportContract.DuplicateKey("source", "ref", "tail\u0000id"),
            ImportContract.DuplicateKey("source", "ref\u0000tail\u0000id"),
            ImportContract.DuplicateKey("source", "ref", "tail:id\u0000"),
            ImportContract.DuplicateKey("source", "ref", "tail:id ")
        };

        Assert.AreEqual(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.IsTrue(keys.All(key => key.Length == 64 && key.All(character =>
            character is >= '0' and <= '9' or >= 'A' and <= 'F')));
        Assert.AreNotEqual(ImportContract.DuplicateKey("", ""), ImportContract.DuplicateKey("", "", " "));
    }

    [TestMethod]
    public void DuplicateKey_NullRequiredFields_RejectsWithoutEchoingInput()
    {
        var source = Assert.ThrowsExactly<ArgumentNullException>(() => ImportContract.DuplicateKey(null!, "private-sentinel"));
        var reference = Assert.ThrowsExactly<ArgumentNullException>(() => ImportContract.DuplicateKey("tripit-calendar", null!));

        Assert.AreEqual("sourceType", source.ParamName);
        Assert.AreEqual("sourceReference", reference.ParamName);
        Assert.IsFalse(source.ToString().Contains("private-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ImportDraft_OptionalFields_DefaultToNullAndPreserveSourceValues()
    {
        var checkedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var source = new ImportSource(ImportSourceType.TripItCalendar, "fixture-1", checkedAt);
        var time = new ImportTime("2027-04-02", null, null, null, false, true);
        var item = new ImportItem("key", ImportItemKind.Unknown, new("Synthetic", ImportFieldStatus.Suggested), time,
            new(null, ImportFieldStatus.Unverified), new(null, ImportFieldStatus.Unverified),
            new(null, ImportFieldStatus.Conflicted), new(null, ImportFieldStatus.Unverified), null, false, ["X-SYNTHETIC-NOTE"]);
        var draft = new ImportDraft(source, [item], ["unknown-fields"]);

        Assert.IsNull(time.LocalStart);
        Assert.IsNull(time.LocalEnd);
        Assert.IsNull(time.EndTimeZone);
        Assert.IsNull(time.LocalDateConfidence);
        Assert.IsNull(time.StartsAtUtcConfidence);
        Assert.IsNull(time.EndsAtUtcConfidence);
        Assert.IsNull(time.TimeZoneConfidence);
        Assert.IsNull(time.AllDayConfidence);
        Assert.IsNull(time.FloatingConfidence);
        Assert.IsNull(time.LocalStartConfidence);
        Assert.IsNull(time.LocalEndConfidence);
        Assert.IsNull(time.EndTimeZoneConfidence);
        Assert.IsNull(item.RecurrenceRule);
        Assert.IsNull(item.RecurrenceDates);
        Assert.IsNull(item.ExcludedDates);
        Assert.IsNull(item.Sequence);
        Assert.IsNull(item.UnknownValues);
        Assert.IsNull(item.RecurrenceTimeZone);
        Assert.IsNull(item.RecurrenceRange);
        Assert.IsNull(draft.Duplicates);
        Assert.IsNull(draft.KnownDuplicates);
        Assert.IsNull(draft.CalendarTimeZone);
        Assert.AreSame(source, draft.Source);
        Assert.AreEqual(checkedAt, draft.Source.CheckedAt);
        Assert.AreEqual(ImportFieldStatus.Conflicted, item.Description.Status);
        Assert.AreEqual("X-SYNTHETIC-NOTE", Assert.ContainsSingle(item.UnknownFields));
        Assert.AreEqual("unknown-fields", Assert.ContainsSingle(draft.Warnings));

        var updatedTime = time with { LocalStart = "2027-04-02T09:30:00", LocalEnd = "2027-04-02T11:00:00",
            EndTimeZone = "Asia/Tokyo" };
        var updatedItem = item with { RecurrenceRule = "FREQ=DAILY", RecurrenceDates = ["20270402T093000"],
            ExcludedDates = ["20270403T093000"], Sequence = 2,
            UnknownValues = new Dictionary<string, string[]> { ["X-SYNTHETIC-NOTE"] = ["first", "second"] },
            RecurrenceTimeZone = "Asia/Singapore", RecurrenceRange = "THISANDFUTURE", Time = updatedTime };
        var duplicate = new ImportDuplicate(item.Key, "recurrence");
        var updatedDraft = draft with { Items = [updatedItem], Duplicates = [duplicate], KnownDuplicates = [item.Key],
            CalendarTimeZone = "Asia/Singapore" };

        Assert.AreEqual("2027-04-02T09:30:00", updatedItem.Time?.LocalStart);
        Assert.AreEqual("2027-04-02T11:00:00", updatedItem.Time?.LocalEnd);
        Assert.AreEqual("Asia/Tokyo", updatedItem.Time?.EndTimeZone);
        Assert.AreEqual("FREQ=DAILY", updatedItem.RecurrenceRule);
        Assert.AreEqual("20270402T093000", Assert.ContainsSingle(updatedItem.RecurrenceDates!));
        Assert.AreEqual("20270403T093000", Assert.ContainsSingle(updatedItem.ExcludedDates!));
        Assert.AreEqual(2, updatedItem.Sequence);
        CollectionAssert.AreEqual(new[] { "first", "second" }, updatedItem.UnknownValues!["X-SYNTHETIC-NOTE"]);
        Assert.AreEqual("Asia/Singapore", updatedItem.RecurrenceTimeZone);
        Assert.AreEqual("THISANDFUTURE", updatedItem.RecurrenceRange);
        Assert.AreEqual(duplicate, Assert.ContainsSingle(updatedDraft.Duplicates!));
        Assert.AreEqual(item.Key, Assert.ContainsSingle(updatedDraft.KnownDuplicates!));
        Assert.AreEqual("Asia/Singapore", updatedDraft.CalendarTimeZone);
        Assert.IsNull(time.LocalStart);
        Assert.IsNull(item.RecurrenceRule);
    }

    [TestMethod]
    public void ImportTime_MixedTemporalConfidence_RoundTripsIndependently()
    {
        var start = new DateTimeOffset(2027, 4, 2, 1, 30, 0, TimeSpan.Zero);
        var end = start.AddHours(2);
        var time = new ImportTime("2027-04-02", start, end, "Asia/Singapore", false, false,
            "2027-04-02T09:30:00", "2027-04-02T11:30:00", "Asia/Tokyo",
            LocalDateConfidence: ImportFieldStatus.Confirmed, StartsAtUtcConfidence: ImportFieldStatus.Confirmed,
            EndsAtUtcConfidence: ImportFieldStatus.Suggested, TimeZoneConfidence: ImportFieldStatus.Confirmed,
            AllDayConfidence: ImportFieldStatus.Confirmed, FloatingConfidence: ImportFieldStatus.Confirmed,
            LocalStartConfidence: ImportFieldStatus.Confirmed, LocalEndConfidence: ImportFieldStatus.Conflicted,
            EndTimeZoneConfidence: ImportFieldStatus.Unverified);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var json = JsonSerializer.Serialize(time, options);
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual("Confirmed", document.RootElement.GetProperty("startsAtUtcConfidence").GetString());
        Assert.AreEqual("Suggested", document.RootElement.GetProperty("endsAtUtcConfidence").GetString());
        Assert.AreEqual("Conflicted", document.RootElement.GetProperty("localEndConfidence").GetString());
        var restored = JsonSerializer.Deserialize<ImportTime>(json, options);
        Assert.AreEqual(time, restored);
        Assert.IsNotNull(restored);
        Assert.AreEqual(start, restored.StartsAtUtc);
        Assert.AreEqual(end, restored.EndsAtUtc);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.LocalDateConfidence);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.StartsAtUtcConfidence);
        Assert.AreEqual(ImportFieldStatus.Suggested, restored.EndsAtUtcConfidence);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.TimeZoneConfidence);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.AllDayConfidence);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.FloatingConfidence);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restored.LocalStartConfidence);
        Assert.AreEqual(ImportFieldStatus.Conflicted, restored.LocalEndConfidence);
        Assert.AreEqual(ImportFieldStatus.Unverified, restored.EndTimeZoneConfidence);
        var oldShape = JsonSerializer.Deserialize<ImportTime>("""{"startsAtUtc":"2027-04-02T01:30:00Z","endsAtUtc":"2027-04-02T03:30:00Z","allDay":false,"floating":false}""", options);
        Assert.IsNotNull(oldShape);
        Assert.AreEqual(start, oldShape.StartsAtUtc);
        Assert.AreEqual(end, oldShape.EndsAtUtc);
        Assert.IsNull(oldShape.StartsAtUtcConfidence);
        Assert.IsNull(oldShape.EndsAtUtcConfidence);
    }

    [TestMethod]
    public void ImportDraft_JsonRoundTrip_PreservesStatusNamesAndFieldConfidence()
    {
        var checkedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var utc = new DateTimeOffset(2027, 4, 2, 1, 30, 0, TimeSpan.Zero);
        var time = new ImportTime("2027-04-02", utc, null, "Asia/Singapore", false, false,
            "2027-04-02T09:30:00", null, "Asia/Tokyo", StartsAtUtcConfidence: ImportFieldStatus.Confirmed,
            EndsAtUtcConfidence: ImportFieldStatus.Unverified);
        var item = new ImportItem("key", ImportItemKind.Flight, new("Synthetic flight", ImportFieldStatus.Suggested), time,
            new("cancelled", ImportFieldStatus.Cancelled), new(null, ImportFieldStatus.Unverified),
            new(null, ImportFieldStatus.Conflicted), new("fixture-item-1", ImportFieldStatus.Confirmed), null, true,
            ["X-SYNTHETIC-NOTE"], UnknownValues: new Dictionary<string, string[]> { ["X-SYNTHETIC-NOTE"] = ["first", "second"] });
        var draft = new ImportDraft(new(ImportSourceType.TripItCalendar, "fixture-1", checkedAt), [item], ["unknown-fields"],
            [new("key", null)], ["key"], "Asia/Singapore");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var json = JsonSerializer.Serialize(draft, options);
        using var document = JsonDocument.Parse(json);
        var serializedItem = document.RootElement.GetProperty("items")[0];
        Assert.AreEqual("TripItCalendar", document.RootElement.GetProperty("source").GetProperty("type").GetString());
        Assert.AreEqual("Flight", serializedItem.GetProperty("kind").GetString());
        Assert.AreEqual("Suggested", serializedItem.GetProperty("title").GetProperty("status").GetString());
        Assert.AreEqual("Suggested", serializedItem.GetProperty("title").GetProperty("confidence").GetString());
        Assert.AreEqual("Cancelled", serializedItem.GetProperty("status").GetProperty("status").GetString());
        var restored = JsonSerializer.Deserialize<ImportDraft>(json, options);
        Assert.IsNotNull(restored);
        var restoredItem = Assert.ContainsSingle(restored.Items);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restoredItem.Reference.Status);
        Assert.AreEqual(ImportFieldStatus.Conflicted, restoredItem.Description.Status);
        Assert.AreEqual(utc, restoredItem.Time?.StartsAtUtc);
        Assert.AreEqual("Asia/Tokyo", restoredItem.Time?.EndTimeZone);
        Assert.AreEqual(ImportFieldStatus.Confirmed, restoredItem.Time?.StartsAtUtcConfidence);
        Assert.AreEqual(ImportFieldStatus.Unverified, restoredItem.Time?.EndsAtUtcConfidence);
        CollectionAssert.AreEqual(new[] { "first", "second" }, restoredItem.UnknownValues!["X-SYNTHETIC-NOTE"]);
        Assert.AreEqual("key", Assert.ContainsSingle(restored.KnownDuplicates!));
        Assert.AreEqual(new ImportDuplicate("key", null), Assert.ContainsSingle(restored.Duplicates!));
        Assert.AreEqual("Asia/Singapore", restored.CalendarTimeZone);
        Assert.AreEqual(checkedAt, restored.Source.CheckedAt);
        Assert.AreEqual(2, new ImportField<int>(2, ImportFieldStatus.Suggested).Value);
        Assert.IsNull(new ImportField<int?>(null, ImportFieldStatus.Unverified).Value);
        var scored = new ImportField<string>("synthetic", ImportFieldStatus.Unverified, 0.75, ["page 2"]);
        Assert.AreEqual(0.75, scored.ConfidenceScore);
        Assert.AreEqual("page 2", Assert.ContainsSingle(scored.Evidence!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ImportField<string>(null, ImportFieldStatus.Unverified, 1.1));
    }
}
