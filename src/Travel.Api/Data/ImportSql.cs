namespace Travel.Api.Data;

internal static class ImportSql
{
    internal const string Draft = """
        SELECT id,trip_id,fixture,source,revision,state,payload,selections,import_id,created_import FROM m08_import_drafts WHERE trip_id=? AND id=?
        """;

    internal const string Preview = """
        INSERT INTO m08_import_drafts(id,trip_id,actor_id,fixture,source,created_at,updated_at,revision,state,payload)
        SELECT ?,?,?,?, ?,?,?,1,'draft',?
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        RETURNING id
        """;

    internal const string Existing = "SELECT id FROM trip_imports WHERE trip_id=? AND fixture='SG-TEST'";
    internal const string Known = "SELECT record_key,draft_id FROM m08_import_records WHERE trip_id=?";

    internal const string Confirm = """
        UPDATE m08_import_drafts SET state='confirmed',selections=?,revision=revision+1,updated_at=?,payload=?
        WHERE trip_id=? AND id=? AND revision=? AND state='draft'
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        RETURNING id
        """;

    internal const string Command = """
        INSERT INTO m08_import_commands(id,trip_id,draft_id,actor_id,revision,kind,created_at)
        SELECT ?,?,?,?, ?,?,?
        WHERE EXISTS(SELECT 1 FROM m08_import_drafts WHERE id=? AND trip_id=? AND revision=? AND state=?)
          AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND NOT EXISTS(SELECT 1 FROM m08_import_drafts d WHERE d.id=? AND d.trip_id=? AND d.source='icalendar' AND d.state='confirmed' AND
            EXISTS(SELECT 1 FROM json_each(d.payload,'$.knownOwners') o
              LEFT JOIN m08_import_records r ON r.trip_id=d.trip_id AND r.record_key=json_extract(o.value,'$.key')
              WHERE r.draft_id IS NOT json_extract(o.value,'$.draftId')))
          AND NOT EXISTS(SELECT 1 FROM m08_import_drafts d WHERE d.id=? AND d.trip_id=? AND d.source='synthetic' AND d.state='committed' AND
            EXISTS(SELECT 1 FROM m08_document_versions v JOIN json_each(d.payload,'$.documents') i ON v.key=json_extract(i.value,'$.key')
              WHERE v.trip_id=d.trip_id AND v.revision>1))
          AND NOT EXISTS(SELECT 1 FROM m08_itinerary_owners o JOIN itinerary_entries e ON e.trip_id=o.trip_id AND e.id=o.entry_id
            WHERE o.trip_id=?2 AND o.draft_id=?3 AND ?6='rollback' AND o.snapshot<>json_object('title',e.title,'kind',e.kind,'status',e.status,'source',e.source_id,'reference',e.source_reference,
              'reservation',e.reservation_id,'date',e.local_date,'start',e.starts_at_utc,'end',e.ends_at_utc,'zone',e.time_zone,'dateOnly',e.date_only,'position',e.position))
          AND NOT EXISTS(SELECT 1 FROM m08_readiness_owners o JOIN travel_readiness r ON r.trip_id=o.trip_id
            WHERE o.trip_id=?2 AND o.draft_id=?3 AND ?6='rollback' AND o.snapshot<>json_object('display',r.display_time_zone,'dietary',r.dietary_requirement,
              'options',json(r.suitable_options),'entry',r.entry_requirement,'status',r.entry_status,'source',r.source_id,'reference',r.source_reference,'url',r.source_url,'checked',r.checked_at))
        ON CONFLICT(trip_id,draft_id,kind) DO NOTHING RETURNING id
        """;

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
        SELECT COALESCE(m.id,d.trip_id||':'||d.key) AS id,d.key,d.object_key,COALESCE(m.title,d.key) AS title,
          COALESCE(m.media_type,'application/octet-stream') AS media_type,COALESCE(m.status,'unverified') AS status,
          m.source_id,m.source_reference,s.status AS source_status,s.type AS source_type,s.checked_at AS source_checked_at,s.url AS source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM documents d LEFT JOIN travel_documents m ON m.trip_id=d.trip_id AND m.key=d.key
        LEFT JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE d.trip_id=? ORDER BY d.key
        """;

    internal const string Document = """
        SELECT COALESCE(m.id,d.trip_id||':'||d.key) AS id,d.key,d.object_key,COALESCE(m.title,d.key) AS title,
          COALESCE(m.media_type,'application/octet-stream') AS media_type,COALESCE(m.status,'unverified') AS status,
          m.source_id,m.source_reference,s.status AS source_status,s.type AS source_type,s.checked_at AS source_checked_at,s.url AS source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM documents d LEFT JOIN travel_documents m ON m.trip_id=d.trip_id AND m.key=d.key
        LEFT JOIN sources s ON s.trip_id=m.trip_id AND s.id=m.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE d.trip_id=? AND d.key=?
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
        SELECT r.trip_id,r.display_time_zone,r.dietary_requirement,r.suitable_options,r.entry_requirement,r.entry_status,r.source_id,
          r.source_reference,r.source_url,r.checked_at,s.status AS source_status,s.type AS source_type,s.checked_at AS source_checked_at,s.url AS linked_source_url,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds
        FROM travel_readiness r LEFT JOIN sources s ON s.trip_id=r.trip_id AND s.id=r.source_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE r.trip_id=?
        """;
}
