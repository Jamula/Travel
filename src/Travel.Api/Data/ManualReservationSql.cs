namespace Travel.Api.Data;

internal static class ManualReservationSql
{
    internal const string List = """
        SELECT r.id,r.key,r.title,r.category,r.reference,r.status,r.source_id,r.source_reference,r.starts_at_utc,r.ends_at_utc,r.time_zone,
          s.key AS source_key,s.status AS source_status,s.checked_at AS source_checked_at,s.url AS source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds,COALESCE(v.revision,1) AS revision
        FROM reservations r JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
        WHERE r.trip_id=? ORDER BY r.key
        """;
    internal const string Read = """
        SELECT r.id,r.key,r.title,r.category,r.reference,r.status,r.source_id,r.source_reference,r.starts_at_utc,r.ends_at_utc,r.time_zone,
          s.key AS source_key,s.status AS source_status,s.checked_at AS source_checked_at,s.url AS source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds,COALESCE(v.revision,1) AS revision
        FROM reservations r JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
        WHERE r.trip_id=? AND r.key=?
        """;
    internal const string Command = """
        INSERT INTO m02_reservation_commands(id,kind,trip_id,actor_id,reservation_id,key,title,category,status,starts_at_utc,ends_at_utc,time_zone,source_id,revision,created_at)
        SELECT ?,?,?,?,?,?,?,?,?,?,?,?,?,?,?
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
          AND ((?='create' AND NOT EXISTS(SELECT 1 FROM reservations WHERE trip_id=? AND key=?))
            OR (?='edit' AND EXISTS(SELECT 1 FROM reservations r WHERE r.trip_id=? AND r.key=?
              AND COALESCE((SELECT revision FROM m02_reservation_revisions v WHERE v.trip_id=r.trip_id AND v.reservation_id=r.id),1)=?)))
        RETURNING id
        """;
}
