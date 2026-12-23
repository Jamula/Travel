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
          i.starts_at_utc,i.ends_at_utc,i.time_zone,i.date_only,i.position,s.status AS source_status,
          s.checked_at AS source_checked_at,f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM itinerary_entries i JOIN sources s ON s.trip_id=i.trip_id AND s.id=i.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE i.trip_id=? ORDER BY i.position,i.key
        """;

    internal const string Reservations = """
        SELECT r.id,r.key,r.title,r.category,r.reference,r.status,r.source_id,r.source_reference,r.starts_at_utc,
          r.ends_at_utc,r.time_zone,s.status AS source_status,s.checked_at AS source_checked_at,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM reservations r JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE r.trip_id=? ORDER BY r.key
        """;

    internal const string Sources = """
        SELECT s.id,s.key,s.reference,s.type,s.status,s.checked_at,s.url,f.stale AS freshness_stale,
          f.max_age_seconds AS freshness_max_age_seconds FROM sources s
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE s.trip_id=? ORDER BY s.key
        """;

    internal const string Source = """
        SELECT s.id,s.key,s.reference,s.type,s.status,s.checked_at,s.url,f.stale AS freshness_stale,
          f.max_age_seconds AS freshness_max_age_seconds FROM sources s
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE s.trip_id=? AND s.key=?
        """;

    // The M07 command trigger applies verification and explicit staleness in one statement.
    internal const string UpdateSource = """
        INSERT INTO m07_source_commands(id,trip_id,source_id,stale,max_age_seconds,checked_at,updated_at)
        SELECT lower(hex(randomblob(16))),s.trip_id,s.id,0,f.max_age_seconds,?,COALESCE(f.updated_at,?) FROM sources s
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE s.trip_id=? AND s.key=?
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        RETURNING source_id AS id,checked_at
        """;

    internal const string Documents = """
        SELECT m.id,d.key,d.object_key,m.title,m.media_type,m.status,m.source_id,m.source_reference,s.status AS source_status,
          s.checked_at AS source_checked_at,f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM travel_documents m JOIN documents d ON d.trip_id=m.trip_id AND d.key=m.key
        JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE m.trip_id=? ORDER BY m.key
        """;

    internal const string Document = """
        SELECT m.id,d.key,d.object_key,m.title,m.media_type,m.status,m.source_id,m.source_reference,s.status AS source_status,
          s.checked_at AS source_checked_at,f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM travel_documents m JOIN documents d ON d.trip_id=m.trip_id AND d.key=m.key
        JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE m.trip_id=? AND m.key=?
        """;

    internal const string Conflicts = """
        SELECT id,target_type,target_id,source_id,other_source_id,detail FROM conflicts WHERE trip_id=? ORDER BY target_id,source_id
        """;

    internal const string Transportation = """
        SELECT l.id,l.key,l.title,l.source_id,l.source_reference,l.reservation_id,l.origin,l.destination,l.starts_at_utc,l.ends_at_utc,
          l.time_zone,l.buffer_minutes,l.required_buffer_minutes,l.status,s.status AS source_status,s.reference AS source_matched_reference,
          s.checked_at AS source_checked_at,s.url AS source_url,f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds,
          r.status AS reservation_status,EXISTS(SELECT 1 FROM conflicts c WHERE c.trip_id=l.trip_id AND c.target_id=l.reservation_id) AS reservation_conflict
        FROM transportation_legs l LEFT JOIN sources s ON s.trip_id=l.trip_id AND s.id=l.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        LEFT JOIN reservations r ON r.trip_id=l.trip_id AND r.id=l.reservation_id
        WHERE l.trip_id=? ORDER BY l.key
        """;

    internal const string Readiness = """
        SELECT trip_id,display_time_zone,dietary_requirement,suitable_options,entry_requirement,entry_status,source_id,
          source_reference,source_url,checked_at FROM travel_readiness WHERE trip_id=?
        """;
}
