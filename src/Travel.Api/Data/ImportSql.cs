namespace Travel.Api.Data;

internal static class ImportSql
{
    internal const string Import = """
        INSERT INTO trip_imports(id,trip_id,fixture,actor_id,created_at,runs,payload) VALUES(?,?,?,?,?,1,?)
        ON CONFLICT(trip_id,fixture) DO UPDATE SET runs=trip_imports.runs+1
        RETURNING id,trip_id,fixture,runs
        """;

    internal const string Itinerary = """
        SELECT i.id,i.key,i.title,i.kind,i.status,i.source_id,i.source_reference,i.reservation_id,i.local_date,
          i.starts_at_utc,i.ends_at_utc,i.time_zone,i.date_only,i.position,s.status AS source_status
        FROM itinerary_entries i JOIN sources s ON s.trip_id=i.trip_id AND s.id=i.source_id
        WHERE i.trip_id=? ORDER BY i.position,i.key
        """;

    internal const string Reservations = """
        SELECT r.id,r.key,r.title,r.category,r.reference,r.status,r.source_id,r.source_reference,r.starts_at_utc,
          r.ends_at_utc,r.time_zone,s.status AS source_status
        FROM reservations r JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        WHERE r.trip_id=? ORDER BY r.key
        """;

    internal const string Sources = """
        SELECT id,key,reference,type,status,checked_at,url FROM sources WHERE trip_id=? ORDER BY key
        """;

    internal const string Source = """
        SELECT id,key,reference,type,status,checked_at,url FROM sources WHERE trip_id=? AND key=?
        """;

    internal const string UpdateSource = """
        UPDATE sources SET checked_at=? WHERE trip_id=? AND key=?
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        RETURNING id,key,reference,type,status,checked_at,url
        """;

    internal const string Documents = """
        SELECT m.id,d.key,d.object_key,m.title,m.media_type,m.status,m.source_id,m.source_reference,s.status AS source_status
        FROM travel_documents m JOIN documents d ON d.trip_id=m.trip_id AND d.key=m.key
        JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id WHERE m.trip_id=? ORDER BY m.key
        """;

    internal const string Document = """
        SELECT m.id,d.key,d.object_key,m.title,m.media_type,m.status,m.source_id,m.source_reference,s.status AS source_status
        FROM travel_documents m JOIN documents d ON d.trip_id=m.trip_id AND d.key=m.key
        JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id WHERE m.trip_id=? AND m.key=?
        """;

    internal const string Conflicts = """
        SELECT id,target_type,target_id,source_id,other_source_id,detail FROM conflicts WHERE trip_id=? ORDER BY target_id,source_id
        """;

    internal const string Transportation = """
        SELECT id,key,title,source_id,source_reference,reservation_id,origin,destination,starts_at_utc,ends_at_utc,
          time_zone,buffer_minutes,required_buffer_minutes,status FROM transportation_legs WHERE trip_id=? ORDER BY key
        """;

    internal const string Readiness = """
        SELECT trip_id,display_time_zone,dietary_requirement,suitable_options,entry_requirement,entry_status,source_id,
          source_reference,source_url,checked_at FROM travel_readiness WHERE trip_id=?
        """;
}
