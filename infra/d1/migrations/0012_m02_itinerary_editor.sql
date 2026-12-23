CREATE TABLE IF NOT EXISTS m02_itinerary_revisions (
  entry_id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), revision INTEGER NOT NULL CHECK(revision>=1),
  UNIQUE(trip_id,entry_id), FOREIGN KEY(trip_id,entry_id) REFERENCES itinerary_entries(trip_id,id) ON DELETE CASCADE
);
CREATE TRIGGER IF NOT EXISTS m02_itinerary_revision_insert AFTER INSERT ON itinerary_entries
BEGIN
  INSERT INTO m02_itinerary_revisions(entry_id,trip_id,revision) VALUES(NEW.id,NEW.trip_id,1)
    ON CONFLICT(entry_id) DO NOTHING;
END;
INSERT INTO m02_itinerary_revisions(entry_id,trip_id,revision)
  SELECT id,trip_id,1 FROM itinerary_entries WHERE 1 ON CONFLICT(entry_id) DO NOTHING;
CREATE TRIGGER IF NOT EXISTS m02_itinerary_import_collision BEFORE INSERT ON trip_imports
WHEN NOT EXISTS(SELECT 1 FROM trip_imports WHERE trip_id=NEW.trip_id AND fixture=NEW.fixture)
  AND EXISTS(SELECT 1 FROM json_each(NEW.payload,'$.itinerary') p JOIN itinerary_entries i ON i.trip_id=NEW.trip_id
    WHERE (i.key=json_extract(p.value,'$.key') OR i.id=json_extract(p.value,'$.id') OR
      i.id=json_extract(p.value,'$.key') OR i.key=json_extract(p.value,'$.id'))
      AND (i.id<>json_extract(p.value,'$.id') OR i.key<>json_extract(p.value,'$.key')))
BEGIN
  SELECT RAISE(IGNORE);
END;
CREATE TABLE IF NOT EXISTS m02_itinerary_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  idempotency_key TEXT NOT NULL, fingerprint TEXT NOT NULL, entry_id TEXT NOT NULL, entry_key TEXT NOT NULL,
  operation TEXT NOT NULL CHECK(operation IN ('create','edit')), revision INTEGER CHECK(revision>=1),
  source_id TEXT, payload TEXT, created_at TEXT NOT NULL, UNIQUE(trip_id,actor_id,idempotency_key)
);
CREATE TRIGGER IF NOT EXISTS m02_itinerary_command AFTER INSERT ON m02_itinerary_commands
BEGIN
  INSERT INTO sources(id,trip_id,key,reference,type,status)
    SELECT NEW.source_id,NEW.trip_id,'manual','manual','manual','unverified' WHERE NEW.operation='create'
    ON CONFLICT(trip_id,key) DO NOTHING;
  SELECT CASE WHEN NEW.operation='create' AND NOT EXISTS(SELECT 1 FROM sources WHERE trip_id=NEW.trip_id AND key='manual'
    AND reference='manual' AND type='manual' AND status='unverified') THEN RAISE(ABORT,'manual source is reserved') END;
  INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,local_date,starts_at_utc,ends_at_utc,time_zone,date_only,position)
    SELECT NEW.entry_id,NEW.trip_id,NEW.entry_key,json_extract(NEW.payload,'$.title'),json_extract(NEW.payload,'$.kind'),
      json_extract(NEW.payload,'$.status'),s.id,'manual',json_extract(NEW.payload,'$.localDate'),json_extract(NEW.payload,'$.startsAtUtc'),
      json_extract(NEW.payload,'$.endsAtUtc'),json_extract(NEW.payload,'$.timeZone'),json_extract(NEW.payload,'$.dateOnly'),json_extract(NEW.payload,'$.position')
    FROM sources s WHERE s.trip_id=NEW.trip_id AND s.key='manual' AND NEW.operation='create';
  UPDATE itinerary_entries SET title=json_extract(NEW.payload,'$.title'),kind=json_extract(NEW.payload,'$.kind'),
    status=json_extract(NEW.payload,'$.status'),local_date=json_extract(NEW.payload,'$.localDate'),starts_at_utc=json_extract(NEW.payload,'$.startsAtUtc'),
    ends_at_utc=json_extract(NEW.payload,'$.endsAtUtc'),time_zone=json_extract(NEW.payload,'$.timeZone'),
    date_only=json_extract(NEW.payload,'$.dateOnly'),position=json_extract(NEW.payload,'$.position')
    WHERE trip_id=NEW.trip_id AND id=NEW.entry_id AND NEW.operation='edit';
  UPDATE m02_itinerary_revisions SET revision=revision+1
    WHERE trip_id=NEW.trip_id AND entry_id=NEW.entry_id AND NEW.operation='edit';
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,CASE NEW.operation WHEN 'create' THEN 'itinerary.create' ELSE 'itinerary.edit' END,
      (SELECT revision FROM m02_itinerary_revisions WHERE entry_id=NEW.entry_id),NEW.created_at);
  UPDATE m02_itinerary_commands SET payload=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(12,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
