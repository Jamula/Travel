using System.Globalization;
using System.Text.Json;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class TripTemplateItinerary(IWorkerGateway data) : ITripTemplateItinerary
{
    public async Task<IReadOnlyList<TemplateEntry>> ReadAsync(string tripId, CancellationToken token)
    {
        var rows = (await data.Query(TemplateItinerarySql.Read, [tripId], token)).Rows;
        if (rows.Count == 0)
            return (await data.Query(M03Sql.ClonedEntries, [tripId], token)).Rows
                .Select(row => new TemplateEntry(row.Text("title"), (int)row.Number("day_offset"), (int)row.Number("sort_order")))
                .ToArray();

        var dated = rows.Select(row =>
        {
            var date = row.OptionalText("local_date");
            var day = date is null
                ? DateOnly.ParseExact(TripImport.LocalDate(TripImport.ToUtc(row.Text("starts_at_utc")), row.Text("time_zone")),
                    "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            return (Day: day, Title: row.Text("title"), Position: (int)row.Number("position"));
        }).ToArray();
        var first = dated.Min(item => item.Day);
        return dated.Select(item => new TemplateEntry(item.Title, item.Day.DayNumber - first.DayNumber, item.Position)).ToArray();
    }

    public async Task CopyAsync(string targetTripId, IReadOnlyList<TemplateEntry> entries, CancellationToken token)
    {
        if (entries.Count == 0) return;
        var lifecycle = (await data.Query(TemplateItinerarySql.Start, [targetTripId], token)).First;
        if (lifecycle?.OptionalText("start_date") is not { } startText) return;
        var start = DateOnly.ParseExact(startText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sourceId = TokenService.NewId();
        await data.Query(TemplateItinerarySql.SourceCreate, [sourceId, targetTripId], token);
        sourceId = (await data.Query(TemplateItinerarySql.Source, [targetTripId], token)).First!.Value.Text("id");
        try
        {
            var payload = JsonSerializer.Serialize(entries.Select((entry, index) => new
            {
                id = TokenService.NewId(), key = $"template-{index + 1}", title = entry.Title,
                localDate = start.AddDays(entry.DayOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), position = entry.SortOrder
            }));
            await data.Query(TemplateItinerarySql.Copy, [targetTripId, sourceId, payload], token);
        }
        catch (DataUnavailableException)
        {
            await data.Query(TemplateItinerarySql.CleanupEntries, [targetTripId, sourceId], token);
            await data.Query(TemplateItinerarySql.CleanupSource, [targetTripId, sourceId], token);
            throw;
        }
    }
}

internal static class TemplateItinerarySql
{
    internal const string Read = """
        SELECT title,position,local_date,starts_at_utc,time_zone FROM itinerary_entries
        WHERE trip_id=? ORDER BY position,id
        """;
    internal const string Start = "SELECT start_date FROM trip_lifecycle WHERE trip_id=?";
    internal const string SourceCreate = """
        INSERT INTO sources(id,trip_id,key,reference,type,status) VALUES(?,?,'template','template','template','suggested')
        ON CONFLICT(trip_id,key) DO NOTHING
        """;
    internal const string Source = "SELECT id FROM sources WHERE trip_id=? AND key='template'";
    internal const string Copy = """
        INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,local_date,date_only,position)
        SELECT json_extract(value,'$.id'),?,json_extract(value,'$.key'),json_extract(value,'$.title'),'activity','optional',?,'template',
          json_extract(value,'$.localDate'),1,json_extract(value,'$.position')
        FROM json_each(?) WHERE 1
        ON CONFLICT(trip_id,key) DO NOTHING
        """;
    internal const string CleanupEntries = "DELETE FROM itinerary_entries WHERE trip_id=? AND source_id=?";
    internal const string CleanupSource = "DELETE FROM sources WHERE trip_id=? AND id=?";
}
