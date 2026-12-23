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
  import_id TEXT NOT NULL, PRIMARY KEY(trip_id,record_key)
);
CREATE TRIGGER IF NOT EXISTS m08_import_commit AFTER INSERT ON m08_import_commands WHEN NEW.kind='commit'
BEGIN
  SELECT CASE WHEN (SELECT state FROM m08_import_drafts WHERE id=NEW.draft_id)='confirmed' THEN 1 ELSE RAISE(ABORT,'import not confirmed') END;
  UPDATE m08_import_drafts SET import_id=COALESCE((SELECT id FROM trip_imports WHERE trip_id=NEW.trip_id AND fixture='SG-TEST'),NEW.id),
    created_import=CASE WHEN EXISTS(SELECT 1 FROM trip_imports WHERE trip_id=NEW.trip_id AND fixture='SG-TEST') THEN 0 ELSE 1 END
    WHERE id=NEW.draft_id AND source='synthetic';
  INSERT INTO trip_imports(id,trip_id,fixture,actor_id,created_at,runs,payload)
    SELECT d.import_id,d.trip_id,d.fixture,NEW.actor_id,NEW.created_at,1,d.payload FROM m08_import_drafts d
    WHERE d.id=NEW.draft_id AND d.source='synthetic' AND d.created_import=1;
  UPDATE m08_import_drafts SET import_id=NEW.id WHERE id=NEW.draft_id AND source='icalendar';
  INSERT INTO sources(id,trip_id,key,reference,type,status,checked_at,url)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.reference'),
      json_extract(value,'$.type'),json_extract(value,'$.status'),json_extract(value,'$.checkedAt'),json_extract(value,'$.url')
    FROM m08_import_drafts d,json_each(d.payload,'$.sources') WHERE d.id=NEW.draft_id AND d.source='icalendar'
    ON CONFLICT(trip_id,key) DO NOTHING;
  INSERT INTO m08_import_records(trip_id,record_key,draft_id,import_id)
    SELECT NEW.trip_id,json_extract(value,'$.key'),NEW.draft_id,NEW.id FROM m08_import_drafts d,json_each(d.payload,'$.itinerary')
    WHERE d.id=NEW.draft_id AND d.source='icalendar'
    ON CONFLICT(trip_id,record_key) DO NOTHING;
  INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,reservation_id,local_date,starts_at_utc,ends_at_utc,time_zone,date_only,position)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.title'),
      json_extract(value,'$.kind'),json_extract(value,'$.status'),json_extract(value,'$.sourceId'),json_extract(value,'$.sourceReference'),
      json_extract(value,'$.reservationId'),json_extract(value,'$.localDate'),json_extract(value,'$.startsAtUtc'),
      json_extract(value,'$.endsAtUtc'),json_extract(value,'$.timeZone'),json_extract(value,'$.dateOnly'),json_extract(value,'$.position')
    FROM m08_import_drafts d,json_each(d.payload,'$.itinerary')
    WHERE d.id=NEW.draft_id AND d.source='icalendar'
      AND EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.record_key=json_extract(value,'$.key') AND r.draft_id=NEW.draft_id)
    ON CONFLICT(trip_id,key) DO NOTHING;
  UPDATE m08_import_drafts SET created_import=CASE WHEN EXISTS(SELECT 1 FROM m08_import_records WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id) THEN 1 ELSE 0 END
    WHERE id=NEW.draft_id AND source='icalendar';
  UPDATE m08_import_drafts SET state='committed',revision=revision+1,updated_at=NEW.created_at WHERE id=NEW.draft_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'import.commit',(SELECT revision FROM m08_import_drafts WHERE id=NEW.draft_id),NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m08_import_rollback AFTER INSERT ON m08_import_commands WHEN NEW.kind='rollback'
BEGIN
  SELECT CASE WHEN (SELECT state FROM m08_import_drafts WHERE id=NEW.draft_id)='committed' AND
    (SELECT created_import FROM m08_import_drafts WHERE id=NEW.draft_id)=1 THEN 1 ELSE RAISE(ABORT,'import cannot roll back') END;
  DELETE FROM conflicts WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.conflicts') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM transportation_legs WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.transportation') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM travel_readiness WHERE trip_id=NEW.trip_id AND EXISTS(SELECT 1 FROM m08_import_drafts WHERE id=NEW.draft_id AND source='synthetic');
  DELETE FROM travel_documents WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.documents') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM documents WHERE trip_id=NEW.trip_id AND key IN
    (SELECT json_extract(value,'$.key') FROM m08_import_drafts d,json_each(d.payload,'$.documents') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM itinerary_entries WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.itinerary') WHERE d.id=NEW.draft_id AND
      (d.source='synthetic' OR EXISTS(SELECT 1 FROM m08_import_records r WHERE r.trip_id=NEW.trip_id AND r.draft_id=NEW.draft_id AND r.record_key=json_extract(value,'$.key'))));
  DELETE FROM reservations WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.reservations') WHERE d.id=NEW.draft_id AND d.source='synthetic');
  DELETE FROM sources WHERE trip_id=NEW.trip_id AND id IN
    (SELECT json_extract(value,'$.id') FROM m08_import_drafts d,json_each(d.payload,'$.sources') WHERE d.id=NEW.draft_id) AND
    NOT EXISTS(SELECT 1 FROM itinerary_entries i WHERE i.trip_id=NEW.trip_id AND i.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM reservations r WHERE r.trip_id=NEW.trip_id AND r.source_id=sources.id) AND
    NOT EXISTS(SELECT 1 FROM travel_documents t WHERE t.trip_id=NEW.trip_id AND t.source_id=sources.id);
  DELETE FROM trip_imports WHERE trip_id=NEW.trip_id AND id IN
    (SELECT import_id FROM m08_import_drafts WHERE id=NEW.draft_id AND source='synthetic');
  DELETE FROM m08_import_records WHERE trip_id=NEW.trip_id AND draft_id=NEW.draft_id;
  UPDATE m08_import_drafts SET state='rolled_back',revision=revision+1,updated_at=NEW.created_at WHERE id=NEW.draft_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'import.rollback',(SELECT revision FROM m08_import_drafts WHERE id=NEW.draft_id),NEW.created_at);
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
