namespace Travel.Api.Data;

internal static class ManualReservationSql
{
    internal const string List = """
        SELECT r.id,r.key,COALESCE(v.title,r.title) AS title,COALESCE(v.category,r.category) AS category,
          COALESCE(v.status,r.status) AS status,r.source_id,r.source_reference,
          CASE WHEN v.revision>1 THEN v.starts_at_utc ELSE r.starts_at_utc END AS starts_at_utc,
          CASE WHEN v.revision>1 THEN v.ends_at_utc ELSE r.ends_at_utc END AS ends_at_utc,
          CASE WHEN v.revision>1 THEN v.time_zone ELSE r.time_zone END AS time_zone,
          r.title AS original_title,r.category AS original_category,r.status AS original_status,
          r.starts_at_utc AS original_starts_at_utc,r.ends_at_utc AS original_ends_at_utc,r.time_zone AS original_time_zone,
          s.key AS source_key,s.status AS source_status,s.checked_at AS source_checked_at,s.url AS source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds,COALESCE(v.revision,1) AS revision
        FROM reservations r JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
        WHERE r.trip_id=? ORDER BY r.key
        """;
    internal const string Read = """
        SELECT r.id,r.key,COALESCE(v.title,r.title) AS title,COALESCE(v.category,r.category) AS category,
          COALESCE(v.status,r.status) AS status,r.source_id,r.source_reference,
          CASE WHEN v.revision>1 THEN v.starts_at_utc ELSE r.starts_at_utc END AS starts_at_utc,
          CASE WHEN v.revision>1 THEN v.ends_at_utc ELSE r.ends_at_utc END AS ends_at_utc,
          CASE WHEN v.revision>1 THEN v.time_zone ELSE r.time_zone END AS time_zone,
          r.title AS original_title,r.category AS original_category,r.status AS original_status,
          r.starts_at_utc AS original_starts_at_utc,r.ends_at_utc AS original_ends_at_utc,r.time_zone AS original_time_zone,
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
    internal const string CreateCommand = """
        SELECT id,fingerprint,result FROM m02_reservation_create_commands WHERE trip_id=? AND actor_id=? AND idempotency_key=?
        """;
    internal const string Create = """
        INSERT INTO m02_reservation_create_commands(id,trip_id,actor_id,idempotency_key,fingerprint,result,created_at)
        SELECT ?,?,?,?,?,?,?
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
          AND NOT EXISTS(SELECT 1 FROM reservations WHERE trip_id=? AND key=?)
          AND NOT EXISTS(SELECT 1 FROM m02_reservation_create_commands WHERE trip_id=? AND actor_id=? AND idempotency_key=?)
        ON CONFLICT(trip_id,actor_id,idempotency_key) DO NOTHING
        RETURNING id
        """;
}
