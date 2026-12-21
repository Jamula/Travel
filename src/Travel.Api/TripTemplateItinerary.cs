using System.Globalization;
using Travel.Api.Data;

namespace Travel.Api;

public sealed class TripTemplateItinerary(IWorkerGateway data) : ITripTemplateItinerary
{
    public async Task<IReadOnlyList<TemplateEntry>> ReadAsync(string tripId, CancellationToken token)
    {
        var rows = (await data.Query("""
            SELECT title,position,local_date,starts_at_utc,time_zone FROM itinerary_entries
            WHERE trip_id=? ORDER BY position,id
            """, [tripId], token)).Rows;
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
        var lifecycle = (await data.Query("SELECT start_date FROM trip_lifecycle WHERE trip_id=?", [targetTripId], token)).First;
        if (lifecycle?.OptionalText("start_date") is not { } startText) return;
        var start = DateOnly.ParseExact(startText, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sourceId = TokenService.NewId();
        await data.Query("""
            INSERT INTO sources(id,trip_id,key,reference,type,status) VALUES(?,?,'template','template','template','suggested')
            ON CONFLICT(trip_id,key) DO NOTHING
            """, [sourceId, targetTripId], token);
        sourceId = (await data.Query("SELECT id FROM sources WHERE trip_id=? AND key='template'", [targetTripId], token)).First!.Value.Text("id");
        try
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                await data.Query("""
                    INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,local_date,date_only,position)
                    VALUES(?,?,?,?, 'activity','optional',?,'template',?,1,?)
                    ON CONFLICT(trip_id,key) DO NOTHING
                    """, [TokenService.NewId(), targetTripId, $"template-{index + 1}", entry.Title, sourceId,
                    start.AddDays(entry.DayOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entry.SortOrder], token);
            }
        }
        catch (DataUnavailableException)
        {
            await data.Query("DELETE FROM itinerary_entries WHERE trip_id=? AND source_id=?", [targetTripId, sourceId], token);
            await data.Query("DELETE FROM sources WHERE trip_id=? AND id=?", [targetTripId, sourceId], token);
            throw;
        }
    }
}
