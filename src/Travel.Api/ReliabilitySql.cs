namespace Travel.Api;

internal static class M07Sql
{
    // The global Cosmos coordinator occupies one of the 100 transaction slots.
    private const string InterruptedBatchLimit = "99";
    internal static int InterruptedBatchSize { get; } = int.Parse(InterruptedBatchLimit, System.Globalization.CultureInfo.InvariantCulture);
    internal const string Access = "SELECT role FROM trip_members WHERE trip_id=? AND user_id=?";
    internal const string Trip = """
        SELECT t.id,t.slug,t.title,l.start_date,l.end_date,l.archived_at FROM trips t
        JOIN trip_members m ON m.trip_id=t.id LEFT JOIN trip_lifecycle l ON l.trip_id=t.id
        WHERE t.id=? AND m.user_id=?
        """;
    internal const string Reminder = """
        SELECT r.*,a.source_key FROM m07_reminders r LEFT JOIN m07_reminder_sources a ON a.trip_id=r.trip_id AND a.reminder_id=r.id
        WHERE r.trip_id=? AND r.id=?
        """;
    internal const string ReminderByKey = """
        SELECT r.*,a.source_key FROM m07_reminders r LEFT JOIN m07_reminder_sources a ON a.trip_id=r.trip_id AND a.reminder_id=r.id
        WHERE r.trip_id=? AND r.key=?
        """;
    internal const string Reminders = """
        SELECT r.*,a.source_key FROM m07_reminders r LEFT JOIN m07_reminder_sources a ON a.trip_id=r.trip_id AND a.reminder_id=r.id
        WHERE r.trip_id=? ORDER BY r.due_at,r.id
        """;
    internal const string Schedule = """
        INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at)
        SELECT ?,?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND NOT EXISTS(SELECT 1 FROM m07_reminders WHERE trip_id=? AND key=?) RETURNING *
        """;
    internal const string ScheduleWithSource = """
        INSERT INTO m07_reminder_source_commands(id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at,source_key)
        SELECT ?,?,?,?,?,?,?,?,?,s.key FROM sources s WHERE s.trip_id=?
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=s.trip_id AND user_id=? AND role='owner')
          AND NOT EXISTS(SELECT 1 FROM m07_reminders WHERE trip_id=? AND key=?) AND s.key=?
        RETURNING id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at,source_key,'pending' AS state,
          0 AS attempts,NULL AS claimed_at,NULL AS last_attempt_at,NULL AS last_failure
        """;
    internal const string ReminderSource = "SELECT source_key FROM m07_reminder_sources WHERE trip_id=? AND reminder_id=?";
    internal const string ReminderSources = """
        SELECT reminder_id,source_key FROM m07_reminder_sources
        WHERE trip_id=? AND reminder_id IN (SELECT value FROM json_each(?))
        """;
    internal const string Retry = """
        UPDATE m07_reminders SET state='submitting',attempts=attempts+1,claimed_at=?,last_attempt_at=?,updated_at=?
        WHERE id=? AND trip_id=? AND state='failed' AND due_at<=? AND (? IS NULL OR attempts=?) AND
          EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner') RETURNING *
        """;
    internal const string Due = """
        SELECT r.* FROM m07_reminders r WHERE r.state='pending' AND r.due_at<=? AND (? IS NULL OR r.trip_id=?)
        ORDER BY r.due_at,r.id LIMIT ?
        """;
    internal const string ClaimDue = """
        UPDATE m07_reminders SET state='submitting',attempts=attempts+1,claimed_at=?,last_attempt_at=?,updated_at=?
        WHERE id=? AND trip_id=? AND state='pending' AND due_at<=? RETURNING *
        """;
    internal const string Finish = """
        UPDATE m07_reminders SET state=?,last_failure=?,claimed_at=NULL,updated_at=?
        WHERE trip_id=? AND id=? AND state='submitting' AND attempts=? RETURNING *
        """;
    internal const string Interrupted = """
        UPDATE m07_reminders SET state='failed',last_failure='interrupted',claimed_at=NULL,updated_at=?
        WHERE id IN (SELECT id FROM m07_reminders WHERE state='submitting' AND claimed_at<=? AND (? IS NULL OR trip_id=?)
          ORDER BY claimed_at,id LIMIT
        """ + " " + InterruptedBatchLimit + " " + """
          )
          AND state='submitting'
        RETURNING id
        """;
    internal const string Sources = """
        SELECT s.id,s.key,s.reference,s.type,s.status,s.checked_at,s.url,f.stale,f.max_age_seconds,f.updated_at
        FROM sources s LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE s.trip_id=? ORDER BY s.key
        """;
    internal const string Source = """
        SELECT s.id,s.key,s.reference,s.type,s.status,s.checked_at,s.url,f.stale,f.max_age_seconds,f.updated_at
        FROM sources s LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE s.trip_id=? AND s.key=?
        """;
    internal const string Freshness = """
        INSERT INTO m07_source_commands(id,trip_id,source_id,stale,max_age_seconds,checked_at,updated_at)
        SELECT ?,s.trip_id,s.id,?,?,?,? FROM sources s WHERE s.trip_id=? AND s.key=?
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=s.trip_id AND user_id=? AND role='owner')
        RETURNING source_id
        """;
    internal const string Entries = """
        SELECT id,kind,title,body,created_at,updated_at FROM m07_archive_entries
        WHERE trip_id=? AND (? IS NULL OR kind=?) ORDER BY created_at,id
        """;
    internal const string Entry = "SELECT id,kind,title,body,created_at,updated_at FROM m07_archive_entries WHERE trip_id=? AND id=?";
    internal const string AddEntry = """
        INSERT INTO m07_archive_entries(id,trip_id,kind,title,body,created_at,updated_at)
        SELECT ?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
        RETURNING id,kind,title,body,created_at,updated_at
        """;
    internal const string Itinerary = """
        SELECT i.id,i.key,i.title,i.kind,i.status,i.source_reference,i.local_date,i.starts_at_utc,i.ends_at_utc,i.time_zone,i.date_only,i.position
        FROM itinerary_entries i WHERE i.trip_id=? ORDER BY i.position,i.key
        """;
    internal const string Reservations = """
        SELECT r.id,r.key,COALESCE(v.title,r.title) AS title,COALESCE(v.category,r.category) AS category,
          COALESCE(v.status,r.status) AS status,r.source_reference,
          CASE WHEN v.revision>1 THEN v.starts_at_utc ELSE r.starts_at_utc END AS starts_at_utc,
          CASE WHEN v.revision>1 THEN v.ends_at_utc ELSE r.ends_at_utc END AS ends_at_utc,
          CASE WHEN v.revision>1 THEN v.time_zone ELSE r.time_zone END AS time_zone
        FROM reservations r LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
        WHERE r.trip_id=? ORDER BY r.key
        """;
}
