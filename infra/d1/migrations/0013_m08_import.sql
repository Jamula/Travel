CREATE TABLE IF NOT EXISTS m08_import_drafts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  fixture TEXT, source TEXT NOT NULL CHECK(source IN ('synthetic','icalendar')), created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
  revision INTEGER NOT NULL CHECK(revision>=1), state TEXT NOT NULL CHECK(state IN ('draft','confirmed','committed','rolled_back')),
  payload TEXT NOT NULL CHECK(json_valid(payload)), selections TEXT NOT NULL DEFAULT '[]' CHECK(json_valid(selections)),
  import_id TEXT, created_import INTEGER NOT NULL DEFAULT 0 CHECK(created_import IN (0,1))
);
CREATE INDEX IF NOT EXISTS m08_drafts_by_trip ON m08_import_drafts(trip_id,created_at);
CREATE TABLE IF NOT EXISTS m08_import_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  actor_id TEXT NOT NULL REFERENCES users(id), revision INTEGER NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('commit','rollback')),
  created_at TEXT NOT NULL, UNIQUE(trip_id,draft_id,kind)
);
CREATE TABLE IF NOT EXISTS m08_import_records (
  trip_id TEXT NOT NULL REFERENCES trips(id), record_key TEXT NOT NULL, draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  import_id TEXT NOT NULL, candidate_id TEXT, payload TEXT, PRIMARY KEY(trip_id,record_key)
);
CREATE TABLE IF NOT EXISTS m08_import_versions (
  trip_id TEXT NOT NULL REFERENCES trips(id), record_key TEXT NOT NULL, draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  prior_record TEXT, prior_entry TEXT, prior_revision INTEGER, current_revision INTEGER, PRIMARY KEY(trip_id,record_key,draft_id)
);
CREATE TABLE IF NOT EXISTS m08_document_versions (
  trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=1),
  PRIMARY KEY(trip_id,key), FOREIGN KEY(trip_id,key) REFERENCES documents(trip_id,key)
);
CREATE TABLE IF NOT EXISTS m08_source_owners (
  trip_id TEXT NOT NULL REFERENCES trips(id), source_id TEXT NOT NULL, draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  PRIMARY KEY(trip_id,source_id)
);
CREATE TABLE IF NOT EXISTS m08_itinerary_owners (
  trip_id TEXT NOT NULL REFERENCES trips(id), entry_id TEXT NOT NULL, draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  snapshot TEXT NOT NULL, PRIMARY KEY(trip_id,entry_id,draft_id)
);
CREATE TABLE IF NOT EXISTS m08_reservation_owners (
  trip_id TEXT NOT NULL REFERENCES trips(id), reservation_id TEXT NOT NULL, draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id),
  snapshot TEXT NOT NULL, PRIMARY KEY(trip_id,reservation_id,draft_id)
);
CREATE TABLE IF NOT EXISTS m08_readiness_owners (
  trip_id TEXT NOT NULL REFERENCES trips(id), draft_id TEXT NOT NULL REFERENCES m08_import_drafts(id), snapshot TEXT NOT NULL,
  PRIMARY KEY(trip_id,draft_id)
);
CREATE TRIGGER IF NOT EXISTS m08_document_revision AFTER UPDATE OF created_by,created_at ON documents
BEGIN
  INSERT INTO m08_document_versions(trip_id,key,revision) VALUES(NEW.trip_id,NEW.key,2)
    ON CONFLICT(trip_id,key) DO UPDATE SET revision=revision+1;
END;
DROP TRIGGER IF EXISTS m08_import_commit;
CREATE TRIGGER IF NOT EXISTS m08_import_commit AFTER INSERT ON m08_import_commands WHEN NEW.kind='commit'
BEGIN
  SELECT CASE WHEN (SELECT state FROM m08_import_drafts WHERE id=NEW.draft_id)='confirmed' THEN 1 ELSE RAISE(ABORT,'import not confirmed') END;
  UPDATE m08_import_drafts SET import_id=COALESCE((SELECT id FROM trip_imports WHERE trip_id=NEW.trip_id AND fixture='SG-TEST'),NEW.id),
    created_import=CASE WHEN EXISTS(SELECT 1 FROM trip_imports WHERE trip_id=NEW.trip_id AND fixture='SG-TEST') THEN 0 ELSE 1 END
    WHERE id=NEW.draft_id AND source='synthetic';
  INSERT OR IGNORE INTO m08_source_owners(trip_id,source_id,draft_id)
    SELECT NEW.trip_id,json_extract(value,'$.id'),NEW.draft_id FROM m08_import_drafts d,json_each(d.payload,'$.sources')
    WHERE d.id=NEW.draft_id AND d.source='synthetic' AND d.created_import=1 AND
      NOT EXISTS(SELECT 1 FROM sources s WHERE s.trip_id=NEW.trip_id AND s.id=json_extract(value,'$.id'));
  INSERT INTO trip_imports(id,trip_id,fixture,actor_id,created_at,runs,payload)
    SELECT d.import_id,d.trip_id,d.fixture,NEW.actor_id,NEW.created_at,1,d.payload FROM m08_import_drafts d
    WHERE d.id=NEW.draft_id AND d.source='synthetic' AND d.created_import=1;
  SELECT CASE WHEN EXISTS(SELECT 1 FROM m08_import_drafts d WHERE d.id=NEW.draft_id AND d.source='synthetic' AND d.created_import=1
    AND NOT EXISTS(SELECT 1 FROM trip_imports i WHERE i.id=d.import_id AND i.trip_id=d.trip_id)) THEN RAISE(ABORT,'synthetic import collision') END;
  UPDATE m08_import_drafts SET import_id=NEW.id WHERE id=NEW.draft_id AND source='icalendar';
  INSERT INTO m08_import_versions(trip_id,record_key,draft_id,prior_record,prior_entry,prior_revision)
    SELECT NEW.trip_id,json_extract(i.value,'$.key'),NEW.draft_id,
      (SELECT json_object('draft_id',r.draft_id,'import_id',r.import_id,'candidate_id',r.candidate_id,'payload',json(r.payload)) FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.record_key=json_extract(i.value,'$.key')),
      (SELECT json_object('id',e.id,'key',e.key,'title',e.title,'kind',e.kind,'status',e.status,'source_id',e.source_id,'source_reference',e.source_reference,
        'reservation_id',e.reservation_id,'local_date',e.local_date,'starts_at_utc',e.starts_at_utc,'ends_at_utc',e.ends_at_utc,'time_zone',e.time_zone,'date_only',e.date_only,'position',e.position)
        FROM itinerary_entries e WHERE e.trip_id=NEW.trip_id AND e.key=json_extract(i.value,'$.key')),
      (SELECT revision FROM m02_itinerary_revisions WHERE trip_id=NEW.trip_id AND entry_id=(SELECT id FROM itinerary_entries WHERE trip_id=NEW.trip_id AND key=json_extract(i.value,'$.key')))
    FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') i
    WHERE d.id=NEW.draft_id AND d.source='icalendar' AND (NOT EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.record_key=json_extract(i.value,'$.key'))
      OR EXISTS(SELECT 1 FROM json_each(d.selections) s WHERE json_extract(s.value,'$.conflictId')='duplicate:'||json_extract(i.value,'$.key') AND json_extract(s.value,'$.choice')='accept-import'));
  SELECT CASE WHEN EXISTS(SELECT 1 FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') i JOIN itinerary_entries e ON e.trip_id=NEW.trip_id
      AND (e.key=json_extract(i.value,'$.key') OR e.id=json_extract(i.value,'$.id') OR e.id=json_extract(i.value,'$.key') OR e.key=json_extract(i.value,'$.id'))
      WHERE d.id=NEW.draft_id AND d.source='icalendar' AND
        NOT EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.record_key=e.key AND r.record_key=json_extract(i.value,'$.key') AND e.id=json_extract(i.value,'$.id')))
    THEN RAISE(ABORT,'manual itinerary collision') END;
  INSERT OR IGNORE INTO m08_source_owners(trip_id,source_id,draft_id)
    SELECT NEW.trip_id,json_extract(value,'$.id'),NEW.draft_id FROM m08_import_drafts d,json_each(d.payload,'$.sources')
    WHERE d.id=NEW.draft_id AND d.source='icalendar' AND
      EXISTS(SELECT 1 FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id) AND
      NOT EXISTS(SELECT 1 FROM sources s WHERE s.trip_id=NEW.trip_id AND (s.id=json_extract(value,'$.id') OR s.key=json_extract(value,'$.key')));
  INSERT INTO sources(id,trip_id,key,reference,type,status,checked_at,url)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.reference'),
      json_extract(value,'$.type'),json_extract(value,'$.status'),json_extract(value,'$.checkedAt'),json_extract(value,'$.url')
    FROM m08_import_drafts d,json_each(d.payload,'$.sources') WHERE d.id=NEW.draft_id AND d.source='icalendar' AND
      EXISTS(SELECT 1 FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id)
    ON CONFLICT(trip_id,key) DO NOTHING;
  INSERT INTO m08_import_records(trip_id,record_key,draft_id,import_id,candidate_id,payload)
    SELECT NEW.trip_id,json_extract(i.value,'$.key'),NEW.draft_id,NEW.id,json_extract(i.value,'$.candidateId'),
      (SELECT c.value FROM json_each(d.payload,'$.candidates') c WHERE json_extract(c.value,'$.candidateId')=json_extract(i.value,'$.candidateId'))
    FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') i
    WHERE d.id=NEW.draft_id AND d.source='icalendar' AND EXISTS(SELECT 1 FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.record_key=json_extract(i.value,'$.key') AND v.draft_id=NEW.draft_id)
    ON CONFLICT(trip_id,record_key) DO UPDATE SET draft_id=excluded.draft_id,import_id=excluded.import_id,candidate_id=excluded.candidate_id,payload=excluded.payload;
  INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,reservation_id,local_date,starts_at_utc,ends_at_utc,time_zone,date_only,position)
    SELECT json_extract(i.value,'$.id'),NEW.trip_id,json_extract(i.value,'$.key'),json_extract(i.value,'$.title'),
      json_extract(i.value,'$.kind'),json_extract(i.value,'$.status'),
      COALESCE((SELECT s.id FROM sources s JOIN json_each(d.payload,'$.sources') p ON s.key=json_extract(p.value,'$.key')
        WHERE s.trip_id=NEW.trip_id AND json_extract(p.value,'$.id')=json_extract(i.value,'$.sourceId')),json_extract(i.value,'$.sourceId')),
      json_extract(i.value,'$.sourceReference'),json_extract(i.value,'$.reservationId'),json_extract(i.value,'$.localDate'),json_extract(i.value,'$.startsAtUtc'),
      json_extract(i.value,'$.endsAtUtc'),json_extract(i.value,'$.timeZone'),json_extract(i.value,'$.dateOnly'),json_extract(i.value,'$.position')
    FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') i
    WHERE d.id=NEW.draft_id AND d.source='icalendar'
      AND EXISTS(SELECT 1 FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.record_key=json_extract(i.value,'$.key') AND v.draft_id=NEW.draft_id)
    ON CONFLICT(trip_id,key) DO UPDATE SET title=excluded.title,kind=excluded.kind,status=excluded.status,source_id=excluded.source_id,source_reference=excluded.source_reference,
      reservation_id=excluded.reservation_id,local_date=excluded.local_date,starts_at_utc=excluded.starts_at_utc,ends_at_utc=excluded.ends_at_utc,time_zone=excluded.time_zone,date_only=excluded.date_only,position=excluded.position;
  UPDATE m02_itinerary_revisions SET revision=revision+1 WHERE trip_id=NEW.trip_id AND entry_id IN
    (SELECT id FROM itinerary_entries i JOIN m08_import_versions v ON v.trip_id=i.trip_id AND v.record_key=i.key
      WHERE v.draft_id=NEW.draft_id AND v.prior_entry IS NOT NULL);
  UPDATE m08_import_versions SET current_revision=(SELECT revision FROM m02_itinerary_revisions WHERE trip_id=NEW.trip_id AND entry_id=
    (SELECT id FROM itinerary_entries WHERE trip_id=NEW.trip_id AND key=m08_import_versions.record_key)) WHERE draft_id=NEW.draft_id;
  UPDATE m08_import_drafts SET created_import=CASE WHEN EXISTS(SELECT 1 FROM m08_import_records WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id) THEN 1 ELSE 0 END
    WHERE id=NEW.draft_id AND source='icalendar';
  INSERT OR REPLACE INTO m08_itinerary_owners(trip_id,entry_id,draft_id,snapshot)
    SELECT NEW.trip_id,e.id,NEW.draft_id,json_object('title',e.title,'kind',e.kind,'status',e.status,'source',e.source_id,'reference',e.source_reference,
      'reservation',e.reservation_id,'date',e.local_date,'start',e.starts_at_utc,'end',e.ends_at_utc,'zone',e.time_zone,'dateOnly',e.date_only,'position',e.position)
    FROM itinerary_entries e JOIN m08_import_drafts d ON d.id=NEW.draft_id
    JOIN json_each(d.payload,'$.itinerary') i ON json_extract(i.value,'$.key')=e.key
    WHERE e.trip_id=NEW.trip_id AND (d.source='synthetic' AND d.created_import=1 OR d.source='icalendar' AND
      EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.record_key=e.key AND r.draft_id=NEW.draft_id));
  INSERT OR IGNORE INTO m08_readiness_owners(trip_id,draft_id,snapshot)
    SELECT NEW.trip_id,NEW.draft_id,json_object('display',display_time_zone,'dietary',dietary_requirement,'options',json(suitable_options),'entry',entry_requirement,'status',entry_status,'source',source_id,'reference',source_reference,'url',source_url,'checked',checked_at)
    FROM travel_readiness WHERE trip_id=NEW.trip_id AND EXISTS(SELECT 1 FROM m08_import_drafts WHERE id=NEW.draft_id AND source='synthetic' AND created_import=1);
  INSERT OR IGNORE INTO m08_reservation_owners(trip_id,reservation_id,draft_id,snapshot)
    SELECT NEW.trip_id,r.id,NEW.draft_id,json_object('key',r.key,'title',r.title,'category',r.category,'reference',r.reference,'status',r.status,
      'source',r.source_id,'sourceReference',r.source_reference,'start',r.starts_at_utc,'end',r.ends_at_utc,'zone',r.time_zone)
    FROM reservations r JOIN m08_import_drafts d ON d.id=NEW.draft_id JOIN json_each(d.payload,'$.reservations') i ON json_extract(i.value,'$.id')=r.id
    WHERE r.trip_id=NEW.trip_id AND d.source='synthetic' AND d.created_import=1;
  UPDATE m08_import_drafts SET state='committed',revision=revision+1,updated_at=NEW.created_at WHERE id=NEW.draft_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'import.commit',(SELECT revision FROM m08_import_drafts WHERE id=NEW.draft_id),NEW.created_at);
END;
DROP TRIGGER IF EXISTS m08_import_rollback;
CREATE TRIGGER IF NOT EXISTS m08_import_rollback BEFORE INSERT ON m08_import_commands WHEN NEW.kind='rollback'
BEGIN
  SELECT CASE WHEN (SELECT state FROM m08_import_drafts WHERE id=NEW.draft_id)='committed' AND
    (SELECT created_import FROM m08_import_drafts WHERE id=NEW.draft_id)=1 THEN 1 ELSE RAISE(ABORT,'import cannot roll back') END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM m08_import_versions v LEFT JOIN m08_import_records r ON r.trip_id=v.trip_id AND r.record_key=v.record_key
    WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id AND (r.draft_id IS NULL OR r.draft_id<>NEW.draft_id)) THEN 1 ELSE RAISE(IGNORE) END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM m08_itinerary_owners o LEFT JOIN itinerary_entries e ON e.trip_id=o.trip_id AND e.id=o.entry_id
    WHERE o.trip_id=NEW.trip_id AND o.draft_id=NEW.draft_id AND (e.id IS NULL OR o.snapshot<>json_object('title',e.title,'kind',e.kind,'status',e.status,
      'source',e.source_id,'reference',e.source_reference,'reservation',e.reservation_id,'date',e.local_date,'start',e.starts_at_utc,'end',e.ends_at_utc,
      'zone',e.time_zone,'dateOnly',e.date_only,'position',e.position))) THEN 1 ELSE RAISE(IGNORE) END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM m08_reservation_owners o LEFT JOIN reservations r ON r.trip_id=o.trip_id AND r.id=o.reservation_id
    WHERE o.trip_id=NEW.trip_id AND o.draft_id=NEW.draft_id AND (r.id IS NULL OR o.snapshot<>json_object('key',r.key,'title',r.title,'category',r.category,
      'reference',r.reference,'status',r.status,'source',r.source_id,'sourceReference',r.source_reference,'start',r.starts_at_utc,'end',r.ends_at_utc,
      'zone',r.time_zone))) THEN 1 ELSE RAISE(IGNORE) END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM m08_readiness_owners o LEFT JOIN travel_readiness r ON r.trip_id=o.trip_id
    WHERE o.trip_id=NEW.trip_id AND o.draft_id=NEW.draft_id AND (r.trip_id IS NULL OR o.snapshot<>json_object('display',r.display_time_zone,
      'dietary',r.dietary_requirement,'options',json(r.suitable_options),'entry',r.entry_requirement,'status',r.entry_status,'source',r.source_id,
      'reference',r.source_reference,'url',r.source_url,'checked',r.checked_at))) THEN 1 ELSE RAISE(IGNORE) END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM m08_import_drafts d,json_each(d.payload,'$.documents') i
    LEFT JOIN m08_document_versions v ON v.trip_id=d.trip_id AND v.key=json_extract(i.value,'$.key')
    WHERE d.id=NEW.draft_id AND d.trip_id=NEW.trip_id AND d.source='synthetic' AND COALESCE(v.revision,1)>1)
    THEN 1 ELSE RAISE(IGNORE) END;
  DELETE FROM conflicts WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.conflicts') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM transportation_legs WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.transportation') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM travel_readiness WHERE trip_id=NEW.trip_id AND EXISTS(SELECT 1 FROM m08_readiness_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id);
  DELETE FROM m08_readiness_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  DELETE FROM travel_documents WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.documents') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM m08_document_versions WHERE trip_id=NEW.trip_id AND key IN
    (SELECT json_extract(value,'$.key') FROM m08_import_drafts d,json_each(d.payload,'$.documents') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM documents WHERE trip_id=NEW.trip_id AND key IN
    (SELECT json_extract(value,'$.key') FROM m08_import_drafts d,json_each(d.payload,'$.documents') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM itinerary_entries WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') WHERE d.id=NEW.draft_id AND
      (d.source='synthetic' OR EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.draft_id=NEW.draft_id AND r.record_key=json_extract(value,'$.key'))));
  INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,reservation_id,local_date,starts_at_utc,ends_at_utc,time_zone,date_only,position)
    SELECT json_extract(prior_entry,'$.id'),NEW.trip_id,json_extract(prior_entry,'$.key'),json_extract(prior_entry,'$.title'),json_extract(prior_entry,'$.kind'),
      json_extract(prior_entry,'$.status'),json_extract(prior_entry,'$.source_id'),json_extract(prior_entry,'$.source_reference'),json_extract(prior_entry,'$.reservation_id'),
      json_extract(prior_entry,'$.local_date'),json_extract(prior_entry,'$.starts_at_utc'),json_extract(prior_entry,'$.ends_at_utc'),json_extract(prior_entry,'$.time_zone'),
      json_extract(prior_entry,'$.date_only'),json_extract(prior_entry,'$.position')
    FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id AND v.prior_entry IS NOT NULL AND
      EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=v.trip_id AND r.record_key=v.record_key AND r.draft_id=NEW.draft_id);
  UPDATE m02_itinerary_revisions SET revision=MAX(COALESCE((SELECT MAX(COALESCE(v.prior_revision,1),COALESCE(v.current_revision,1))+1 FROM m08_import_versions v
      WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id AND v.prior_entry IS NOT NULL AND
      json_extract(v.prior_entry,'$.id')=m02_itinerary_revisions.entry_id),1),revision)
    WHERE trip_id=NEW.trip_id AND entry_id IN (SELECT json_extract(prior_entry,'$.id') FROM m08_import_versions WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id AND prior_entry IS NOT NULL);
  INSERT INTO m08_import_records(trip_id,record_key,draft_id,import_id,candidate_id,payload)
    SELECT NEW.trip_id,record_key,json_extract(prior_record,'$.draft_id'),json_extract(prior_record,'$.import_id'),json_extract(prior_record,'$.candidate_id'),json_extract(prior_record,'$.payload')
    FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id AND v.prior_record IS NOT NULL AND
      EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=v.trip_id AND r.record_key=v.record_key AND r.draft_id=NEW.draft_id)
    ON CONFLICT(trip_id,record_key) DO UPDATE SET draft_id=excluded.draft_id,import_id=excluded.import_id,candidate_id=excluded.candidate_id,payload=excluded.payload;
  DELETE FROM m08_import_records WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id AND EXISTS(
    SELECT 1 FROM m08_import_versions v WHERE v.trip_id=NEW.trip_id AND v.draft_id=NEW.draft_id AND v.record_key=m08_import_records.record_key AND v.prior_record IS NULL);
  DELETE FROM m08_import_versions WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  DELETE FROM m08_itinerary_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  DELETE FROM reservations WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.reservations') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM m08_reservation_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  DELETE FROM sources WHERE trip_id=NEW.trip_id AND id IN
    (SELECT source_id FROM m08_source_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id) AND
    NOT EXISTS(SELECT 1 FROM itinerary_entries i WHERE i.trip_id=NEW.trip_id AND i.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM reservations r WHERE r.trip_id=NEW.trip_id AND r.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM travel_documents t WHERE t.trip_id=NEW.trip_id AND t.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM m07_source_freshness f WHERE f.trip_id=NEW.trip_id AND f.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM m07_source_commands c WHERE c.trip_id=NEW.trip_id AND c.source_id=sources.id);
  DELETE FROM m08_source_owners WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  DELETE FROM trip_imports WHERE trip_id=NEW.trip_id AND id IN
    (SELECT import_id FROM m08_import_drafts WHERE id=NEW.draft_id AND source='synthetic');
  UPDATE m08_import_drafts SET state='rolled_back',revision=revision+1,updated_at=NEW.created_at WHERE id=NEW.draft_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'import.rollback',(SELECT revision FROM m08_import_drafts WHERE id=NEW.draft_id),NEW.created_at);
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(13,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
